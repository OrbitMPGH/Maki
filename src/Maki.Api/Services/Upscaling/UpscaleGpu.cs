using System.Globalization;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>What the GPU step needs from <see cref="GpuRuntime"/>; tests fake it.</summary>
public interface IGpuRuntime
{
    GpuRuntimeResolved? Resolve();

    GpuRuntimeLease? ResolveAndUse();

    GpuRuntimeResolved? ResolveCandidate();

    GpuRuntimeLease? ResolveCandidateAndUse();

    bool Promote(string candidate);

    bool Reject(string candidate);

    bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus);
}

/// <summary>What a page tells <see cref="UpscaleEngines.Choose"/> for the GPU step: the settings and its size.</summary>
internal sealed record GpuPage(UpscaleOptions Options, int Width, int Height);

/// <summary>
/// The GPU step of engine choice, and everything it schedules. A page runs on an Intel GPU only when all of this
/// holds, checked in order, and otherwise on the CPU at once, never waiting: the device setting allows a GPU,
/// <c>MAKI_UPSCALE_GPU</c> is not 0, OpenVINO is available, sysfs lists an Intel GPU this process can open that the
/// setting would use (Automatic only a discrete one), Intel's runtime resolves (else <see cref="IGpuRuntime.RequestInstall"/>,
/// the trigger rule), a <c>devices</c> probe found a matching device, the device is not marked unusable, a GPU
/// engine probe passed for the model file, and a <c>verify</c> probe passed for the page's context shape. Anything
/// unknown is scheduled here, one child at a time, in the background.
///
/// <para>
/// Every result is stored under the runtime's identity (<see cref="UpscaleEngineState.Gpu"/>), so a new driver is
/// probed and verified afresh. A newer download waiting as the runtime's candidate is probed through
/// <see cref="IGpuRuntime.ResolveCandidateAndUse"/> on the device, the models and the shapes in use: it is promoted when
/// all pass and rejected otherwise, so a release that fails never replaces a working one.
/// </para>
///
/// <para>
/// A worker that dies (<see cref="GpuWorkerException"/>) fails its page's tiles; the page runs again on the CPU and the
/// crash is stored. The second within 24 hours marks the device unusable, as do three shapes that fail
/// verification. The workers (<see cref="GpuWorker"/>, one per device) live here and stop at shutdown.
/// </para>
/// </summary>
public sealed class UpscaleGpu : IDisposable
{
    /// <summary>The device was marked unusable after its worker died twice in a day.</summary>
    public const string Crashed = "crashed";

    internal const int CrashLimit = 2;
    internal const int FailedShapeLimit = 3;
    internal static readonly TimeSpan CrashWindow = TimeSpan.FromHours(24);

    private readonly IGpuRuntime _runtime;
    private readonly UpscaleEngineState _state;
    private readonly IUpscaleProbe _probe;
    private readonly OpenVinoRuntime _openVino;
    private readonly Func<UpscaleModelInfo, string?> _modelPath;
    private readonly Func<IReadOnlyList<IntelGpu>> _findGpus;
    private readonly string? _gpuVariable;
    private readonly string? _engineVariable;
    private readonly Func<string, GpuWorkerLaunch>? _launch;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Queue<(string Key, Func<CancellationToken, Task> Work)> _queue = new();
    private readonly HashSet<string> _scheduled = [];
    private readonly HashSet<string> _devicesProbed = [];
    private readonly HashSet<string> _candidatesTried = [];
    private readonly Dictionary<string, GpuWorker> _workers = [];
    private Task? _loop;
    private (DateTimeOffset At, IReadOnlyList<IntelGpu> Gpus)? _gpus;
    private (DateTimeOffset At, GpuRuntimeResolved? Runtime)? _resolved;
    private DateTimeOffset? _candidateCheckedAt;
    private bool _disposed;

