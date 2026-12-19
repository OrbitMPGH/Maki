using System.Runtime.InteropServices;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

// Picks GPU -> OpenVINO CPU (Maki 2x only, probed in a child first) -> ONNX Runtime.
// Choose never blocks on a probe; unknown configurations are scheduled and the page takes the next engine.
public sealed class UpscaleEngines
{
    public const string EngineVariable = "MAKI_UPSCALE_ENGINE";
    public const string OrtKey = "ort";
    // Beyond 12 streams each extra stream adds ~10 MiB while competing for L2/L3 cache.
    internal const int MaxOpenVinoStreams = 12;

    private readonly OpenVinoRuntime _runtime;
    private readonly ILogger<UpscaleEngines> _logger;
    private readonly string? _variable;
    private readonly Func<CpuTopology.Snapshot> _topology;
    private readonly Func<CpuTopology.Snapshot> _freshTopology;
    private readonly UpscaleEngineState? _state;
    private readonly UpscaleCalibration? _calibration;
    private readonly Func<UpscaleModelInfo, string?> _modelPath;
    private readonly UpscaleGpu? _gpu;
    private readonly ConcurrentDictionary<(string Key, string? Model), bool> _confirmed = new();
    private readonly ConcurrentDictionary<string, bool> _failed = new();
    private readonly Lock _tripwire = new();
    private readonly Dictionary<string, int> _armed = [];
    private int _tripwireUnsaved;

    public UpscaleEngines(
        OpenVinoRuntime runtime, UpscaleEngineState state, UpscaleCalibration calibration, UpscaleModelStore store, UpscaleGpu gpu,
        ILogger<UpscaleEngines> logger)
        : this(runtime, logger, Environment.GetEnvironmentVariable(EngineVariable), null, state, calibration,
            info => store.PathOf(info.Id), gpu: gpu)
    {
    }

    internal UpscaleEngines(
        OpenVinoRuntime runtime, ILogger<UpscaleEngines> logger, string? engine, Func<CpuTopology.Snapshot>? topology = null,
        UpscaleEngineState? state = null, UpscaleCalibration? calibration = null, Func<UpscaleModelInfo, string?>? modelPath = null,
        Func<CpuTopology.Snapshot>? freshTopology = null, UpscaleGpu? gpu = null)
    {
        _gpu = gpu;
        _runtime = runtime;
        _logger = logger;
        _variable = ParseVariable(engine);
        _topology = topology ?? (static () => CpuTopology.Current);
        _freshTopology = freshTopology ?? topology ?? CpuTopology.Refresh;
        _state = state;
        _calibration = calibration;
        _modelPath = modelPath ?? (static _ => null);
    }

    internal static string? ParseVariable(string? raw) =>
        UpscaleOptions.ParseCpuEngine(raw) is var engine && engine != UpscaleOptions.Auto ? engine : null;

    internal static string Mode(string? variable, string? cpuEngine) => variable ?? UpscaleOptions.ParseCpuEngine(cpuEngine);

    internal static bool OpenVinoAvailable(OpenVinoRuntime runtime, string? variable) =>
        runtime.Available && variable != UpscaleOptions.OnnxRuntimeEngine;

    internal static bool SuitsOpenVino(UpscaleModelId id) => id == UpscaleModelId.Maki2x;

    // 1:1 up to 4 threads; above 4, largest exact divisor <= min(MaxOpenVinoStreams, threads/2) to cut per-stream activation memory.
    internal static int OpenVinoStreams(int inferenceThreads)
    {
        if (inferenceThreads <= 4)
            return Math.Max(1, inferenceThreads);

        for (var streams = Math.Min(MaxOpenVinoStreams, inferenceThreads / 2); streams >= 2; streams--)
            if (inferenceThreads % streams == 0)
                return streams;

        return Math.Min(inferenceThreads, MaxOpenVinoStreams);
    }

    private static string StreamTag(EngineChoice choice) =>
        choice.InferenceThreads > 0 && choice.InferenceThreads != choice.Streams
            ? string.Create(CultureInfo.InvariantCulture, $"s{choice.Streams}t{choice.InferenceThreads}")
            : string.Create(CultureInfo.InvariantCulture, $"s{choice.Streams}");

