using System.Diagnostics;
using System.Globalization;
using Maki.Core.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Finds the fastest safe CPU engine for Maki 2x and HQ on this machine, in child processes through
/// <see cref="IUpscaleProbe"/>, so the server's own memory and stability are untouched. One background task, started
/// by the first <see cref="Request"/>; never at startup and never while the tier is off.
///
/// <para>
/// A due model runs once the queue has had no foreground work for <see cref="QuietBefore"/> (30 s) and no page is
/// running. While it runs it holds a lease: a foreground page calls <see cref="Preempt"/>, which kills the child and
/// makes the model due again, so a reader never waits for it. Prepare-ahead waits for it instead
/// (<see cref="HoldsBackground"/>), since background pages would skew the timing.
/// </para>
///
/// <para>
/// Per model: each OpenVINO candidate without a stored probe gets an untimed safety probe, and a failure removes it.
/// Under the <c>openvino</c> setting that is all. Under <c>auto</c>, two rounds of timed probes follow, the second
/// in reverse order, a candidate's score is the mean of its two, and <see cref="UpscaleEngines.Winner"/> picks.
/// If ONNX Runtime's first pass over the sample page takes more than 20 s, every candidate of that model runs on the
/// top half of it instead.
/// </para>
/// </summary>
public sealed class UpscaleCalibration : IDisposable
{
    /// <summary>The ONNX Runtime first pass past which a model is measured on half the sample page.</summary>
    internal static readonly TimeSpan SlowFirstPass = TimeSpan.FromSeconds(20);

    private readonly IUpscaleProbe _probe;
    private readonly UpscaleEngineState _state;
    private readonly UpscaleModelCatalog _catalog;
    private readonly Func<UpscaleModelId, string?> _pathOf;
    private readonly IAppSettings _settings;
    private readonly UpscaleQueue? _queue;
    private readonly OpenVinoRuntime _runtime;
    private readonly Func<CpuTopology.Snapshot> _topology;
    private readonly string? _variable;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<UpscaleModelId> _due = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;
    private CancellationTokenSource? _running;
    private long _lastForeground;
    private bool _holding;

