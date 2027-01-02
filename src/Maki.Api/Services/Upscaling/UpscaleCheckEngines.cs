using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Io;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The engine modes of <see cref="UpscaleCheck"/>, each in the config dir it was given.
/// <list type="bullet">
/// <item><c>devices</c>: the sysfs list with the discrete or integrated guess and access, this process's groups, and the
/// <c>devices</c> probe with the runtime's environment. "no Intel GPU" when sysfs lists none, and then no child
/// starts.</item>
/// <item><c>compare</c>: every page and the synthetic ones through the GPU and through ONNX Runtime on the same 256 px
/// plan, tile by tile; stops at the first tile more than <see cref="UpscaleProbe.GpuLevels"/> levels off.</item>
/// <item><c>bench</c>: whole pages per engine, each engine and model in a child of its own (so peaks do not mix), in
/// order then reversed; decode, tile stage and finish per page, and memory.</item>
/// <item><c>lifecycle</c>: one engine per child: a burst, then readings after it, after the working memory is released
/// and after a full unload, and the first page after each.</item>
/// <item><c>mixed</c>: pages that change size every page and every few pages on the GPU: recompiles, time lost, and the
/// worker's memory as it goes.</item>
/// <item><c>calibrate</c>: the server's calibration for each model, in a fresh state file per round.</item>
/// </list>
/// The GPU modes skip with "no Intel GPU" when sysfs lists none and fail when no runtime resolves (run <c>runtime</c>
/// first). Nothing here raises the tile size or the tiles in flight above the server's.
/// </summary>
internal sealed class UpscaleCheckEngines : IDisposable
{
    internal const string Ort = "ort";
    internal const string OvCpu = "ovcpu";
    internal const string OvCpuPinned = "ovcpu-pin";
    internal const string Gpu = "gpu";

    internal static readonly string[] EngineNames = [Ort, OvCpu, OvCpuPinned, Gpu];

    /// <summary>The longest one engine's child may run, when the deadline leaves that much.</summary>
    private static readonly TimeSpan MaxChildTimeout = TimeSpan.FromMinutes(20);

    /// <summary>Kept back from the deadline for the parent's own summary.</summary>
    private static readonly TimeSpan ParentReserve = TimeSpan.FromSeconds(20);

    /// <summary>A child stops itself this long before the parent would kill it, so its summary is still printed.</summary>
    private static readonly TimeSpan ChildReserve = TimeSpan.FromSeconds(15);

    /// <summary>A child is not started with less than this left.</summary>
    private static readonly TimeSpan MinChildTime = TimeSpan.FromSeconds(30);

    /// <summary>The most bytes one page file or archive entry may have; a larger one is skipped unread.</summary>
    internal const long MaxPageBytes = 48L * 1024 * 1024;

    /// <summary>The most bytes the pages of one run may hold together.</summary>
    internal const long MaxPagesBytes = 256L * 1024 * 1024;

    private readonly CheckArgs _args;
    private readonly TextWriter _output;
    private readonly Func<string, string?> _environment;
    private readonly CheckHooks _hooks;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly UpscaleCheck.CheckHttpClients? _ownHttp;
    private readonly IHttpClientFactory _http;
    private readonly string _configDir;
    private readonly AppPaths _paths;
    private readonly UpscaleCheck.CheckSettings _settings;
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly UpscaleModelStore _store;
    private readonly OpenVinoRuntime _openVino;
    private readonly List<IDisposable> _owned = [];
    private readonly CancellationToken _stop;
    private readonly DateTimeOffset _deadline;
    private GpuRuntime? _gpuRuntime;
    private UpscaleProbe? _probe;
    private GpuSide? _gpu;

    /// <summary>The GPU a mode runs on, and its worker, made again after a full unload.</summary>
    private sealed class GpuSide(UpscaleGpuDevice device, string identity, Func<GpuWorker> start)
    {
        public UpscaleGpuDevice Device { get; } = device;

        public string Identity { get; } = identity;

        public GpuWorker? Worker { get; private set; }

        public GpuWorker Current => Worker ??= start();

        public void Stop()
        {
            Worker?.Dispose();
            Worker = null;
        }
    }

