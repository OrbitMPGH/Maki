using System.Collections.Concurrent;
using System.Globalization;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Which engine a page runs on. Maki 2x and HQ may run on OpenVINO's CPU engine where <c>openvino/</c> is beside the app;
/// everything else, and every case below that is not settled yet, runs on ONNX Runtime. <see cref="Choose"/> never waits
/// for a probe: what is unknown is scheduled on <see cref="UpscaleCalibration"/> and the page takes ONNX Runtime now.
///
/// <list type="bullet">
/// <item><c>onnxruntime</c> (the <c>cpuengine</c> setting or <c>MAKI_UPSCALE_ENGINE</c>, which wins) never loads OpenVINO.</item>
/// <item><c>openvino</c> takes the first of pinned (only with the whole machine) and unpinned whose probe passed.</item>
/// <item><c>auto</c> takes the calibration's winner while it is valid for the threads and the model file.</item>
/// </list>
///
/// No OpenVINO configuration loads in the server before a child process ran it (<see cref="UpscaleProbe"/>). One that
/// throws in the server anyway is marked <see cref="UpscaleEngineState.FailedAtRuntime"/> and skipped from then on, and
/// the tripwire marks one the server died on.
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
    private readonly UpscaleEngineState? _state;
    private readonly UpscaleCalibration? _calibration;
    private readonly Func<UpscaleModelInfo, long?> _modelLength;
    private readonly ConcurrentDictionary<string, bool> _confirmed = new();
    private readonly ConcurrentDictionary<string, bool> _failed = new();

    public UpscaleEngines(
        OpenVinoRuntime runtime, UpscaleEngineState state, UpscaleCalibration calibration, UpscaleModelStore store,
        ILogger<UpscaleEngines> logger)
        : this(runtime, logger, Environment.GetEnvironmentVariable(EngineVariable), null, state, calibration,
            info => LengthOf(store.PathOf(info.Id)))
    {
    }

    /// <param name="engine">The <see cref="EngineVariable"/> value.</param>
    /// <param name="state">Null turns probing off: OpenVINO configurations are trusted unprobed and nothing is stored. Tests only.</param>
    internal UpscaleEngines(
        OpenVinoRuntime runtime, ILogger<UpscaleEngines> logger, string? engine, Func<CpuTopology.Snapshot>? topology = null,
        UpscaleEngineState? state = null, UpscaleCalibration? calibration = null, Func<UpscaleModelInfo, long?>? modelLength = null)
    {
        _runtime = runtime;
        _logger = logger;
        _variable = ParseVariable(engine);
        _topology = topology ?? (static () => CpuTopology.Current);
        _state = state;
        _calibration = calibration;
        _modelLength = modelLength ?? (static _ => null);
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

    internal static long? LengthOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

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
    /// ONNX Runtime. Between OpenVINO candidates the higher wins outright.
    /// </summary>
    internal static string Winner(IReadOnlyDictionary<string, double> scores)
    {
        var ort = scores.GetValueOrDefault(OrtKey);
        var best = scores.Where(s => s.Key != OrtKey).OrderByDescending(s => s.Value).Select(s => (KeyValuePair<string, double>?)s)
            .FirstOrDefault();
        return best is { } b && b.Value > 0 && b.Value >= ort * 1.05 ? b.Key : OrtKey;
    }

    internal EngineChoice Choose(UpscaleModelInfo info, int threads, string? cpuEngine = null)
    {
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

        if (mode == UpscaleOptions.OpenVinoEngine)
        {
            var unknown = false;
            foreach (var candidate in candidates)
            {
                var probe = _state.Probe(ProbeKey(info.Id, candidate));
                if (probe is { Ok: true })
                {
                    return candidate;
                }

                unknown |= probe is null;
            }

            if (unknown)
            {
                _calibration?.Request(info.Id);
            }

            return EngineChoice.OnnxRuntime;
        }

        if (Calibrated(info, threads, candidates) is { } winner)
        {
            return winner;
        }

        _calibration?.Request(info.Id);
        return EngineChoice.OnnxRuntime;
    }

    /// <summary>
    /// The calibration's winner among <paramref name="candidates"/>, or null when this model has no calibration valid
    /// for these threads and this model file. A winner that failed since gives way to the next best.
    /// </summary>
    private EngineChoice? Calibrated(UpscaleModelInfo info, int threads, IReadOnlyList<EngineChoice> candidates)
    {
        if (_state!.Calibration(info.Id) is not { } entry || !IsValid(entry, threads, _modelLength(info)))
        {
            return null;
        }

        var byKey = candidates.ToDictionary(CandidateKey);
        var scores = entry.TilesPerSecond
            .Where(s => s.Key == OrtKey || (byKey.TryGetValue(s.Key, out var c) && _state.Probe(ProbeKey(info.Id, c)) is not { Ok: false }))
            .ToDictionary(s => s.Key, s => s.Value);
        var winner = scores.Count == 0 ? entry.Winner : Winner(scores);
        return winner == OrtKey ? EngineChoice.OnnxRuntime : byKey.GetValueOrDefault(winner) ?? EngineChoice.OnnxRuntime;
    }

    internal static bool IsValid(UpscaleCalibrationEntry entry, int threads, long? modelLength) =>
        entry.Threads == threads && (modelLength is null || entry.ModelLength == modelLength);

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path)
    {
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu)
        {
            throw new InvalidOperationException($"No loader for the {choice.Kind} engine.");
        }

        return OpenVinoTileModel.Load(_runtime, path, info, choice, _logger);
    }

    /// <summary>
    /// The tripwire, before the server loads <paramref name="choice"/>: until a page completes on it in this process,
    /// the state file says it is loading, so a restart after a native crash finds the entry and marks it.
    /// </summary>
    internal void Loading(UpscaleModelInfo info, EngineChoice choice)
    {
        if (choice.Kind == UpscaleEngineKind.OpenVinoCpu && _state is not null && !_confirmed.ContainsKey(ProbeKey(info.Id, choice)))
        {
            _state.BeginLoading(ProbeKey(info.Id, choice));
        }
    }

    /// <summary>A page finished on <paramref name="choice"/>: the first one in this process clears the tripwire.</summary>
    internal void PageDone(UpscaleModelInfo info, EngineChoice choice)
    {
        if (choice.Kind == UpscaleEngineKind.OpenVinoCpu && _state is not null && _confirmed.TryAdd(ProbeKey(info.Id, choice), true))
        {
            _state.EndLoading(ProbeKey(info.Id, choice));
        }
    }

    /// <summary>
    /// Whether <paramref name="error"/> while loading or running <paramref name="choice"/> was OpenVINO's. If so the
    /// configuration is marked failed, logged once, and the next <see cref="Choose"/> skips it.
    /// </summary>
    internal bool Failed(UpscaleModelInfo info, EngineChoice choice, Exception error)
    {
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

        _state?.SetProbe(key, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.FailedAtRuntime, error.Message));
        _state?.EndLoading(key);
        return true;
    }

    /// <summary>A foreground page is starting: a running calibration stops and is due again.</summary>
    internal void ForegroundPage() => _calibration?.Preempt();

    /// <summary>Frees OpenVINO's core once no model holds it.</summary>
    internal void ReleaseCoreIfUnused() => _runtime.ReleaseCoreIfUnused();
}