    internal static string ProbeKey(UpscaleModelId id, EngineChoice choice) =>
        $"ovcpu|{id.Value}|{StreamTag(choice)}|{(choice.Pinned ? "pin" : "nopin")}";

    internal static string CandidateKey(EngineChoice choice) => choice.Kind == UpscaleEngineKind.OnnxCpu
        ? OrtKey
        : $"ovcpu|{StreamTag(choice)}|{(choice.Pinned ? "pin" : "nopin")}";

    internal static EngineChoice OpenVinoCpu(UpscaleModelInfo info, int threads, int physicalCores, bool pinned)
    {
        var tile = UpscaleTiling.Plan(UpscaleTiling.TileSize, UpscaleTiling.TileSize, multiple: 4, square: true)[0];
        var inferenceThreads = Math.Max(1, Math.Min(threads, Math.Min(physicalCores, OnnxPageUpscaler.MaxWorkers(tile, info, openVino: true))));
        return new EngineChoice(UpscaleEngineKind.OpenVinoCpu, "CPU", UpscaleTiling.TileSize, SquareContext: true, InFlight: 0,
            Streams: OpenVinoStreams(inferenceThreads), Pinned: pinned, InferenceThreads: inferenceThreads);
    }

    internal static IReadOnlyList<EngineChoice> OpenVinoCandidates(UpscaleModelInfo info, int threads, CpuTopology.Snapshot topology)
    {
        var unpinned = OpenVinoCpu(info, threads, topology.PhysicalCores, pinned: false);
        return topology.MayPin ? [unpinned with { Pinned = true }, unpinned] : [unpinned];
    }

    // OpenVINO must beat ONNX Runtime by 5% to justify its memory footprint.
    internal static string Winner(IReadOnlyDictionary<string, double> scores)
    {
        var ort = scores.GetValueOrDefault(OrtKey);
        var best = scores.Where(s => s.Key != OrtKey).OrderByDescending(s => s.Value)
            .Select(s => (KeyValuePair<string, double>?)s).FirstOrDefault();
        return best is { } b && b.Value > 0 && b.Value >= ort * 1.05 ? b.Key : OrtKey;
    }

    internal static UpscaleProbeEntry? Applies(UpscaleProbeEntry? entry, string model, DateTimeOffset now) =>
        entry is null || entry.Model != model || entry.RetryAfter <= now ? null : entry;

    internal static bool IsValid(UpscaleCalibrationEntry entry, int threads, string? model, DateTimeOffset now) =>
        entry.Threads == threads && model is not null && entry.Model == model && !(entry.RetryAfter <= now);

    internal static TimeSpan Backoff(int attempts) => TimeSpan.FromHours(Math.Min(168, Math.Pow(4, Math.Max(0, attempts - 1))));

    internal string? Fingerprint(UpscaleModelInfo info) => ModelFingerprint.Of(_modelPath(info));

