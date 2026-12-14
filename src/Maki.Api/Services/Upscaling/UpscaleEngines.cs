using System.Collections.Concurrent;
using System.Globalization;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Which engine a page runs on. First the GPU (<see cref="UpscaleGpu"/>: every model, on an Intel GPU whose runtime,
/// device, model and page shape a child process has checked). Then Maki 2x may run on OpenVINO's CPU engine where
/// <c>openvino/</c> is beside the app; everything else, and every case below that is not settled yet, runs on ONNX
/// Runtime. <see cref="Choose"/> never waits for a probe: what is unknown is scheduled (on <see cref="UpscaleCalibration"/>
/// for the CPU) and the page takes the next engine now.
///
/// <list type="bullet">
/// <item><c>onnxruntime</c> (the <c>cpuengine</c> setting or <c>MAKI_UPSCALE_ENGINE</c>, which wins) never loads OpenVINO.</item>
/// <item><c>openvino</c> takes the first of pinned (only with the whole machine) and unpinned whose probe passed.</item>
/// <item><c>auto</c> takes the calibration's winner while it is valid for the threads and the model file, among the
/// candidates whose probe passed on that file.</item>
/// </list>
///
/// No OpenVINO configuration loads in the server before a child process ran it on the same model file
/// (<see cref="UpscaleProbe"/>), which <see cref="MayLoad"/> checks again at load. One that throws in the server anyway
/// is marked <see cref="UpscaleEngineState.FailedAtRuntime"/> and skipped from then on, and the tripwire
/// (<see cref="Arm"/>) marks one the server died on.
/// </summary>
public sealed class UpscaleEngines
{
    public const string EngineVariable = "MAKI_UPSCALE_ENGINE";

    /// <summary>The calibration key of ONNX Runtime.</summary>
    public const string OrtKey = "ort";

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

    /// <param name="engine">The <see cref="EngineVariable"/> value.</param>
    /// <param name="topology">The CPU reading <see cref="Choose"/> uses; <see cref="CpuTopology.Current"/> when null.</param>
    /// <param name="state">Null turns probing off: OpenVINO configurations are trusted unprobed and nothing is stored. Tests only.</param>
    /// <param name="modelPath">Where a model's file is, for its <see cref="ModelFingerprint"/>.</param>
    /// <param name="freshTopology">
    /// A new CPU reading for loading a pinned configuration; <see cref="CpuTopology.Refresh"/>, or <paramref name="topology"/>
    /// when that was given.
    /// </param>
    /// <param name="gpu">The GPU step; none when null.</param>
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

    /// <summary><c>onnxruntime</c> or <c>openvino</c> from <see cref="EngineVariable"/>, or null when unset or anything else.</summary>
    internal static string? ParseVariable(string? raw) => UpscaleOptions.ParseCpuEngine(raw) is var engine && engine != UpscaleOptions.Auto
        ? engine
        : null;

    /// <summary>The engine mode in force: the variable when set, else the setting.</summary>
    internal static string Mode(string? variable, string? cpuEngine) => variable ?? UpscaleOptions.ParseCpuEngine(cpuEngine);

    /// <summary>x64 Windows or Linux, <c>openvino/</c> beside the app, and not ruled out by <see cref="EngineVariable"/>.</summary>
    internal static bool OpenVinoAvailable(OpenVinoRuntime runtime, string? variable) =>
        runtime.Available && variable != UpscaleOptions.OnnxRuntimeEngine;

    /// <summary>The models OpenVINO's CPU engine was measured on.</summary>
    internal static bool SuitsOpenVino(UpscaleModelId id) => id == UpscaleModelId.Maki2x;

    /// <summary>Maximum concurrent OpenVINO CPU streams: beyond 12, extra streams add ~10 MiB each while competing for L2/L3 cache.</summary>
    internal const int MaxOpenVinoStreams = 12;

    /// <summary>
    /// Decoupled stream count for <paramref name="inferenceThreads"/>: keeps 1:1 up to 4 threads, and above 4 picks
    /// the largest exact divisor at most <c>min(MaxOpenVinoStreams, inferenceThreads / 2)</c> so OpenVINO's
    /// <c>NUM_STREAMS * floor(INFERENCE_NUM_THREADS / NUM_STREAMS)</c> scheduler uses every requested thread while
    /// cutting per-stream activation memory.
    /// </summary>
    internal static int OpenVinoStreams(int inferenceThreads)
    {
        if (inferenceThreads <= 4)
        {
            return Math.Max(1, inferenceThreads);
        }

        var cap = Math.Min(MaxOpenVinoStreams, inferenceThreads / 2);
        for (var streams = cap; streams >= 2; streams--)
        {
            if (inferenceThreads % streams == 0)
            {
                return streams;
            }
        }

        return Math.Min(inferenceThreads, MaxOpenVinoStreams);
    }

    private static string StreamTag(EngineChoice choice) =>
        choice.InferenceThreads > 0 && choice.InferenceThreads != choice.Streams
            ? string.Create(CultureInfo.InvariantCulture, $"s{choice.Streams}t{choice.InferenceThreads}")
            : string.Create(CultureInfo.InvariantCulture, $"s{choice.Streams}");

    /// <summary>One probe's key: engine, model, streams and pinning, such as <c>ovcpu|maki-2x|s8|pin</c> or <c>ovcpu|maki-2x|s8t12|pin</c>.</summary>
    internal static string ProbeKey(UpscaleModelId id, EngineChoice choice) =>
        $"ovcpu|{id.Value}|{StreamTag(choice)}|{(choice.Pinned ? "pin" : "nopin")}";

    /// <summary>A calibration candidate's key: <see cref="OrtKey"/>, or <c>ovcpu|s8|pin</c> and <c>ovcpu|s8t12|nopin</c>.</summary>
    internal static string CandidateKey(EngineChoice choice) => choice.Kind == UpscaleEngineKind.OnnxCpu
        ? OrtKey
        : $"ovcpu|{StreamTag(choice)}|{(choice.Pinned ? "pin" : "nopin")}";

    /// <summary>
    /// The square plan (one 120 x 120 compile per model) with decoupled streams and inference threads:
    /// <c>INFERENCE_NUM_THREADS = min(threads, physical cores, MaxWorkers)</c> and
    /// <c>NUM_STREAMS = OpenVinoStreams(INFERENCE_NUM_THREADS)</c>.
    /// </summary>
    internal static EngineChoice OpenVinoCpu(UpscaleModelInfo info, int threads, int physicalCores, bool pinned)
    {
        var tile = UpscaleTiling.Plan(UpscaleTiling.TileSize, UpscaleTiling.TileSize, multiple: 4, square: true)[0];
        var inferenceThreads = Math.Max(1, Math.Min(threads, Math.Min(physicalCores, OnnxPageUpscaler.MaxWorkers(tile, info, openVino: true))));
        var streams = OpenVinoStreams(inferenceThreads);
        return new EngineChoice(UpscaleEngineKind.OpenVinoCpu, "CPU", UpscaleTiling.TileSize, SquareContext: true, InFlight: 0,
            Streams: streams, Pinned: pinned, InferenceThreads: inferenceThreads);
    }

    /// <summary>The OpenVINO CPU candidates in the order the <c>openvino</c> setting tries them: pinned (whole machine only), unpinned.</summary>
    internal static IReadOnlyList<EngineChoice> OpenVinoCandidates(UpscaleModelInfo info, int threads, CpuTopology.Snapshot topology)
    {
        var unpinned = OpenVinoCpu(info, threads, topology.PhysicalCores, pinned: false);
        return topology.MayPin ? [unpinned with { Pinned = true }, unpinned] : [unpinned];
    }

    /// <summary>
    /// The highest score, except that OpenVINO must beat ONNX Runtime by 5%: it costs memory, so a tie goes to
    /// ONNX Runtime. Between OpenVINO candidates the higher wins outright. No scores at all is ONNX Runtime.
    /// </summary>
    internal static string Winner(IReadOnlyDictionary<string, double> scores)
    {
        var ort = scores.GetValueOrDefault(OrtKey);
        var best = scores.Where(s => s.Key != OrtKey).OrderByDescending(s => s.Value).Select(s => (KeyValuePair<string, double>?)s)
            .FirstOrDefault();
        return best is { } b && b.Value > 0 && b.Value >= ort * 1.05 ? b.Key : OrtKey;
    }

    /// <summary>
    /// A stored probe as it applies to the model file <paramref name="model"/> now: null (unknown) when there is
    /// none, it ran another file, or the back-off of a failure that was not lasting has run out.
    /// </summary>
    internal static UpscaleProbeEntry? Applies(UpscaleProbeEntry? entry, string model, DateTimeOffset now) =>
        entry is null || entry.Model != model || entry.RetryAfter <= now ? null : entry;

    /// <summary>Whether a calibration holds for these threads and this model file, and any back-off it carries has not run out.</summary>
    internal static bool IsValid(UpscaleCalibrationEntry entry, int threads, string? model, DateTimeOffset now) =>
        entry.Threads == threads && model is not null && entry.Model == model && !(entry.RetryAfter <= now);

    /// <summary>
    /// How long a failure that is not lasting (a timeout, or ONNX Runtime itself not measured) waits before it is tried
    /// again: an hour, then four times as long each time in a row, at most a week.
    /// </summary>
    internal static TimeSpan Backoff(int attempts) => TimeSpan.FromHours(Math.Min(168, Math.Pow(4, Math.Max(0, attempts - 1))));

    internal string? Fingerprint(UpscaleModelInfo info) => ModelFingerprint.Of(_modelPath(info));

    /// <param name="page">The page's settings and size, for the GPU step; null skips it (a page rerun after the GPU failed).</param>
    /// <param name="schedule">False reads the choice without requesting a calibration, a probe or an install.</param>
    internal EngineChoice Choose(UpscaleModelInfo info, int threads, string? cpuEngine = null, GpuPage? page = null, bool schedule = true)
    {
        if (page is not null && _gpu?.Choose(info, threads, page, schedule) is { } onGpu)
        {
            return onGpu;
        }

        if (!SuitsOpenVino(info.Id) || !OpenVinoAvailable(_runtime, _variable))
        {
            return EngineChoice.OnnxRuntime;
        }

        var mode = Mode(_variable, cpuEngine);
        if (mode == UpscaleOptions.OnnxRuntimeEngine)
        {
            return EngineChoice.OnnxRuntime;
        }

        var topology = _topology();
        var candidates = OpenVinoCandidates(info, threads, topology).Where(c => !_failed.ContainsKey(ProbeKey(info.Id, c))).ToList();
        if (_state is null)
        {
            return mode == UpscaleOptions.OpenVinoEngine && candidates.Count > 0 ? candidates[0] : EngineChoice.OnnxRuntime;
        }

        // A file that cannot be read cannot be loaded either; there is nothing to measure.
        if (Fingerprint(info) is not { } model)
        {
            return EngineChoice.OnnxRuntime;
        }

        var view = _state.Snapshot();
        var now = DateTimeOffset.UtcNow;
        var calibration = view.Calibration.GetValueOrDefault(info.Id.Value) is { } entry && IsValid(entry, threads, model, now)
            ? entry
            : null;
        if (mode == UpscaleOptions.OpenVinoEngine)
        {
            var unknown = false;
            foreach (var candidate in candidates)
            {
                var probe = Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, candidate)), model, now);
                if (probe is { Ok: true })
                {
                    return candidate;
                }

                unknown |= probe is null;
            }

            // ONNX Runtime could not even be measured lately: the probes wait for the same back-off.
            if (schedule && unknown && calibration?.RetryAfter is null)
            {
                _calibration?.Request(info.Id);
            }

            return EngineChoice.OnnxRuntime;
        }

        if (calibration is null)
        {
            if (schedule)
            {
                _calibration?.Request(info.Id);
            }

            return EngineChoice.OnnxRuntime;
        }

        var byKey = candidates.ToDictionary(CandidateKey);
        var missingCandidate = calibration.RetryAfter is null && candidates.Any(c =>
            !calibration.TilesPerSecond.ContainsKey(CandidateKey(c))
            && Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, c)), model, now) is not { Ok: false });
        if (missingCandidate && schedule)
        {
            _calibration?.Request(info.Id);
        }

        var scores = calibration.TilesPerSecond
            .Where(s => s.Key == OrtKey
                || (byKey.TryGetValue(s.Key, out var c)
                    && Applies(view.Probes.GetValueOrDefault(ProbeKey(info.Id, c)), model, now) is { Ok: true }))
            .ToDictionary(s => s.Key, s => s.Value);
        return byKey.GetValueOrDefault(Winner(scores)) ?? EngineChoice.OnnxRuntime;
    }

    /// <summary>
    /// Checked as the server loads <paramref name="choice"/> from <paramref name="path"/>: a pinned configuration
    /// still has the whole machine (a fresh CPU reading, not the cached one), and the probe that passed it ran this
    /// very file. False means ONNX Runtime runs the page instead; nothing is marked failed.
    /// </summary>
    internal bool MayLoad(UpscaleModelInfo info, EngineChoice choice, string path)
    {
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu)
        {
            return true;
        }

        if (choice.Pinned && _freshTopology() is { MayPin: false } fresh)
        {
            _logger.LogInformation("Upscale engine {Key} is not loaded: this process no longer has the whole machine ({Detail})",
                ProbeKey(info.Id, choice), fresh.Detail);
            return false;
        }

        if (_state is null)
        {
            return true;
        }

        var model = ModelFingerprint.Of(path);
        if (model is not null && Applies(_state.Probe(ProbeKey(info.Id, choice)), model, DateTimeOffset.UtcNow) is { Ok: true })
        {
            return true;
        }

        _logger.LogDebug("Upscale engine {Key} is not loaded: no probe passed on the model file it would load", ProbeKey(info.Id, choice));
        if (model is not null)
        {
            _calibration?.Request(info.Id);
        }

        return false;
    }

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path)
    {
        if (choice.Kind == UpscaleEngineKind.OpenVinoGpu && _gpu is not null)
        {
            return _gpu.Load(info, choice, path);
        }

        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu)
        {
            throw new InvalidOperationException($"No loader for the {choice.Kind} engine.");
        }

        return OpenVinoTileModel.Load(_runtime, path, info, choice, _logger);
    }

    /// <summary>What <see cref="Arm"/> did.</summary>
    internal enum Tripwire
    {
        /// <summary>Nothing to guard: not OpenVINO, no state, or a page already ran on it in this process.</summary>
        None,

        /// <summary>The entry is written; <see cref="Disarm"/> must follow.</summary>
        Armed,

        /// <summary>The entry could not be saved, so OpenVINO must not be entered: the page runs on ONNX Runtime.</summary>
        Unsaved,
    }

    /// <summary>
    /// The tripwire, before a page loads or runs <paramref name="choice"/> while no page has run an inference on it in
    /// this process: the state file says it is loading, so a restart after a native crash finds the entry and marks it.
    /// </summary>
    internal Tripwire Arm(UpscaleModelInfo info, EngineChoice choice)
    {
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu || _state is null)
        {
            return Tripwire.None;
        }

        var key = ProbeKey(info.Id, choice);
        var model = Fingerprint(info);
        if (_confirmed.ContainsKey((key, model)))
        {
            return Tripwire.None;
        }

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
                {
                    _logger.LogInformation(
                        "Upscale engine {Key} was not loaded because its crash marker could not be saved; pages run on ONNX Runtime until it can",
                        key);
                }

                return Tripwire.Unsaved;
            }

            _armed[key] = 1;
            return Tripwire.Armed;
        }
    }

    /// <summary>
    /// The page that <see cref="Arm"/> guarded ended without taking the process down. The entry goes once no other
    /// page holds it. <paramref name="inferred"/> (an inference ran on OpenVINO) confirms the configuration, so later
    /// pages in this process need no entry.
    /// </summary>
    internal void Disarm(UpscaleModelInfo info, EngineChoice choice, bool inferred)
    {
        var key = ProbeKey(info.Id, choice);
        if (inferred)
        {
            _confirmed.TryAdd((key, Fingerprint(info)), true);
        }

        lock (_tripwire)
        {
            if (!_armed.TryGetValue(key, out var pages))
            {
                return;
            }

            if (pages > 1)
            {
                _armed[key] = pages - 1;
                return;
            }

            _armed.Remove(key);
            _state?.EndLoading(key);
        }
    }

    /// <summary>
    /// Whether <paramref name="error"/> while loading or running <paramref name="choice"/> was OpenVINO's. If so the
    /// configuration is marked failed, logged once, and the next <see cref="Choose"/> skips it.
    /// </summary>
    internal bool Failed(UpscaleModelInfo info, EngineChoice choice, Exception error)
    {
        if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
        {
            return _gpu?.Failed(choice, error) ?? false;
        }

        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu
            || error is not (OpenVinoException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException))
        {
            return false;
        }

        var key = ProbeKey(info.Id, choice);
        if (_failed.TryAdd(key, true))
        {
            _logger.LogInformation(error, "Upscale engine {Key} failed in the server and is not used again; the page runs on the next engine", key);
        }

        _state?.SetProbe(key, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.FailedAtRuntime, error.Message,
            Fingerprint(info)));
        return true;
    }

    /// <summary>
    /// A foreground page is starting: a running calibration stops and is due again, and none starts until the
    /// returned lease is disposed and the server has been quiet a while.
    /// </summary>
    internal IDisposable? ForegroundPage() => _calibration?.BeginForeground();

    /// <summary>Frees OpenVINO's core once no model holds it.</summary>
    internal void ReleaseCoreIfUnused() => _runtime.ReleaseCoreIfUnused();

    /// <summary>The upscaling settings were saved: Intel's GPU runtime is installed when a GPU would now be used.</summary>
    public void SettingsSaved(UpscaleOptions after) => _gpu?.SettingsSaved(after);

    /// <summary>The GPU workers and their own memory, for <c>GET system/memory</c>.</summary>
    internal IReadOnlyList<object> GpuWorkers() => _gpu?.Diagnostics() ?? [];

    /// <summary>The GPU's background probes: a completed task when none is queued.</summary>
    internal Task GpuProbing => _gpu?.Probing ?? Task.CompletedTask;

    /// <summary>
    /// What every enabled, downloaded model runs on now for the sample page, the GPUs, Intel's runtime and the
    /// calibration, for Settings and Health. Reads stored results only: nothing is scheduled, probed or installed.
    /// </summary>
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
        var engines = new List<ModelEngineStatus>();
        var fallback = false;
        foreach (var info in models)
        {
            var asked = info.GpuOnly ? new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height) : page;
            var choice = Choose(info, options.Threads, options.CpuEngine, asked, schedule: false);
            var file = SuitsOpenVino(info.Id) && _state is not null ? Fingerprint(info) : null;
            var measured = file is not null && view?.Calibration.GetValueOrDefault(info.Id.Value) is { } entry
                && IsValid(entry, options.Threads, file, now) && entry.RetryAfter is null
                ? entry.TilesPerSecond
                : null;
            engines.Add(new ModelEngineStatus(info.Id, choice, measured,
                info.GpuOnly && choice.Kind != UpscaleEngineKind.OpenVinoGpu ? GpuWaiting(asked.Declined) : null));

            // A test run of OpenVINO took its child down, or the server died on it, and the model runs on ONNX Runtime.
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

    /// <summary>The GPU's checks for the model have not all run yet.</summary>
    internal const string WaitingChecks = "checking";

    /// <summary>A check failed on the device or for the model, so it stays off the GPU until something changes.</summary>
    internal const string WaitingFailed = "failed";

    /// <summary>No Intel GPU the device setting would use.</summary>
    internal const string WaitingNoGpu = "noGpu";

    /// <summary>What a GPU-only model waits on, from why the GPU step declined it (<see cref="GpuPage.Declined"/>).</summary>
    internal static string GpuWaiting(string? declined) => declined?.Split(' ')[0] switch
    {
        null or "off" or "noGpu" or "noDevice" => WaitingNoGpu,
        "devicesFailed" or "unusable" or "noModel" or "engineFailed" or "shapeFailed" => WaitingFailed,
        _ => WaitingChecks,
    };

    /// <summary>
    /// Measure again: stops a running calibration, forgets the stored CPU failures and calibrations, and marks every enabled
    /// model the <c>auto</c> engine measures due. The GPU's results stay.
    /// </summary>
    public void Recalibrate(UpscaleOptions options)
    {
        _calibration?.Stop();
        ClearCpu();
        _calibration?.RequestIfStale(options);
    }

    /// <summary>Forgets the CPU engines' failures and calibrations, so the next measurement starts afresh. Passed probes stay.</summary>
    internal void ClearCpu()
    {
        _failed.Clear();
        _state?.ClearCpuResults();
    }

    /// <summary>OpenVINO's CPU engine may run here: its libraries are beside the app and <c>MAKI_UPSCALE_ENGINE</c> allows it.</summary>
    internal bool OpenVinoUsable => OpenVinoAvailable(_runtime, _variable);

    /// <summary>Whether OpenVINO's pinned candidate exists on this machine now (<see cref="CpuTopology.Snapshot.MayPin"/>).</summary>
    internal bool MayPin => _topology().MayPin;

    /// <summary><c>onnxruntime</c> or <c>openvino</c> when <see cref="EngineVariable"/> sets the CPU engine, else null.</summary>
    internal string? Forced => _variable;

    /// <summary>Whether <paramref name="info"/> runs on a GPU now for the sample page under <paramref name="options"/>. Schedules nothing.</summary>
    internal bool RunsOnGpu(UpscaleModelInfo info, UpscaleOptions options) =>
        Choose(info, options.Threads, options.CpuEngine, new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height),
            schedule: false).Kind == UpscaleEngineKind.OpenVinoGpu;

    /// <summary>The GPU step, when there is one.</summary>
    internal UpscaleGpu? Gpu => _gpu;

    /// <summary>The calibration, when there is one.</summary>
    internal UpscaleCalibration? Calibration => _calibration;

    /// <summary>Reads sysfs and the GPU runtime again now, for setup's Check again.</summary>
    public void RescanGpus() => _gpu?.Rescan();

    /// <summary>
    /// Where Intel GPU upscaling can run at all: <c>linux</c> (x64 Linux), <c>arm</c> (an Arm server) or <c>other</c>
    /// (x64 Windows or macOS, whose OpenVINO ships without the GPU plugin).
    /// </summary>
    public static string Platform =>
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is System.Runtime.InteropServices.Architecture.Arm64
            or System.Runtime.InteropServices.Architecture.Arm
            ? "arm"
            : System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
              && OperatingSystem.IsLinux()
                ? "linux"
                : "other";

    /// <summary>Installs Intel's GPU runtime now, skipping the back-off, when an Intel GPU is there.</summary>
    public bool InstallGpuRuntime() => _gpu?.InstallNow() ?? false;

    /// <summary>Stops the GPU workers and deletes the downloaded GPU runtime. False when that was refused.</summary>
    public bool RemoveGpuRuntime() => _gpu?.RemoveRuntime() ?? false;
}

