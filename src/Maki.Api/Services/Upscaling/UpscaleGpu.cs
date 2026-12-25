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

    /// <summary>An install or update ended without an error.</summary>
    event Action? Installed;

    /// <inheritdoc cref="GpuRuntime.Snapshot"/>
    GpuRuntimeSnapshot Snapshot(bool needed = true);

    /// <inheritdoc cref="GpuRuntime.TryAgain"/>
    Task TryAgain();

    /// <inheritdoc cref="GpuRuntime.Remove"/>
    bool Remove();
}

/// <summary>What a page tells <see cref="UpscaleEngines.Choose"/> for the GPU step: the settings and its size.</summary>
internal sealed record GpuPage(UpscaleOptions Options, int Width, int Height)
{
    /// <summary>Why the GPU step sent the page to the CPU, for the page's Debug line; null when it did not.</summary>
    public string? Declined { get; set; }
}

/// <summary>One Intel GPU sysfs lists, as Settings and Health show it.</summary>
/// <param name="Kind"><see cref="UpscaleGpuDevice.Discrete"/> or <see cref="UpscaleGpuDevice.Integrated"/>.</param>
/// <param name="Name">OpenVINO's name for it; null until a <c>devices</c> probe listed it.</param>
/// <param name="Problem">Why it cannot be used, a reason code such as <see cref="UpscaleGpu.NoAccess"/>; null when usable or not tried yet.</param>
/// <param name="Pci">Its PCI address as sysfs lists it.</param>
internal sealed record GpuStatusEntry(string Kind, string? Name, string? Problem, string? Pci = null);

/// <summary>Where the GPU checks have got for setup: the step they wait on, or the reason they stopped there.</summary>
/// <param name="Step"><see cref="Runtime"/>, <see cref="Devices"/>, <see cref="Engine"/>, <see cref="Verify"/> or <see cref="Ready"/>.</param>
/// <param name="Problem">A reason code when the checks stopped at <paramref name="Step"/>; null while they wait on it.</param>
/// <param name="DeviceName">OpenVINO's name for the device, once a <c>devices</c> probe listed it.</param>
/// <param name="DeviceKey">The device's key (<see cref="UpscaleGpu.DeviceKey"/>), once one was picked.</param>
internal sealed record GpuSetupStage(string Step, string? Problem = null, string? DeviceName = null, string? DeviceKey = null)
{
    public const string Runtime = "runtime";
    public const string Devices = "devices";
    public const string Engine = "engine";
    public const string Verify = "verify";
    public const string Ready = "ready";

    public static GpuSetupStage Failed(string step, string problem, string? deviceName = null, string? deviceKey = null) =>
        new(step, problem, deviceName, deviceKey);
}

/// <summary>The GPUs and Intel's runtime, read without scheduling anything.</summary>
/// <param name="Runtime">Null when no Intel GPU was found or the GPU is turned off.</param>
internal sealed record GpuStatus(IReadOnlyList<GpuStatusEntry> Gpus, GpuRuntimeSnapshot? Runtime)
{
    public static readonly GpuStatus None = new([], null);
}

/// <summary>
/// The GPU step of engine choice, and everything it schedules. A page runs on an Intel GPU only when all of this
/// holds, checked in order, and otherwise on the CPU at once, never waiting: the device setting allows a GPU,
/// <c>MAKI_UPSCALE_GPU</c> is not 0, OpenVINO is available, sysfs lists an Intel GPU this process can open that the
/// setting would use (Automatic only a discrete one), Intel's runtime resolves (else <see cref="IGpuRuntime.RequestInstall"/>,
/// the trigger rule), a <c>devices</c> probe found a matching device whose PCI address is an openable render node, the
/// device is not marked unusable, a GPU engine probe passed for the model file, a <c>verify</c> probe passed for the
/// page's context shape, and no probe holds the device. Anything unknown is scheduled here, one child at a time, in
/// the background.
///
/// <para>
/// Every result is stored under the runtime's identity (<see cref="UpscaleEngineState.Gpu"/>) and the device's PCI
/// address (<see cref="DeviceKey"/>), so a new driver is probed and verified afresh and two identical cards never share
/// results. The choice carries both, and the worker runs that very runtime on that device or the page runs on the CPU.
/// A newer download waiting as the runtime's candidate is probed through <see cref="IGpuRuntime.ResolveCandidateAndUse"/>
/// on the device, the models and the shapes in use: it is promoted when all pass and rejected when one fails, so a
/// release that fails never replaces a working one; a timeout tries it again later.
/// </para>
///
/// <para>
/// A worker that dies (<see cref="GpuWorkerException"/>) fails its page's tiles; the page runs again on the CPU and the
/// crash is stored once per worker, per device. The second within 24 hours marks the device unusable, as do three
/// shapes that fail verification. The workers (<see cref="GpuWorker"/>, one per device) live here and stop at shutdown.
/// </para>
/// </summary>
public sealed partial class UpscaleGpu : IDisposable
{
    /// <summary>The device was marked unusable after its worker died twice in a day.</summary>
    public const string Crashed = "crashed";

    /// <summary>The render node exists but this process cannot open it.</summary>
    public const string NoAccess = "noAccess";

    /// <summary>Intel's runtime is in, but the <c>devices</c> probe did not list a GPU sysfs has.</summary>
    public const string NoDriver = "noDriver";

    /// <summary><c>MAKI_UPSCALE_GPU=0</c>.</summary>
    public const string Disabled = "disabled";

    /// <summary>Sysfs lists no Intel GPU the device setting would use.</summary>
    public const string NotFound = "notFound";

    internal const int CrashLimit = 2;
    internal const int FailedShapeLimit = 3;

    /// <summary>Shapes a check ahead takes per child: one process loads both engines once for all of them.</summary>
    internal const int PrewarmBatch = 8;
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

    /// <summary>Shape checks ahead: run only when no other probe is queued.</summary>
    private readonly Queue<(string Key, Func<CancellationToken, Task> Work)> _backgroundQueue = new();
    private readonly HashSet<string> _scheduled = [];
    private readonly HashSet<string> _devicesProbed = [];
    private readonly Dictionary<string, (DateTimeOffset RetryAt, int Attempts)> _candidates = [];
    private readonly Dictionary<string, GpuWorker> _workers = [];
    private readonly Dictionary<string, GpuDeviceGate> _devices = [];
    private readonly HashSet<string> _prewarming = [];
    private CancellationTokenSource _prewarmStop = new();
    private Task? _loop;
    private (DateTimeOffset At, IReadOnlyList<IntelGpu> Gpus)? _gpus;
    private (DateTimeOffset At, GpuRuntimeResolved? Runtime)? _resolved;
    private DateTimeOffset? _candidateCheckedAt;
    private bool _disposed;