    /// <param name="stop">Fires at the run's deadline; each mode stops and prints what it has.</param>
    public UpscaleCheckEngines(CheckArgs args, TextWriter output, Func<string, string?> environment, IHttpClientFactory? http, CheckHooks? hooks,
        CancellationToken stop = default)
    {
        _args = args;
        _stop = stop;
        _deadline = DateTimeOffset.UtcNow + UpscaleCheck.Budget(args.Deadline);
        _output = output;
        _environment = environment;
        _hooks = hooks ?? new CheckHooks();
        _configDir = args.ConfigDir!;
        _loggers = UpscaleCheck.Loggers();
        _logger = _loggers.CreateLogger("UpscaleCheck");
        _ownHttp = http is null ? new UpscaleCheck.CheckHttpClients() : null;
        _http = http ?? _ownHttp!;
        _paths = new AppPaths(_configDir);
        _settings = new UpscaleCheck.CheckSettings()
            .Set(SettingKeys.UpscalingEnabled, "true")
            .Set(SettingKeys.UpscalingThreads, Threads.ToString(CultureInfo.InvariantCulture))
            .Set(SettingKeys.UpscalingModels, string.Join(',', _catalog.All.Select(m => m.Id.Value)));
        _store = new UpscaleModelStore(_http, _paths, _settings, _catalog, _loggers.CreateLogger<UpscaleModelStore>(),
            Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder));
        _openVino = new OpenVinoRuntime(_loggers.CreateLogger<OpenVinoRuntime>());
    }

    private int Threads => _args.Threads ?? UpscaleOptions.DefaultThreads;

    private string Mode => _args.Mode;

    private void Emit(object value) => UpscaleCheck.Emit(_output, value);

    public void Dispose()
    {
        _gpu?.Stop();
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            owned.Dispose();
        }

        _probe?.Dispose();
        _gpuRuntime?.Dispose();
        _openVino.Dispose();
        _ownHttp?.Dispose();
        _loggers.Dispose();
    }

    // ---- runtime-offline and runtime-update ----

    public async Task<int> RuntimeOfflineAsync()
    {
        var root = Path.Combine(_configDir, "offline-check", GpuRuntime.FolderName);
        if (_args.Prepare)
        {
            DeleteFolder(Path.GetDirectoryName(root)!);
            using var runtime = new GpuRuntime(root, _http, _loggers.CreateLogger<GpuRuntime>(), null);
            var latest = await runtime.LatestReleaseAsync(force: true, CancellationToken.None);
            var packages = await UpscaleCheck.DownloadPackagesAsync(latest.Release, _http.CreateClient(GpuRuntime.HttpClientName),
                runtime.OfflineFolder, CancellationToken.None);
            File.Delete(runtime.ReleaseFile);
            Emit(new { mode = Mode, step = "prepared", version = latest.Release.Version, folder = runtime.OfflineFolder, packages });
            return 0;
        }

        var empty = Path.Combine(_configDir, "offline-empty", GpuRuntime.FolderName);
        try
        {
            bool installed;
            using (var runtime = new GpuRuntime(root, _http, _loggers.CreateLogger<GpuRuntime>(), null))
            {
                if (runtime.OfflinePackages() is null)
                {
                    Emit(new { mode = Mode, step = "install-offline", ok = false,
                        detail = $"{runtime.OfflineFolder} does not hold the four packages: run {UpscaleCheck.RuntimeOffline} --prepare first, with the network." });
                    return 1;
                }

                var clock = Stopwatch.StartNew();
                using (runtime.TryTakeOwnership())
                {
                    await runtime.InstallAsync(force: true);
                }

                var resolved = runtime.Resolve();
                installed = runtime.LastOutcome == GpuRuntime.OutcomeInstalled && runtime.LastReport is { Offline: true } && resolved is not null;
                Emit(new
                {
                    mode = Mode, step = "install-offline", ok = installed, outcome = runtime.LastOutcome, problem = runtime.LastFailure?.Reason,
                    detail = runtime.LastFailure?.Detail, fromOfflineFolder = runtime.LastReport?.Offline, version = runtime.LastReport?.Version,
                    bytesOnDisk = runtime.LastReport?.Bytes, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1), resolved = resolved?.Identity,
                });
            }

            DeleteFolder(Path.GetDirectoryName(empty)!);
            bool failedToCpu;
            using (var runtime = new GpuRuntime(empty, _http, _loggers.CreateLogger<GpuRuntime>(), null))
            {
                using (runtime.TryTakeOwnership())
                {
                    await runtime.InstallAsync(force: true);
                }

                var resolved = runtime.Resolve();
                var choice = ChooseWithout(runtime);
                failedToCpu = runtime.LastOutcome == GpuRuntime.OutcomeFailed && resolved is null && choice is null;
                Emit(new
                {
                    mode = Mode, step = "install-empty", ok = failedToCpu, outcome = runtime.LastOutcome, problem = runtime.LastFailure?.Reason,
                    detail = runtime.LastFailure?.Detail, resolved = resolved?.Identity, engine = choice?.Kind.ToString() ?? "cpu",
                });
            }

            return installed && failedToCpu ? 0 : 1;
        }
        finally
        {
            DeleteFolder(Path.GetDirectoryName(root)!);
            DeleteFolder(Path.GetDirectoryName(empty)!);
        }
    }

    /// <summary>What the server's GPU step chooses for Maki 2x with <paramref name="runtime"/> as its only runtime.</summary>
    private EngineChoice? ChooseWithout(GpuRuntime runtime)
    {
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var state = new UpscaleEngineState(Path.Combine(_configDir, "offline-empty", UpscaleEngineState.FileName), () => _openVino.Identity,
            static () => CpuTopology.Current.Signature, _logger);
        using var gpu = new UpscaleGpu(runtime, state, Probe(), _openVino, i => _store.IsReady(i.Id) ? _store.PathOf(i) : null,
            IntelGpuDevices.Find, _environment(GpuRuntime.GpuVariable), _environment(UpscaleEngines.EngineVariable), _logger);
        var options = UpscaleOptions.LoadAsync(_settings, CancellationToken.None).GetAwaiter().GetResult();
        var choice = gpu.Choose(info, Threads, new GpuPage(options, 1000, 1400));
        state.Dispose();
        return choice;
    }

    public async Task<int> RuntimeUpdateAsync()
    {
        if (_hooks.GpuDevice is null && IntelGpuDevices.Find().Count == 0)
        {
            Emit(new { mode = Mode, step = "gpu", result = "no Intel GPU", detail = "Nothing to update: sysfs lists no Intel GPU." });
            return 0;
        }

        using var main = new GpuRuntime(Path.Combine(_configDir, GpuRuntime.FolderName), _http, _loggers.CreateLogger<GpuRuntime>(), null);
        if (main.ReadStore().Current is not { } version || !main.IsComplete(version))
        {
            Emit(new { mode = Mode, step = "planted", ok = false, detail = $"No runtime is installed in {main.Root}: run {UpscaleCheck.Runtime} first." });
            return 1;
        }

        var root = Path.Combine(_configDir, "update-check", GpuRuntime.FolderName);
        DeleteFolder(Path.GetDirectoryName(root)!);
        var older = UpscaleCheck.OlderVersion(version);
        try
        {
            CopyFolder(main.VersionFolder(version), Path.Combine(root, "intel", older));
            File.WriteAllText(Path.Combine(root, "intel", "state.json"),
                JsonSerializer.Serialize(new { current = older, rejected = Array.Empty<string>(), retired = Array.Empty<string>() }));

            using var runtime = new GpuRuntime(root, _http, _loggers.CreateLogger<GpuRuntime>(), null);
            var planted = runtime.Resolve();
            var ok = planted?.Identity == $"intel:{older}";
            Emit(new { mode = Mode, step = "planted", ok, version = older, resolved = planted?.Identity });

            if (await OpenGpuAsync(runtime) is not { } gpu)
            {
                return 1;
            }

            var info = _catalog.Get(UpscaleModelId.Maki2x);
            var before = await RunOnWorkerAsync(gpu, info);
            ok &= before == planted?.Identity;
            Emit(new { mode = Mode, step = "worker-before", ok = before == planted?.Identity, runtime = before });

            using (runtime.TryTakeOwnership())
            {
                await runtime.InstallAsync(force: true);
            }

            var snapshot = runtime.Snapshot();
            ok &= runtime.LastOutcome == GpuRuntime.OutcomeInstalled && snapshot.Candidate is not null;
            Emit(new { mode = Mode, step = "install-beside", ok = snapshot.Candidate is not null, outcome = runtime.LastOutcome,
                problem = runtime.LastFailure?.Reason, current = snapshot.Version, candidate = snapshot.Candidate });

            var state = new UpscaleEngineState(Path.Combine(_configDir, "update-check", UpscaleEngineState.FileName), () => _openVino.Identity,
                static () => CpuTopology.Current.Signature, _logger);
            using (var engines = new UpscaleGpu(runtime, state, Probe(), _openVino, i => _store.IsReady(i.Id) ? _store.PathOf(i) : null,
                       IntelGpuDevices.Find, _environment(GpuRuntime.GpuVariable), _environment(UpscaleEngines.EngineVariable), _logger))
            {
                await engines.TryCandidateAsync(info, Threads, UpscaleOptions.Auto, CancellationToken.None);
            }

            state.Dispose();
            var promoted = runtime.ReadStore();
            var latest = $"intel:{promoted.Current}";
            ok &= promoted.Current != older;
            Emit(new { mode = Mode, step = "promoted", ok = promoted.Current != older, current = promoted.Current, candidate = promoted.Candidate,
                rejected = promoted.Rejected });

            gpu.Stop();
            _gpu = null;
            if (await OpenGpuAsync(runtime) is not { } promotedGpu)
            {
                return 1;
            }

            var after = await RunOnWorkerAsync(promotedGpu, info);
            ok &= after == latest;
            promotedGpu.Stop();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Directory.Exists(runtime.VersionFolder(older)) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }

            var gone = !Directory.Exists(runtime.VersionFolder(older));
            ok &= gone;
            Emit(new { mode = Mode, step = "worker-after", ok = after == latest && gone, runtime = after, oldFolderDeleted = gone });
            return ok ? 0 : 1;
        }
        finally
        {
            _gpu?.Stop();
            _gpu = null;
            DeleteFolder(Path.GetDirectoryName(root)!);
        }
    }

    /// <summary>One sample page on the GPU worker; the runtime identity its child started with.</summary>
    private async Task<string?> RunOnWorkerAsync(GpuSide gpu, UpscaleModelInfo info)
    {
        using var upscaler = Upscaler(Gpu);
        await upscaler.UpscaleAsync(UpscaleSamplePage.Create(), info.Id, CancellationToken.None);
        return gpu.Worker?.Runtime;
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            var target = Path.Combine(to, entry.Name);
            if (entry.LinkTarget is { } link)
            {
                File.CreateSymbolicLink(target, link);
            }
            else if (entry is DirectoryInfo folder)
            {
                CopyFolder(folder.FullName, target);
            }
            else
            {
                File.Copy(entry.FullName, target);
            }
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---- devices ----

    public async Task<int> DevicesAsync()
    {
        Emit(new { mode = Mode, step = "process", ids = ProcessIds() });
        var gpus = IntelGpuDevices.Find();
        Emit(new { mode = Mode, step = "sysfs", gpus = gpus.Select(g => new { g.RenderNode, g.PciAddress, guess = g.Integrated ? "integrated" : "discrete", g.NoAccess }) });
        if (gpus.Count == 0)
        {
            Emit(new { mode = Mode, step = "devices", result = "no Intel GPU" });
            return 0;
        }

        if (Runtime() is not { } runtime)
        {
            return 1;
        }

        var result = await Probe().RunAsync(DevicesRequest(gpus.Count), GpuRuntime.Environment(runtime), CancellationToken.None);
        var devices = result.Output?.Devices ?? [];
        var openable = UpscaleGpu.Openable(devices, gpus);
        Emit(new
        {
            mode = Mode, step = "devices", ok = result.Passed, reason = result.Reason, detail = result.Detail, openVino = result.Output?.OpenVino,
            runtime = runtime.Identity,
            devices = devices.Select(d => new
            {
                d.Id, d.Name, d.Type, d.Pci,
                sysfsGuess = gpus.FirstOrDefault(g => string.Equals(g.PciAddress, d.Pci, StringComparison.OrdinalIgnoreCase)) is { } g
                    ? g.Integrated ? UpscaleGpuDevice.Integrated : UpscaleGpuDevice.Discrete
                    : null,
                openable = openable.Contains(d),
            }),
            automatic = UpscaleGpu.Pick(openable, UpscaleOptions.Auto)?.Name,
        });
        return result.Passed ? 0 : 1;
    }

    private UpscaleProbeRequest DevicesRequest(int expected) =>
        new(UpscaleOptions.OpenVinoEngine, "", "", 1, Kind: UpscaleProbeRequest.DevicesKind, OpenVinoFolder: _openVino.Folder,
            ExpectedGpus: expected);

    /// <summary>The uid, gid and groups this process runs as, from <c>/proc/self/status</c>.</summary>
    private static IReadOnlyDictionary<string, string>? ProcessIds()
    {
        try
        {
            return File.ReadLines("/proc/self/status")
                .Select(line => line.Split(':', 2))
                .Where(parts => parts.Length == 2 && parts[0] is "Uid" or "Gid" or "Groups")
                .ToDictionary(parts => parts[0], parts => string.Join(' ', parts[1].Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private UpscaleProbe Probe() => _probe ??= new UpscaleProbe(_loggers.CreateLogger<UpscaleProbe>());

    /// <summary>The runtime in the config dir, or null with the reason printed.</summary>
    private GpuRuntimeResolved? Runtime()
    {
        if (!_openVino.Available)
        {
            Emit(new { mode = Mode, step = "gpu", ok = false, detail = $"OpenVINO is not beside the app in {_openVino.Folder}." });
            return null;
        }

        _gpuRuntime ??= new GpuRuntime(Path.Combine(_configDir, GpuRuntime.FolderName), _http, _loggers.CreateLogger<GpuRuntime>(),
            _environment(GpuRuntime.RuntimeDirVariable));
        if (_gpuRuntime.Resolve() is { } resolved)
        {
            return resolved;
        }

        Emit(new { mode = Mode, step = "gpu", ok = false, detail = $"No GPU runtime resolves in {_configDir}: run {UpscaleCheck.Runtime} first." });
        return null;
    }

    private enum GpuState
    {
        Ready,
        None,
        Failed,
    }

    /// <summary>The GPU the server would pick on Automatic, its worker ready to start, after the <c>devices</c> probe.</summary>
    private async Task<(GpuSide? Side, GpuState State)> GpuAsync()
    {
        if (_gpu is not null)
        {
            return (_gpu, GpuState.Ready);
        }

        if (_hooks.GpuDevice is { } fake)
        {
            _gpu = new GpuSide(fake, "", () => new GpuWorker("check", _hooks.GpuLaunch!, _logger));
            return (_gpu, GpuState.Ready);
        }

        if (IntelGpuDevices.Find().Count == 0)
        {
            Emit(new { mode = Mode, step = "gpu", result = "no Intel GPU", detail = "sysfs lists no Intel GPU, so nothing ran on one." });
            return (null, GpuState.None);
        }

        if (Runtime() is null)
        {
            return (null, GpuState.Failed);
        }

        _gpu = await OpenGpuAsync(_gpuRuntime!);
        return (_gpu, _gpu is null ? GpuState.Failed : GpuState.Ready);
    }

    private async Task<GpuSide?> OpenGpuAsync(GpuRuntime runtime)
    {
        if (_hooks.GpuDevice is { } fake)
        {
            return _gpu = new GpuSide(fake, "", () => new GpuWorker("check", _hooks.GpuLaunch!, _logger));
        }

        var gpus = IntelGpuDevices.Find();
        if (runtime.Resolve() is not { } resolved)
        {
            Emit(new { mode = Mode, step = "gpu", ok = false, detail = "No GPU runtime resolves." });
            return null;
        }

        var result = await Probe().RunAsync(DevicesRequest(gpus.Count), GpuRuntime.Environment(resolved), CancellationToken.None);
        if (!result.Passed || UpscaleGpu.Pick(UpscaleGpu.Openable(result.Output?.Devices ?? [], gpus), UpscaleOptions.Auto) is not { } device)
        {
            Emit(new { mode = Mode, step = "gpu", ok = false, reason = result.Reason, detail = result.Detail ?? "No discrete Intel GPU this process can open." });
            return null;
        }

        Emit(new { mode = Mode, step = "gpu", ok = true, device = device.Name, id = device.Id, pci = device.Pci, runtime = resolved.Identity });
        return _gpu = new GpuSide(device, resolved.Identity, () => new GpuWorker(UpscaleGpu.DeviceKey(device),
            new GpuWorkerLaunch(UpscaleOptions.OpenVinoEngine, _openVino.Folder, runtime.ResolveAndUse), _logger));
    }

    /// <summary>The server's GPU engine probe for one model: the 256 px plan, two tiles in flight, at most 4 levels off.</summary>
    private async Task<bool> GpuProbeAsync(UpscaleModelInfo info, string path)
    {
        if (_hooks.GpuDevice is not null || _gpu is null)
        {
            return _gpu is not null;
        }

        var result = await Probe().RunAsync(
            new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, info.RuntimeKey, path, Threads, UpscaleTiling.GpuTileSize, Square: false,
                InFlight: EngineChoice.GpuInFlight, Device: _gpu.Device.Id, OpenVinoFolder: _openVino.Folder),
            GpuRuntime.Environment(_gpuRuntime!.Resolve()!), CancellationToken.None);
        Emit(new { mode = Mode, step = "gpu-probe", model = info.RuntimeKey, ok = result.Passed, reason = result.Reason, detail = result.Detail,
            maxDifference = result.Output?.MaxDifference });
        return result.Passed;
    }

    // ---- engines, models and pages ----

    /// <summary>An upscaler whose every page runs on <paramref name="engine"/>, as the server would run it there.</summary>
    private OnnxPageUpscaler Upscaler(string engine, bool gpuPlan = false)
    {
        var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, _loggers.CreateLogger<OnnxPageUpscaler>());
        switch (engine)
        {
            case Ort:
                upscaler.ChooseEngine = _ => gpuPlan ? EngineChoice.OnnxRuntime with { TileSize = UpscaleTiling.GpuTileSize } : EngineChoice.OnnxRuntime;
                break;
            case OvCpu or OvCpuPinned:
                upscaler.ChooseEngine = info => UpscaleEngines.OpenVinoCpu(info, Threads, CpuTopology.PhysicalCoresAvailable, engine == OvCpuPinned);
                upscaler.LoadEngine = (info, choice, path) => OpenVinoTileModel.Load(_openVino, path, info, choice, _logger);
                break;
            case Gpu:
                var gpu = _gpu ?? throw new InvalidOperationException("No GPU is open.");
                upscaler.ChooseEngine = _ => EngineChoice.Gpu(gpu.Device.Id, gpu.Device.Name, UpscaleGpu.DeviceKey(gpu.Device), gpu.Identity);
                upscaler.LoadEngine = (info, _, path) => new GpuWorkerTileModel(gpu.Current, info, path, new GpuTarget(gpu.Device.Id, gpu.Identity));
                break;
        }

        return upscaler;
    }

    private IReadOnlyList<UpscaleModelId> Models(params UpscaleModelId[] fallback) => _args.Models ?? fallback;

    /// <summary>The model's file, downloaded from the release manifest when it is not bundled; null when it cannot be had.</summary>
    private async Task<string?> ModelPathAsync(UpscaleModelId id)
    {
        if (!_store.IsReady(id))
        {
            try
            {
                await _store.DownloadAsync(id);
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "Could not download {Model}", id);
            }
        }

        if (_store.IsReady(id))
        {
            return _store.PathOf(id);
        }

        Emit(new { mode = Mode, step = "model", model = id.Value, ok = false, detail = "Not bundled and could not be downloaded." });
        return null;
    }

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".avif", ".gif", ".bmp", ".jxl"];

    private static bool IsImage(string name) => ImageExtensions.Contains(Path.GetExtension(name).ToLowerInvariant());

    private static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant() is ".cbz" or ".zip";

    /// <summary>Up to <see cref="CheckArgs.MaxPages"/> pages from <c>--pages</c>, else the sample page.</summary>
    private List<(string Name, byte[] Bytes)> Pages()
    {
        var pages = ReadPages();
        if (pages.Count == 0)
        {
            pages.Add(("sample", UpscaleSamplePage.Create()));
        }

        return pages;
    }

    /// <summary>
    /// Up to <see cref="CheckArgs.MaxPages"/> pages from <c>--pages</c> (an image, a .cbz, or a folder of either, read only).
    /// A file or entry over <see cref="MaxPageBytes"/> is skipped unread, reading stops at <see cref="MaxPagesBytes"/> in
    /// all, and a page whose header says it is over <see cref="ImageCodec.MaxUpscalePixels"/> (or that has no header a
    /// loader reads) is skipped before anything decodes it.
    /// </summary>
    private List<(string Name, byte[] Bytes)> ReadPages()
    {
        var pages = new List<(string Name, byte[] Bytes)>();
        if (_args.Pages is not { } path)
        {
            return pages;
        }

        long total = 0;
        foreach (var (name, length, open) in PageSources(path))
        {
            if (pages.Count >= _args.MaxPages)
            {
                break;
            }

            if (length > MaxPageBytes)
            {
                Emit(new { mode = Mode, step = "page-skipped", page = name, bytes = length, detail = $"Over {MaxPageBytes / 1048576} MB." });
                continue;
            }

            if (total + length > MaxPagesBytes)
            {
                Emit(new { mode = Mode, step = "page-skipped", page = name, detail = $"The pages read so far reach {MaxPagesBytes / 1048576} MB, so no more are read." });
                break;
            }

            byte[]? bytes;
            using (var stream = open())
            {
                bytes = ReadAtMost(stream, Math.Min(MaxPageBytes, MaxPagesBytes - total));
            }

            if (bytes is null)
            {
                Emit(new { mode = Mode, step = "page-skipped", page = name, detail = "Longer than its size says, past the byte budget." });
                continue;
            }

            (int Width, int Height, int Bands)? shape;
            try
            {
                shape = ImageCodec.TryShape(bytes);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                shape = null;
            }

            if (shape is not { } size)
            {
                Emit(new { mode = Mode, step = "page-skipped", page = name, detail = "No image header a loader reads." });
                continue;
            }

            if ((long)size.Width * size.Height > ImageCodec.MaxUpscalePixels)
            {
                Emit(new { mode = Mode, step = "page-skipped", page = name, width = size.Width, height = size.Height,
                    detail = $"Over {ImageCodec.MaxUpscalePixels / 1_000_000} MP, which the server does not upscale." });
                continue;
            }

            total += bytes.Length;
            pages.Add((name, bytes));
        }

        return pages;
    }

    /// <summary>Each image under <paramref name="path"/>, with the size it says it has and a way to open it.</summary>
    private static IEnumerable<(string Name, long Length, Func<Stream> Open)> PageSources(string path)
    {
        IEnumerable<string> files = File.Exists(path)
            ? [path]
            : Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                : [];
        foreach (var file in files)
        {
            if (IsImage(file))
            {
                yield return (Path.GetFileName(file), new FileInfo(file).Length, () => File.OpenRead(file));
            }
            else if (IsArchive(file))
            {
                using var zip = LegacyText.OpenZip(file);
                foreach (var entry in zip.Entries.Where(e => IsImage(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
                {
                    yield return ($"{Path.GetFileName(file)}/{entry.FullName}", entry.Length, entry.Open);
                }
            }
        }
    }

    /// <summary>The stream's bytes, or null once it passes <paramref name="limit"/>.</summary>
    private static byte[]? ReadAtMost(Stream stream, long limit)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (copy.Length + read > limit)
            {
                return null;
            }

            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }

    // ---- compare ----

    public async Task<int> CompareAsync()
    {
        var (gpu, state) = await GpuAsync();
        if (gpu is null)
        {
            return state == GpuState.None ? 0 : 1;
        }

        // Real pages stay encoded and are decoded one at a time, so only one source raster is held.
        var real = ReadPages();
        var synthetic = _hooks.SyntheticPages ?? CachedSyntheticPages.Value;
        IEnumerable<(string Name, Raster? Source)> Sources()
        {
            foreach (var (name, bytes) in real)
            {
                var (raster, skip) = ImageCodec.DecodeForUpscale(bytes, preserveGrey: true);
                if (raster is null)
                {
                    Emit(new { mode = Mode, step = "page-skipped", page = name, detail = skip });
                }

                yield return (name, raster);
            }

            foreach (var (name, source) in synthetic)
            {
                yield return (name, source);
            }
        }

        var models = Models(UpscaleModelId.Maki2x, UpscaleModelId.Maki2xPro, UpscaleModelId.SpanS, UpscaleModelId.RealEsrganAv3);
        var ran = new List<string>();
        var notLoaded = new List<string>();
        var worst = 0;
        var stopped = false;
        foreach (var id in models)
        {
            if (_stop.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            if (await ModelPathAsync(id) is null)
            {
                notLoaded.Add(id.Value);
                continue;
            }

            foreach (var active in _catalog.Get(id).Variants())
            {
                if (!await GpuProbeAsync(active, _store.PathOf(active)))
                {
                    return 1;
                }

                using var onGpu = Upscaler(Gpu);
                using var onCpu = Upscaler(Ort, gpuPlan: true);
                foreach (var (name, source) in Sources())
                {
                    if (source is null)
                    {
                        continue;
                    }

                    if (_stop.IsCancellationRequested)
                    {
                        stopped = true;
                        break;
                    }

                    var gpuPage = onGpu.Run(source, active, Threads, luma: false, CancellationToken.None);
                    var cpuPage = onCpu.Run(source, active, Threads, luma: false, CancellationToken.None);
                    var tiles = UpscaleTiling.Plan(source.Width, source.Height, multiple: active.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4,
                        tile: UpscaleTiling.GpuTileSize, pad: active.ContextPad);
                    var diffs = tiles.Select(tile => TileDifference(gpuPage, cpuPage, tile, active.OutputScale)).ToArray();
                    var max = diffs.Max();
                    var at = Array.IndexOf(diffs, max);
                    var shape = $"{tiles[0].ContextWidth}x{tiles[0].ContextHeight}";
                    worst = Math.Max(worst, max);
                    Emit(new
                    {
                        mode = Mode, step = "page", model = active.RuntimeKey, page = name, width = source.Width, height = source.Height, shape,
                        tiles = tiles.Count, maxDifference = max, worstTile = at, tilesOver2 = diffs.Count(d => d > 2),
                    });
                    if (max > UpscaleProbe.GpuLevels)
                    {
                        var tile = tiles[at];
                        Emit(new
                        {
                            mode = Mode, step = "stop", model = active.RuntimeKey, page = name, shape, tile = at, x = tile.X, y = tile.Y,
                            tileWidth = tile.Width, tileHeight = tile.Height, difference = max,
                            detail = $"A tile is {max} levels from ONNX Runtime, past {UpscaleProbe.GpuLevels}: do not ship the GPU engine until this is understood.",
                        });
                        return 1;
                    }
                }

                if (stopped)
                {
                    break;
                }
            }

            if (stopped)
            {
                break;
            }

            ran.Add(id.Value);
        }

        var ok = notLoaded.Count == 0 && !stopped;
        Emit(new
        {
            mode = Mode, step = "result", ok, maxDifference = worst, pages = real.Count + synthetic.Count, modelsRun = ran, modelsNotLoaded = notLoaded,
            stoppedEarly = stopped,
            detail = stopped ? "The deadline came before every model and page was compared." : notLoaded.Count > 0 ? "A model could not be loaded, so it was not compared." : null,
        });
        return ok ? 0 : 1;
    }

    /// <summary>The largest difference over one tile's interior of two stitched pages.</summary>
    internal static int TileDifference(OnnxPageUpscaler.StitchedPage a, OnnxPageUpscaler.StitchedPage b, UpscaleTile tile, int scale)
    {
        var max = 0;
        var rowBytes = a.Width * a.Bands;
        for (var y = tile.Y * scale; y < (tile.Y + tile.Height) * scale; y++)
        {
            var start = y * rowBytes + tile.X * scale * a.Bands;
            var end = start + tile.Width * scale * a.Bands;
            for (var i = start; i < end; i++)
            {
                max = Math.Max(max, Math.Abs(a.Pixels[i] - b.Pixels[i]));
            }
        }

        return max;
    }

    private static readonly Lazy<IReadOnlyList<(string Name, Raster Source)>> CachedSyntheticPages =
        new(() => SyntheticPages().ToList());

    /// <summary>The page sizes the conformance tests use, a dark ramp, a 2 px checker, and flat black and white each with one line.</summary>
    internal static IEnumerable<(string Name, Raster Source)> SyntheticPages()
    {
        foreach (var (w, h) in new[] { (1, 1), (3, 300), (255, 257), (256, 256), (257, 255), (300, 513), (784, 1145) })
        {
            yield return ($"pattern-{w}x{h}", Synthetic(w, h, (x, y) =>
            {
                var v = (byte)((x * 7 + y * 13 + x * y % 17) % 256);
                return new Rgba(v, (byte)(x * 3 % 256), (byte)(255 - y % 256));
            }));
        }

        yield return ("dark-ramp", Synthetic(640, 480, (x, _) => new Rgba((byte)(x * 33 / 640), (byte)(x * 33 / 640), (byte)(x * 20 / 640))));
        yield return ("checker-2px", Synthetic(512, 512, (x, y) => (x / 2 + y / 2) % 2 == 0 ? new Rgba(0, 0, 0) : new Rgba(255, 255, 255)));
        yield return ("black-one-line", Synthetic(600, 800, (x, y) => y == 400 ? new Rgba(255, 255, 255) : new Rgba(0, 0, 0)));
        yield return ("white-one-line", Synthetic(600, 800, (x, y) => x == 300 ? new Rgba(0, 0, 0) : new Rgba(255, 255, 255)));
    }

    private static Raster Synthetic(int width, int height, Func<int, int, Rgba> pixel)
    {
        var raster = new Raster(width, height, bands: 3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            raster[x, y] = pixel(x, y);
        }

        return raster;
    }

    // ---- bench and lifecycle: a child per engine and model ----

    public Task<int> BenchAsync() => _args.Engine is { } engine ? BenchChildAsync(engine) : ParentAsync(rounds: _args.Rounds, reverse: true);

    public Task<int> LifecycleAsync() => _args.Engine is { } engine ? LifecycleChildAsync(engine) : ParentAsync(rounds: 1, reverse: false);

    /// <summary>The engines this machine has: ONNX Runtime, OpenVINO's CPU plugin (pinned only on the whole machine) and the GPU.</summary>
    private List<string> Engines()
    {
        var engines = new List<string> { Ort };
        if (_openVino.Available)
        {
            engines.Add(OvCpu);
            if (CpuTopology.MayPin)
            {
                engines.Add(OvCpuPinned);
            }
        }

        if (_hooks.GpuDevice is not null || IntelGpuDevices.Find().Count > 0)
        {
            engines.Add(Gpu);
        }
        else
        {
            Emit(new { mode = Mode, step = "gpu", result = "no Intel GPU", detail = "sysfs lists no Intel GPU, so only the CPU engines run." });
        }

        return engines;
    }

    private async Task<int> ParentAsync(int rounds, bool reverse)
    {
        var engines = Engines();
        var models = Models(UpscaleModelId.Maki2x);
        var order = new List<string>();
        for (var round = 0; round < rounds; round++)
        {
            order.AddRange(engines);
            if (reverse)
            {
                order.AddRange(Enumerable.Reverse(engines));
            }
        }

        var summaries = new List<JsonObject>();
        var failed = 0;
        foreach (var id in models)
        {
            foreach (var engine in order)
            {
                if (engine is OvCpu or OvCpuPinned && !UpscaleEngines.SuitsOpenVino(id))
                {
                    continue;
                }

                var (code, lines) = await RunChildAsync(engine, id);
                summaries.AddRange(lines.Where(line => line["step"]?.GetValue<string>() == "summary"));
                if (code != 0)
                {
                    failed++;
                    Emit(new { mode = Mode, step = "child", engine, model = id.Value, ok = false, exitCode = code });
                }
            }
        }

        if (Mode == UpscaleCheck.Bench)
        {
            foreach (var model in summaries.GroupBy(s => s["model"]!.GetValue<string>()))
            {
                double Mean(IEnumerable<JsonObject> runs, string field) => runs.Average(r => r[field]!.GetValue<double>());
                var byEngine = model.GroupBy(s => s["engine"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.ToList());
                var baseline = byEngine.GetValueOrDefault(Ort);
                foreach (var (engine, runs) in byEngine)
                {
                    var tiles = Mean(runs, "tilesSeconds");
                    var page = Mean(runs, "pageSeconds");
                    Emit(new
                    {
                        mode = Mode, step = "result", model = model.Key, engine, runs = runs.Count, tilesSeconds = Math.Round(tiles, 4),
                        pageSeconds = Math.Round(page, 4),
                        tilesSpeedup = baseline is null ? (double?)null : Math.Round(Mean(baseline, "tilesSeconds") / tiles, 2),
                        pageSpeedup = baseline is null ? (double?)null : Math.Round(Mean(baseline, "pageSeconds") / page, 2),
                        peakRssMb = runs.Max(r => r["memory"]?["peakRssMb"]?.GetValue<double>() ?? 0),
                        workerPeakRssMb = runs.Max(r => r["worker"]?["peakRssBytes"]?.GetValue<long>() / 1048576.0) is { } worker
                            ? Math.Round(worker, 1)
                            : (double?)null,
                    });
                }
            }
        }

        EmitContainerPeak();
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// The cgroup's <c>memory.peak</c>, once per mode: every process in the container since it started, so it is not any
    /// one engine's figure (each child reports its own <c>VmHWM</c> as <c>peakRssMb</c>).
    /// </summary>
    private void EmitContainerPeak()
    {
        if (CheckMemory.ContainerPeakMb() is { } peak)
        {
            Emit(new { mode = Mode, step = "container", memoryPeakMb = peak,
                detail = "memory.peak: the container's high-water mark since it started, every process in it." });
        }
    }

    /// <summary>One engine and model in a child of this process, its lines passed through.</summary>
    private async Task<(int Code, List<JsonObject> Lines)> RunChildAsync(string engine, UpscaleModelId model)
    {
        var command = _hooks.ChildCommand ?? UpscaleProbe.DefaultCommand(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location)
            ?? throw new InvalidOperationException("This process cannot start a child.");

        // The child gets what is left before the deadline less the parent's reserve, and stops itself a little before
        // that, so one slow engine can neither run past the deadline nor lose its summary to the kill.
        var left = _deadline - DateTimeOffset.UtcNow - ParentReserve;
        if (left < MinChildTime)
        {
            Emit(new { mode = Mode, step = "child", engine, model = model.Value, ok = false,
                detail = $"Not started: {Math.Max(0, (int)left.TotalSeconds)} s left before the deadline." });
            return (124, []);
        }

        var timeout = left < MaxChildTimeout ? left : MaxChildTimeout;
        var childDeadline = DateTimeOffset.UtcNow + timeout - ChildReserve;
        var start = new ProcessStartInfo(command.Executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        var arguments = new List<string>(command.Prefix)
        {
            UpscaleCheck.Argument, Mode, "--engine", engine, "--config-dir", _configDir, "--models", model.Value,
            "--threads", Threads.ToString(CultureInfo.InvariantCulture), "--max-pages", _args.MaxPages.ToString(CultureInfo.InvariantCulture),
            "--deadline", childDeadline.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        };
        if (_args.Pages is { } pages)
        {
            arguments.AddRange(["--pages", pages]);
        }

        if (_args.Count > 0)
        {
            arguments.AddRange(["--count", _args.Count.ToString(CultureInfo.InvariantCulture)]);
        }

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var child = Process.Start(start) ?? throw new InvalidOperationException("The child did not start.");
        UpscaleProbe.PreferForOom(child);
        var errors = child.StandardError.ReadToEndAsync();
        var lines = new List<JsonObject>();
        using var kill = new CancellationTokenSource(timeout);
        try
        {
            while (await child.StandardOutput.ReadLineAsync(kill.Token) is { } line)
            {
                _output.WriteLine(line);
                _output.Flush();
                try
                {
                    if (JsonNode.Parse(line) is JsonObject json)
                    {
                        lines.Add(json);
                    }
                }
                catch (JsonException)
                {
                }
            }

            await child.WaitForExitAsync(kill.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Emit(new { mode = Mode, step = "child", engine, model = model.Value, ok = false, detail = $"Killed after {(int)timeout.TotalSeconds} s." });
        }

        var stderr = await errors;
        if (child.ExitCode != 0 && stderr.Length > 0)
        {
            await Console.Error.WriteAsync(stderr[^Math.Min(stderr.Length, 4000)..]);
        }

        return (child.ExitCode, lines);
    }

    /// <summary>The engine, or null with the reason printed: a GPU not there, a model OpenVINO does not run.</summary>
    private async Task<(bool Ok, string? Path)> PrepareEngineAsync(string engine, UpscaleModelId id)
    {
        if (engine is OvCpu or OvCpuPinned && (!_openVino.Available || !UpscaleEngines.SuitsOpenVino(id)))
        {
            Emit(new { mode = Mode, step = "summary-skipped", engine, model = id.Value, detail = "OpenVINO is missing or does not run this model." });
            return (false, null);
        }

        if (await ModelPathAsync(id) is not { } path)
        {
            return (false, null);
        }

        if (engine == Gpu)
        {
            var (gpu, _) = await GpuAsync();
            if (gpu is null)
            {
                return (false, path);
            }

            foreach (var variant in _catalog.Get(id).Variants())
            {
                if (!await GpuProbeAsync(variant, _store.PathOf(variant)))
                {
                    return (false, path);
                }
            }
        }

        return (true, path);
    }

    private async Task<int> BenchChildAsync(string engine)
    {
        var failed = false;
        var pages = Pages();
        foreach (var id in Models(UpscaleModelId.Maki2x))
        {
            var (ok, _) = await PrepareEngineAsync(engine, id);
            if (!ok)
            {
                failed |= engine == Gpu;
                continue;
            }

            var info = _catalog.Get(id);
            using var upscaler = Upscaler(engine);
            var counts = new int[2];
            upscaler.TileCompleted = _ => counts[0]++;
            upscaler.TileSkipped = _ => counts[1]++;
            var clock = Stopwatch.StartNew();
            var runs = new List<(double Decode, double Tiles, double Finish)>();
            var stopped = false;
            try
            {
                var first = await upscaler.UpscaleAsync(pages[0].Bytes, id, _stop);
                Emit(new { mode = Mode, step = "warmup", engine, model = id.Value, seconds = Math.Round(clock.Elapsed.TotalSeconds, 3), outcome = first.Outcome.ToString() });

                foreach (var (name, bytes) in pages)
                {
                    _stop.ThrowIfCancellationRequested();
                    counts[0] = counts[1] = 0;
                    clock.Restart();
                    using var decoded = await upscaler.DecodeAsync(bytes, _stop);
                    var decode = clock.Elapsed.TotalSeconds;
                    clock.Restart();
                    var pending = await upscaler.StartAsync(bytes, id, new UpscaleRun { Decoded = decoded }, _stop);
                    var tiles = clock.Elapsed.TotalSeconds;
                    clock.Restart();
                    var result = await pending.FinishAsync(_stop);
                    var finish = clock.Elapsed.TotalSeconds;
                    _stop.ThrowIfCancellationRequested();
                    if (result.Outcome != UpscaleOutcome.Ready)
                    {
                        failed = true;
                    }

                    runs.Add((decode, tiles, finish));
                    Emit(new
                    {
                        mode = Mode, step = "page", engine, model = id.Value, page = name, width = decoded?.Width, height = decoded?.Height,
                        outcome = result.Outcome.ToString(), reason = result.Reason, format = result.Extension, decodeSeconds = Math.Round(decode, 4),
                        tilesSeconds = Math.Round(tiles, 4), finishSeconds = Math.Round(finish, 4), pageSeconds = Math.Round(decode + tiles + finish, 4),
                        tiles = counts[0], skipped = counts[1],
                    });
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                stopped = true;
                failed = true;
            }

            var loaded = info.Variants()
                .Select(v => upscaler.LoadedModelOf(v.RuntimeKey, EngineKind(engine)))
                .OfType<TileModel>()
                .ToList();
            if (runs.Count == 0)
            {
                Emit(new { mode = Mode, step = "summary-skipped", engine, model = id.Value, stoppedEarly = stopped, memory = CheckMemory.Read(),
                    detail = "The deadline came before a page was timed." });
                continue;
            }

            var shapes = loaded.Select(Shape).OfType<string>().Distinct().ToList();
            Emit(new
            {
                mode = Mode, step = "summary", engine, model = id.Value, pages = runs.Count, threads = Threads, stoppedEarly = stopped,
                decodeSeconds = runs.Average(r => r.Decode), tilesSeconds = runs.Average(r => r.Tiles), finishSeconds = runs.Average(r => r.Finish),
                pageSeconds = runs.Average(r => r.Decode + r.Tiles + r.Finish),
                compiles = loaded.Count > 0 ? loaded.Sum(m => m.Compiles) : (int?)null,
                compiledShape = shapes.Count > 0 ? string.Join(',', shapes) : null,
                memory = CheckMemory.Read(), worker = engine == Gpu ? _gpu?.Worker?.Stats() : null,
            });
        }

        return failed ? 1 : 0;
    }

    private static UpscaleEngineKind EngineKind(string engine) => engine switch
    {
        OvCpu or OvCpuPinned => UpscaleEngineKind.OpenVinoCpu,
        Gpu => UpscaleEngineKind.OpenVinoGpu,
        _ => UpscaleEngineKind.OnnxCpu,
    };

    private static string? Shape(TileModel? model) => model?.CompiledShape is { } shape ? $"{shape.Width}x{shape.Height}" : null;

    private async Task<int> LifecycleChildAsync(string engine)
    {
        var failed = false;
        var pages = Pages();
        var burst = _args.Count > 0 ? _args.Count : 8;
        foreach (var id in Models(UpscaleModelId.Maki2x))
        {
            var (ok, _) = await PrepareEngineAsync(engine, id);
            if (!ok)
            {
                failed |= engine == Gpu;
                continue;
            }

            NativeHeap.CollectAndTrim();
            var idle = CheckMemory.Read();
            var upscaler = Upscaler(engine);
            try
            {
                async Task<double> PageAsync(int i)
                {
                    _stop.ThrowIfCancellationRequested();
                    var clock = Stopwatch.StartNew();
                    var result = await upscaler.UpscaleAsync(pages[i % pages.Count].Bytes, id, _stop);
                    _stop.ThrowIfCancellationRequested();
                    failed |= result.Outcome != UpscaleOutcome.Ready;
                    return clock.Elapsed.TotalSeconds;
                }

                var times = new List<double>();
                for (var i = 0; i < burst; i++)
                {
                    times.Add(await PageAsync(i));
                }

                var working = engine == Gpu ? _gpu?.Worker?.Stats() : null;
                NativeHeap.CollectAndTrim();
                var afterBurst = CheckMemory.Read();
                var released = upscaler.ReleaseWorkingMemory();
                NativeHeap.CollectAndTrim();
                var afterRelease = CheckMemory.Read();
                var firstAfterRelease = await PageAsync(0);
                var warm = await PageAsync(1);

                upscaler.ReleaseModel(id);
                var workerPid = _gpu?.Worker?.Pid;
                _gpu?.Stop();
                NativeHeap.CollectAndTrim();
                var afterUnload = CheckMemory.Read();
                var firstAfterUnload = await PageAsync(0);

                Emit(new
                {
                    mode = Mode, step = "summary", engine, model = id.Value, burst, threads = Threads,
                    firstPageSeconds = Math.Round(times[0], 4), burstPageSeconds = Math.Round(times.Skip(1).DefaultIfEmpty(times[0]).Average(), 4),
                    idle, afterBurst, workerWhileWorking = working, releasedWorkingMemory = released, afterRelease,
                    firstPageAfterReleaseSeconds = Math.Round(firstAfterRelease, 4), warmPageSeconds = Math.Round(warm, 4),
                    afterUnload, workerExited = workerPid is null || ProcessGone(workerPid.Value),
                    rssAfterUnloadOverIdleMb = Math.Round(afterUnload.RssMb - idle.RssMb, 1),
                    firstPageAfterUnloadSeconds = Math.Round(firstAfterUnload, 4),
                });
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                failed = true;
                Emit(new { mode = Mode, step = "summary", engine, model = id.Value, burst, threads = Threads, stoppedEarly = true, idle,
                    now = CheckMemory.Read(), detail = "The deadline came before the lifecycle finished." });
            }
            finally
            {
                upscaler.Dispose();
                _gpu?.Stop();
            }
        }

        return failed ? 1 : 0;
    }

    private static bool ProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(10_000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // ---- mixed ----

    /// <summary>Source sizes for <c>mixed</c>, manga pages and a webtoon slice.</summary>
    internal static readonly (int Width, int Height)[] MixedSizes = [(1080, 1528), (800, 1200), (1200, 1700), (720, 4000), (960, 1360), (1100, 1600)];

    /// <summary>The size of page <paramref name="i"/> of <paramref name="count"/>: a new one every page for the first half, every four after.</summary>
    internal static int MixedSize(int i, int count) => (i < count / 2 ? i : (i - count / 2) / 4) % MixedSizes.Length;

    public async Task<int> MixedAsync()
    {
        var engine = _args.Engine ?? Gpu;
        var id = Models(UpscaleModelId.Maki2x)[0];
        if (engine == Gpu)
        {
            var (gpu, state) = await GpuAsync();
            if (gpu is null)
            {
                return state == GpuState.None ? 0 : 1;
            }
        }

        var (ok, _) = await PrepareEngineAsync(engine, id);
        if (!ok)
        {
            return 1;
        }

        var info = _catalog.Get(id);
        var count = _args.Count > 0 ? _args.Count : 200;
        var mixedSizes = _hooks.MixedSizes ?? MixedSizes;
        var sources = new Raster?[mixedSizes.Count];
        using var upscaler = Upscaler(engine);
        var kind = EngineKind(engine);
        var times = new List<(int Size, double Seconds, bool Compiled)>();
        var compiles = 0;
        var readings = new List<object>();
        var stopped = false;
        for (var i = 0; i < count; i++)
        {
            var size = MixedSize(i, count) % mixedSizes.Count;
            var source = sources[size] ??= Synthetic(mixedSizes[size].Width, mixedSizes[size].Height, (x, y) =>
                new Rgba((byte)((x * 7 + y * 3) % 256), (byte)(x * y % 251), (byte)((x ^ y) % 256)));
            var active = info.ForPage(UpscalePixels.IsGreyscale(source.Pixels));
            var clock = Stopwatch.StartNew();
            try
            {
                _stop.ThrowIfCancellationRequested();
                upscaler.Run(source, active, Threads, luma: false, _stop);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            var seconds = clock.Elapsed.TotalSeconds;
            var now = info.Variants().Sum(v => upscaler.LoadedModelOf(v.RuntimeKey, kind)?.Compiles ?? 0);
            times.Add((size, seconds, now > compiles));
            compiles = now;
            if (i % 20 == 19 || i == count - 1)
            {
                var reading = new
                {
                    mode = Mode, step = "progress", page = i + 1, compiles, memory = CheckMemory.Read(),
                    worker = engine == Gpu ? _gpu?.Worker?.Stats() : null,
                };
                readings.Add(reading);
                Emit(reading);
            }
        }

        var steady = times.Where(t => !t.Compiled).GroupBy(t => t.Size).ToDictionary(g => g.Key, g => Median(g.Select(t => t.Seconds)));
        var lost = times.Where(t => t.Compiled && steady.ContainsKey(t.Size)).Sum(t => Math.Max(0, t.Seconds - steady[t.Size]));
        Emit(new
        {
            mode = Mode, step = "summary", engine, model = id.Value, pages = times.Count, compiles, pagesWithACompile = times.Count(t => t.Compiled),
            secondsLostToCompiles = Math.Round(lost, 3), totalSeconds = Math.Round(times.Sum(t => t.Seconds), 3),
            first = readings.FirstOrDefault(), last = readings.LastOrDefault(), stoppedEarly = stopped,
        });
        EmitContainerPeak();
        return stopped ? 1 : 0;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    // ---- calibrate ----

    public async Task<int> CalibrateAsync()
    {
        if (!_openVino.Available)
        {
            Emit(new { mode = Mode, step = "calibrate", result = "skipped", detail = $"OpenVINO is not beside the app in {_openVino.Folder}." });
            return 0;
        }

        var models = Models(UpscaleModelId.Maki2x).Where(UpscaleEngines.SuitsOpenVino).ToList();
        foreach (var id in models)
        {
            await ModelPathAsync(id);
        }

        var winners = new Dictionary<string, HashSet<string>>();
        var rounds = Math.Max(2, _args.Rounds);
        var stopped = false;
        for (var round = 1; round <= rounds && !stopped; round++)
        {
            var folder = Path.Combine(_configDir, $"calibrate-{round}");
            DeleteFolder(folder);
            using var state = new UpscaleEngineState(Path.Combine(folder, UpscaleEngineState.FileName), () => _openVino.Identity,
                static () => CpuTopology.Current.Signature, _logger);
            using var calibration = new UpscaleCalibration(Probe(), state, _catalog, id => _store.IsReady(id) ? _store.PathOf(id) : null,
                _settings, null, _openVino, _environment(UpscaleEngines.EngineVariable), null, _logger) { QuietBefore = TimeSpan.Zero };
            var clock = Stopwatch.StartNew();
            foreach (var id in models)
            {
                calibration.Request(id);
            }

            var deadline = DateTime.UtcNow.AddMinutes(15);
            while ((calibration.Due.Count > 0 || !calibration.Loop.IsCompleted) && DateTime.UtcNow < deadline)
            {
                if (_stop.IsCancellationRequested)
                {
                    stopped = true;
                    break;
                }

                await Task.Delay(250);
            }

            foreach (var id in models)
            {
                var entry = state.Calibration(id);
                if (entry is not null)
                {
                    (winners.TryGetValue(id.Value, out var set) ? set : winners[id.Value] = []).Add(entry.Winner);
                }

                Emit(new
                {
                    mode = Mode, step = "calibration", round, model = id.Value, winner = entry?.Winner, tilesPerSecond = entry?.TilesPerSecond,
                    threads = entry?.Threads, half = entry?.Half, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1),
                });
            }
        }

        var same = models.All(id => winners.TryGetValue(id.Value, out var set) && set.Count == 1);
        Emit(new { mode = Mode, step = "result", ok = same && !stopped, sameWinner = same, stoppedEarly = stopped,
            winners = winners.ToDictionary(w => w.Key, w => w.Value.ToArray()) });
        return same && !stopped ? 0 : 1;
    }
}

/// <summary>
/// This process's memory, for the checks: Linux reads <c>/proc</c>. <see cref="PeakRssMb"/> is this process's own
/// high-water mark (<c>VmHWM</c>); <see cref="CgroupCurrentMb"/> is the whole container's now. The container's peak is
/// read once a mode (<see cref="ContainerPeakMb"/>), since it spans every child.
/// </summary>
internal sealed record CheckMemory(
    double RssMb, double PeakRssMb, double? PssAnonMb, double? PssFileMb, double ManagedMb, double? CgroupCurrentMb,
    double? PrivateMb = null)
{
    public static CheckMemory Read()
    {
        var managed = Mb(GC.GetTotalMemory(false));
        if (!OperatingSystem.IsLinux())
        {
            using var self = Process.GetCurrentProcess();
            return new CheckMemory(Mb(self.WorkingSet64), Mb(self.PeakWorkingSet64), null, null, managed, null, Mb(self.PrivateMemorySize64));
        }

        var status = Fields("/proc/self/status");
        var rollup = Fields("/proc/self/smaps_rollup");
        return new CheckMemory(
            Kb(status, "VmRSS") ?? 0, Kb(status, "VmHWM") ?? 0, Kb(rollup, "Pss_Anon"), Kb(rollup, "Pss_File"), managed,
            Cgroup("memory.current"));
    }

    /// <summary>The cgroup's <c>memory.peak</c>: the container's high-water mark since it started; null outside one.</summary>
    public static double? ContainerPeakMb() => OperatingSystem.IsLinux() ? Cgroup("memory.peak") : null;

    private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

    private static Dictionary<string, string> Fields(string path)
    {
        try
        {
            return File.ReadLines(path).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1].Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static double? Kb(Dictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) && long.TryParse(value.Split(' ')[0], CultureInfo.InvariantCulture, out var kb)
            ? Math.Round(kb / 1024.0, 1)
            : null;

    /// <summary>The container's own counter at the cgroup v2 root it sees; null outside a container or on cgroup v1.</summary>
    private static double? Cgroup(string file)
    {
        try
        {
            var path = Path.Combine("/sys/fs/cgroup", file);
            return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture, out var bytes) ? Mb(bytes) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