/// <summary>What the upscale engines are doing, for Settings and Health.</summary>
/// <param name="OpenVino">OpenVINO's libraries ship for this platform and are beside the app.</param>
/// <param name="Forced"><c>onnxruntime</c> or <c>openvino</c> from <c>MAKI_UPSCALE_ENGINE</c>, else null.</param>
/// <param name="Calibration"><c>idle</c>, <c>due</c> or <c>running</c>.</param>
/// <param name="Fallback">A model OpenVINO would run is on ONNX Runtime because a test run of OpenVINO crashed.</param>
internal sealed record UpscaleEngineStatus(
    bool OpenVino, string? Forced, IReadOnlyList<GpuStatusEntry> Gpus, GpuRuntimeSnapshot? GpuRuntime,
    IReadOnlyList<ModelEngineStatus> Models, string Calibration, bool Fallback);

/// <param name="Measured">Calibration scores in tiles a second by candidate, while the calibration holds.</param>
/// <param name="Waiting">
/// For a GPU-only model the GPU does not take now: <see cref="UpscaleEngines.WaitingChecks"/>,
/// <see cref="UpscaleEngines.WaitingFailed"/> or <see cref="UpscaleEngines.WaitingNoGpu"/>; else null.
/// </param>
internal sealed record ModelEngineStatus(
    UpscaleModelId Model, EngineChoice Choice, IReadOnlyDictionary<string, double>? Measured, string? Waiting = null);
