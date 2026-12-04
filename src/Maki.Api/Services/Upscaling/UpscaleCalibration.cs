using System.Diagnostics;
using System.Globalization;
using Maki.Core.Configuration;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Finds the fastest safe CPU engine for Maki 2x on this machine, in child processes through
/// <see cref="IUpscaleProbe"/>, so the server's own memory and stability are untouched. One background task, started
/// by the first <see cref="Request"/>; never at startup and never while the tier is off.
///
/// <para>
/// A due model runs once the queue has had no foreground work for <see cref="QuietBefore"/> (30 s), no page is
/// running and no foreground page holds a lease (<see cref="BeginForeground"/>: the worker's pages and the Settings
/// speed test, for as long as they run). Quiet is checked again under the lock that starts the child. While it runs it
/// holds a lease of its own: a foreground page kills the child and makes the model due again, so a reader never waits
/// for it. Prepare-ahead waits for it instead (<see cref="HoldsBackground"/>), since background pages would skew the timing.
/// </para>
///
/// <para>
/// Per model: a quick ONNX Runtime sample of a few tiles first, which says how long the sample page takes. Past
/// <see cref="SlowFirstPass"/> every probe of the model runs on the top half of the page, and each child's timeout grows
/// with the work it is given. Then each OpenVINO candidate without a stored probe for this model file gets an untimed
/// safety probe, and a failure removes it. Under the <c>openvino</c> setting that is all. Under <c>auto</c>, two rounds
/// of timed probes follow, the second in reverse order, a candidate's score is the mean of its two, and
/// <see cref="UpscaleEngines.Winner"/> picks. A timeout is never a lasting failure: it is tried again after
/// <see cref="UpscaleEngines.Backoff"/>, and so is the whole model when ONNX Runtime itself could not be measured.
/// </para>
///
/// <para>
/// Every result is bound to the CPU signature read when its child started, and dropped when the CPUs changed by the
/// time it returned. A settings save that changes what the calibration depends on raises a revision: the running child
/// is killed, and an older run can neither store a result nor take a newer request off the queue.
/// </para>
/// </summary>
public sealed class UpscaleCalibration : IDisposable
{
    /// <summary>An ONNX Runtime pass over the sample page past which a model is measured on half of it.</summary>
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
    private readonly List<(UpscaleModelId Id, long Revision)> _due = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;
    private long _loopGeneration;
    private long _revision;
    private CancellationTokenSource? _running;
    private long _lastForeground;
    private int _foreground;
    private bool _holding;
    private int _measuring;