    public UpscaleCalibration(
        IUpscaleProbe probe, UpscaleEngineState state, UpscaleModelCatalog catalog, UpscaleModelStore store, IAppSettings settings,
        UpscaleQueue queue, OpenVinoRuntime runtime, ILogger<UpscaleCalibration> logger)
        : this(probe, state, catalog, id => store.IsReady(id) ? store.PathOf(id) : null, settings, queue, runtime,
            Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable), null, logger)
    {
    }

    internal UpscaleCalibration(
        IUpscaleProbe probe, UpscaleEngineState state, UpscaleModelCatalog catalog, Func<UpscaleModelId, string?> pathOf,
        IAppSettings settings, UpscaleQueue? queue, OpenVinoRuntime runtime, string? engineVariable,
        Func<CpuTopology.Snapshot>? topology, ILogger logger)
    {
        _probe = probe;
        _state = state;
        _catalog = catalog;
        _pathOf = pathOf;
        _settings = settings;
        _queue = queue;
        _runtime = runtime;
        _variable = UpscaleEngines.ParseVariable(engineVariable);
        _topology = topology ?? (static () => CpuTopology.Current);
        _logger = logger;
        _lastForeground = Stopwatch.GetTimestamp();
    }

    /// <summary>How long the queue must have had no foreground work before a model runs.</summary>
    internal TimeSpan QuietBefore { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the quiet wait looks at the queue.</summary>
    internal TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long each timed probe runs passes.</summary>
    internal double TimedSeconds { get; set; } = 2;

    /// <summary>Models waiting to run, oldest first.</summary>
    internal IReadOnlyList<UpscaleModelId> Due
    {
        get
        {
            lock (_gate)
            {
                return [.. _due];
            }
        }
    }

    /// <summary>The background task, or a completed one. Tests only.</summary>
    internal Task Loop
    {
        get
        {
            lock (_gate)
            {
                return _loop ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>A calibration is about to run or running: prepare-ahead pages wait.</summary>
    public bool HoldsBackground
    {
        get
        {
            lock (_gate)
            {
                return _holding;
            }
        }
    }

    /// <summary>A child is running for a model now.</summary>
    public bool Running
    {
        get
        {
            lock (_gate)
            {
                return _running is not null;
            }
        }
    }

    /// <summary>Marks <paramref name="id"/> due. It runs later, in the background, when the server is quiet.</summary>
    public void Request(UpscaleModelId id)
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            if (!_due.Contains(id))
            {
                _due.Add(id);
            }

            _loop ??= Task.Run(LoopAsync);
        }
    }

    /// <summary>
    /// Requests every model in <paramref name="options"/> that the <c>auto</c> engine would measure and that has no
    /// calibration valid for its threads and file. For a settings save with the tier on.
    /// </summary>
    public void RequestIfStale(UpscaleOptions options)
    {
        if (!options.Enabled || !UpscaleEngines.OpenVinoAvailable(_runtime, _variable)
            || UpscaleEngines.Mode(_variable, options.CpuEngine) != UpscaleOptions.Auto)
        {
            return;
        }

        foreach (var id in options.Models.Where(UpscaleEngines.SuitsOpenVino))
        {
            if (_pathOf(id) is not { } path)
            {
                continue;
            }

            if (_state.Calibration(id) is not { } entry || !UpscaleEngines.IsValid(entry, options.Threads, UpscaleEngines.LengthOf(path)))
            {
                Request(id);
            }
        }
    }

    /// <summary>A foreground page is starting: stop a running calibration (its child is killed) and start the quiet wait over.</summary>
    public void Preempt()
    {
        lock (_gate)
        {
            _lastForeground = Stopwatch.GetTimestamp();
            _running?.Cancel();
        }
    }

    public void Dispose()
    {
        Task? loop;
        lock (_gate)
        {
            _stopping.Cancel();
            _running?.Cancel();
            loop = _loop;
        }

        try
        {
            loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }

    private async Task LoopAsync()
    {
        var stop = _stopping.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (_due.Count == 0)
                    {
                        _loop = null;
                        return;
                    }
                }

                await WaitForQuietAsync(stop);
                var options = await UpscaleOptions.LoadAsync(_settings, stop);
                UpscaleModelId model;
                CancellationTokenSource running;
                lock (_gate)
                {
                    if (!options.Enabled || _due.Count == 0)
                    {
                        _due.Clear();
                        _holding = false;
                        _loop = null;
                        return;
                    }

                    model = _due[0];
                    running = _running = CancellationTokenSource.CreateLinkedTokenSource(stop);
                }

                try
                {
                    await CalibrateAsync(model, options, running.Token);
                    Done(model);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    _logger.LogDebug("Measuring the upscale engines for {Model} stopped for a reader's page; it runs again later", model);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogInformation(ex, "Measuring the upscale engines for {Model} failed", model);
                    Done(model);
                }
                finally
                {
                    lock (_gate)
                    {
                        _running = null;
                        _holding = false;
                    }

                    running.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _holding = false;
                if (stop.IsCancellationRequested)
                {
                    _loop = null;
                }
            }
        }
    }

    private void Done(UpscaleModelId model)
    {
        lock (_gate)
        {
            _due.Remove(model);
        }
    }

    /// <summary>Returns once nothing ran in the foreground for <see cref="QuietBefore"/> and no page is running, holding background pages back from then.</summary>
    private async Task WaitForQuietAsync(CancellationToken ct)
    {
        while (true)
        {
            if (_queue is { HasForegroundWork: true })
            {
                lock (_gate)
                {
                    _lastForeground = Stopwatch.GetTimestamp();
                }
            }

            lock (_gate)
            {
                _holding = Stopwatch.GetElapsedTime(_lastForeground) >= QuietBefore;
                if (_holding && _queue is not { IsWorking: true })
                {
                    return;
                }
            }

            await Task.Delay(Poll, ct);
        }
    }

    private async Task CalibrateAsync(UpscaleModelId model, UpscaleOptions options, CancellationToken ct)
    {
        var mode = UpscaleEngines.Mode(_variable, options.CpuEngine);
        if (mode == UpscaleOptions.OnnxRuntimeEngine || !UpscaleEngines.SuitsOpenVino(model)
            || !UpscaleEngines.OpenVinoAvailable(_runtime, _variable)
            || !_catalog.TryGet(model, out var info) || _pathOf(model) is not { } path)
        {
            return;
        }

        var clock = Stopwatch.StartNew();
        var threads = options.Threads;
        var openVino = UpscaleEngines.OpenVinoCandidates(info, threads, _topology()).Reverse().ToList();
        var alive = new List<EngineChoice>();
        foreach (var candidate in openVino)
        {
            var key = UpscaleEngines.ProbeKey(model, candidate);
            if (_state.Probe(key) is not { } entry)
            {
                var result = await RunAsync(info, path, candidate, threads, 0, half: false, ct);
                entry = Store(key, result);
                _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key,
                    result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
            }

            if (entry.Ok)
            {
                alive.Add(candidate);
            }
        }

        if (mode == UpscaleOptions.OpenVinoEngine)
        {
            return;
        }

        var length = UpscaleEngines.LengthOf(path) ?? 0;
        if (alive.Count == 0)
        {
            _state.SetCalibration(model, new UpscaleCalibrationEntry(threads, length, UpscaleEngines.OrtKey,
                new Dictionary<string, double>(), DateTimeOffset.UtcNow));
            _logger.LogInformation("Upscale model {Model} runs on ONNX Runtime: no OpenVINO configuration passed its test", model);
            return;
        }

        List<EngineChoice> order = [EngineChoice.OnnxRuntime, .. alive];
        var rounds = new Dictionary<string, List<double>>();
        var half = false;
        for (var round = 0; round < 2; round++)
        {
            foreach (var candidate in round == 0 ? order : Enumerable.Reverse(order))
            {
                var ort = candidate.Kind == UpscaleEngineKind.OnnxCpu;
                if (!ort && !alive.Contains(candidate))
                {
                    continue;
                }

                var result = await RunAsync(info, path, candidate, threads, TimedSeconds, half, ct);
                if (round == 0 && ort && !half && result is { Passed: true, Output: { } first }
                    && first.FirstPassSeconds > SlowFirstPass.TotalSeconds)
                {
                    half = true;
                    result = await RunAsync(info, path, candidate, threads, TimedSeconds, half, ct);
                }

                if (!result.Passed)
                {
                    if (ort)
                    {
                        _logger.LogInformation("Could not measure upscale model {Model} on ONNX Runtime ({Reason}: {Detail}); it stays there",
                            model, result.Reason, result.Detail);
                        return;
                    }

                    Store(UpscaleEngines.ProbeKey(model, candidate), result);
                    alive.Remove(candidate);
                    rounds.Remove(UpscaleEngines.CandidateKey(candidate));
                    _logger.LogInformation("Upscale engine {Key} failed while being measured: {Reason} ({Detail})",
                        UpscaleEngines.ProbeKey(model, candidate), result.Reason, result.Detail);
                    continue;
                }

                var key = UpscaleEngines.CandidateKey(candidate);
                if (!rounds.TryGetValue(key, out var scores))
                {
                    rounds[key] = scores = [];
                }

                scores.Add(result.Output!.TilesPerSecond);
            }
        }

        var means = rounds.Where(r => r.Value.Count == 2).ToDictionary(r => r.Key, r => Math.Round(r.Value.Average(), 2));
        var winner = UpscaleEngines.Winner(means);
        _state.SetCalibration(model, new UpscaleCalibrationEntry(threads, length, winner, means, DateTimeOffset.UtcNow, half));
        _logger.LogInformation(
            "Measured the upscale engines for {Model} at {Threads} threads in {Seconds:F0} s{Half}: {Scores} tiles a second; {Winner} is used",
            model, threads, clock.Elapsed.TotalSeconds, half ? " on half the sample page" : "",
            string.Join(", ", means.Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Key} {m.Value:F1}"))), winner);
    }

    private UpscaleProbeEntry Store(string key, UpscaleProbeResult result)
    {
        var entry = new UpscaleProbeEntry(result.Passed, DateTimeOffset.UtcNow, result.Reason, result.Passed ? null : result.Detail);
        _state.SetProbe(key, entry, result.Output?.OpenVino);
        return entry;
    }

    private Task<UpscaleProbeResult> RunAsync(
        UpscaleModelInfo info, string path, EngineChoice choice, int threads, double seconds, bool half, CancellationToken ct)
    {
        var openVino = choice.Kind == UpscaleEngineKind.OpenVinoCpu;
        return _probe.RunAsync(new UpscaleProbeRequest(
            openVino ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine,
            info.Id.Value, path, threads, choice.TileSize,
            // ONNX Runtime is timed as the server runs it, on today's plan.
            Square: choice.SquareContext, Streams: choice.Streams, Pinned: choice.Pinned, InFlight: choice.InFlight,
            Seconds: seconds, Half: half, OpenVinoFolder: openVino ? _runtime.Folder : null), ct);
    }
}