    /// <summary>
    /// The settings and models of the last save that wanted a GPU. What a save cannot test yet (the device list,
    /// the runtime or a model file is still on its way) is tested once that arrives.
    /// </summary>
    private (UpscaleOptions Options, IReadOnlyList<UpscaleModelInfo> Models)? _saved;

    public UpscaleGpu(
        GpuRuntime runtime, UpscaleEngineState state, IUpscaleProbe probe, OpenVinoRuntime openVino, UpscaleModelStore store,
        ILogger<UpscaleGpu> logger)
        : this(runtime, state, probe, openVino, info => store.IsReady(info.Id) ? store.PathOf(info) : null, IntelGpuDevices.Find,
            Environment.GetEnvironmentVariable(GpuRuntime.GpuVariable), Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable),
            logger)
    {
    }

    /// <param name="launch">How each device's worker starts, by device key; OpenVINO with the runtime's lease when null. Tests only.</param>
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
        _runtime.Installed += RuntimeInstalled;
    }

    /// <summary>How long the sysfs list and the resolved runtime are reused before they are read again.</summary>
    internal TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(30);

    internal Func<DateTimeOffset> Now { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>How long a device must have had no page before a shape is checked ahead on it.</summary>
    internal TimeSpan PrewarmQuiet { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a shape check ahead looks again whether the device has gone quiet.</summary>
    internal TimeSpan PrewarmPoll { get; set; } = TimeSpan.FromSeconds(5);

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

    /// <summary>
    /// What a device's results, worker and crashes go by: its PCI address, which stays with the card whatever order
    /// OpenVINO lists it in; name and index only when the plugin gives no address.
    /// </summary>
    internal static string DeviceKey(UpscaleGpuDevice device) =>
        string.IsNullOrEmpty(device.Pci) ? $"{device.Name}@{device.Id}" : device.Pci;

    /// <summary><c>ovgpu|&lt;device key&gt;|&lt;model&gt;</c>: one GPU engine probe.</summary>
    internal static string ProbeKey(string device, UpscaleModelId model) => ProbeKey(device, model.Value);

    /// <summary><c>ovgpu|&lt;device key&gt;|&lt;runtime key&gt;</c>: one GPU engine probe for a specific model variant.</summary>
    internal static string ProbeKey(string device, string runtimeKey) => $"ovgpu|{device}|{runtimeKey}";

    /// <summary><c>&lt;device key&gt;|&lt;model&gt;|&lt;w&gt;x&lt;h&gt;</c>: one verified shape.</summary>
    internal static string ShapeKey(string device, UpscaleModelId model, int width, int height) =>
        ShapeKey(device, model.Value, width, height);

    /// <summary><c>&lt;device key&gt;|&lt;runtime key&gt;|&lt;w&gt;x&lt;h&gt;</c>: one verified shape for a specific model variant.</summary>
    internal static string ShapeKey(string device, string runtimeKey, int width, int height) =>
        string.Create(CultureInfo.InvariantCulture, $"{device}|{runtimeKey}|{width}x{height}");

    /// <summary>
    /// The Intel GPUs a <c>devices</c> probe ran for: their PCI addresses, guesses, render nodes and whether this process
    /// can open them, so a changed list or a change of access lists them again.
    /// </summary>
    internal static string SysfsSignature(IReadOnlyList<IntelGpu> gpus) =>
        string.Join(',', gpus.Select(g => $"{g.PciAddress}:{(g.Integrated ? "i" : "d")}:{g.RenderNode}:{(g.NoAccess ? "no" : "rw")}"));

    /// <summary>The context shape every tile of a <paramref name="width"/> x <paramref name="height"/> page has on the GPU plan.</summary>
    internal static (int Width, int Height) Shape(UpscaleModelInfo info, int width, int height)
    {
        var tile = UpscaleTiling.Plan(Math.Max(1, width), Math.Max(1, height),
            multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: UpscaleTiling.GpuTileSize, pad: info.ContextPad)[0];
        return (tile.ContextWidth, tile.ContextHeight);
    }

    /// <summary>
    /// The devices OpenVINO listed that are render nodes this process can open, matched by PCI address. A device the
    /// plugin gives no address for counts only when sysfs lists one Intel GPU and it opens.
    /// </summary>
    internal static IReadOnlyList<UpscaleGpuDevice> Openable(IReadOnlyList<UpscaleGpuDevice> devices, IReadOnlyList<IntelGpu> gpus) =>
        devices.Where(d => string.IsNullOrEmpty(d.Pci)
                ? gpus.Count == 1 && !gpus[0].NoAccess
                : gpus.Any(g => !g.NoAccess && string.Equals(g.PciAddress, d.Pci, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    /// <summary>The device the setting asks for among those OpenVINO listed: Automatic and discrete take a discrete card.</summary>
    internal static UpscaleGpuDevice? Pick(IReadOnlyList<UpscaleGpuDevice> devices, string setting) =>
        devices.FirstOrDefault(d => d.Type == (setting == "gpu:integrated" ? UpscaleGpuDevice.Integrated : UpscaleGpuDevice.Discrete));

    /// <summary>The GPU for this page, or null for the CPU. Never waits; schedules what is unknown.</summary>
    /// <param name="schedule">
    /// False reads what a page would get now and starts nothing: no probe, no install, no candidate check. A page shape not
    /// verified yet then counts when another shape of the model passed on the device. For Settings and Health.
    /// </param>
    internal EngineChoice? Choose(UpscaleModelInfo info, int threads, GpuPage page, bool schedule = true)
    {
        EngineChoice? No(string why)
        {
            page.Declined = why;
            return null;
        }

        var setting = page.Options.Device;
        if (setting == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return No("off");
        }

        var gpus = Gpus();
        if (!Usable(gpus, setting))
        {
            return No("noGpu");
        }

        if (schedule)
        {
            _runtime.RequestInstall(page.Options, gpus);
        }

        if (Resolved() is not { } runtime)
        {
            return No("noRuntime");
        }

        if (schedule)
        {
            CheckCandidate(info, threads, page);
        }

        var identity = runtime.Identity;
        var view = schedule ? _state.Gpu(identity) : _state.GpuIfCurrent(identity);
        var now = Now();
        if (view.Devices is not { } listed || listed.Sysfs != SysfsSignature(gpus))
        {
            if (schedule)
            {
                ScheduleDevices(gpus, identity);
            }

            return No("devicesUnknown");
        }

        if (!listed.Ok)
        {
            if (schedule && !(listed.RetryAfter > now))
            {
                ScheduleDevices(gpus, identity);
            }

            return No("devicesFailed");
        }

        bool probed;
        lock (_gate)
        {
            probed = _devicesProbed.Contains(identity);
        }

        if (!probed && schedule)
        {
            ScheduleDevices(gpus, identity);
        }

        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device)
        {
            return No("noDevice");
        }

        var key = DeviceKey(device);
        if (schedule)
        {
            // A page on its way, to the GPU or the CPU: shapes are checked ahead only once no page has come for a while.
            Device(key).Touch();
        }

        if (view.Unusable.ContainsKey(key) || _modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
        {
            return No(view.Unusable.ContainsKey(key) ? "unusable" : "noModel");
        }

        switch (UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, info.RuntimeKey)), model, now))
        {
            case null:
                if (schedule)
                {
                    ScheduleEngineProbe(device, identity, info, path, threads);
                }

                return No("engineUntested");
            case { Ok: false }:
                return No("engineFailed");
        }

        if (schedule)
        {
            SchedulePrewarm(device, identity, info, path, threads);
        }

        var (width, height) = Shape(info, page.Width, page.Height);
        switch (UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(key, info.RuntimeKey, width, height)), model, now))
        {
            case null when schedule:
                ScheduleVerify(device, identity, info, path, threads, width, height);
                return No($"shapeUnverified {width}x{height}");
            case null:
                var prefix = $"{key}|{info.RuntimeKey}|";
                if (!view.Shapes.Any(s => s.Key.StartsWith(prefix, StringComparison.Ordinal) && UpscaleEngines.Applies(s.Value, model, now) is { Ok: true }))
                {
                    return No($"shapeUnverified {width}x{height}");
                }

                break;
            case { Ok: false }:
                return No($"shapeFailed {width}x{height}");
        }

        // A probe has the device: this page goes to the CPU rather than wait.
        if (schedule && Device(key).Probing)
        {
            return No("probing");
        }

        return EngineChoice.Gpu(device.Id, device.Name, key, identity);
    }

    /// <summary>
    /// The Intel GPUs sysfs lists, each with OpenVINO's name once a <c>devices</c> probe listed it and why it cannot be used,
    /// and Intel's runtime. Reads the cached sysfs list, the resolved runtime and the stored results; starts nothing.
    /// </summary>
    /// <param name="models">The enabled models whose GPU probes say whether a device works.</param>
    internal GpuStatus Status(UpscaleOptions options, IReadOnlyList<UpscaleModelInfo> models)
    {
        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return GpuStatus.None;
        }

        var gpus = Gpus();
        if (gpus.Count == 0)
        {
            return GpuStatus.None;
        }

        if (_gpuVariable == "0")
        {
            return new GpuStatus(gpus.Select(g => new GpuStatusEntry(KindOf(g), null, Disabled, g.PciAddress)).ToList(), null);
        }

        var runtime = Resolved();
        var view = runtime is null ? null : _state.GpuIfCurrent(runtime.Identity);
        var listed = view?.Devices is { } devices && devices.Sysfs == SysfsSignature(gpus) ? devices : null;
        var now = Now();
        var entries = new List<GpuStatusEntry>();
        foreach (var gpu in gpus)
        {
            var device = listed is { Ok: true } ? Listed(listed.Devices, gpus, gpu) : null;
            var kind = device?.Type ?? KindOf(gpu);
            string? problem = null;
            if (gpu.NoAccess)
            {
                problem = NoAccess;
            }
            else if (listed is { Ok: false })
            {
                problem = Reason(listed.Reason);
            }
            else if (listed is not null && device is null)
            {
                problem = NoDriver;
            }
            else if (device is not null && view is not null)
            {
                var key = DeviceKey(device);
                problem = view.Unusable.TryGetValue(key, out var unusable) ? Reason(unusable.Reason) : ProbeProblem(view, key, models, now);
            }

            entries.Add(new GpuStatusEntry(kind, device?.Name, problem, gpu.PciAddress));
        }

        var needed = options.Device != "cpu" && Usable(gpus, options.Device);
        return new GpuStatus(entries, _runtime.Snapshot(needed));
    }

    /// <summary>OpenVINO's device name without trademarks and suffixes: "Intel(R) Arc(TM) A310 LP Graphics (dGPU)" is "Intel Arc A310 LP".</summary>
    internal static string DisplayName(string name)
    {
        var plain = name.Replace("(R)", "", StringComparison.Ordinal).Replace("(TM)", "", StringComparison.Ordinal);
        plain = TrailingKind().Replace(plain, "");
        plain = Graphics().Replace(plain, " ");
        return string.Join(' ', plain.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\((?:dGPU|iGPU)\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex TrailingKind();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+Graphics\b")]
    private static partial System.Text.RegularExpressions.Regex Graphics();

    private static string KindOf(IntelGpu gpu) => gpu.Integrated ? UpscaleGpuDevice.Integrated : UpscaleGpuDevice.Discrete;

    /// <summary>The device OpenVINO listed for <paramref name="gpu"/>: by PCI address, or the one without an address when sysfs lists one GPU.</summary>
    private static UpscaleGpuDevice? Listed(IReadOnlyList<UpscaleGpuDevice> devices, IReadOnlyList<IntelGpu> gpus, IntelGpu gpu) =>
        devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Pci) && string.Equals(d.Pci, gpu.PciAddress, StringComparison.OrdinalIgnoreCase))
        ?? (gpus.Count == 1 ? devices.FirstOrDefault(d => string.IsNullOrEmpty(d.Pci)) : null);

    /// <summary>A probe's reason as one of the codes Settings and Health word: crashed, timed out, wrong output, or failed.</summary>
    internal static string Reason(string? reason) => reason switch
    {
        UpscaleProbe.Crashed => Crashed,
        UpscaleProbe.TimedOut => UpscaleProbe.TimedOut,
        UpscaleProbe.WrongOutput => UpscaleProbe.WrongOutput,
        _ => UpscaleProbe.Failed,
    };

    /// <summary>The reason when every enabled model probed on the device failed, else null.</summary>
    private string? ProbeProblem(UpscaleEngineState.GpuView view, string key, IReadOnlyList<UpscaleModelInfo> models, DateTimeOffset now)
    {
        var results = models
            .SelectMany(m => m.Variants())
            .Select(m => _modelPath(m) is { } path && ModelFingerprint.Of(path) is { } file
                ? UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, m.RuntimeKey)), file, now)
                : null)
            .OfType<UpscaleProbeEntry>()
            .ToList();
        return results.Count > 0 && results.TrueForAll(r => !r.Ok) ? Reason(results[0].Reason) : null;
    }

    /// <summary>
    /// Reads sysfs and the runtime again, for setup's Check again, and forgets the probes' back-offs so the next page or
    /// setup tries them at once. Crashes and the unusable mark stay in force for pages.
    /// </summary>
    internal void Rescan()
    {
        Gpus(fresh: true);
        Forget();
        if (Resolved() is { } runtime)
        {
            lock (_gate)
            {
                _devicesProbed.Remove(runtime.Identity);
            }

            _state.ClearGpuBackoffs(runtime.Identity);
        }
    }

    /// <summary>The reservation of <paramref name="deviceKey"/>. Tests only.</summary>
    internal GpuDeviceGate DeviceGate(string deviceKey) => Device(deviceKey);

    /// <summary>Whether a probe holds <paramref name="deviceKey"/>, which sends pages to the CPU meanwhile.</summary>
    internal bool DeviceProbing(string deviceKey) => Device(deviceKey).Probing;

    /// <summary>
    /// Setup's own test of the GPU <paramref name="page"/>'s device setting would use, run now on <paramref name="ct"/>
    /// rather than on the background loop: the device list (unless one passed for this sysfs list), the engine probe for
    /// the model and the sample page's shape, each stored as the background probes store theirs. It runs even where a
    /// stored failure, a back-off or the unusable mark would stop pages, and only when all of it passes are the device's
    /// crashes and unusable mark cleared. <paramref name="step"/> names each step as it starts.
    /// </summary>
    internal async Task<GpuSetupStage> SetupProbeAsync(
        UpscaleModelInfo info, int threads, GpuPage page, Action<string> step, CancellationToken ct)
    {
        var setting = page.Options.Device;
        if (_gpuVariable == "0")
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, Disabled);
        }

        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleProbe.Failed);
        }

        var gpus = Gpus(fresh: true);
        if (!Usable(gpus, setting))
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, gpus.Any(g => g.NoAccess) ? NoAccess : NotFound);
        }

        Forget();
        using var lease = _runtime.ResolveAndUse();
        if (lease is null)
        {
            return new GpuSetupStage(GpuSetupStage.Runtime);
        }

        var identity = lease.Runtime.Identity;
        var environment = GpuRuntime.Environment(lease.Runtime);
        step(GpuSetupStage.Devices);
        var listed = _state.Gpu(identity).Devices;
        if (listed is not { Ok: true } || listed.Sysfs != SysfsSignature(gpus))
        {
            listed = await ProbeDevicesAsync(gpus, lease.Runtime, listed, ct);
            lock (_gate)
            {
                _devicesProbed.Add(identity);
            }

            _state.SetGpuDevices(identity, listed);
            if (!listed.Ok)
            {
                return GpuSetupStage.Failed(GpuSetupStage.Devices, Reason(listed.Reason));
            }
        }

        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, NoDriver);
        }

        var key = DeviceKey(device);
        if (_modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Engine, UpscaleProbe.Failed, device.Name, key);
        }

        step(GpuSetupStage.Engine);
        var probeKey = ProbeKey(key, info.RuntimeKey);
        UpscaleProbeResult run;
        using (await Device(key).ProbeAsync(ct))
        {
            run = await _probe.RunAsync(RunRequest(device, info, path, threads), environment, ct);
        }

        _state.SetGpuProbe(identity, probeKey, Entry(run, model, _state.GpuIfCurrent(identity).Probes.GetValueOrDefault(probeKey)));
        _logger.LogInformation("Setup tested upscale engine {Key}: {Outcome}", probeKey, run.Passed ? "passed" : $"{run.Reason} ({run.Detail})");
        if (!run.Passed)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(run.Reason), device.Name, key);
        }

        // The sample page's shape first, then every shape a page could take, so no page meets an unchecked one later.
        step(GpuSetupStage.Verify);
        var (width, height) = Shape(info, page.Width, page.Height);
        var shapeKey = ShapeKey(key, info.RuntimeKey, width, height);
        List<(int Width, int Height)> shapes = [(width, height), .. MissingShapes(identity, key, info, model).Where(s => s != (width, height))];
        var wrong = await VerifyShapesAsync(device, identity, info, path, threads, shapes, lease, background: false, ct);
        if (_state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(shapeKey) is not { Ok: true })
        {
            return GpuSetupStage.Failed(GpuSetupStage.Verify,
                Reason(_state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(shapeKey)?.Reason), device.Name, key);
        }

        if (wrong >= FailedShapeLimit)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Verify, Reason(UpscaleProbe.WrongOutput), device.Name, key);
        }

        _state.ClearGpuMarks(identity, key);
        return new GpuSetupStage(GpuSetupStage.Ready, null, device.Name, key);
    }

    /// <summary>The Intel GPUs sysfs lists, read now.</summary>
    internal IReadOnlyList<IntelGpu> FreshGpus() => Gpus(fresh: true);

    /// <summary>The runtime that resolves now, past the cache.</summary>
    internal GpuRuntimeResolved? FreshRuntime()
    {
        Forget();
        return Resolved();
    }

    /// <summary>Intel's runtime, for setup's install step.</summary>
    internal IGpuRuntime Runtime => _runtime;

    /// <summary>Whether <c>MAKI_UPSCALE_GPU</c> turns the GPU off.</summary>
    internal bool TurnedOff => _gpuVariable == "0";

    /// <summary>
    /// How far the checks <see cref="Choose"/> makes have got for this model and page under the page's device setting, for
    /// the setup wizard: the step it waits on, or the reason it stopped. Reads stored results and schedules nothing; the
    /// wizard calls <see cref="Choose"/> to schedule.
    /// </summary>
    internal GpuSetupStage SetupStage(UpscaleModelInfo info, GpuPage page)
    {
        var setting = page.Options.Device;
        if (_gpuVariable == "0")
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, Disabled);
        }

        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleProbe.Failed);
        }

        var gpus = Gpus();
        if (!Usable(gpus, setting))
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, gpus.Any(g => g.NoAccess) ? NoAccess : NotFound);
        }

        if (Resolved() is not { } runtime)
        {
            return new GpuSetupStage(GpuSetupStage.Runtime);
        }

        var view = _state.GpuIfCurrent(runtime.Identity);
        var now = Now();
        if (view.Devices is not { } listed || listed.Sysfs != SysfsSignature(gpus))
        {
            return new GpuSetupStage(GpuSetupStage.Devices);
        }

        if (!listed.Ok)
        {
            return listed.RetryAfter > now
                ? GpuSetupStage.Failed(GpuSetupStage.Devices, Reason(listed.Reason))
                : new GpuSetupStage(GpuSetupStage.Devices);
        }

        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Devices, NoDriver);
        }

        var key = DeviceKey(device);
        if (view.Unusable.TryGetValue(key, out var unusable))
        {
            return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(unusable.Reason), device.Name, key);
        }

        if (_modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
        {
            return GpuSetupStage.Failed(GpuSetupStage.Engine, UpscaleProbe.Failed, device.Name, key);
        }

        switch (UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, info.RuntimeKey)), model, now))
        {
            case null:
                return new GpuSetupStage(GpuSetupStage.Engine, null, device.Name, key);
            case { Ok: false } failed:
                return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(failed.Reason), device.Name, key);
        }

        var (width, height) = Shape(info, page.Width, page.Height);
        return UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(key, info.RuntimeKey, width, height)), model, now) switch
        {
            null => new GpuSetupStage(GpuSetupStage.Verify, null, device.Name, key),
            { Ok: false } failed => GpuSetupStage.Failed(GpuSetupStage.Verify, Reason(failed.Reason), device.Name, key),
            _ => new GpuSetupStage(GpuSetupStage.Ready, null, device.Name, key),
        };
    }

    /// <summary>Installs Intel's runtime now, skipping the back-off, when an Intel GPU this process can open is there.</summary>
    internal bool InstallNow()
    {
        if (_gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable) || !Gpus(fresh: true).Any(g => !g.NoAccess))
        {
            return false;
        }

        _ = _runtime.TryAgain();
        Forget();
        return true;
    }

    /// <summary>Stops every GPU worker, so nothing holds the runtime, then deletes the downloaded runtime. False when it was refused.</summary>
    internal bool RemoveRuntime()
    {
        StopPrewarm();
        List<GpuWorker> workers;
        lock (_gate)
        {
            workers = [.. _workers.Values];
        }

        foreach (var worker in workers)
        {
            worker.Stop();
        }

        var removed = _runtime.Remove();
        Forget();
        return removed;
    }

    /// <summary>Settings were saved: installs the runtime when needed and queues GPU probes for the enabled models.</summary>
    /// <remarks>Stops every shape check ahead: the next page on the GPU starts the ones its device and model still need.</remarks>
    public void SettingsSaved(UpscaleOptions after, IEnumerable<UpscaleModelInfo>? models = null)
    {
        StopPrewarm();
        var off = !after.Enabled || after.Device == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable);
        lock (_gate)
        {
            _saved = off ? null : (after, [.. models ?? []]);
        }

        if (off)
        {
            return;
        }

        var gpus = Gpus(fresh: true);
        if (!Usable(gpus, after.Device))
        {
            return;
        }

        _runtime.RequestInstall(after, gpus);
        TestSaved();
    }

    /// <summary>Queues the GPU probes the saved settings still need, as far as the runtime, device list and model files are there.</summary>
    internal void TestSaved()
    {
        (UpscaleOptions Options, IReadOnlyList<UpscaleModelInfo> Models)? saved;
        lock (_gate)
        {
            saved = _disposed ? null : _saved;
        }

        if (saved is not var (options, models) || Resolved() is null)
        {
            return;
        }

        var page = new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height);
        foreach (var variant in models.SelectMany(m => m.Variants()))
        {
            Choose(variant, options.Threads, page, schedule: true);
        }
    }

    private void RuntimeInstalled()
    {
        Forget();
        TestSaved();
    }

    /// <summary>Stops every shape check ahead; the next page on the GPU starts them again.</summary>
    private void StopPrewarm()
    {
        CancellationTokenSource stop;
        lock (_gate)
        {
            stop = _prewarmStop;
            _prewarmStop = new CancellationTokenSource();
        }

        stop.Cancel();
    }

    /// <summary>An Intel GPU this process can open that the setting would use: Automatic only takes what sysfs calls discrete.</summary>
    private static bool Usable(IReadOnlyList<IntelGpu> gpus, string setting) =>
        gpus.Any(g => !g.NoAccess && (setting != UpscaleOptions.Auto || !g.Integrated));

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path) =>
        new GpuWorkerTileModel(Worker(choice.DeviceKey), info, path, new GpuTarget(choice.Device, choice.Runtime));

    /// <summary>
    /// Whether <paramref name="error"/> on the GPU engine was the worker's: then the page runs again on the CPU. A crash
    /// is stored against the runtime and device the page was chosen for, once per worker; the second within a day marks
    /// the device unusable.
    /// </summary>
    internal bool Failed(EngineChoice choice, Exception error)
    {
        if (error is not (GpuWorkerException or IOException or UnauthorizedAccessException))
        {
            return false;
        }

        if (error is not GpuWorkerException { Crash: true } crash || choice.Runtime.Length == 0)
        {
            _logger.LogInformation("The GPU engine on {Device} could not run a page; it runs on the CPU: {Error}", choice.DeviceName,
                error.Message);
            return true;
        }

        var crashes = _state.AddGpuCrash(choice.Runtime, choice.DeviceKey, crash.Worker, Now(), CrashWindow);
        if (crashes is null)
        {
            _logger.LogInformation("The GPU upscale worker on {Device} failed on {Runtime}, no longer the runtime in use; the page runs on the CPU: {Error}",
                choice.DeviceName, choice.Runtime, error.Message);
        }
        else if (crashes >= CrashLimit)
        {
            _state.SetGpuUnusable(choice.Runtime, choice.DeviceKey, new UpscaleGpuUnusable(Crashed, Now()));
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
            runtime = w.Runtime,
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

        _runtime.Installed -= RuntimeInstalled;
        _stopping.Cancel();
        StopPrewarm();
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

    private GpuWorker Worker(string key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_workers.TryGetValue(key, out var worker))
            {
                var launch = _launch?.Invoke(key)
                    ?? new GpuWorkerLaunch(UpscaleOptions.OpenVinoEngine, _openVino.Folder, _runtime.ResolveAndUse,
                        CacheRoot: _openVino.CacheRoot, OpenVinoIdentity: _openVino.Identity);
                _workers[key] = worker = new GpuWorker(key, launch, _logger, DeviceUnlocked(key));
                WorkerCreated?.Invoke(worker);
            }

            return worker;
        }
    }

    /// <summary>The reservation a device's worker and probes share.</summary>
    private GpuDeviceGate Device(string key)
    {
        lock (_gate)
        {
            return DeviceUnlocked(key);
        }
    }

    private GpuDeviceGate DeviceUnlocked(string key)
    {
        if (!_devices.TryGetValue(key, out var gate))
        {
            _devices[key] = gate = new GpuDeviceGate();
        }

        return gate;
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

    /// <param name="background">A shape check ahead: it runs after every other queued probe.</param>
    private bool Schedule(string key, Func<CancellationToken, Task> work, bool background = false)
    {
        lock (_gate)
        {
            if (_disposed || !_scheduled.Add(key))
            {
                return false;
            }

            (background ? _backgroundQueue : _queue).Enqueue((key, work));
            _loop ??= Task.Run(LoopAsync);
            return true;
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
                if (_queue.Count + _backgroundQueue.Count == 0 || stop.IsCancellationRequested)
                {
                    _queue.Clear();
                    _backgroundQueue.Clear();
                    _scheduled.Clear();
                    _loop = null;
                    return;
                }

                next = _queue.Count > 0 ? _queue.Dequeue() : _backgroundQueue.Dequeue();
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
        new(UpscaleOptions.OpenVinoEngine, info.RuntimeKey, path, threads, UpscaleTiling.GpuTileSize, Square: false,
            InFlight: EngineChoice.GpuInFlight, Device: device.Id, OpenVinoFolder: _openVino.Folder);

    /// <param name="threads">Workers for the ONNX Runtime reference tiles, at most four (one a tile).</param>
    /// <param name="shapes">One shape, or several for one child to check in turn (about 2 s each counted for its timeout).</param>
    private UpscaleProbeRequest VerifyRequest(
        UpscaleGpuDevice device, UpscaleModelInfo info, string path, int threads, IReadOnlyList<(int Width, int Height)> shapes) =>
        new(UpscaleOptions.OpenVinoEngine, info.RuntimeKey, path, Math.Clamp(threads, 1, 4), Device: device.Id, Kind: UpscaleProbeRequest.VerifyKind,
            OpenVinoFolder: _openVino.Folder, ContextWidth: shapes[0].Width, ContextHeight: shapes[0].Height,
            ExpectedSeconds: shapes.Count > 1 ? 2.0 * shapes.Count : 0,
            Shapes: shapes.Count > 1 ? [.. shapes.Select(shape => new[] { shape.Width, shape.Height })] : null);

    /// <summary>A probe that opens a device, under a lease on <paramref name="identity"/>; nothing when another runtime is in use now.</summary>
    /// <param name="skipped">Completed with false when the work does not run for want of that runtime.</param>
    /// <returns>False when the same probe is queued already.</returns>
    private bool ScheduleOnDevice(string key, string identity, Func<GpuRuntimeLease, CancellationToken, Task> work,
        TaskCompletionSource<bool>? skipped = null, bool background = false) =>
        Schedule(key + "@" + identity, async ct =>
        {
            try
            {
                using var lease = _runtime.ResolveAndUse();
                if (lease?.Runtime.Identity == identity)
                {
                    await work(lease, ct);
                }
            }
            finally
            {
                // Completes a waiter the work did not answer: no lease, or a throw before the work ran.
                skipped?.TrySetResult(false);
            }
        }, background);

    private void ScheduleDevices(IReadOnlyList<IntelGpu> gpus, string identity) =>
        ScheduleOnDevice("devices", identity, async (lease, ct) =>
        {
            var previous = _state.GpuIfCurrent(identity).Devices;
            var entry = await ProbeDevicesAsync(gpus, lease.Runtime, previous, ct);
            lock (_gate)
            {
                _devicesProbed.Add(identity);
            }

            _state.SetGpuDevices(identity, entry);
            _logger.LogInformation("Listed the Intel GPUs for upscaling: {Outcome}", entry.Ok
                ? string.Join(", ", entry.Devices.Select(d => $"{d.Id} {d.Name} ({d.Type}, {d.Pci ?? "no PCI address"})"))
                : $"{entry.Reason} ({entry.Detail}); listed again after {entry.RetryAfter:u}");
            if (entry.Ok)
            {
                TestSaved();
            }
        });

    /// <summary>A failed or timed-out listing backs off and is tried again, as a timed-out CPU probe is.</summary>
    private async Task<UpscaleGpuDevicesEntry> ProbeDevicesAsync(
        IReadOnlyList<IntelGpu> gpus, GpuRuntimeResolved runtime, UpscaleGpuDevicesEntry? previous, CancellationToken ct)
    {
        var result = await _probe.RunAsync(DevicesRequest(gpus.Count, _openVino.Folder), GpuRuntime.Environment(runtime), ct);
        var now = Now();
        var sysfs = SysfsSignature(gpus);
        if (result.Passed)
        {
            return new UpscaleGpuDevicesEntry(true, now, sysfs, result.Output?.Devices ?? []);
        }

        var attempts = (previous is { Ok: false } last && last.Sysfs == sysfs ? last.Attempts : 0) + 1;
        return new UpscaleGpuDevicesEntry(false, now, sysfs, result.Output?.Devices ?? [], result.Reason, result.Detail,
            now + UpscaleEngines.Backoff(attempts), attempts);
    }

    private void ScheduleEngineProbe(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads)
    {
        var key = ProbeKey(DeviceKey(device), info.RuntimeKey);
        Device(DeviceKey(device)).CancelBackground();
        ScheduleOnDevice(key, identity, async (lease, ct) =>
        {
            if (ModelFingerprint.Of(path) is not { } model)
            {
                return;
            }

            UpscaleProbeResult result;
            using (await Device(DeviceKey(device)).ProbeAsync(ct))
            {
                result = await _probe.RunAsync(RunRequest(device, info, path, threads), GpuRuntime.Environment(lease.Runtime), ct);
            }

            var previous = _state.GpuIfCurrent(identity).Probes.GetValueOrDefault(key);
            _state.SetGpuProbe(identity, key, Entry(result, model, previous));
            _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key, result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
            if (result.Passed && MissingShapes(identity, DeviceKey(device), info, model) is { Count: > 0 } missing)
            {
                // Every shape at once while pages still run on the CPU anyway, so none of them meets an unchecked shape later.
                await VerifyShapesAsync(device, identity, info, path, threads, missing, lease, background: false, ct);
            }
        });
    }

    /// <summary>The <see cref="PrewarmShapes"/> with no answer stored for this model file, in order.</summary>
    private List<(int Width, int Height)> MissingShapes(string identity, string deviceKey, UpscaleModelInfo info, string model)
    {
        var view = _state.GpuIfCurrent(identity);
        var now = Now();
        return [.. PrewarmShapes(info.ContextPad).Where(shape =>
            UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(deviceKey, info.RuntimeKey, shape.Width, shape.Height)), model, now) is null)];
    }

    /// <remarks>
    /// A page waits on the CPU for this, so a shape check ahead running for another shape is stopped and tried again later;
    /// one already running for this shape is left to finish, since the dedupe drops this one.
    /// </remarks>
    private void ScheduleVerify(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, int width, int height)
    {
        if (ScheduleOnDevice(ShapeKey(DeviceKey(device), info.RuntimeKey, width, height), identity,
                (lease, ct) => VerifyShapesAsync(device, identity, info, path, threads, [(width, height)], lease, background: false, ct)))
        {
            Device(DeviceKey(device)).CancelBackground();
        }
    }

    /// <summary>
    /// Compares context shapes on the GPU with ONNX Runtime, all in one child, and stores each one's result. A background
    /// check runs only while no page uses the device and ends, storing nothing, when a page or probe wants it.
    /// </summary>
    /// <returns>How many shapes came out wrong; null when a background check could not start or was stopped.</returns>
    private async Task<int?> VerifyShapesAsync(
        UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, IReadOnlyList<(int Width, int Height)> shapes,
        GpuRuntimeLease lease, bool background, CancellationToken ct)
    {
        var deviceKey = DeviceKey(device);
        if (ModelFingerprint.Of(path) is not { } model)
        {
            return 0;
        }

        var request = VerifyRequest(device, info, path, threads, shapes);
        UpscaleProbeResult result;
        if (background)
        {
            using var hold = Device(deviceKey).TryBackground(PrewarmQuiet);
            if (hold is null)
            {
                return null;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hold.Stop);
            try
            {
                result = await _probe.RunAsync(request, GpuRuntime.Environment(lease.Runtime), linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }
        else
        {
            using (await Device(deviceKey).ProbeAsync(ct))
            {
                result = await _probe.RunAsync(request, GpuRuntime.Environment(lease.Runtime), ct);
            }
        }

        var wrong = 0;
        var checks = result.Output?.ShapeChecks;
        for (var i = 0; i < shapes.Count; i++)
        {
            var (width, height) = shapes[i];
            UpscaleProbeResult outcome;
            if (checks?.FirstOrDefault(c => (c.Width, c.Height) == (width, height)) is { } check)
            {
                outcome = check.MaxDifference <= UpscaleProbe.GpuLevels
                    ? new UpscaleProbeResult(true, null, new UpscaleProbeOutput(true, MaxDifference: check.MaxDifference), null)
                    : UpscaleProbeResult.Fail(UpscaleProbe.WrongOutput, $"{check.MaxDifference} levels from ONNX Runtime");
            }
            else if (i == 0 || result.Reason == UpscaleProbe.TimedOut)
            {
                // A child that gave no answer per shape: a timeout backs every shape off, any other failure counts once.
                outcome = result;
            }
            else
            {
                continue;
            }

            var key = ShapeKey(deviceKey, info.RuntimeKey, width, height);
            _state.SetGpuShape(identity, key, Entry(outcome, model, _state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(key)));
            wrong += outcome.Passed || outcome.Reason == UpscaleProbe.TimedOut ? 0 : 1;
        }

        var level = background && result.Passed ? LogLevel.Debug : LogLevel.Information;
        var outcomeText = result.Passed ? $"{result.Output?.MaxDifference} levels from the CPU at most" : $"{result.Reason} ({result.Detail})";
        if (shapes.Count == 1)
        {
            _logger.Log(level, "Verified the GPU's output for {Key}: {Outcome}", ShapeKey(deviceKey, info.RuntimeKey, shapes[0].Width, shapes[0].Height),
                outcomeText);
        }
        else
        {
            _logger.Log(level, "Verified the GPU's output for {Count} tile shapes of {Model} on {Device}: {Outcome}", shapes.Count, info.RuntimeKey,
                device.Name, outcomeText);
        }

        if (wrong == 0)
        {
            return 0;
        }

        // Only failures on model files still in use count: a retired model or older weights says nothing about this GPU now.
        var inUse = new UpscaleModelCatalog().All
            .SelectMany(m => m.Variants())
            .Select(m => _modelPath(m) is { } p ? ModelFingerprint.Of(p) : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var failed = _state.GpuIfCurrent(identity).Shapes.Count(s => s.Key.StartsWith(deviceKey + "|", StringComparison.Ordinal)
            && !s.Value.Ok && s.Value.Reason != UpscaleProbe.TimedOut && s.Value.Model is { } file && inUse.Contains(file));
        if (failed >= FailedShapeLimit)
        {
            _state.SetGpuUnusable(identity, deviceKey, new UpscaleGpuUnusable(UpscaleProbe.WrongOutput, Now()));
            _logger.LogInformation("{Count} page shapes failed verification on {Device}; the GPU is no longer used", failed, device.Name);
        }

        return wrong;
    }

    /// <summary>
    /// The shapes checked ahead, widest and tallest first: every height for the widths a page of more than
    /// <see cref="UpscaleTiling.GpuTileSize"/> px across can take, since short webtoon slivers take the low heights.
    /// </summary>
    internal static IEnumerable<(int Width, int Height)> PrewarmShapes(int pad = UpscaleTiling.ContextPad)
    {
        var sides = UpscaleTiling.GpuContextSidesFor(pad).Reverse().ToList();
        var widths = sides.Where(side => side > UpscaleTiling.GpuTileSize / 2 + 2 * pad);
        return widths.SelectMany(width => sides.Select(height => (width, height)));
    }

    /// <summary>
    /// The engine probe checks every <see cref="PrewarmShapes"/> as soon as it passes. This picks up what that left: a
    /// device whose engine probe passed before those checks existed, or a shape that timed out. It checks up to
    /// <see cref="PrewarmBatch"/> shapes per child while the device is quiet (<see cref="PrewarmQuiet"/>), through the probe
    /// loop, each batch stopped by the first page or probe that wants the device and tried again later. Once per model,
    /// device and runtime in this process; a settings save stops it.
    /// </summary>
    private void SchedulePrewarm(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads)
    {
        var key = PrewarmKey(DeviceKey(device), info, ModelFingerprint.Of(path), identity);
        CancellationToken stop;
        lock (_gate)
        {
            if (_disposed || !_prewarming.Add(key))
            {
                return;
            }

            stop = _prewarmStop.Token;
        }

        _ = Task.Run(() => PrewarmAsync(device, identity, info, path, threads, key, stop));
    }

    private static string PrewarmKey(string deviceKey, UpscaleModelInfo info, string? model, string identity) =>
        $"prewarm|{deviceKey}|{info.RuntimeKey}|{model}@{identity}";

    private async Task PrewarmAsync(
        UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, string key, CancellationToken stop)
    {
        var deviceKey = DeviceKey(device);
        var gate = Device(deviceKey);
        var checkedAhead = 0;
        var finished = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var view = _state.GpuIfCurrent(identity);
                var now = Now();
                if (view.Runtime != identity || view.Unusable.ContainsKey(deviceKey) || ModelFingerprint.Of(path) is not { } model
                    || UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(deviceKey, info.RuntimeKey)), model, now) is not { Ok: true })
                {
                    return;
                }

                var missing = MissingShapes(identity, deviceKey, info, model).Take(PrewarmBatch).ToList();
                if (missing.Count == 0)
                {
                    // A timed-out shape is not done: it is tried again after its back-off, by the loop the next page starts.
                    finished = !PrewarmShapes(info.ContextPad).Any(shape =>
                        view.Shapes.GetValueOrDefault(ShapeKey(deviceKey, info.RuntimeKey, shape.Width, shape.Height)) is { Ok: false, RetryAfter: not null });
                    if (checkedAhead > 0)
                    {
                        _logger.LogInformation("Checked {Count} GPU tile shapes ahead for {Model} on {Device}", checkedAhead, info.RuntimeKey, device.Name);
                    }

                    return;
                }

                var (width, height) = missing[0];
                if (!gate.QuietFor(PrewarmQuiet))
                {
                    await Task.Delay(PrewarmPoll, stop);
                    continue;
                }

                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var queued = ScheduleOnDevice(ShapeKey(deviceKey, info.RuntimeKey, width, height), identity, async (lease, ct) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
                    try
                    {
                        done.TrySetResult(!stop.IsCancellationRequested && await VerifyShapesAsync(device, identity, info, path, threads, missing,
                            lease, background: true, linked.Token) is not null);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        done.TrySetResult(false);
                    }
                    catch (Exception ex)
                    {
                        done.TrySetException(ex);
                        throw;
                    }
                }, done, background: true);
                if (!queued || !await done.Task.WaitAsync(stop))
                {
                    await Task.Delay(PrewarmPoll, stop);
                    continue;
                }

                checkedAhead += missing.Count;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Checking GPU tile shapes ahead for {Model} failed", info.Id);
        }
        finally
        {
            // Done stays marked, so later pages start nothing; a stop or failure lets the next page start it again.
            if (!finished)
            {
                lock (_gate)
                {
                    _prewarming.Remove(key);
                }
            }
        }
    }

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

    /// <summary>
    /// A newer runtime waiting as the candidate is looked at once a minute at most and tried once per version per process,
    /// again after a back-off when a probe of it timed out.
    /// </summary>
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
            var attempts = 0;
            if (_candidates.TryGetValue(version, out var tried))
            {
                if (now < tried.RetryAt)
                {
                    return;
                }

                attempts = tried.Attempts;
            }

            _candidates[version] = (DateTimeOffset.MaxValue, attempts);
        }

        var setting = page.Options.Device;
        Schedule("candidate|" + version, async ct =>
        {
            try
            {
                await TryCandidateAsync(info, threads, setting, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Marked as being tried until it ends; left so, the runtime would never be tried again until a restart.
                Fail(version, UpscaleProbe.TimedOut, "testing it failed");
                throw;
            }
        });
    }

    /// <summary>
    /// The candidate on the device, every model the current runtime has passed (and this page's model) and every shape it
    /// passed for each, one child a model:
    /// promoted when all pass, rejected at the first failure, tried again later after a timeout. The current runtime
    /// stays in use until then.
    /// </summary>
    internal async Task TryCandidateAsync(UpscaleModelInfo info, int threads, string setting, CancellationToken ct)
    {
        using var lease = _runtime.ResolveCandidateAndUse();
        if (lease?.Runtime is not { Version: { } version } candidate)
        {
            return;
        }

        var current = Resolved() is { } now ? _state.GpuIfCurrent(now.Identity) : null;
        var gpus = Gpus(fresh: true);
        var environment = GpuRuntime.Environment(candidate);
        var devices = await ProbeDevicesAsync(gpus, candidate, null, ct);
        if (!devices.Ok)
        {
            Fail(version, devices.Reason, $"the devices probe failed: {devices.Reason} ({devices.Detail})");
            return;
        }

        if (Pick(Openable(devices.Devices, gpus), setting) is not { } device)
        {
            _logger.LogDebug("Intel's GPU runtime {Version} lists no GPU the device setting uses; it waits", version);
            return;
        }

        var key = DeviceKey(device);
        var catalog = new UpscaleModelCatalog();
        var models = new Dictionary<string, UpscaleModelInfo>(StringComparer.Ordinal) { [info.RuntimeKey] = info };
        foreach (var probe in current?.Probes.Where(p => p.Value.Ok).Select(p => p.Key) ?? [])
        {
            var parts = probe.Split('|');
            // A retired id parses as its replacement, whose own probe is what counts here.
            if (parts.Length == 3 && parts[1] == key && catalog.TryResolveRuntimeKey(parts[2], out var known) && known.RuntimeKey == parts[2])
            {
                models.TryAdd(known.RuntimeKey, known);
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

            UpscaleProbeResult run;
            using (await Device(key).ProbeAsync(ct))
            {
                run = await _probe.RunAsync(RunRequest(device, model, path, threads), environment, ct);
            }

            if (!run.Passed)
            {
                Fail(version, run.Reason, $"{model.RuntimeKey} failed the GPU probe: {run.Reason} ({run.Detail})");
                return;
            }

            probes[ProbeKey(key, model.RuntimeKey)] = new UpscaleProbeEntry(true, Now(), Model: file);
            var prefix = $"{key}|{model.RuntimeKey}|";
            var passed = (current?.Shapes.Where(s => s.Value.Ok && s.Key.StartsWith(prefix, StringComparison.Ordinal)) ?? [])
                .Select(s => (Key: s.Key, Size: s.Key[prefix.Length..].Split('x')))
                .Where(s => s.Size.Length == 2)
                .Select(s => (s.Key, Width: int.Parse(s.Size[0], CultureInfo.InvariantCulture), Height: int.Parse(s.Size[1], CultureInfo.InvariantCulture)))
                .ToList();
            if (passed.Count == 0)
            {
                continue;
            }

            // Every shape the current runtime passed, in one child.
            UpscaleProbeResult verify;
            using (await Device(key).ProbeAsync(ct))
            {
                verify = await _probe.RunAsync(VerifyRequest(device, model, path, threads, [.. passed.Select(s => (s.Width, s.Height))]), environment, ct);
            }

            if (!verify.Passed)
            {
                Fail(version, verify.Reason, $"{model.RuntimeKey} failed verification: {verify.Reason} ({verify.Detail})");
                return;
            }

            foreach (var shape in passed)
            {
                shapes[shape.Key] = new UpscaleProbeEntry(true, Now(), Model: file);
            }
        }

        if (!_runtime.Promote(version))
        {
            return;
        }

        Forget();
        _state.ReplaceGpu(new UpscaleEngineState.GpuView(candidate.Identity, devices, probes, shapes,
            new Dictionary<string, IReadOnlyList<UpscaleGpuCrash>>(), new Dictionary<string, UpscaleGpuUnusable>()));
        lock (_gate)
        {
            _devicesProbed.Add(candidate.Identity);
        }

        Forget();
        _logger.LogInformation("Intel's GPU runtime {Version} passed on {Device} and is used from now on", version, device.Name);
    }

    /// <summary>A timed-out probe tries the candidate again after a back-off; any other failure rejects it.</summary>
    private void Fail(string version, string? reason, string why)
    {
        if (reason == UpscaleProbe.TimedOut)
        {
            DateTimeOffset retry;
            lock (_gate)
            {
                var attempts = (_candidates.TryGetValue(version, out var tried) ? tried.Attempts : 0) + 1;
                retry = Now() + UpscaleEngines.Backoff(attempts);
                _candidates[version] = (retry, attempts);
            }

            _logger.LogInformation("Intel's GPU runtime {Version} is not used yet: {Why}; it is tried again after {Retry:u}", version, why, retry);
            return;
        }

        _logger.LogInformation("Intel's GPU runtime {Version} is not used: {Why}", version, why);
        _runtime.Reject(version);
        Forget();
    }
}