    public UpscaleGpu(
        GpuRuntime runtime, UpscaleEngineState state, IUpscaleProbe probe, OpenVinoRuntime openVino, UpscaleModelStore store,
        ILogger<UpscaleGpu> logger)
        : this(runtime, state, probe, openVino, info => store.IsReady(info.Id) ? store.PathOf(info.Id) : null, IntelGpuDevices.Find,
            Environment.GetEnvironmentVariable(GpuRuntime.GpuVariable), Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable),
            logger)
    {
    }

    /// <param name="launch">How each device's worker starts; OpenVINO with the runtime's lease when null. Tests only.</param>
    internal UpscaleGpu(
        IGpuRuntime runtime, UpscaleEngineState state, IUpscaleProbe probe, OpenVinoRuntime openVino, Func<UpscaleModelInfo, string?> modelPath,
        Func<IReadOnlyList<IntelGpu>> findGpus, string? gpuVariable, string? engineVariable, ILogger logger,
        Func<string, GpuWorkerLaunch>? launch = null)
    {
        _runtime = runtime;
        _state = state;
        _probe = probe;
        _openVino = openVino;
        _modelPath = modelPath;
        _findGpus = findGpus;
        _gpuVariable = gpuVariable?.Trim();
        _engineVariable = UpscaleEngines.ParseVariable(engineVariable);
        _launch = launch;
        _logger = logger;
    }

    /// <summary>How long the sysfs list and the resolved runtime are reused before they are read again.</summary>
    internal TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(30);

    internal Func<DateTimeOffset> Now { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Called with each worker as it is made. Tests only.</summary>
    internal Action<GpuWorker>? WorkerCreated { get; set; }

    /// <summary>The background probes: a completed task when none is queued. Tests only.</summary>
    internal Task Probing
    {
        get
        {
            lock (_gate)
            {
                return _loop ?? Task.CompletedTask;
            }
        }
    }

    /// <summary><c>ovgpu|&lt;device name&gt;|&lt;model&gt;</c>: one GPU engine probe.</summary>
    internal static string ProbeKey(string deviceName, UpscaleModelId model) => $"ovgpu|{deviceName}|{model.Value}";

    /// <summary><c>&lt;device name&gt;|&lt;model&gt;|&lt;w&gt;x&lt;h&gt;</c>: one verified shape.</summary>
    internal static string ShapeKey(string deviceName, UpscaleModelId model, int width, int height) =>
        string.Create(CultureInfo.InvariantCulture, $"{deviceName}|{model.Value}|{width}x{height}");

    /// <summary>The Intel GPUs a <c>devices</c> probe ran for: their PCI addresses and guesses, so a changed list is seen.</summary>
    internal static string SysfsSignature(IReadOnlyList<IntelGpu> gpus) =>
        string.Join(',', gpus.Select(g => $"{g.PciAddress}:{(g.Integrated ? "i" : "d")}"));

    /// <summary>The context shape every tile of a <paramref name="width"/> x <paramref name="height"/> page has on the GPU plan.</summary>
    internal static (int Width, int Height) Shape(UpscaleModelInfo info, int width, int height)
    {
        var tile = UpscaleTiling.Plan(Math.Max(1, width), Math.Max(1, height),
            multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: UpscaleTiling.GpuTileSize)[0];
        return (tile.ContextWidth, tile.ContextHeight);
    }

    /// <summary>The device the setting asks for among those OpenVINO listed: Automatic and discrete take a discrete card.</summary>
    internal static UpscaleGpuDevice? Pick(IReadOnlyList<UpscaleGpuDevice> devices, string setting) =>
        devices.FirstOrDefault(d => d.Type == (setting == "gpu:integrated" ? UpscaleGpuDevice.Integrated : UpscaleGpuDevice.Discrete));

    /// <summary>The GPU for this page, or null for the CPU. Never waits; schedules what is unknown.</summary>
    internal EngineChoice? Choose(UpscaleModelInfo info, int threads, GpuPage page)
    {
        var setting = page.Options.Device;
        if (setting == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return null;
        }

        var gpus = Gpus();
        if (!Usable(gpus, setting))
        {
            return null;
        }

        _runtime.RequestInstall(page.Options, gpus);
        if (Resolved() is not { } runtime)
        {
            return null;
        }

        CheckCandidate(info, threads, page);
        var view = _state.Gpu(runtime.Identity);
        var sysfs = SysfsSignature(gpus);
        if (view.Devices is not { } listed || listed.Sysfs != sysfs)
        {
            ScheduleDevices(gpus);
            return null;
        }

        bool probed;
        lock (_gate)
        {
            probed = _devicesProbed.Contains(runtime.Identity);
        }

        if (!probed)
        {
            ScheduleDevices(gpus);
        }

        if (!listed.Ok || Pick(listed.Devices, setting) is not { } device || view.Unusable.ContainsKey(device.Name)
            || _modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
        {
            return null;
        }

        var now = Now();
        switch (UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(device.Name, info.Id)), model, now))
        {
            case null:
                ScheduleEngineProbe(device, info, path, threads);
                return null;
            case { Ok: false }:
                return null;
        }

        var (width, height) = Shape(info, page.Width, page.Height);
        switch (UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(device.Name, info.Id, width, height)), model, now))
        {
            case null:
                ScheduleVerify(device, info, path, width, height);
                return null;
            case { Ok: false }:
                return null;
        }

        return EngineChoice.Gpu(device.Id, device.Name);
    }

    /// <summary>Settings were saved: the trigger rule's other point. Starts the runtime's install when a GPU would be used.</summary>
    public void SettingsSaved(UpscaleOptions after)
    {
        if (after.Device == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return;
        }

        var gpus = Gpus(fresh: true);
        if (Usable(gpus, after.Device))
        {
            _runtime.RequestInstall(after, gpus);
        }
    }

    /// <summary>An Intel GPU this process can open that the setting would use: Automatic only takes what sysfs calls discrete.</summary>
    private static bool Usable(IReadOnlyList<IntelGpu> gpus, string setting) =>
        gpus.Any(g => !g.NoAccess && (setting != UpscaleOptions.Auto || !g.Integrated));

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path) =>
        new GpuWorkerTileModel(Worker(choice.Device), info, path);

    /// <summary>
    /// Whether <paramref name="error"/> on the GPU engine was the worker's: then the page runs again on the CPU, and a
    /// crash is stored, the second within a day marking the device unusable.
    /// </summary>
    internal bool Failed(EngineChoice choice, Exception error)
    {
        if (error is not (GpuWorkerException or IOException or UnauthorizedAccessException))
        {
            return false;
        }

        if (error is not GpuWorkerException { Crash: true } || Resolved() is not { } runtime)
        {
            _logger.LogInformation("The GPU engine on {Device} could not run a page; it runs on the CPU: {Error}", choice.DeviceName,
                error.Message);
            return true;
        }

        var crashes = _state.AddGpuCrash(runtime.Identity, Now(), CrashWindow);
        if (crashes >= CrashLimit)
        {
            _state.SetGpuUnusable(runtime.Identity, choice.DeviceName, new UpscaleGpuUnusable(Crashed, Now()));
            _logger.LogInformation(
                "The GPU upscale worker on {Device} failed {Count} times within a day and the GPU is no longer used: {Error}",
                choice.DeviceName, crashes, error.Message);
        }
        else
        {
            _logger.LogInformation("The GPU upscale worker on {Device} failed; the page runs on the CPU: {Error}", choice.DeviceName,
                error.Message);
        }

        return true;
    }

    /// <summary>Each worker: its device, whether its child runs, and the child's own memory.</summary>
    internal IReadOnlyList<object> Diagnostics()
    {
        List<GpuWorker> workers;
        lock (_gate)
        {
            workers = [.. _workers.Values];
        }

        return workers.Select(w => (object)new
        {
            device = w.Device,
            running = w.Running,
            pid = w.Pid,
            starts = w.Starts,
            stats = w.Stats(),
        }).ToList();
    }

    public void Dispose()
    {
        List<GpuWorker> workers;
        Task? loop;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            workers = [.. _workers.Values];
            _workers.Clear();
            loop = _loop;
        }

        _stopping.Cancel();
        foreach (var worker in workers)
        {
            worker.Dispose();
        }

        try
        {
            loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }

    private GpuWorker Worker(string device)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_workers.TryGetValue(device, out var worker))
            {
                var launch = _launch?.Invoke(device)
                    ?? new GpuWorkerLaunch(UpscaleOptions.OpenVinoEngine, _openVino.Folder, _runtime.ResolveAndUse);
                _workers[device] = worker = new GpuWorker(device, launch, _logger);
                WorkerCreated?.Invoke(worker);
            }

            return worker;
        }
    }

    private IReadOnlyList<IntelGpu> Gpus(bool fresh = false)
    {
        var now = Now();
        lock (_gate)
        {
            if (!fresh && _gpus is { } cached && now - cached.At < CacheFor)
            {
                return cached.Gpus;
            }
        }

        var gpus = _findGpus();
        lock (_gate)
        {
            _gpus = (now, gpus);
        }

        return gpus;
    }

    private GpuRuntimeResolved? Resolved()
    {
        var now = Now();
        lock (_gate)
        {
            if (_resolved is { } cached && now - cached.At < CacheFor)
            {
                return cached.Runtime;
            }
        }

        var runtime = _runtime.Resolve();
        lock (_gate)
        {
            _resolved = (now, runtime);
        }

        return runtime;
    }

    private void Forget()
    {
        lock (_gate)
        {
            _resolved = null;
        }
    }

    private void Schedule(string key, Func<CancellationToken, Task> work)
    {
        lock (_gate)
        {
            if (_disposed || !_scheduled.Add(key))
            {
                return;
            }

            _queue.Enqueue((key, work));
            _loop ??= Task.Run(LoopAsync);
        }
    }

    private async Task LoopAsync()
    {
        var stop = _stopping.Token;
        while (true)
        {
            (string Key, Func<CancellationToken, Task> Work) next;
            lock (_gate)
            {
                if (_queue.Count == 0 || stop.IsCancellationRequested)
                {
                    _queue.Clear();
                    _scheduled.Clear();
                    _loop = null;
                    return;
                }

                next = _queue.Dequeue();
            }

            try
            {
                await next.Work(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "Testing the upscale GPU ({Key}) failed", next.Key);
            }
            finally
            {
                lock (_gate)
                {
                    _scheduled.Remove(next.Key);
                }
            }
        }
    }

    private static UpscaleProbeRequest DevicesRequest(int expected, string folder) =>
        new(UpscaleOptions.OpenVinoEngine, "", "", 1, Kind: UpscaleProbeRequest.DevicesKind, OpenVinoFolder: folder,
            ExpectedGpus: expected);

    private UpscaleProbeRequest RunRequest(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int threads) =>
        new(UpscaleOptions.OpenVinoEngine, info.Id.Value, path, threads, UpscaleTiling.GpuTileSize, Square: false,
            InFlight: EngineChoice.GpuInFlight, Device: device.Id, OpenVinoFolder: _openVino.Folder);

    private UpscaleProbeRequest VerifyRequest(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int width, int height) =>
        new(UpscaleOptions.OpenVinoEngine, info.Id.Value, path, 1, Device: device.Id, Kind: UpscaleProbeRequest.VerifyKind,
            OpenVinoFolder: _openVino.Folder, ContextWidth: width, ContextHeight: height);

    private void ScheduleDevices(IReadOnlyList<IntelGpu> gpus) =>
        Schedule("devices", async ct =>
        {
            using var lease = _runtime.ResolveAndUse();
            if (lease is null)
            {
                return;
            }

            var runtime = lease.Runtime;
            var entry = await ProbeDevicesAsync(gpus, runtime, ct);
            lock (_gate)
            {
                _devicesProbed.Add(runtime.Identity);
            }

            _state.SetGpuDevices(runtime.Identity, entry);
            _logger.LogInformation("Listed the Intel GPUs for upscaling: {Outcome}", entry.Ok
                ? string.Join(", ", entry.Devices.Select(d => $"{d.Id} {d.Name} ({d.Type})"))
                : $"{entry.Reason} ({entry.Detail})");
        });

    private async Task<UpscaleGpuDevicesEntry> ProbeDevicesAsync(IReadOnlyList<IntelGpu> gpus, GpuRuntimeResolved runtime, CancellationToken ct)
    {
        var result = await _probe.RunAsync(DevicesRequest(gpus.Count, _openVino.Folder), GpuRuntime.Environment(runtime), ct);
        return new UpscaleGpuDevicesEntry(result.Passed, Now(), SysfsSignature(gpus), result.Output?.Devices ?? [],
            result.Passed ? null : result.Reason, result.Passed ? null : result.Detail);
    }

    private void ScheduleEngineProbe(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int threads) =>
        Schedule(ProbeKey(device.Name, info.Id), async ct =>
        {
            using var lease = _runtime.ResolveAndUse();
            if (lease is null || ModelFingerprint.Of(path) is not { } model)
            {
                return;
            }

            var key = ProbeKey(device.Name, info.Id);
            var result = await _probe.RunAsync(RunRequest(device, info, path, threads), GpuRuntime.Environment(lease.Runtime), ct);
            var previous = _state.Gpu(lease.Runtime.Identity).Probes.GetValueOrDefault(key);
            _state.SetGpuProbe(lease.Runtime.Identity, key, Entry(result, model, previous));
            _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key, result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
        });

    private void ScheduleVerify(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int width, int height) =>
        Schedule(ShapeKey(device.Name, info.Id, width, height), async ct =>
        {
            using var lease = _runtime.ResolveAndUse();
            if (lease is null || ModelFingerprint.Of(path) is not { } model)
            {
                return;
            }

            var identity = lease.Runtime.Identity;
            var key = ShapeKey(device.Name, info.Id, width, height);
            var result = await _probe.RunAsync(VerifyRequest(device, info, path, width, height), GpuRuntime.Environment(lease.Runtime), ct);
            var previous = _state.Gpu(identity).Shapes.GetValueOrDefault(key);
            _state.SetGpuShape(identity, key, Entry(result, model, previous));
            _logger.LogInformation("Verified the GPU's output for {Key}: {Outcome}", key,
                result.Passed ? $"{result.Output?.MaxDifference} levels from the CPU" : $"{result.Reason} ({result.Detail})");
            if (result.Passed || result.Reason == UpscaleProbe.TimedOut)
            {
                return;
            }

            var failed = _state.Gpu(identity).Shapes.Count(s => s.Key.StartsWith(device.Name + "|", StringComparison.Ordinal) && !s.Value.Ok
                && s.Value.Reason != UpscaleProbe.TimedOut);
            if (failed >= FailedShapeLimit)
            {
                _state.SetGpuUnusable(identity, device.Name, new UpscaleGpuUnusable(UpscaleProbe.WrongOutput, Now()));
                _logger.LogInformation("{Count} page shapes failed verification on {Device}; the GPU is no longer used", failed, device.Name);
            }
        });

    /// <summary>A timeout is not lasting: it backs off as on the CPU and is tried again.</summary>
    private UpscaleProbeEntry Entry(UpscaleProbeResult result, string model, UpscaleProbeEntry? previous)
    {
        var now = Now();
        if (result.Reason != UpscaleProbe.TimedOut)
        {
            return new UpscaleProbeEntry(result.Passed, now, result.Reason, result.Passed ? null : result.Detail, model);
        }

        var attempts = (previous is { Reason: UpscaleProbe.TimedOut } last && last.Model == model ? last.Attempts : 0) + 1;
        return new UpscaleProbeEntry(false, now, UpscaleProbe.TimedOut, result.Detail, model, now + UpscaleEngines.Backoff(attempts), attempts);
    }

    /// <summary>A newer runtime waiting as the candidate is probed once a minute at most, once per version per process.</summary>
    private void CheckCandidate(UpscaleModelInfo info, int threads, GpuPage page)
    {
        var now = Now();
        lock (_gate)
        {
            if (_candidateCheckedAt is { } at && now - at < TimeSpan.FromMinutes(1))
            {
                return;
            }

            _candidateCheckedAt = now;
        }

        if (_runtime.ResolveCandidate() is not { Version: { } version })
        {
            return;
        }

        lock (_gate)
        {
            if (!_candidatesTried.Add(version))
            {
                return;
            }
        }

        var setting = page.Options.Device;
        Schedule("candidate|" + version, ct => TryCandidateAsync(info, threads, setting, ct));
    }

    /// <summary>
    /// The candidate on the device, every model and every shape the current runtime has passed (and this page's model):
    /// promoted when all pass, rejected at the first failure. The current runtime stays in use either way until then.
    /// </summary>
    internal async Task TryCandidateAsync(UpscaleModelInfo info, int threads, string setting, CancellationToken ct)
    {
        using var lease = _runtime.ResolveCandidateAndUse();
        if (lease?.Runtime is not { Version: { } version } candidate)
        {
            return;
        }

        var current = Resolved() is { } now ? _state.Gpu(now.Identity) : null;
        var gpus = Gpus(fresh: true);
        var environment = GpuRuntime.Environment(candidate);
        var devices = await ProbeDevicesAsync(gpus, candidate, ct);
        if (!devices.Ok)
        {
            Reject(version, $"the devices probe failed: {devices.Reason} ({devices.Detail})");
            return;
        }

        if (Pick(devices.Devices, setting) is not { } device)
        {
            _logger.LogDebug("Intel's GPU runtime {Version} lists no GPU the device setting uses; it waits", version);
            return;
        }

        var catalog = new UpscaleModelCatalog();
        var models = new Dictionary<UpscaleModelId, UpscaleModelInfo> { [info.Id] = info };
        foreach (var key in current?.Probes.Where(p => p.Value.Ok).Select(p => p.Key) ?? [])
        {
            var parts = key.Split('|');
            if (parts.Length == 3 && parts[1] == device.Name && UpscaleModelId.TryParse(parts[2], out var id) && catalog.TryGet(id, out var known))
            {
                models.TryAdd(id, known);
            }
        }

        var probes = new Dictionary<string, UpscaleProbeEntry>();
        var shapes = new Dictionary<string, UpscaleProbeEntry>();
        foreach (var model in models.Values)
        {
            if (_modelPath(model) is not { } path || ModelFingerprint.Of(path) is not { } file)
            {
                continue;
            }

            var run = await _probe.RunAsync(RunRequest(device, model, path, threads), environment, ct);
            if (!run.Passed)
            {
                Reject(version, $"{model.Id} failed the GPU probe: {run.Reason} ({run.Detail})");
                return;
            }

            probes[ProbeKey(device.Name, model.Id)] = new UpscaleProbeEntry(true, Now(), Model: file);
            var prefix = $"{device.Name}|{model.Id.Value}|";
            foreach (var (key, entry) in current?.Shapes.Where(s => s.Value.Ok && s.Key.StartsWith(prefix, StringComparison.Ordinal)) ?? [])
            {
                var size = key[prefix.Length..].Split('x');
                var width = int.Parse(size[0], CultureInfo.InvariantCulture);
                var height = int.Parse(size[1], CultureInfo.InvariantCulture);
                var verify = await _probe.RunAsync(VerifyRequest(device, model, path, width, height), environment, ct);
                if (!verify.Passed)
                {
                    Reject(version, $"{model.Id} at {width}x{height} failed verification: {verify.Reason} ({verify.Detail})");
                    return;
                }

                shapes[key] = entry with { At = Now() };
            }
        }

        if (!_runtime.Promote(version))
        {
            return;
        }

        _state.ReplaceGpu(new UpscaleEngineState.GpuView(candidate.Identity, devices, probes, shapes, [], new Dictionary<string, UpscaleGpuUnusable>()));
        lock (_gate)
        {
            _devicesProbed.Add(candidate.Identity);
        }

        Forget();
    }

    private void Reject(string version, string why)
    {
        _logger.LogInformation("Intel's GPU runtime {Version} is not used: {Why}", version, why);
        _runtime.Reject(version);
        Forget();
    }
}
