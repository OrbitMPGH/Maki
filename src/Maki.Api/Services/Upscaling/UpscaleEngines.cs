using System.Collections.Concurrent;
using System.Globalization;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Which engine a page runs on. First the GPU (<see cref="UpscaleGpu"/>: every model, on an Intel GPU whose runtime,
/// device, model and page shape a child process has checked). Then Maki 2x and HQ may run on OpenVINO's CPU engine where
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
    internal static bool SuitsOpenVino(UpscaleModelId id) => id == UpscaleModelId.Maki2x || id == UpscaleModelId.Maki2xHq;

    /// <summary>One probe's key: engine, model, streams and pinning, such as <c>ovcpu|maki-2x|s8|pin</c>.</summary>
    internal static string ProbeKey(UpscaleModelId id, EngineChoice choice) =>
        string.Create(CultureInfo.InvariantCulture, $"ovcpu|{id.Value}|s{choice.Streams}|{(choice.Pinned ? "pin" : "nopin")}");

    /// <summary>A calibration candidate's key: <see cref="OrtKey"/>, or <c>ovcpu|s8|pin</c> and <c>ovcpu|s8|nopin</c>.</summary>
    internal static string CandidateKey(EngineChoice choice) => choice.Kind == UpscaleEngineKind.OnnxCpu
        ? OrtKey
        : string.Create(CultureInfo.InvariantCulture, $"ovcpu|s{choice.Streams}|{(choice.Pinned ? "pin" : "nopin")}");

    /// <summary>
    /// The square plan (one 120 x 120 compile per model) with one single-threaded stream per worker:
    /// <c>min(threads, physical cores, MaxWorkers)</c>.
    /// </summary>
    internal static EngineChoice OpenVinoCpu(UpscaleModelInfo info, int threads, int physicalCores, bool pinned)
    {
        var tile = UpscaleTiling.Plan(UpscaleTiling.TileSize, UpscaleTiling.TileSize, multiple: 4, square: true)[0];
        var streams = Math.Max(1, Math.Min(threads, Math.Min(physicalCores, OnnxPageUpscaler.MaxWorkers(tile, info, openVino: true))));
        return new EngineChoice(UpscaleEngineKind.OpenVinoCpu, "CPU", UpscaleTiling.TileSize, SquareContext: true, InFlight: 0,
            Streams: streams, Pinned: pinned);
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
    internal EngineChoice Choose(UpscaleModelInfo info, int threads, string? cpuEngine = null, GpuPage? page = null)
    {
        if (page is not null && _gpu?.Choose(info, threads, page) is { } onGpu)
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
            if (unknown && calibration?.RetryAfter is null)
            {
                _calibration?.Request(info.Id);
            }

            return EngineChoice.OnnxRuntime;
        }

        if (calibration is null)
        {
            _calibration?.Request(info.Id);
            return EngineChoice.OnnxRuntime;
        }

        var byKey = candidates.ToDictionary(CandidateKey);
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
}
