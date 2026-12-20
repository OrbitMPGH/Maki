namespace Maki.Api.Services.Upscaling;

public interface IGpuRuntime {
    GpuRuntimeResolved? Resolve();
    GpuRuntimeLease? ResolveAndUse();
    GpuRuntimeResolved? ResolveCandidate();
    GpuRuntimeLease? ResolveCandidateAndUse();
    bool Promote(string candidate);
    bool Reject(string candidate);
    bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus);
    GpuRuntimeSnapshot Snapshot(bool needed = true);
    Task TryAgain();
    bool Remove();
}

internal sealed record GpuPage(UpscaleOptions Options, int Width, int Height) {
    public string? Declined { get; set; }
}

internal sealed record GpuStatusEntry(string Kind, string? Name, string? Problem, string? Pci = null);

internal sealed record GpuSetupStage(string Step, string? Problem = null, string? DeviceName = null, string? DeviceKey = null) {
    public const string Runtime = "runtime";
    public const string Devices = "devices";
    public const string Engine = "engine";
    public const string Verify = "verify";
    public const string Ready = "ready";
    public static GpuSetupStage Failed(string step, string problem, string? deviceName = null, string? deviceKey = null) =>
        new(step, problem, deviceName, deviceKey);
}

internal sealed record GpuStatus(IReadOnlyList<GpuStatusEntry> Gpus, GpuRuntimeSnapshot? Runtime) {
    public static readonly GpuStatus None = new([], null);
}

