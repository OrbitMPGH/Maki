namespace Maki.Api.Services.Upscaling;

public sealed class UpscaleCalibration : IDisposable {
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
            Environment.GetEnvironmentVariable(UpscaleEngines.EngineVariable), null, logger) { }
    internal UpscaleCalibration(
        IUpscaleProbe probe, UpscaleEngineState state, UpscaleModelCatalog catalog, Func<UpscaleModelId, string?> pathOf,
        IAppSettings settings, UpscaleQueue? queue, OpenVinoRuntime runtime, string? engineVariable,
        Func<CpuTopology.Snapshot>? topology, ILogger logger) {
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

    internal TimeSpan QuietBefore { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);
    internal double TimedSeconds { get; set; } = 2;
    internal Action? AfterQuiet { get; set; }
    internal IReadOnlyList<UpscaleModelId> Due {
        get {
            lock (_gate) return [.. _due.Select(d => d.Id)];
        }
    }

    internal Task Loop {
        get {
            lock (_gate) return _loop ?? Task.CompletedTask;
        }
    }

    public bool HoldsBackground {
        get {
            lock (_gate) return _holding || _measuring > 0;
        }
    }

    public bool Running {
        get {
            lock (_gate) return _running is not null;
        }
    }

    internal static int SampleTiles(int threads) => Math.Max(8, 2 * threads);
    public void Request(UpscaleModelId id) {
        lock (_gate) {
            if (_stopping.IsCancellationRequested) return;
            if (!_due.Any(d => d.Id == id)) _due.Add((id, _revision));
            if (_loop is null) {
                var generation = ++_loopGeneration;
                _loop = Task.Run(() => LoopAsync(generation));
            }
        }
    }

    public void RequestIfStale(UpscaleOptions options) {
        if (!options.Enabled || !UpscaleEngines.OpenVinoAvailable(_runtime, _variable)
            || UpscaleEngines.Mode(_variable, options.CpuEngine) != UpscaleOptions.Auto)
            return;
        foreach (var id in options.Models.Where(UpscaleEngines.SuitsOpenVino)) {
            if (ModelFingerprint.Of(_pathOf(id)) is not { } model) continue;
            if (_state.Calibration(id) is not { } entry || !UpscaleEngines.IsValid(entry, options.Threads, model, DateTimeOffset.UtcNow))
                Request(id);
        }
    }

    public async Task SettleSetupAsync(UpscaleOptions options, CancellationToken ct) {
        if (options.Enabled && ModelFingerprint.Of(_pathOf(UpscaleModelId.Maki2x)) is { } file
            && _state.Calibration(UpscaleModelId.Maki2x) is { } entry
            && UpscaleEngines.IsValid(entry, options.Threads, file, DateTimeOffset.UtcNow))
            await UpscaleSetup.SettlePendingAsync(_settings, entry, DateTimeOffset.MaxValue, ct);
    }

    public void SettingsSaved(UpscaleOptions before, UpscaleOptions after) {
        if (!after.Enabled) {
            Stop();
            return;
        }
        if (before.Threads != after.Threads || before.CpuEngine != after.CpuEngine || !before.Models.SequenceEqual(after.Models))
            Stop();
        RequestIfStale(after);
    }

    public void Stop() {
        lock (_gate) {
            _revision++;
            _due.Clear();
            _ = _running?.CancelAsync();
        }
    }

    public void Preempt() {
        lock (_gate) {
            _lastForeground = Stopwatch.GetTimestamp();
            _ = _running?.CancelAsync();
        }
    }

    public IDisposable BeginForeground() {
        lock (_gate) {
            _foreground++;
            _holding = false;
            _lastForeground = Stopwatch.GetTimestamp();
            _ = _running?.CancelAsync();
        }
        return new Lease(this);
    }

    private void EndForeground() {
        lock (_gate) {
            _foreground--;
            _lastForeground = Stopwatch.GetTimestamp();
        }
    }

    public void Dispose() {
        Task? loop;
        CancellationTokenSource? running;
        lock (_gate) {
            loop = _loop;
            running = _running;
        }
        _stopping.Cancel();
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
        try { loop?.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
    }

    private async Task LoopAsync(long generation) {
        var stop = _stopping.Token;
        var errors = 0;
        try {
            while (!stop.IsCancellationRequested) {
                UpscaleModelId model;
                UpscaleOptions options;
                long revision;
                CancellationTokenSource running;
                try {
                    lock (_gate)
                        if (_due.Count == 0) {
                            Exit(generation);
                            return;
                        }
                    await WaitForQuietAsync(stop);
                    lock (_gate) revision = _revision;
                    AfterQuiet?.Invoke();
                    options = await UpscaleOptions.LoadAsync(_settings, stop);
                    lock (_gate) {
                        if (!options.Enabled || _due.Count == 0) {
                            _due.Clear();
                            Exit(generation);
                            return;
                        }
                        // A page, the speed test or a settings save came in while the settings were read: wait again.
                        if (_revision != revision || !QuietNow()) {
                            _holding = false;
                            continue;
                        }
                        model = _due[0].Id;
                        running = _running = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    }
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    if (errors++ == 0)
                        _logger.LogInformation(ex, "Measuring the upscale engines could not start; it tries again");
                    else _logger.LogDebug(ex, "Measuring the upscale engines could not start; it tries again");
                    lock (_gate) _holding = false;
                    await Task.Delay(Poll * Math.Min(60, errors), stop);
                    continue;
                }
                errors = 0;
                var measuringFrom = DateTimeOffset.UtcNow;
                try {
                    if (await CalibrateAsync(model, options, revision, running.Token)) {
                        Done(model, revision);
                        if (model == UpscaleModelId.Maki2x)
                            await UpscaleSetup.SettlePendingAsync(_settings, _state.Calibration(model), measuringFrom, stop);
                    }
                } catch (OperationCanceledException) when (!stop.IsCancellationRequested) {
                    _logger.LogDebug("Measuring the upscale engines for {Model} stopped for a reader's page or a settings change", model);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    _logger.LogInformation(ex, "Measuring the upscale engines for {Model} failed", model);
                    Done(model, revision);
                } finally {
                    lock (_gate) {
                        if (_running == running) _running = null;
                        _holding = false;
                    }
                    running.Dispose();
                }
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } finally { lock (_gate) { _holding = false; Exit(generation); } }
    }

    private void Exit(long generation) {
        if (_loopGeneration == generation) _loop = null;
    }

    private void Done(UpscaleModelId model, long revision) {
        lock (_gate) _due.RemoveAll(d => d.Id == model && d.Revision <= revision);
    }

    private async Task WaitForQuietAsync(CancellationToken ct) {
        while (true) {
            lock (_gate)
                if (QuietNow()) return;
            await Task.Delay(Poll, ct);
        }
    }

    private bool QuietNow() {
        if (_queue is { HasForegroundWork: true }) _lastForeground = Stopwatch.GetTimestamp();
        _holding = _measuring == 0 && _foreground == 0 && Stopwatch.GetElapsedTime(_lastForeground) >= QuietBefore;
        return _holding && _queue is not { IsWorking: true };
    }

    private bool QuietFor(TimeSpan quiet) {
        var waiting = _queue is { HasForegroundWork: true };
        if (waiting) _lastForeground = Stopwatch.GetTimestamp();
        return !waiting && _running is null && _foreground == 0 && _queue is not { IsWorking: true }
            && Stopwatch.GetElapsedTime(_lastForeground) >= quiet;
    }

    internal async Task<CalibrationRun> MeasureNowAsync(
        UpscaleModelId model, UpscaleOptions options, Action<CalibrationProgress> progress, Action<bool> paused, CancellationToken ct) {
        long started;
        lock (_gate) {
            started = ++_revision;
            _due.Clear();
            _ = _running?.CancelAsync();
            _measuring++;
        }
        var pageTiles = 0;
        try {
            var quiet = TimeSpan.Zero;
            while (true) {
                var waited = false;
                CancellationTokenSource running;
                while (true) {
                    lock (_gate) {
                        if (_revision != started) return new CalibrationRun(null, pageTiles, Superseded: true);
                        // Checked and registered together, so a reader's page that starts now finds the child to stop.
                        if (QuietFor(quiet)) {
                            running = _running = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
                            break;
                        }
                    }
                    if (!waited) {
                        paused(true);
                        waited = true;
                    }
                    await Task.Delay(Poll, ct);
                }
                if (waited) paused(false);
                try {
                    var done = await CalibrateAsync(model, options, started, running.Token, p => {
                        if (p.PageTiles > 0) pageTiles = p.PageTiles;
                        progress(p);
                    }, force: true);
                    if (done) return new CalibrationRun(_state.Calibration(model), pageTiles, Superseded: false);
                } catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_stopping.IsCancellationRequested) {
                    _logger.LogDebug("Measuring the upscale engines for setup paused for a reader's page");
                    quiet = QuietBefore;
                } finally {
                    lock (_gate)
                        if (_running == running) _running = null;
                    running.Dispose();
                }
            }
        } finally { lock (_gate) _measuring--; }
    }

    private bool Publish(long revision, Func<bool> write) {
        lock (_gate) return _revision == revision && write();
    }

    private async Task<bool> CalibrateAsync(
        UpscaleModelId model, UpscaleOptions options, long revision, CancellationToken ct, Action<CalibrationProgress>? progress = null,
        bool force = false) {
        var mode = UpscaleEngines.Mode(_variable, options.CpuEngine);
        if (mode == UpscaleOptions.OnnxRuntimeEngine || !UpscaleEngines.SuitsOpenVino(model)
            || !UpscaleEngines.OpenVinoAvailable(_runtime, _variable)
            || !_catalog.TryGet(model, out var info) || _pathOf(model) is not { } path || ModelFingerprint.Of(path) is not { } file)
            return true;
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
        if (!force && scored) return true;
        if (known && mode == UpscaleOptions.OpenVinoEngine) return true;
        var clock = Stopwatch.StartNew();
        // A few tiles on ONNX Runtime say how long the page takes, which sizes every probe after them.
        progress?.Invoke(new CalibrationProgress(UpscaleEngines.OrtKey, CalibrationProgress.Run));
        var sample = await RunAsync(info, path, EngineChoice.OnnxRuntime, threads, 0, half: false, expected: 0, ct, sampleTiles: SampleTiles(threads));
        if (!SameCpu(cpu)) return false;
        if (!sample.Passed) return OrtFailed(model, threads, file, half: false, sample, revision, cpu, ct);
        var pageSeconds = sample.Output!.SecondsPerTile * sample.Output.PageTiles;
        if (sample.Output.SecondsPerTile > 0)
            progress?.Invoke(new CalibrationProgress(UpscaleEngines.OrtKey, CalibrationProgress.Score, 1 / sample.Output.SecondsPerTile, sample.Output.PageTiles));
        var half = pageSeconds > SlowFirstPass.TotalSeconds;
        var expected = half ? pageSeconds / 2 : pageSeconds;
        var alive = new List<EngineChoice>();
        foreach (var candidate in candidates) {
            var key = UpscaleEngines.ProbeKey(model, candidate);
            if (UpscaleEngines.Applies(_state.Probe(key), file, DateTimeOffset.UtcNow) is not { } entry) {
                progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Run));
                var result = await RunAsync(info, path, candidate, threads, 0, half, expected, ct);
                if (Store(key, result, file, revision, cpu) is not { } stored) {
                    ct.ThrowIfCancellationRequested();
                    return false;
                }
                entry = stored;
                _logger.LogInformation("Tested upscale engine {Key}: {Outcome}", key,
                    result.Passed ? "passed" : $"{result.Reason} ({result.Detail})");
            }
            if (entry.Ok) alive.Add(candidate);
            else progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Fail));
        }
        if (mode == UpscaleOptions.OpenVinoEngine) return true;
        if (alive.Count == 0) {
            var onOrt = new UpscaleCalibrationEntry(threads, file, UpscaleEngines.OrtKey, new Dictionary<string, double>(), DateTimeOffset.UtcNow, half);
            if (!Publish(revision, () => _state.SetCalibration(model, onOrt, cpu))) {
                ct.ThrowIfCancellationRequested();
                return false;
            }
            _logger.LogInformation("Upscale model {Model} runs on ONNX Runtime: no OpenVINO configuration passed its test", model);
            return true;
        }
        List<EngineChoice> order = [EngineChoice.OnnxRuntime, .. alive];
        var rounds = new Dictionary<string, List<double>>();
        for (var round = 0; round < 2; round++)
            foreach (var candidate in round == 0 ? order : Enumerable.Reverse(order)) {
                var ort = candidate.Kind == UpscaleEngineKind.OnnxCpu;
                if (!ort && !alive.Contains(candidate)) continue;
                progress?.Invoke(new CalibrationProgress(UpscaleEngines.CandidateKey(candidate), CalibrationProgress.Run));
                var result = await RunAsync(info, path, candidate, threads, TimedSeconds, half, expected, ct);
                if (!SameCpu(cpu)) return false;
                if (!result.Passed) {
                    if (ort) return OrtFailed(model, threads, file, half, result, revision, cpu, ct);
                    if (Store(UpscaleEngines.ProbeKey(model, candidate), result, file, revision, cpu) is null) {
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
                if (!rounds.TryGetValue(key, out var scores)) rounds[key] = scores = [];
                scores.Add(result.Output!.TilesPerSecond);
                progress?.Invoke(new CalibrationProgress(key, CalibrationProgress.Score, scores.Average()));
            }
        var means = rounds.Where(r => r.Value.Count == 2).ToDictionary(r => r.Key, r => Math.Round(r.Value.Average(), 2));
        var winner = UpscaleEngines.Winner(means);
        var calibration = new UpscaleCalibrationEntry(threads, file, winner, means, DateTimeOffset.UtcNow, half);
        if (!Publish(revision, () => _state.SetCalibration(model, calibration, cpu))) {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        _logger.LogInformation(
            "Measured the upscale engines for {Model} at {Threads} threads in {Seconds:F0} s{Half}: {Scores} tiles a second; {Winner} is used",
            model, threads, clock.Elapsed.TotalSeconds, half ? " on half the sample page" : "",
            string.Join(", ", means.Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Key} {m.Value:F1}"))), winner);
        return true;
    }

    private bool OrtFailed(
        UpscaleModelId model, int threads, string file, bool half, UpscaleProbeResult result, long revision, string cpu,
        CancellationToken ct) {
        var now = DateTimeOffset.UtcNow;
        var attempts = (_state.Calibration(model) is { RetryAfter: not null } last && last.Threads == threads && last.Model == file
            ? last.Attempts
            : 0) + 1;
        var retry = now + UpscaleEngines.Backoff(attempts);
        var entry = new UpscaleCalibrationEntry(threads, file, UpscaleEngines.OrtKey, new Dictionary<string, double>(), now, half, retry, attempts);
        if (!Publish(revision, () => _state.SetCalibration(model, entry, cpu))) {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        _logger.LogInformation(
            "Could not measure upscale model {Model} on ONNX Runtime ({Reason}: {Detail}); it stays there and is measured again after {Retry:u}",
            model, result.Reason, result.Detail, retry);
        return true;
    }

    private UpscaleProbeEntry? Store(string key, UpscaleProbeResult result, string file, long revision, string cpu) {
        var now = DateTimeOffset.UtcNow;
        UpscaleProbeEntry entry;
        if (result.Reason == UpscaleProbe.TimedOut) {
            var attempts = (_state.Probe(key) is { Reason: UpscaleProbe.TimedOut } last && last.Model == file ? last.Attempts : 0) + 1;
            entry = new UpscaleProbeEntry(false, now, UpscaleProbe.TimedOut, result.Detail, file, now + UpscaleEngines.Backoff(attempts), attempts);
        } else entry = new UpscaleProbeEntry(result.Passed, now, result.Reason, result.Passed ? null : result.Detail, file);
        return Publish(revision, () => _state.SetProbe(key, entry, result.Output?.OpenVino, cpu)) ? entry : null;
    }

    private bool SameCpu(string cpu) => _topology().Signature == cpu;
    private async Task<UpscaleProbeResult> RunAsync(
        UpscaleModelInfo info, string path, EngineChoice choice, int threads, double seconds, bool half, double expected,
        CancellationToken ct, int sampleTiles = 0) {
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

    private sealed class Lease(UpscaleCalibration owner) : IDisposable {
        private int _disposed;
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.EndForeground();
        }
    }
}

internal sealed record CalibrationProgress(string Candidate, string State, double? TilesPerSecond = null, int PageTiles = 0) {
    public const string Run = "run";
    public const string Score = "score";
    public const string Fail = "fail";
}

internal sealed record CalibrationRun(UpscaleCalibrationEntry? Entry, int PageTiles, bool Superseded);