    internal EngineChoice Choose(UpscaleModelInfo info, int threads, string? cpuEngine = null, GpuPage? page = null, bool schedule = true)
    {
        if (page is not null && _gpu?.Choose(info, threads, page, schedule) is { } onGpu)
            return onGpu;

        if (!SuitsOpenVino(info.Id) || !OpenVinoAvailable(_runtime, _variable))
            return EngineChoice.OnnxRuntime;

        var mode = Mode(_variable, cpuEngine);
        if (mode == UpscaleOptions.OnnxRuntimeEngine)
            return EngineChoice.OnnxRuntime;

        var candidates = OpenVinoCandidates(info, threads, _topology()).Where(c => !_failed.ContainsKey(ProbeKey(info.Id, c))).ToList();
        if (_state is null)
            return mode == UpscaleOptions.OpenVinoEngine && candidates.Count > 0 ? candidates[0] : EngineChoice.OnnxRuntime;

        if (Fingerprint(info) is not { } model)
            return EngineChoice.OnnxRuntime;

        var view = _state.Snapshot();
        var now = DateTimeOffset.UtcNow;
        var calibration = view.Calibration.GetValueOrDefault(info.Id.Value) is { } entry && IsValid(entry, threads, model, now)
            ? entry : null;

        if (mode == UpscaleOptions.OpenVinoEngine)
        {
            var unknown = false;
            foreach (var candidate in candidates)
            {
                var probe = Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, candidate)), model, now);
                if (probe is { Ok: true }) return candidate;
                unknown |= probe is null;
            }

            if (schedule && unknown && calibration?.RetryAfter is null)
                _calibration?.Request(info.Id);
            return EngineChoice.OnnxRuntime;
        }

        if (calibration is null)
        {
            if (schedule) _calibration?.Request(info.Id);
            return EngineChoice.OnnxRuntime;
        }

        var byKey = candidates.ToDictionary(CandidateKey);
        if (schedule && calibration.RetryAfter is null && candidates.Any(c =>
            !calibration.TilesPerSecond.ContainsKey(CandidateKey(c))
            && Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, c)), model, now) is not { Ok: false }))
            _calibration?.Request(info.Id);

        var scores = calibration.TilesPerSecond
            .Where(s => s.Key == OrtKey
                || (byKey.TryGetValue(s.Key, out var c)
                    && Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, c)), model, now) is { Ok: true }))
            .ToDictionary(s => s.Key, s => s.Value);
        return byKey.GetValueOrDefault(Winner(scores)) ?? EngineChoice.OnnxRuntime;
    }

    internal bool MayLoad(UpscaleModelInfo info, EngineChoice choice, string path)
    {
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu)
            return true;

        if (choice.Pinned && _freshTopology() is { MayPin: false } fresh)
        {
            _logger.LogInformation("Upscale engine {Key} is not loaded: this process no longer has the whole machine ({Detail})",
                ProbeKey(info.Id, choice), fresh.Detail);
            return false;
        }

        if (_state is null)
            return true;

        var model = ModelFingerprint.Of(path);
        if (model is not null && Applies(_state.Probe(ProbeKey(info.Id, choice)), model, DateTimeOffset.UtcNow) is { Ok: true })
            return true;

        _logger.LogDebug("Upscale engine {Key} is not loaded: no probe passed on the model file it would load", ProbeKey(info.Id, choice));
        if (model is not null)
            _calibration?.Request(info.Id);
        return false;
    }

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path) => choice.Kind switch
    {
        UpscaleEngineKind.OpenVinoGpu when _gpu is not null => _gpu.Load(info, choice, path),
        UpscaleEngineKind.OpenVinoCpu => OpenVinoTileModel.Load(_runtime, path, info, choice, _logger),
        _ => throw new InvalidOperationException($"No loader for the {choice.Kind} engine."),
    };

    internal enum Tripwire { None, Armed, Unsaved }

    internal Tripwire Arm(UpscaleModelInfo info, EngineChoice choice)
    {
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu || _state is null)
            return Tripwire.None;

        var key = ProbeKey(info.Id, choice);
        var model = Fingerprint(info);
        if (_confirmed.ContainsKey((key, model)))
            return Tripwire.None;

        lock (_tripwire)
        {
            if (_armed.TryGetValue(key, out var pages))
            {
                _armed[key] = pages + 1;
                return Tripwire.Armed;
            }

            if (!_state.BeginLoading(key, model))
            {
                if (Interlocked.Exchange(ref _tripwireUnsaved, 1) == 0)
                    _logger.LogInformation(
                        "Upscale engine {Key} was not loaded because its crash marker could not be saved; pages run on ONNX Runtime until it can",
                        key);
                return Tripwire.Unsaved;
            }

            _armed[key] = 1;
            return Tripwire.Armed;
        }
    }

    internal void Disarm(UpscaleModelInfo info, EngineChoice choice, bool inferred)
    {
        var key = ProbeKey(info.Id, choice);
        if (inferred)
            _confirmed.TryAdd((key, Fingerprint(info)), true);

        lock (_tripwire)
        {
            if (!_armed.TryGetValue(key, out var pages)) return;
            if (pages > 1) { _armed[key] = pages - 1; return; }
            _armed.Remove(key);
            _state?.EndLoading(key);
        }
    }

    internal bool Failed(UpscaleModelInfo info, EngineChoice choice, Exception error)
    {
        if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
            return _gpu?.Failed(choice, error) ?? false;

        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu
            || error is not (OpenVinoException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException))
            return false;

        var key = ProbeKey(info.Id, choice);
        if (_failed.TryAdd(key, true))
            _logger.LogInformation(error, "Upscale engine {Key} failed in the server and is not used again; the page runs on the next engine", key);

        _state?.SetProbe(key, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.FailedAtRuntime, error.Message,
            Fingerprint(info)));
        return true;
    }

    internal IDisposable? ForegroundPage() => _calibration?.BeginForeground();
    internal void ReleaseCoreIfUnused() => _runtime.ReleaseCoreIfUnused();
    public void SettingsSaved(UpscaleOptions after) => _gpu?.SettingsSaved(after);
    internal IReadOnlyList<object> GpuWorkers() => _gpu?.Diagnostics() ?? [];
    internal Task GpuProbing => _gpu?.Probing ?? Task.CompletedTask;

    internal UpscaleEngineStatus Status(UpscaleOptions options, UpscaleModelCatalog catalog, UpscaleModelStore store) =>
        Status(options, options.Models
            .Where(store.IsReady)
            .Select(id => catalog.TryGet(id, out var info) ? info : null)
            .OfType<UpscaleModelInfo>()
            .ToList());

    internal UpscaleEngineStatus Status(UpscaleOptions options, IReadOnlyList<UpscaleModelInfo> models)
    {
        var page = new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height);
        var view = _state?.Snapshot();
        var now = DateTimeOffset.UtcNow;
        var mode = Mode(_variable, options.CpuEngine);
        var engines = new List<ModelEngineStatus>(models.Count);
        var fallback = false;
        foreach (var info in models)
        {
            var choice = Choose(info, options.Threads, options.CpuEngine, page, schedule: false);
            var file = SuitsOpenVino(info.Id) && _state is not null ? Fingerprint(info) : null;
            var measured = file is not null && view?.Calibration.GetValueOrDefault(info.Id.Value) is { } entry
                && IsValid(entry, options.Threads, file, now) && entry.RetryAfter is null
                ? entry.TilesPerSecond : null;
            engines.Add(new ModelEngineStatus(info.Id, choice, measured));

            fallback |= choice.Kind == UpscaleEngineKind.OnnxCpu && file is not null && mode != UpscaleOptions.OnnxRuntimeEngine
                && OpenVinoAvailable(_runtime, _variable)
                && view!.Probes.Any(p => p.Key.StartsWith($"ovcpu|{info.Id.Value}|", StringComparison.Ordinal) && p.Value.Model == file
                    && p.Value.Reason is UpscaleProbe.Crashed or UpscaleEngineState.CrashedServer);
        }

        var calibration = _calibration is null ? "idle"
            : _calibration.Running ? "running"
            : _calibration.Due.Count > 0 ? "due"
            : "idle";
        var gpu = _gpu?.Status(options, models) ?? GpuStatus.None;
        return new UpscaleEngineStatus(_runtime.Available, _variable, gpu.Gpus, gpu.Runtime, engines, calibration, fallback);
    }

    public void Recalibrate(UpscaleOptions options)
    {
        _calibration?.Stop();
        ClearCpu();
        _calibration?.RequestIfStale(options);
    }

    internal void ClearCpu()
    {
        _failed.Clear();
        _state?.ClearCpuResults();
    }

    internal bool OpenVinoUsable => OpenVinoAvailable(_runtime, _variable);
    internal bool MayPin => _topology().MayPin;
    internal string? Forced => _variable;

    internal bool RunsOnGpu(UpscaleModelInfo info, UpscaleOptions options) =>
        Choose(info, options.Threads, options.CpuEngine, new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height),
            schedule: false).Kind == UpscaleEngineKind.OpenVinoGpu;

    internal UpscaleGpu? Gpu => _gpu;
    internal UpscaleCalibration? Calibration => _calibration;
    public void RescanGpus() => _gpu?.Rescan();

    public static string Platform =>
        RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? "arm"
        : RuntimeInformation.ProcessArchitecture == Architecture.X64 && OperatingSystem.IsLinux() ? "linux"
        : "other";

    public bool InstallGpuRuntime() => _gpu?.InstallNow() ?? false;
    public bool RemoveGpuRuntime() => _gpu?.RemoveRuntime() ?? false;
}

internal sealed record UpscaleEngineStatus(
    bool OpenVino, string? Forced, IReadOnlyList<GpuStatusEntry> Gpus, GpuRuntimeSnapshot? GpuRuntime,
    IReadOnlyList<ModelEngineStatus> Models, string Calibration, bool Fallback);

internal sealed record ModelEngineStatus(UpscaleModelId Model, EngineChoice Choice, IReadOnlyDictionary<string, double>? Measured);