public sealed partial class UpscaleGpu : IDisposable {
    public const string Crashed = "crashed";
    public const string NoAccess = "noAccess";
    public const string NoDriver = "noDriver";
    public const string Disabled = "disabled";
    public const string NotFound = "notFound";
    internal const int CrashLimit = 2;
    internal const int FailedShapeLimit = 3;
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
    public UpscaleGpu(
        GpuRuntime runtime, UpscaleEngineState state, IUpscaleProbe probe, OpenVinoRuntime openVino, UpscaleModelStore store,
        ILogger<UpscaleGpu> logger)
        : this(runtime, state, probe, openVino, info => store.IsReady(info.Id) ? store.PathOf(info.Id) : null, IntelGpuDevices.Find,
            Environment.GetEnvironmentVariable(GpuRuntime.GpuVariable), Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable),
            logger) { }
    internal UpscaleGpu(
        IGpuRuntime runtime, UpscaleEngineState state, IUpscaleProbe probe, OpenVinoRuntime openVino, Func<UpscaleModelInfo, string?> modelPath,
        Func<IReadOnlyList<IntelGpu>> findGpus, string? gpuVariable, string? engineVariable, ILogger logger,
        Func<string, GpuWorkerLaunch>? launch = null) {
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

    internal TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(30);
    internal Func<DateTimeOffset> Now { get; set; } = static () => DateTimeOffset.UtcNow;
    internal TimeSpan PrewarmQuiet { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan PrewarmPoll { get; set; } = TimeSpan.FromSeconds(5);
    internal Action<GpuWorker>? WorkerCreated { get; set; }
    internal Task Probing {
        get {
            lock (_gate) return _loop ?? Task.CompletedTask;
        }
    }

    internal static string DeviceKey(UpscaleGpuDevice device) =>
        string.IsNullOrEmpty(device.Pci) ? $"{device.Name}@{device.Id}" : device.Pci;
    internal static string ProbeKey(string device, UpscaleModelId model) => $"ovgpu|{device}|{model.Value}";
    internal static string ShapeKey(string device, UpscaleModelId model, int width, int height) =>
        string.Create(CultureInfo.InvariantCulture, $"{device}|{model.Value}|{width}x{height}");
    internal static string SysfsSignature(IReadOnlyList<IntelGpu> gpus) =>
        string.Join(',', gpus.Select(g => $"{g.PciAddress}:{(g.Integrated ? "i" : "d")}:{g.RenderNode}:{(g.NoAccess ? "no" : "rw")}"));
    internal static (int Width, int Height) Shape(UpscaleModelInfo info, int width, int height) {
        var tile = UpscaleTiling.Plan(Math.Max(1, width), Math.Max(1, height),
            multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: UpscaleTiling.GpuTileSize)[0];
        return (tile.ContextWidth, tile.ContextHeight);
    }

    internal static IReadOnlyList<UpscaleGpuDevice> Openable(IReadOnlyList<UpscaleGpuDevice> devices, IReadOnlyList<IntelGpu> gpus) =>
        devices.Where(
        d => string.IsNullOrEmpty(d.Pci) ? gpus.Count == 1 && !gpus[0].NoAccess : gpus.Any(g => !g.NoAccess && string.Equals(g.PciAddress, d.Pci, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    internal static UpscaleGpuDevice? Pick(IReadOnlyList<UpscaleGpuDevice> devices, string setting) =>
        devices.FirstOrDefault(d => d.Type == (setting == "gpu:integrated" ? UpscaleGpuDevice.Integrated : UpscaleGpuDevice.Discrete));
    internal EngineChoice? Choose(UpscaleModelInfo info, int threads, GpuPage page, bool schedule = true) {
        EngineChoice? No(string why) {
            page.Declined = why;
            return null;
        }
        var setting = page.Options.Device;
        if (setting == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
            return No("off");
        var gpus = Gpus();
        if (!Usable(gpus, setting)) return No("noGpu");
        if (schedule) _runtime.RequestInstall(page.Options, gpus);
        if (Resolved() is not { } runtime) return No("noRuntime");
        if (schedule) CheckCandidate(info, threads, page);
        var identity = runtime.Identity;
        var view = schedule ? _state.Gpu(identity) : _state.GpuIfCurrent(identity);
        var now = Now();
        if (view.Devices is not { } listed || listed.Sysfs != SysfsSignature(gpus)) {
            if (schedule) ScheduleDevices(gpus, identity);
            return No("devicesUnknown");
        }
        if (!listed.Ok) {
            if (schedule && !(listed.RetryAfter > now)) ScheduleDevices(gpus, identity);
            return No("devicesFailed");
        }
        bool probed;
        lock (_gate) probed = _devicesProbed.Contains(identity);
        if (!probed && schedule) ScheduleDevices(gpus, identity);
        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device) return No("noDevice");
        var key = DeviceKey(device);
        if (schedule) {
            // A page on its way, to the GPU or the CPU: shapes are checked ahead only once no page has come for a while.
            Device(key).Touch();
        }
        if (view.Unusable.ContainsKey(key) || _modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
            return No(view.Unusable.ContainsKey(key) ? "unusable" : "noModel");
        switch (UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, info.Id)), model, now)) {
            case null:
                if (schedule) ScheduleEngineProbe(device, identity, info, path, threads);
                return No("engineUntested");
            case { Ok: false }: return No("engineFailed");
        }
        if (schedule) SchedulePrewarm(device, identity, info, path, threads);
        var (width, height) = Shape(info, page.Width, page.Height);
        switch (UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(key, info.Id, width, height)), model, now)) {
            case null when schedule:
                ScheduleVerify(device, identity, info, path, threads, width, height);
                return No($"shapeUnverified {width}x{height}");
            case null:
                var prefix = $"{key}|{info.Id.Value}|";
                if (!view.Shapes.Any(s => s.Key.StartsWith(prefix, StringComparison.Ordinal) && UpscaleEngines.Applies(s.Value, model, now) is { Ok: true }))
                    return No($"shapeUnverified {width}x{height}");
                break;
            case { Ok: false }: return No($"shapeFailed {width}x{height}");
        }
        // A probe has the device: this page goes to the CPU rather than wait.
        if (schedule && Device(key).Probing) return No("probing");
        return EngineChoice.Gpu(device.Id, device.Name, key, identity);
    }

    internal GpuStatus Status(UpscaleOptions options, IReadOnlyList<UpscaleModelInfo> models) {
        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable)) return GpuStatus.None;
        var gpus = Gpus();
        if (gpus.Count == 0) return GpuStatus.None;
        if (_gpuVariable == "0")
            return new GpuStatus(gpus.Select(g => new GpuStatusEntry(KindOf(g), null, Disabled, g.PciAddress)).ToList(), null);
        var runtime = Resolved();
        var view = runtime is null ? null : _state.GpuIfCurrent(runtime.Identity);
        var listed = view?.Devices is { } devices && devices.Sysfs == SysfsSignature(gpus) ? devices : null;
        var now = Now();
        var entries = new List<GpuStatusEntry>();
        foreach (var gpu in gpus) {
            var device = listed is { Ok: true } ? Listed(listed.Devices, gpus, gpu) : null;
            var kind = device?.Type ?? KindOf(gpu);
            string? problem = null;
            if (gpu.NoAccess) problem = NoAccess;
            else if (listed is { Ok: false }) problem = Reason(listed.Reason);
            else if (listed is not null && device is null) problem = NoDriver;
            else if (device is not null && view is not null) {
                var key = DeviceKey(device);
                problem = view.Unusable.TryGetValue(key, out var unusable) ? Reason(unusable.Reason) : ProbeProblem(view, key, models, now);
            }
            entries.Add(new GpuStatusEntry(kind, device?.Name, problem, gpu.PciAddress));
        }
        var needed = options.Device != "cpu" && Usable(gpus, options.Device);
        return new GpuStatus(entries, _runtime.Snapshot(needed));
    }

    internal static string DisplayName(string name) {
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
    private static UpscaleGpuDevice? Listed(IReadOnlyList<UpscaleGpuDevice> devices, IReadOnlyList<IntelGpu> gpus, IntelGpu gpu) =>
        devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Pci) && string.Equals(d.Pci, gpu.PciAddress, StringComparison.OrdinalIgnoreCase))
        ?? (gpus.Count == 1 ? devices.FirstOrDefault(d => string.IsNullOrEmpty(d.Pci)) : null);
    internal static string Reason(string? reason) => reason switch {
        UpscaleProbe.Crashed => Crashed,
        UpscaleProbe.TimedOut => UpscaleProbe.TimedOut,
        UpscaleProbe.WrongOutput => UpscaleProbe.WrongOutput,
        _ => UpscaleProbe.Failed,
    };
    private string? ProbeProblem(UpscaleEngineState.GpuView view, string key, IReadOnlyList<UpscaleModelInfo> models, DateTimeOffset now) {
        var results = models
            .Select(
            m => _modelPath(m) is { } path && ModelFingerprint.Of(path) is { } file ? UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, m.Id)), file, now) : null)
            .OfType<UpscaleProbeEntry>()
            .ToList();
        return results.Count > 0 && results.TrueForAll(r => !r.Ok) ? Reason(results[0].Reason) : null;
    }

    internal void Rescan() {
        Gpus(fresh: true);
        Forget();
        if (Resolved() is { } runtime) {
            lock (_gate) _devicesProbed.Remove(runtime.Identity);
            _state.ClearGpuBackoffs(runtime.Identity);
        }
    }

    internal GpuDeviceGate DeviceGate(string deviceKey) => Device(deviceKey);
    internal bool DeviceProbing(string deviceKey) => Device(deviceKey).Probing;
    internal async Task<GpuSetupStage> SetupProbeAsync(UpscaleModelInfo info, int threads, GpuPage page, Action<string> step, CancellationToken ct) {
        var setting = page.Options.Device;
        if (_gpuVariable == "0") return GpuSetupStage.Failed(GpuSetupStage.Devices, Disabled);
        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
            return GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleProbe.Failed);
        var gpus = Gpus(fresh: true);
        if (!Usable(gpus, setting))
            return GpuSetupStage.Failed(GpuSetupStage.Devices, gpus.Any(g => g.NoAccess) ? NoAccess : NotFound);
        Forget();
        using var lease = _runtime.ResolveAndUse();
        if (lease is null) return new GpuSetupStage(GpuSetupStage.Runtime);
        var identity = lease.Runtime.Identity;
        var environment = GpuRuntime.Environment(lease.Runtime);
        step(GpuSetupStage.Devices);
        var listed = _state.Gpu(identity).Devices;
        if (listed is not { Ok: true } || listed.Sysfs != SysfsSignature(gpus)) {
            listed = await ProbeDevicesAsync(gpus, lease.Runtime, listed, ct);
            lock (_gate) _devicesProbed.Add(identity);
            _state.SetGpuDevices(identity, listed);
            if (!listed.Ok) return GpuSetupStage.Failed(GpuSetupStage.Devices, Reason(listed.Reason));
        }
        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device)
            return GpuSetupStage.Failed(GpuSetupStage.Devices, NoDriver);
        var key = DeviceKey(device);
        if (_modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
            return GpuSetupStage.Failed(GpuSetupStage.Engine, UpscaleProbe.Failed, device.Name, key);
        step(GpuSetupStage.Engine);
        var probeKey = ProbeKey(key, info.Id);
        UpscaleProbeResult run;
        using (await Device(key).ProbeAsync(ct))
            run = await _probe.RunAsync(RunRequest(device, info, path, threads), environment, ct);
        _state.SetGpuProbe(identity, probeKey, Entry(run, model, _state.GpuIfCurrent(identity).Probes.GetValueOrDefault(probeKey)));
        _logger.LogInformation("Setup tested upscale engine {Key}: {Outcome}", probeKey, run.Passed ? "passed" : $"{run.Reason} ({run.Detail})");
        if (!run.Passed) return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(run.Reason), device.Name, key);
        // The sample page's shape first, then every shape a page could take, so no page meets an unchecked one later.
        step(GpuSetupStage.Verify);
        var (width, height) = Shape(info, page.Width, page.Height);
        var shapeKey = ShapeKey(key, info.Id, width, height);
        List<(int Width, int Height)> shapes = [(width, height), .. MissingShapes(identity, key, info, model).Where(s => s != (width, height))];
        var wrong = await VerifyShapesAsync(device, identity, info, path, threads, shapes, lease, background: false, ct);
        if (_state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(shapeKey) is not { Ok: true })
            return GpuSetupStage.Failed(GpuSetupStage.Verify,
                Reason(_state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(shapeKey)?.Reason), device.Name, key);
        if (wrong >= FailedShapeLimit)
            return GpuSetupStage.Failed(GpuSetupStage.Verify, Reason(UpscaleProbe.WrongOutput), device.Name, key);
        _state.ClearGpuMarks(identity, key);
        return new GpuSetupStage(GpuSetupStage.Ready, null, device.Name, key);
    }

    internal IReadOnlyList<IntelGpu> FreshGpus() => Gpus(fresh: true);
    internal GpuRuntimeResolved? FreshRuntime() {
        Forget();
        return Resolved();
    }

    internal IGpuRuntime Runtime => _runtime;
    internal bool TurnedOff => _gpuVariable == "0";
    internal GpuSetupStage SetupStage(UpscaleModelInfo info, GpuPage page) {
        var setting = page.Options.Device;
        if (_gpuVariable == "0") return GpuSetupStage.Failed(GpuSetupStage.Devices, Disabled);
        if (!UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
            return GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleProbe.Failed);
        var gpus = Gpus();
        if (!Usable(gpus, setting))
            return GpuSetupStage.Failed(GpuSetupStage.Devices, gpus.Any(g => g.NoAccess) ? NoAccess : NotFound);
        if (Resolved() is not { } runtime) return new GpuSetupStage(GpuSetupStage.Runtime);
        var view = _state.GpuIfCurrent(runtime.Identity);
        var now = Now();
        if (view.Devices is not { } listed || listed.Sysfs != SysfsSignature(gpus))
            return new GpuSetupStage(GpuSetupStage.Devices);
        if (!listed.Ok)
            return listed.RetryAfter > now
                ? GpuSetupStage.Failed(GpuSetupStage.Devices, Reason(listed.Reason))
                : new GpuSetupStage(GpuSetupStage.Devices);
        if (Pick(Openable(listed.Devices, gpus), setting) is not { } device)
            return GpuSetupStage.Failed(GpuSetupStage.Devices, NoDriver);
        var key = DeviceKey(device);
        if (view.Unusable.TryGetValue(key, out var unusable))
            return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(unusable.Reason), device.Name, key);
        if (_modelPath(info) is not { } path || ModelFingerprint.Of(path) is not { } model)
            return GpuSetupStage.Failed(GpuSetupStage.Engine, UpscaleProbe.Failed, device.Name, key);
        switch (UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(key, info.Id)), model, now)) {
            case null: return new GpuSetupStage(GpuSetupStage.Engine, null, device.Name, key);
            case { Ok: false } failed: return GpuSetupStage.Failed(GpuSetupStage.Engine, Reason(failed.Reason), device.Name, key);
        }
        var (width, height) = Shape(info, page.Width, page.Height);
        return UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(key, info.Id, width, height)), model, now) switch {
            null => new GpuSetupStage(GpuSetupStage.Verify, null, device.Name, key),
            { Ok: false } failed => GpuSetupStage.Failed(GpuSetupStage.Verify, Reason(failed.Reason), device.Name, key),
            _ => new GpuSetupStage(GpuSetupStage.Ready, null, device.Name, key),
        };
    }

    internal bool InstallNow() {
        if (_gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable) || !Gpus(fresh: true).Any(g => !g.NoAccess))
            return false;
        _ = _runtime.TryAgain();
        Forget();
        return true;
    }

    internal bool RemoveRuntime() {
        StopPrewarm();
        List<GpuWorker> workers;
        lock (_gate) workers = [.. _workers.Values];
        foreach (var worker in workers) worker.Stop();
        var removed = _runtime.Remove();
        Forget();
        return removed;
    }

    public void SettingsSaved(UpscaleOptions after) {
        StopPrewarm();
        if (!after.Enabled || after.Device == "cpu" || _gpuVariable == "0" || !UpscaleEngines.OpenVinoAvailable(_openVino, _engineVariable))
            return;
        var gpus = Gpus(fresh: true);
        if (Usable(gpus, after.Device)) _runtime.RequestInstall(after, gpus);
    }

    private void StopPrewarm() {
        CancellationTokenSource stop;
        lock (_gate) {
            stop = _prewarmStop;
            _prewarmStop = new CancellationTokenSource();
        }
        stop.Cancel();
    }

    private static bool Usable(IReadOnlyList<IntelGpu> gpus, string setting) =>
        gpus.Any(g => !g.NoAccess && (setting != UpscaleOptions.Auto || !g.Integrated));
    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path) =>
        new GpuWorkerTileModel(Worker(choice.DeviceKey), info, path, new GpuTarget(choice.Device, choice.Runtime));
    internal bool Failed(EngineChoice choice, Exception error) {
        if (error is not (GpuWorkerException or IOException or UnauthorizedAccessException)) return false;
        if (error is not GpuWorkerException { Crash: true } crash || choice.Runtime.Length == 0) {
            _logger.LogInformation("The GPU engine on {Device} could not run a page; it runs on the CPU: {Error}", choice.DeviceName, error.Message);
            return true;
        }
        var crashes = _state.AddGpuCrash(choice.Runtime, choice.DeviceKey, crash.Worker, Now(), CrashWindow);
        if (crashes is null)
            _logger.LogInformation("The GPU upscale worker on {Device} failed on {Runtime}, no longer the runtime in use; the page runs on the CPU: {Error}",
                choice.DeviceName, choice.Runtime, error.Message);
        else if (crashes >= CrashLimit) {
            _state.SetGpuUnusable(choice.Runtime, choice.DeviceKey, new UpscaleGpuUnusable(Crashed, Now()));
            _logger.LogInformation(
                "The GPU upscale worker on {Device} failed {Count} times within a day and the GPU is no longer used: {Error}",
                choice.DeviceName, crashes, error.Message);
        } else
            _logger.LogInformation("The GPU upscale worker on {Device} failed; the page runs on the CPU: {Error}", choice.DeviceName, error.Message);
        return true;
    }

    internal IReadOnlyList<object> Diagnostics() {
        List<GpuWorker> workers;
        lock (_gate) workers = [.. _workers.Values];
        return workers.Select(w => (object)new { device = w.Device, running = w.Running, pid = w.Pid, runtime = w.Runtime, starts = w.Starts, stats = w.Stats() }).ToList();
    }

    public void Dispose() {
        List<GpuWorker> workers;
        Task? loop;
        lock (_gate) {
            if (_disposed) return;
            _disposed = true;
            workers = [.. _workers.Values];
            _workers.Clear();
            loop = _loop;
        }
        _stopping.Cancel();
        StopPrewarm();
        foreach (var worker in workers) worker.Dispose();
        try { loop?.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
    }

    private GpuWorker Worker(string key) {
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_workers.TryGetValue(key, out var worker)) {
                var launch = _launch?.Invoke(key)
                    ?? new GpuWorkerLaunch(UpscaleOptions.OpenVinoEngine, _openVino.Folder, _runtime.ResolveAndUse,
                        CacheRoot: _openVino.CacheRoot, OpenVinoIdentity: _openVino.Identity);
                _workers[key] = worker = new GpuWorker(key, launch, _logger, DeviceUnlocked(key));
                WorkerCreated?.Invoke(worker);
            }
            return worker;
        }
    }

    private GpuDeviceGate Device(string key) {
        lock (_gate) return DeviceUnlocked(key);
    }

    private GpuDeviceGate DeviceUnlocked(string key) {
        if (!_devices.TryGetValue(key, out var gate)) _devices[key] = gate = new GpuDeviceGate();
        return gate;
    }

    private IReadOnlyList<IntelGpu> Gpus(bool fresh = false) {
        var now = Now();
        lock (_gate)
            if (!fresh && _gpus is { } cached && now - cached.At < CacheFor) return cached.Gpus;
        var gpus = _findGpus();
        lock (_gate) _gpus = (now, gpus);
        return gpus;
    }

    private GpuRuntimeResolved? Resolved() {
        var now = Now();
        lock (_gate)
            if (_resolved is { } cached && now - cached.At < CacheFor) return cached.Runtime;
        var runtime = _runtime.Resolve();
        lock (_gate) _resolved = (now, runtime);
        return runtime;
    }

    private void Forget() {
        lock (_gate) _resolved = null;
    }

    private bool Schedule(string key, Func<CancellationToken, Task> work, bool background = false) {
        lock (_gate) {
            if (_disposed || !_scheduled.Add(key)) return false;
            (background ? _backgroundQueue : _queue).Enqueue((key, work));
            _loop ??= Task.Run(LoopAsync);
            return true;
        }
    }

    private async Task LoopAsync() {
        var stop = _stopping.Token;
        while (true) {
            (string Key, Func<CancellationToken, Task> Work) next;
            lock (_gate) {
                if (_queue.Count + _backgroundQueue.Count == 0 || stop.IsCancellationRequested) {
                    _queue.Clear();
                    _backgroundQueue.Clear();
                    _scheduled.Clear();
                    _loop = null;
                    return;
                }
                next = _queue.Count > 0 ? _queue.Dequeue() : _backgroundQueue.Dequeue();
            }
            try { await next.Work(stop); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } catch (Exception ex) { _logger.LogInformation(ex, "Testing the upscale GPU ({Key}) failed", next.Key); } finally { lock (_gate) _scheduled.Remove(next.Key); }
        }
    }

    private static UpscaleProbeRequest DevicesRequest(int expected, string folder) =>
        new(UpscaleOptions.OpenVinoEngine, "", "", 1, Kind: UpscaleProbeRequest.DevicesKind, OpenVinoFolder: folder,
            ExpectedGpus: expected);
    private UpscaleProbeRequest RunRequest(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int threads) =>
        new(UpscaleOptions.OpenVinoEngine, info.Id.Value, path, threads, UpscaleTiling.GpuTileSize, Square: false,
            InFlight: EngineChoice.GpuInFlight, Device: device.Id, OpenVinoFolder: _openVino.Folder);
    private UpscaleProbeRequest VerifyRequest(UpscaleGpuDevice device, UpscaleModelInfo info, string path, int threads, IReadOnlyList<(int Width, int Height)> shapes) =>
        new(UpscaleOptions.OpenVinoEngine, info.Id.Value, path, Math.Clamp(threads, 1, 4), Device: device.Id, Kind: UpscaleProbeRequest.VerifyKind,
            OpenVinoFolder: _openVino.Folder, ContextWidth: shapes[0].Width, ContextHeight: shapes[0].Height,
            ExpectedSeconds: shapes.Count > 1 ? 2.0 * shapes.Count : 0,
            Shapes: shapes.Count > 1 ? [.. shapes.Select(shape => new[] { shape.Width, shape.Height })] : null);
    private bool ScheduleOnDevice(string key, string identity, Func<GpuRuntimeLease, CancellationToken, Task> work,
        TaskCompletionSource<bool>? skipped = null, bool background = false) =>
        Schedule(key + "@" + identity, async ct => {
            try {
                using var lease = _runtime.ResolveAndUse();
                if (lease?.Runtime.Identity == identity) await work(lease, ct);
            } finally {
                // Completes a waiter the work did not answer: no lease, or a throw before the work ran.
                skipped?.TrySetResult(false);
            }
        }, background);
    private void ScheduleDevices(IReadOnlyList<IntelGpu> gpus, string identity) =>
        ScheduleOnDevice("devices", identity, async (lease, ct) => {
            var previous = _state.GpuIfCurrent(identity).Devices;
            var entry = await ProbeDevicesAsync(gpus, lease.Runtime, previous, ct);
            lock (_gate) _devicesProbed.Add(identity);
            _state.SetGpuDevices(identity, entry);
            _logger.LogInformation("Listed the Intel GPUs for upscaling: {Outcome}", entry.Ok
                ? string.Join(", ", entry.Devices.Select(d => $"{d.Id} {d.Name} ({d.Type}, {d.Pci ?? "no PCI address"})"))
                : $"{entry.Reason} ({entry.Detail}); listed again after {entry.RetryAfter:u}");
        });
    private async Task<UpscaleGpuDevicesEntry> ProbeDevicesAsync(IReadOnlyList<IntelGpu> gpus, GpuRuntimeResolved runtime, UpscaleGpuDevicesEntry? previous, CancellationToken ct) {
        var result = await _probe.RunAsync(DevicesRequest(gpus.Count, _openVino.Folder), GpuRuntime.Environment(runtime), ct);
        var now = Now();
        var sysfs = SysfsSignature(gpus);
        if (result.Passed) return new UpscaleGpuDevicesEntry(true, now, sysfs, result.Output?.Devices ?? []);
        var attempts = (previous is { Ok: false } last && last.Sysfs == sysfs ? last.Attempts : 0) + 1;
        return new UpscaleGpuDevicesEntry(false, now, sysfs, result.Output?.Devices ?? [], result.Reason, result.Detail,
            now + UpscaleEngines.Backoff(attempts), attempts);
    }

    private void ScheduleEngineProbe(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads) {
        var key = ProbeKey(DeviceKey(device), info.Id);
        Device(DeviceKey(device)).CancelBackground();
        ScheduleOnDevice(key, identity, async (lease, ct) => {
            if (ModelFingerprint.Of(path) is not { } model) return;
            UpscaleProbeResult result;
            using (await Device(DeviceKey(device)).ProbeAsync(ct))
                result = await _probe.RunAsync(RunRequest(device, info, path, threads), GpuRuntime.Environment(lease.Runtime), ct);
            var previous = _state.GpuIfCurrent(identity).Probes.GetValueOrDefault(key);
            _state.SetGpuProbe(identity, key, Entry(result, model, previous));
            _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key, result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
            if (result.Passed && MissingShapes(identity, DeviceKey(device), info, model) is { Count: > 0 } missing) {
                // Every shape at once while pages still run on the CPU anyway, so none of them meets an unchecked shape later.
                await VerifyShapesAsync(device, identity, info, path, threads, missing, lease, background: false, ct);
            }
        });
    }

    private List<(int Width, int Height)> MissingShapes(string identity, string deviceKey, UpscaleModelInfo info, string model) {
        var view = _state.GpuIfCurrent(identity);
        var now = Now();
        return [.. PrewarmShapes().Where(shape =>
            UpscaleEngines.Applies(view.Shapes.GetValueOrDefault(ShapeKey(deviceKey, info.Id, shape.Width, shape.Height)), model, now) is null)];
    }

    private void ScheduleVerify(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, int width, int height) {
        if (ScheduleOnDevice(ShapeKey(DeviceKey(device), info.Id, width, height), identity,
                (lease, ct) => VerifyShapesAsync(device, identity, info, path, threads, [(width, height)], lease, background: false, ct)))
            Device(DeviceKey(device)).CancelBackground();
    }

    private async Task<int?> VerifyShapesAsync(
        UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, IReadOnlyList<(int Width, int Height)> shapes,
        GpuRuntimeLease lease, bool background, CancellationToken ct) {
        var deviceKey = DeviceKey(device);
        if (ModelFingerprint.Of(path) is not { } model) return 0;
        var request = VerifyRequest(device, info, path, threads, shapes);
        UpscaleProbeResult result;
        if (background) {
            using var hold = Device(deviceKey).TryBackground(PrewarmQuiet);
            if (hold is null) return null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hold.Stop);
            try { result = await _probe.RunAsync(request, GpuRuntime.Environment(lease.Runtime), linked.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        } else
            using (await Device(deviceKey).ProbeAsync(ct))
                result = await _probe.RunAsync(request, GpuRuntime.Environment(lease.Runtime), ct);
        var wrong = 0;
        var checks = result.Output?.ShapeChecks;
        for (var i = 0; i < shapes.Count; i++) {
            var (width, height) = shapes[i];
            UpscaleProbeResult outcome;
            if (checks?.FirstOrDefault(c => (c.Width, c.Height) == (width, height)) is { } check)
                outcome = check.MaxDifference <= UpscaleProbe.GpuLevels
                    ? new UpscaleProbeResult(true, null, new UpscaleProbeOutput(true, MaxDifference: check.MaxDifference), null)
                    : UpscaleProbeResult.Fail(UpscaleProbe.WrongOutput, $"{check.MaxDifference} levels from ONNX Runtime");
            else if (i == 0 || result.Reason == UpscaleProbe.TimedOut) {
                // A child that gave no answer per shape: a timeout backs every shape off, any other failure counts once.
                outcome = result;
            } else continue;
            var key = ShapeKey(deviceKey, info.Id, width, height);
            _state.SetGpuShape(identity, key, Entry(outcome, model, _state.GpuIfCurrent(identity).Shapes.GetValueOrDefault(key)));
            wrong += outcome.Passed || outcome.Reason == UpscaleProbe.TimedOut ? 0 : 1;
        }
        var level = background && result.Passed ? LogLevel.Debug : LogLevel.Information;
        var outcomeText = result.Passed ? $"{result.Output?.MaxDifference} levels from the CPU at most" : $"{result.Reason} ({result.Detail})";
        if (shapes.Count == 1)
            _logger.Log(level, "Verified the GPU's output for {Key}: {Outcome}", ShapeKey(deviceKey, info.Id, shapes[0].Width, shapes[0].Height),
                outcomeText);
        else
            _logger.Log(level, "Verified the GPU's output for {Count} tile shapes of {Model} on {Device}: {Outcome}", shapes.Count, info.Id,
                device.Name, outcomeText);
        if (wrong == 0) return 0;
        // Only failures on model files still in use count: a retired model or older weights says nothing about this GPU now.
        var inUse = new UpscaleModelCatalog().All.Select(m => _modelPath(m) is { } p ? ModelFingerprint.Of(p) : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var failed = _state.GpuIfCurrent(identity).Shapes.Count(s => s.Key.StartsWith(deviceKey + "|", StringComparison.Ordinal) && !s.Value.Ok && s.Value.Reason != UpscaleProbe.TimedOut && s.Value.Model is { } file && inUse.Contains(file));
        if (failed >= FailedShapeLimit) {
            _state.SetGpuUnusable(identity, deviceKey, new UpscaleGpuUnusable(UpscaleProbe.WrongOutput, Now()));
            _logger.LogInformation("{Count} page shapes failed verification on {Device}; the GPU is no longer used", failed, device.Name);
        }
        return wrong;
    }

    internal static IEnumerable<(int Width, int Height)> PrewarmShapes() {
        var sides = UpscaleTiling.GpuContextSides.Reverse().ToList();
        var widths = sides.Where(side => side > UpscaleTiling.GpuTileSize / 2 + 2 * UpscaleTiling.ContextPad);
        return widths.SelectMany(width => sides.Select(height => (width, height)));
    }

    private void SchedulePrewarm(UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads) {
        var key = PrewarmKey(DeviceKey(device), info, ModelFingerprint.Of(path), identity);
        CancellationToken stop;
        lock (_gate) {
            if (_disposed || !_prewarming.Add(key)) return;
            stop = _prewarmStop.Token;
        }
        _ = Task.Run(() => PrewarmAsync(device, identity, info, path, threads, key, stop));
    }

    private static string PrewarmKey(string deviceKey, UpscaleModelInfo info, string? model, string identity) =>
        $"prewarm|{deviceKey}|{info.Id.Value}|{model}@{identity}";
    private async Task PrewarmAsync(
        UpscaleGpuDevice device, string identity, UpscaleModelInfo info, string path, int threads, string key, CancellationToken stop) {
        var deviceKey = DeviceKey(device);
        var gate = Device(deviceKey);
        var checkedAhead = 0;
        var finished = false;
        try {
            while (!stop.IsCancellationRequested) {
                var view = _state.GpuIfCurrent(identity);
                var now = Now();
                if (view.Runtime != identity || view.Unusable.ContainsKey(deviceKey) || ModelFingerprint.Of(path) is not { } model
                    || UpscaleEngines.Applies(view.Probes.GetValueOrDefault(ProbeKey(deviceKey, info.Id)), model, now) is not { Ok: true })
                    return;
                var missing = MissingShapes(identity, deviceKey, info, model).Take(PrewarmBatch).ToList();
                if (missing.Count == 0) {
                    // A timed-out shape is not done: it is tried again after its back-off, by the loop the next page starts.
                    finished = !PrewarmShapes().Any(shape =>
                        view.Shapes.GetValueOrDefault(ShapeKey(deviceKey, info.Id, shape.Width, shape.Height)) is { Ok: false, RetryAfter: not null });
                    if (checkedAhead > 0)
                        _logger.LogInformation("Checked {Count} GPU tile shapes ahead for {Model} on {Device}", checkedAhead, info.Id, device.Name);
                    return;
                }
                var (width, height) = missing[0];
                if (!gate.QuietFor(PrewarmQuiet)) {
                    await Task.Delay(PrewarmPoll, stop);
                    continue;
                }
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var queued = ScheduleOnDevice(ShapeKey(deviceKey, info.Id, width, height), identity, async (lease, ct) => {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
                    try {
                        done.TrySetResult(!stop.IsCancellationRequested && await VerifyShapesAsync(device, identity, info, path, threads, missing, lease, background: true, linked.Token) is not null);
                    } catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) {
                        done.TrySetResult(false);
                    } catch (Exception ex) {
                        done.TrySetException(ex);
                        throw;
                    }
                }, done, background: true);
                if (!queued || !await done.Task.WaitAsync(stop)) {
                    await Task.Delay(PrewarmPoll, stop);
                    continue;
                }
                checkedAhead += missing.Count;
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } catch (Exception ex) { _logger.LogInformation(ex, "Checking GPU tile shapes ahead for {Model} failed", info.Id); } finally {
            // Done stays marked, so later pages start nothing; a stop or failure lets the next page start it again.
            if (!finished) lock (_gate) _prewarming.Remove(key);
        }
    }

    private UpscaleProbeEntry Entry(UpscaleProbeResult result, string model, UpscaleProbeEntry? previous) {
        var now = Now();
        if (result.Reason != UpscaleProbe.TimedOut)
            return new UpscaleProbeEntry(result.Passed, now, result.Reason, result.Passed ? null : result.Detail, model);
        var attempts = (previous is { Reason: UpscaleProbe.TimedOut } last && last.Model == model ? last.Attempts : 0) + 1;
        return new UpscaleProbeEntry(false, now, UpscaleProbe.TimedOut, result.Detail, model, now + UpscaleEngines.Backoff(attempts), attempts);
    }

    private void CheckCandidate(UpscaleModelInfo info, int threads, GpuPage page) {
        var now = Now();
        lock (_gate) {
            if (_candidateCheckedAt is { } at && now - at < TimeSpan.FromMinutes(1)) return;
            _candidateCheckedAt = now;
        }
        if (_runtime.ResolveCandidate() is not { Version: { } version }) return;
        lock (_gate) {
            var attempts = 0;
            if (_candidates.TryGetValue(version, out var tried)) {
                if (now < tried.RetryAt) return;
                attempts = tried.Attempts;
            }
            _candidates[version] = (DateTimeOffset.MaxValue, attempts);
        }
        var setting = page.Options.Device;
        Schedule("candidate|" + version, async ct => {
            try { await TryCandidateAsync(info, threads, setting, ct); } catch (Exception) when (!ct.IsCancellationRequested) {
                // Marked as being tried until it ends; left so, the runtime would never be tried again until a restart.
                Fail(version, UpscaleProbe.TimedOut, "testing it failed");
                throw;
            }
        });
    }

    internal async Task TryCandidateAsync(UpscaleModelInfo info, int threads, string setting, CancellationToken ct) {
        using var lease = _runtime.ResolveCandidateAndUse();
        if (lease?.Runtime is not { Version: { } version } candidate) return;
        var current = Resolved() is { } now ? _state.GpuIfCurrent(now.Identity) : null;
        var gpus = Gpus(fresh: true);
        var environment = GpuRuntime.Environment(candidate);
        var devices = await ProbeDevicesAsync(gpus, candidate, null, ct);
        if (!devices.Ok) {
            Fail(version, devices.Reason, $"the devices probe failed: {devices.Reason} ({devices.Detail})");
            return;
        }
        if (Pick(Openable(devices.Devices, gpus), setting) is not { } device) {
            _logger.LogDebug("Intel's GPU runtime {Version} lists no GPU the device setting uses; it waits", version);
            return;
        }
        var key = DeviceKey(device);
        var catalog = new UpscaleModelCatalog();
        var models = new Dictionary<UpscaleModelId, UpscaleModelInfo> { [info.Id] = info };
        foreach (var probe in current?.Probes.Where(p => p.Value.Ok).Select(p => p.Key) ?? []) {
            var parts = probe.Split('|');
            // A retired id parses as its replacement, whose own probe is what counts here.
            if (parts.Length == 3 && parts[1] == key && UpscaleModelId.TryParse(parts[2], out var id) && id.Value == parts[2]
                && catalog.TryGet(id, out var known))
                models.TryAdd(id, known);
        }
        var probes = new Dictionary<string, UpscaleProbeEntry>();
        var shapes = new Dictionary<string, UpscaleProbeEntry>();
        foreach (var model in models.Values) {
            if (_modelPath(model) is not { } path || ModelFingerprint.Of(path) is not { } file) continue;
            UpscaleProbeResult run;
            using (await Device(key).ProbeAsync(ct))
                run = await _probe.RunAsync(RunRequest(device, model, path, threads), environment, ct);
            if (!run.Passed) {
                Fail(version, run.Reason, $"{model.Id} failed the GPU probe: {run.Reason} ({run.Detail})");
                return;
            }
            probes[ProbeKey(key, model.Id)] = new UpscaleProbeEntry(true, Now(), Model: file);
            var prefix = $"{key}|{model.Id.Value}|";
            var passed = (current?.Shapes.Where(s => s.Value.Ok && s.Key.StartsWith(prefix, StringComparison.Ordinal)) ?? [])
                .Select(s => (Key: s.Key, Size: s.Key[prefix.Length..].Split('x')))
                .Where(s => s.Size.Length == 2)
                .Select(s => (s.Key, Width: int.Parse(s.Size[0], CultureInfo.InvariantCulture), Height: int.Parse(s.Size[1], CultureInfo.InvariantCulture)))
                .ToList();
            if (passed.Count == 0) continue;
            // Every shape the current runtime passed, in one child.
            UpscaleProbeResult verify;
            using (await Device(key).ProbeAsync(ct))
                verify = await _probe.RunAsync(VerifyRequest(device, model, path, threads, [.. passed.Select(s => (s.Width, s.Height))]), environment, ct);
            if (!verify.Passed) {
                Fail(version, verify.Reason, $"{model.Id} failed verification: {verify.Reason} ({verify.Detail})");
                return;
            }
            foreach (var shape in passed) shapes[shape.Key] = new UpscaleProbeEntry(true, Now(), Model: file);
        }
        if (!_runtime.Promote(version)) return;
        Forget();
        _state.ReplaceGpu(new UpscaleEngineState.GpuView(candidate.Identity, devices, probes, shapes,
            new Dictionary<string, IReadOnlyList<UpscaleGpuCrash>>(), new Dictionary<string, UpscaleGpuUnusable>()));
        lock (_gate) _devicesProbed.Add(candidate.Identity);
        Forget();
        _logger.LogInformation("Intel's GPU runtime {Version} passed on {Device} and is used from now on", version, device.Name);
    }

    private void Fail(string version, string? reason, string why) {
        if (reason == UpscaleProbe.TimedOut) {
            DateTimeOffset retry;
            lock (_gate) {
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