    public UpscaleCalibration(
        IUpscaleProbe probe, UpscaleEngineState state, UpscaleModelCatalog catalog, UpscaleModelStore store, IAppSettings settings,
        UpscaleQueue queue, OpenVinoRuntime runtime, ILogger<UpscaleCalibration> logger)
        : this(probe, state, catalog, id => store.IsReady(id) ? store.PathOf(id) : null, settings, queue, runtime,
            Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable), null, logger)
    {
    }

    /// <param name="topology">
    /// A fresh CPU reading, taken as each child starts and again as it returns; <see cref="CpuTopology.Refresh"/> when null.
    /// </param>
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
        _topology = topology ?? CpuTopology.Refresh;
        _logger = logger;
        _lastForeground = Stopwatch.GetTimestamp();
    }

    /// <summary>How long the queue must have had no foreground work before a model runs.</summary>
    internal TimeSpan QuietBefore { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the quiet wait looks at the queue.</summary>
    internal TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long each timed probe runs passes.</summary>
    internal double TimedSeconds { get; set; } = 2;

    /// <summary>Called when the quiet wait returns, before the settings are read and the child starts. Tests only.</summary>
    internal Action? AfterQuiet { get; set; }

    /// <summary>Models waiting to run, oldest first.</summary>
    internal IReadOnlyList<UpscaleModelId> Due
    {
        get
        {
            lock (_gate)
            {
                return [.. _due.Select(d => d.Id)];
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
                return _holding || _measuring > 0;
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

    /// <summary>The ONNX Runtime tiles the first, quick measurement times at <paramref name="threads"/>.</summary>
    internal static int SampleTiles(int threads) => Math.Max(8, 2 * threads);

    /// <summary>Marks <paramref name="id"/> due. It runs later, in the background, when the server is quiet.</summary>
    public void Request(UpscaleModelId id)
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            if (!_due.Any(d => d.Id == id))
            {
                _due.Add((id, _revision));
            }

            if (_loop is null)
            {
                var generation = ++_loopGeneration;
                _loop = Task.Run(() => LoopAsync(generation));
            }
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
            if (ModelFingerprint.Of(_pathOf(id)) is not { } model)
            {
                continue;
            }

            if (_state.Calibration(id) is not { } entry || !UpscaleEngines.IsValid(entry, options.Threads, model, DateTimeOffset.UtcNow))
            {
                Request(id);
            }
        }
    }

    /// <summary>
    /// Setup saved a CPU result still pending while Maki 2x already has a valid measurement, which nothing runs again:
    /// that measurement settles it.
    /// </summary>
    public async Task SettleSetupAsync(UpscaleOptions options, CancellationToken ct)
    {
        if (options.Enabled && ModelFingerprint.Of(_pathOf(UpscaleModelId.Maki2x)) is { } file
            && _state.Calibration(UpscaleModelId.Maki2x) is { } entry
            && UpscaleEngines.IsValid(entry, options.Threads, file, DateTimeOffset.UtcNow))
        {
            await UpscaleSetup.SettlePendingAsync(_settings, entry, DateTimeOffset.MaxValue, ct);
        }
    }

    /// <summary>
    /// The upscaling settings were saved. Turning the tier off stops a running child and drops every due model; a
    /// change to what the calibration depends on (threads, the CPU engine, the models) stops it and queues the stale
    /// models again under a new revision.
    /// </summary>
    public void SettingsSaved(UpscaleOptions before, UpscaleOptions after)
    {
        if (!after.Enabled)
        {
            Stop();
            return;
        }

        if (before.Threads != after.Threads || before.CpuEngine != after.CpuEngine || !before.Models.SequenceEqual(after.Models))
        {
            Stop();
        }

        RequestIfStale(after);
    }

    /// <summary>Kills a running child, drops every due model, and makes sure nothing an older run measured is stored.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _revision++;
            _due.Clear();
            _ = _running?.CancelAsync();
        }
    }

    /// <summary>A foreground page is starting: stop a running calibration (its child is killed) and start the quiet wait over.</summary>
    public void Preempt()
    {
        lock (_gate)
        {
            _lastForeground = Stopwatch.GetTimestamp();
            _ = _running?.CancelAsync();
        }
    }

    /// <summary>
    /// <see cref="Preempt"/>, and no calibration starts until the lease is disposed and <see cref="QuietBefore"/> has
    /// passed since. For as long as a foreground page (the worker's or the Settings speed test's) runs.
    /// </summary>
    public IDisposable BeginForeground()
    {
        lock (_gate)
        {
            _foreground++;
            _holding = false;
            _lastForeground = Stopwatch.GetTimestamp();
            _ = _running?.CancelAsync();
        }

        return new Lease(this);
    }

    private void EndForeground()
    {
        lock (_gate)
        {
            _foreground--;
            _lastForeground = Stopwatch.GetTimestamp();
        }
    }

    public void Dispose()
    {
        Task? loop;
        CancellationTokenSource? running;
        lock (_gate)
        {
            loop = _loop;
            running = _running;
        }

        _stopping.Cancel();
        try
        {
            running?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }

    private async Task LoopAsync(long generation)
    {
        var stop = _stopping.Token;
        var errors = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                UpscaleModelId model;
                UpscaleOptions options;
                long revision;
                CancellationTokenSource running;
                try
                {
                    lock (_gate)
                    {
                        if (_due.Count == 0)
                        {
                            Exit(generation);
                            return;
                        }
                    }

                    await WaitForQuietAsync(stop);
                    lock (_gate)
                    {
                        revision = _revision;
                    }

                    AfterQuiet?.Invoke();
                    options = await UpscaleOptions.LoadAsync(_settings, stop);
                    lock (_gate)
                    {
                        if (!options.Enabled || _due.Count == 0)
                        {
                            _due.Clear();
                            Exit(generation);
                            return;
                        }

                        // A page, the speed test or a settings save came in while the settings were read: wait again.
                        if (_revision != revision || !QuietNow())
                        {
                            _holding = false;
                            continue;
                        }

                        model = _due[0].Id;
                        running = _running = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (errors++ == 0)
                    {
                        _logger.LogInformation(ex, "Measuring the upscale engines could not start; it tries again");
                    }
                    else
                    {
                        _logger.LogDebug(ex, "Measuring the upscale engines could not start; it tries again");
                    }

                    lock (_gate)
                    {
                        _holding = false;
                    }

                    await Task.Delay(Poll * Math.Min(60, errors), stop);
                    continue;
                }

                errors = 0;
                var measuringFrom = DateTimeOffset.UtcNow;
                try
                {
                    if (await CalibrateAsync(model, options, revision, running.Token))
                    {
                        Done(model, revision);
                        if (model == UpscaleModelId.Maki2x)
                        {
                            await UpscaleSetup.SettlePendingAsync(_settings, _state.Calibration(model), measuringFrom, stop);
                        }
                    }
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    _logger.LogDebug("Measuring the upscale engines for {Model} stopped for a reader's page or a settings change", model);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogInformation(ex, "Measuring the upscale engines for {Model} failed", model);
                    Done(model, revision);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_running == running)
                        {
                            _running = null;
                        }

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
                Exit(generation);
            }
        }
    }

    /// <summary>Under the lock: this loop is ending, so the next <see cref="Request"/> starts a new one.</summary>
    private void Exit(long generation)
    {
        if (_loopGeneration == generation)
        {
            _loop = null;
        }
    }

    /// <summary>The run under <paramref name="revision"/> finished <paramref name="model"/>; a request made since stays.</summary>
    private void Done(UpscaleModelId model, long revision)
    {
        lock (_gate)
        {
            _due.RemoveAll(d => d.Id == model && d.Revision <= revision);
        }
    }

    /// <summary>Returns once <see cref="QuietNow"/>, holding background pages back from when the foreground is quiet.</summary>
    private async Task WaitForQuietAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_gate)
            {
                if (QuietNow())
                {
                    return;
                }
            }

            await Task.Delay(Poll, ct);
        }
    }

    /// <summary>Under the lock: no foreground lease, no reader work for <see cref="QuietBefore"/>, and no page running.</summary>
    private bool QuietNow()
    {
        if (_queue is { HasForegroundWork: true })
        {
            _lastForeground = Stopwatch.GetTimestamp();
        }

        _holding = _measuring == 0 && _foreground == 0 && Stopwatch.GetElapsedTime(_lastForeground) >= QuietBefore;
        return _holding && _queue is not { IsWorking: true };
    }

    /// <summary>
    /// Under the lock, for <see cref="MeasureNowAsync"/>: no foreground lease, no reader work queued or running, no child
    /// left from the background loop, and <paramref name="quiet"/> since the last reader's page.
    /// </summary>
    private bool QuietFor(TimeSpan quiet)
    {
        var waiting = _queue is { HasForegroundWork: true };
        if (waiting)
        {
            _lastForeground = Stopwatch.GetTimestamp();
        }

        return !waiting && _running is null && _foreground == 0 && _queue is not { IsWorking: true }
            && Stopwatch.GetElapsedTime(_lastForeground) >= quiet;
    }

    /// <summary>
    /// Measures <paramref name="model"/> afresh now, for the setup wizard, instead of waiting for the background loop's
    /// quiet spell: the background loop is stopped and starts nothing while this runs. It starts once no reader's page is
    /// waiting or running and the loop's last child has ended. A reader's page still stops it (its child is killed), and
    /// it starts again once the queue has been quiet for <see cref="QuietBefore"/>. The stored calibration and every probe
    /// result stay in force until the new measurement is stored, so a run that is cancelled or fails changes nothing, and
    /// a configuration that crashed is not tried again. A settings save while it runs ends it (<see cref="CalibrationRun.Superseded"/>).
    /// </summary>
    internal async Task<CalibrationRun> MeasureNowAsync(
        UpscaleModelId model, UpscaleOptions options, Action<CalibrationProgress> progress, Action<bool> paused, CancellationToken ct)
    {
        long started;
        lock (_gate)
        {
            started = ++_revision;
            _due.Clear();
            _ = _running?.CancelAsync();
            _measuring++;
        }

        var pageTiles = 0;
        try
        {
            var quiet = TimeSpan.Zero;
            while (true)
            {
                var waited = false;
                CancellationTokenSource running;
                while (true)
                {
                    lock (_gate)
                    {
                        if (_revision != started)
                        {
                            return new CalibrationRun(null, pageTiles, Superseded: true);
                        }

                        // Checked and registered together, so a reader's page that starts now finds the child to stop.
                        if (QuietFor(quiet))
                        {
                            running = _running = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
                            break;
                        }
                    }

                    if (!waited)
                    {
                        paused(true);
                        waited = true;
                    }

                    await Task.Delay(Poll, ct);
                }

                if (waited)
                {
                    paused(false);
                }

                try
                {
                    var done = await CalibrateAsync(model, options, started, running.Token, p =>
                    {
                        if (p.PageTiles > 0)
                        {
                            pageTiles = p.PageTiles;
                        }

                        progress(p);
                    }, force: true);
                    if (done)
                    {
                        return new CalibrationRun(_state.Calibration(model), pageTiles, Superseded: false);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_stopping.IsCancellationRequested)
                {
                    _logger.LogDebug("Measuring the upscale engines for setup paused for a reader's page");
                    quiet = QuietBefore;
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_running == running)
                        {
                            _running = null;
                        }
                    }

                    running.Dispose();
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _measuring--;
            }
        }
    }

    /// <summary>Stores what the run under <paramref name="revision"/> found, unless a settings save came since. Under the lock.</summary>
    private bool Publish(long revision, Func<bool> write)
    {
        lock (_gate)
        {
            return _revision == revision && write();
        }
    }

    /// <returns>False when the model must run again: the CPUs changed under it, or a newer revision took over.</returns>
    /// <param name="force">Measure again even when a valid calibration is stored (setup's own run).</param>
    private async Task<bool> CalibrateAsync(
        UpscaleModelId model, UpscaleOptions options, long revision, CancellationToken ct, Action<CalibrationProgress>? progress = null,
        bool force = false)
    {
        var mode = UpscaleEngines.Mode(_variable, options.CpuEngine);
        if (mode == UpscaleOptions.OnnxRuntimeEngine || !UpscaleEngines.SuitsOpenVino(model)
            || !UpscaleEngines.OpenVinoAvailable(_runtime, _variable)
            || !_catalog.TryGet(model, out var info) || _pathOf(model) is not { } path || ModelFingerprint.Of(path) is not { } file)
        {
            return true;
        }

        var threads = options.Threads;
        var topology = _topology();
        var cpu = topology.Signature;
        var candidates = UpscaleEngines.OpenVinoCandidates(info, threads, topology).Reverse().ToList();
        var known = candidates.All(c => UpscaleEngines.Applies(_state.Probe(UpscaleEngines.ProbeKey(model, c)), file, DateTimeOffset.UtcNow) is not null);
        var scored = _state.Calibration(model) is { } existing
            && UpscaleEngines.IsValid(existing, threads, file, DateTimeOffset.UtcNow)
            && (existing.RetryAfter is not null
                || (known && mode == UpscaleOptions.Auto
                    && candidates.All(c => existing.TilesPerSecond.ContainsKey(UpscaleEngines.CandidateKey(c))
                        || UpscaleEngines.Applies(_state.Probe(UpscaleEngines.ProbeKey(model, c)), file, DateTimeOffset.UtcNow) is { Ok: false })));
        if (!force && scored)
        {
            return true;
        }

        if (known && mode == UpscaleOptions.OpenVinoEngine)
        {
            return true;
        }

        var clock = Stopwatch.StartNew();

        // A few tiles on ONNX Runtime say how long the page takes, which sizes every probe after them.
        progress?.Invoke(new CalibrationProgress(UpscaleEngines.OrtKey, CalibrationProgress.Run));
        var sample = await RunAsync(info, path, EngineChoice.OnnxRuntime, threads, 0, half: false, expected: 0, ct,
            sampleTiles: SampleTiles(threads));
        if (!SameCpu(cpu))
        {
            return false;
        }

        if (!sample.Passed)
        {
            return OrtFailed(model, threads, file, half: false, sample, revision, cpu, ct);
        }

        var pageSeconds = sample.Output!.SecondsPerTile * sample.Output.PageTiles;
        if (sample.Output.SecondsPerTile > 0)
        {
            progress?.Invoke(new CalibrationProgress(UpscaleEngines.OrtKey, CalibrationProgress.Score, 1 / sample.Output.SecondsPerTile,
                sample.Output.PageTiles));
        }

        var half = pageSeconds > SlowFirstPass.TotalSeconds;
        var expected = half ? pageSeconds / 2 : pageSeconds;

        var alive = new List<EngineChoice>();
        foreach (var candidate in candidates)
        {
            var key = UpscaleEngines.ProbeKey(model, candidate);
            if (UpscaleEngines.Applies(_state.Probe(key), file, DateTimeOffset.UtcNow) is not { } entry)
            {
                progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Run));
                var result = await RunAsync(info, path, candidate, threads, 0, half, expected, ct);
                if (Store(key, result, file, revision, cpu) is not { } stored)
                {
                    ct.ThrowIfCancellationRequested();
                    return false;
                }

                entry = stored;
                _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key,
                    result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
            }

            if (entry.Ok)
            {
                alive.Add(candidate);
            }
            else
            {
                progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Fail));
            }
        }

        if (mode == UpscaleOptions.OpenVinoEngine)
        {
            return true;
        }

        if (alive.Count == 0)
        {
            var onOrt = new UpscaleCalibrationEntry(threads, file, UpscaleEngines.OrtKey, new Dictionary<string, double>(),
                DateTimeOffset.UtcNow, half);
            if (!Publish(revision, () => _state.SetCalibration(model, onOrt, cpu)))
            {
                ct.ThrowIfCancellationRequested();
                return false;
            }

            _logger.LogInformation("Upscale model {Model} runs on ONNX Runtime: no OpenVINO configuration passed its test", model);
            return true;
        }

        List<EngineChoice> order = [EngineChoice.OnnxRuntime, .. alive];
        var rounds = new Dictionary<string, List<double>>();
        for (var round = 0; round < 2; round++)
        {
            foreach (var candidate in round == 0 ? order : Enumerable.Reverse(order))
            {
                var ort = candidate.Kind == UpscaleEngineKind.OnnxCpu;
                if (!ort && !alive.Contains(candidate))
                {
                    continue;
                }

                progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Run));
                var result = await RunAsync(info, path, candidate, threads, TimedSeconds, half, expected, ct);
                if (!SameCpu(cpu))
                {
                    return false;
                }

                if (!result.Passed)
                {
                    if (ort)
                    {
                        return OrtFailed(model, threads, file, half, result, revision, cpu, ct);
                    }

                    if (Store(UpscaleEngines.ProbeKey(model, candidate), result, file, revision, cpu) is null)
                    {
                        ct.ThrowIfCancellationRequested();
                        return false;
                    }

                    alive.Remove(candidate);
                    rounds.Remove(UpscaleEngines.CandidateKey(candidate));
                    progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Fail));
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
                progress?.Invoke(new CalibrationProgress(key, CalibrationProgress.Score, scores.Average()));
            }
        }

        var means = rounds.Where(r => r.Value.Count == 2).ToDictionary(r => r.Key, r => Math.Round(r.Value.Average(), 2));
        var winner = UpscaleEngines.Winner(means);
        var calibration = new UpscaleCalibrationEntry(threads, file, winner, means, DateTimeOffset.UtcNow, half);
        if (!Publish(revision, () => _state.SetCalibration(model, calibration, cpu)))
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }

        _logger.LogInformation(
            "Measured the upscale engines for {Model} at {Threads} threads in {Seconds:F0} s{Half}: {Scores} tiles a second; {Winner} is used",
            model, threads, clock.Elapsed.TotalSeconds, half ? " on half the sample page" : "",
            string.Join(", ", means.Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Key} {m.Value:F1}"))), winner);
        return true;
    }

    /// <summary>
    /// ONNX Runtime itself could not be measured. The model stays on it, and the entry says so until a back-off runs
    /// out, so the calibration does not start again after every quiet spell.
    /// </summary>
    private bool OrtFailed(
        UpscaleModelId model, int threads, string file, bool half, UpscaleProbeResult result, long revision, string cpu,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var attempts = (_state.Calibration(model) is { RetryAfter: not null } last && last.Threads == threads && last.Model == file
            ? last.Attempts
            : 0) + 1;
        var retry = now + UpscaleEngines.Backoff(attempts);
        var entry = new UpscaleCalibrationEntry(threads, file, UpscaleEngines.OrtKey, new Dictionary<string, double>(), now, half,
            retry, attempts);
        if (!Publish(revision, () => _state.SetCalibration(model, entry, cpu)))
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }

        _logger.LogInformation(
            "Could not measure upscale model {Model} on ONNX Runtime ({Reason}: {Detail}); it stays there and is measured again after {Retry:u}",
            model, result.Reason, result.Detail, retry);
        return true;
    }

    /// <summary>
    /// Stores a probe's result for this model file and these CPUs. A timeout is not lasting: it is unknown again after
    /// a back-off. Null when it was dropped (the CPUs changed, or a newer revision took over).
    /// </summary>
    private UpscaleProbeEntry? Store(string key, UpscaleProbeResult result, string file, long revision, string cpu)
    {
        var now = DateTimeOffset.UtcNow;
        UpscaleProbeEntry entry;
        if (result.Reason == UpscaleProbe.TimedOut)
        {
            var attempts = (_state.Probe(key) is { Reason: UpscaleProbe.TimedOut } last && last.Model == file ? last.Attempts : 0) + 1;
            entry = new UpscaleProbeEntry(false, now, UpscaleProbe.TimedOut, result.Detail, file, now + UpscaleEngines.Backoff(attempts),
                attempts);
        }
        else
        {
            entry = new UpscaleProbeEntry(result.Passed, now, result.Reason, result.Passed ? null : result.Detail, file);
        }

        return Publish(revision, () => _state.SetProbe(key, entry, result.Output?.OpenVino, cpu)) ? entry : null;
    }

    /// <summary>A fresh CPU reading still gives <paramref name="cpu"/>; it also brings the state's reading up to date.</summary>
    private bool SameCpu(string cpu) => _topology().Signature == cpu;

    private async Task<UpscaleProbeResult> RunAsync(
        UpscaleModelInfo info, string path, EngineChoice choice, int threads, double seconds, bool half, double expected,
        CancellationToken ct, int sampleTiles = 0)
    {
        var openVino = choice.Kind == UpscaleEngineKind.OpenVinoCpu;
        var cacheDir = openVino ? _runtime.ResolveCacheDir("cpu", OpenVinoRuntime.CpuHostKey()) : null;
        var result = await _probe.RunAsync(new UpscaleProbeRequest(
            openVino ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine,
            info.Id.Value, path, threads, choice.TileSize,
            // ONNX Runtime is timed as the server runs it, on today's plan.
            Square: choice.SquareContext, Streams: choice.Streams, Pinned: choice.Pinned, InFlight: choice.InFlight,
            Seconds: seconds, Half: half, OpenVinoFolder: openVino ? _runtime.Folder : null, SampleTiles: sampleTiles,
            ExpectedSeconds: Math.Round(expected, 2), InferenceThreads: choice.InferenceThreads, CacheDir: cacheDir), ct);
        // The CPUs as the child ends, so a change while it ran is seen before its result is stored.
        _topology();
        return result;
    }

    private sealed class Lease(UpscaleCalibration owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndForeground();
            }
        }
    }
}

/// <summary>One step of a calibration, for the setup wizard's rows.</summary>
/// <param name="Candidate"><see cref="UpscaleEngines.OrtKey"/> or an OpenVINO candidate key such as <c>ovcpu|s8|pin</c>.</param>
/// <param name="State"><see cref="Run"/>, <see cref="Score"/> or <see cref="Fail"/>.</param>
/// <param name="TilesPerSecond">The candidate's score so far, with <see cref="Score"/>.</param>
/// <param name="PageTiles">The sample page's tiles, with ONNX Runtime's first score.</param>
internal sealed record CalibrationProgress(string Candidate, string State, double? TilesPerSecond = null, int PageTiles = 0)
{
    public const string Run = "run";
    public const string Score = "score";
    public const string Fail = "fail";
}

/// <summary>What setup's measurement found.</summary>
/// <param name="Entry">The calibration stored now; null when nothing was stored (the <c>openvino</c> mode only probes).</param>
/// <param name="PageTiles">The sample page's tiles on ONNX Runtime's plan, 0 when not measured.</param>
/// <param name="Superseded">A settings save came while it ran, so it ended without storing anything.</param>
internal sealed record CalibrationRun(UpscaleCalibrationEntry? Entry, int PageTiles, bool Superseded);
