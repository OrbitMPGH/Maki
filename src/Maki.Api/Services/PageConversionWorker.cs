namespace Maki.Api.Services;

public enum PageConversionPassState { Idle, Running, Paused }
public enum PageConversionHold { None, LowDisk, ConversionOff, SettingsChanged }
public sealed record PageConversionPassTotals(DateTime StartedAtUtc, DateTime? FinishedAtUtc, int Converted, int Unchanged, int Hardlinked, int Failed, long SavedBytes);

public class PageConversionWorker(
    IServiceScopeFactory scopes, IAppSettings settings, ILogger<PageConversionWorker> logger,
    Maki.Api.Jobs.ArtifactBuildGate? buildGate = null, Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null,
    Maki.Api.Services.Upscaling.UpscaleQueue? upscaleQueue = null) : BackgroundService {
    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);
    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        Maki.Api.Jobs.BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(Maki.Api.Jobs.BrowserIdleShutdownJob.IdleMinutesVariable));
    public const long DiskReserveBytes = 1L << 30;
    public const int MaxQueueAttempts = 5;
    internal TimeSpan BusyRetry { get; set; } = TimeSpan.FromMinutes(2);
    internal TimeSpan FailedRetry { get; set; } = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LowDiskRetry = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan IdleFallback = TimeSpan.FromMinutes(30);
    private const int BatchSize = 20;
    internal TimeSpan DelayBetweenFiles { get; set; } = TimeSpan.FromMilliseconds(250);
    internal static bool Encoded(FileConversion result) =>
        result.Status == FileConversionStatus.Converted || result.Outcome is not null;
    // Static so a download or import can wake the worker without holding a reference to it.
    private static readonly SemaphoreSlim Wake = new(0, 1);
    private readonly Dictionary<int, (DateTime RetryAt, int Failures)> _queueRetry = [];
    private DateTime _queueHeldUntil;
    // The earliest retry among the files the last queue run saw; null while conversion is off.
    private DateTime? _queueNextRetry;
    private readonly Lock _sync = new();
    private PageConversionPassTotals? _current;
    private string? _currentFile;
    private (string Path, DateTime StartedAtUtc)? _working;
    private int? _workingFileId;
    private PageConversionHold _hold;
    // Bumped by every start and pause, so a run that outlives one (busy on a file while the wizard
    // pauses, saves and starts again) stops after that file instead of finishing under the old plan.
    private int _generation;
    private TaskCompletionSource _generationChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (int Generation, Task Changed) GenerationSnapshot() {
        lock (_sync) return (_generation, _generationChanged.Task);
    }

    private void BumpGeneration() {
        TaskCompletionSource prev;
        lock (_sync) {
            _generation++;
            prev = _generationChanged;
            _generationChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult();
    }

    // The file a run was busy with when it was stopped, decided by the old plan after the save's recheck ran.
    private int? _recheckFileId;
    public sealed record Snapshot(PageConversionPassState State, PageConversionHold Hold, string? CurrentFile, PageConversionPassTotals? Pass);
    public (string Path, DateTime StartedAtUtc)? Working {
        get {
            lock (_sync) return _working;
        }
    }

    public int? WorkingFileId {
        get {
            lock (_sync) return _workingFileId;
        }
    }

    public PageConversionPassTotals? CurrentPass {
        get {
            lock (_sync) return _current;
        }
    }

    public async Task<Snapshot> SnapshotAsync(CancellationToken ct) {
        var state = await StateAsync(ct);
        var last = LastPass(await settings.GetAsync(SettingKeys.PageConversionLastPass, ct));
        lock (_sync)
            return new Snapshot(state, state == PageConversionPassState.Paused ? _hold : PageConversionHold.None,
                state == PageConversionPassState.Running ? _currentFile : null, _current ?? last);
    }

    public async Task StartPassAsync(CancellationToken ct) {
        lock (_sync) _hold = PageConversionHold.None;
        BumpGeneration();
        await settings.SetAsync(SettingKeys.PageConversionPass, "running", ct);
        Signal();
    }

    public static void Signal() {
        try { Wake.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task PauseAsync(CancellationToken ct) {
        BumpGeneration();
        if (await StateAsync(ct) == PageConversionPassState.Running)
            await settings.SetAsync(SettingKeys.PageConversionPass, "paused", ct);
    }

    public async Task PauseForSettingsAsync(PageConversionHold hold, CancellationToken ct) {
        BumpGeneration();
        if (await StateAsync(ct) == PageConversionPassState.Running) await HoldAsync(hold, ct);
    }

    public async Task<PageConversionPassState> StateAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.PageConversionPass, ct) switch {
            "running" => PageConversionPassState.Running,
            "paused" => PageConversionPassState.Paused,
            _ => PageConversionPassState.Idle
        };
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        ImageWorkGate.SetConversionLimit(PageConversionOptions.ParseParallel(await settings.GetAsync(SettingKeys.PageConversionParallel, stoppingToken)));
        using var collect = new DeferredCollect();
        while (!stoppingToken.IsCancellationRequested)
            try {
                collect.Busy();
                if (await RunQueueAsync(stoppingToken) > 0) collect.Worked();
                if (await StateAsync(stoppingToken) == PageConversionPassState.Running) {
                    collect.Worked();
                    if (await RunPassAsync(stoppingToken)) continue;
                }
                collect.Idle();
                await Wake.WaitAsync(IdleWait(DateTime.UtcNow), stoppingToken);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; } catch (Exception ex) {
                logger.LogError(ex, "Page conversion pass failed");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
    }

    internal TimeSpan IdleWait(DateTime now) {
        var next = now + IdleFallback;
        if (_queueNextRetry is { } retry && retry < next) next = retry;
        if (_queueHeldUntil > now && _queueHeldUntil < next) next = _queueHeldUntil;
        return next > now ? next - now : TimeSpan.Zero;
    }

    private void RetryNoLaterThan(DateTime retryAt) {
        if (_queueNextRetry is not { } earliest || retryAt < earliest) _queueNextRetry = retryAt;
    }

    internal async Task<bool> RunPassAsync(CancellationToken ct) {
        var (generation, generationChanged) = GenerationSnapshot();
        DateTime started;
        lock (_sync) {
            _current ??= new PageConversionPassTotals(DateTime.UtcNow, null, 0, 0, 0, 0, 0);
            started = _current.StartedAtUtc;
        }
        var lastId = 0;
        var cache = new PageConversionPassCache { PassId = started.ToString("O", CultureInfo.InvariantCulture) };
        PageConversionPlan? plan = null;
        try {
            while (true) {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                int? stopped;
                lock (_sync) (stopped, _recheckFileId) = (_recheckFileId, null);
                if (stopped is not null)
                    await new PageConversionPlanService(db).RecheckFileAsync(await PageConversionOptions.LoadPlanAsync(db, ct), stopped.Value, ct);
                var batch = await PendingQuery(db).Where(f => f.Id > lastId).OrderBy(f => f.Id)
                    .Select(
        f => new { f.Id, f.RelativePath, f.Size, Root = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()})
                    .Take(BatchSize)
                    .ToListAsync(ct);
                if (Volatile.Read(ref _generation) != generation) return true;
                if (batch.Count == 0) {
                    await FinishAsync(ct);
                    return false;
                }
                foreach (var file in batch) {
                    lastId = file.Id;
                    if (Volatile.Read(ref _generation) != generation) return true;
                    if (await StateAsync(ct) != PageConversionPassState.Running) return false;
                    // New downloads go first, so a pass over a large library does not hold them up for hours.
                    await RunQueueAsync(ct);
                    plan ??=await PageConversionOptions.LoadPlanAsync(db, ct);
                    if (plan is null) {
                        await HoldAsync(PageConversionHold.ConversionOff, ct);
                        return false;
                    }
                    if (file.Root is not null && DiskSpace.AvailableFor(file.Root) is { } free &&
                        free < file.Size + DiskReserveBytes) {
                        await HoldAsync(PageConversionHold.LowDisk, ct);
                        return false;
                    }
                    if (!await WaitForQuietAsync(ct, generationChanged) || Volatile.Read(ref _generation) != generation)
                        return true;
                    if (await StateAsync(ct) != PageConversionPassState.Running) return false;
                    lock (_sync) _currentFile = file.RelativePath;
                    FileConversion result;
                    try {
                        using var fileScope = scopes.CreateScope();
                        using var converting = Converting(file.Id, file.RelativePath);
                        result = await fileScope.ServiceProvider.GetRequiredService<PageConversionService>().ConvertAsync(file.Id, plan, cache, ct);
                    }
                    // One file that throws every time must not restart the pass on it forever.
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                        logger.LogError(ex, "Could not convert the pages of {Path}", file.RelativePath);
                        result = new FileConversion(FileConversionStatus.Failed);
                    }
                    Count(result);
                    if (Volatile.Read(ref _generation) != generation) {
                        lock (_sync) _recheckFileId = file.Id;
                        return true;
                    }
                    if (DelayBetweenFiles > TimeSpan.Zero && Encoded(result)) await Task.Delay(DelayBetweenFiles, ct);
                }
            }
        } finally { lock (_sync) _currentFile = null; }
    }

    public static IQueryable<ChapterFile> PendingQuery(MakiDbContext db) =>
        UncheckedQuery(db).Where(f => f.ConversionQueuedAtUtc == null);
    public static IQueryable<ChapterFile> QueuedQuery(MakiDbContext db) =>
        UncheckedQuery(db).Where(f => f.ConversionQueuedAtUtc != null);
    private static IQueryable<ChapterFile> UncheckedQuery(MakiDbContext db) =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(
        f => f.ConversionCheckedAtUtc == null && (f.RelativePath.ToLower().EndsWith(".cbz") || f.RelativePath.ToLower().EndsWith(".zip")) && !db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.PendingImportLink != PendingImportLink.None));
    internal async Task<int> RunQueueAsync(CancellationToken ct) {
        _queueNextRetry = null;
        if (DateTime.UtcNow < _queueHeldUntil) return 0;
        var settled = 0;
        var lastId = 0;
        var cache = new PageConversionPassCache();
        PageConversionPlan? plan = null;
        while (true) {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var batch = await QueuedQuery(db).Where(f => f.Id > lastId).OrderBy(f => f.Id)
                .Select(
        f => new { f.Id, f.RelativePath, f.Size, Root = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()})
                .Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0) return settled;
            plan ??= await PageConversionOptions.LoadPlanAsync(db, ct);
            if (plan is null) return settled;
            foreach (var file in batch) {
                lastId = file.Id;
                var now = DateTime.UtcNow;
                if (_queueRetry.TryGetValue(file.Id, out var retry) && retry.RetryAt > now) {
                    RetryNoLaterThan(retry.RetryAt);
                    continue;
                }
                if (file.Root is not null && DiskSpace.AvailableFor(file.Root) is { } free &&
                    free < file.Size + DiskReserveBytes) {
                    logger.LogWarning("Page conversion queue held for {Minutes} minutes: {Free} bytes free on {Root}",
                        LowDiskRetry.TotalMinutes, free, file.Root);
                    _queueHeldUntil = now + LowDiskRetry;
                    return settled;
                }
                FileConversion result;
                try {
                    await WaitForQuietAsync(ct);
                    using var fileScope = scopes.CreateScope();
                    using var converting = Converting(file.Id, file.RelativePath);
                    result = await fileScope.ServiceProvider.GetRequiredService<PageConversionService>()
                        .ConvertAsync(file.Id, plan, cache, ct, queued: true);
                } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                    logger.LogError(ex, "Could not convert the pages of {Path}", file.RelativePath);
                    result = new FileConversion(FileConversionStatus.Failed);
                }
                if (await SettleQueuedAsync(db, file.Id, file.RelativePath, result.Status, ct)) settled++;
                if (DelayBetweenFiles > TimeSpan.Zero && Encoded(result)) await Task.Delay(DelayBetweenFiles, ct);
            }
        }
    }

    private bool BrowserBlocking => browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0;
    internal async Task<bool> WaitForQuietAsync(CancellationToken ct, Task? interrupt = null) {
        while (buildGate is { IsIdle: false } || BrowserBlocking ||
               upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true }) {
            if (interrupt is { IsCompleted: true }) return false;
            if (interrupt is null) {
                if (buildGate is { IsIdle: false }) await buildGate.WaitUntilIdleAsync(ct);
                else await Task.Delay(QuietPoll, ct);
                continue;
            }
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var wait = buildGate is { IsIdle: false }
                ? buildGate.WaitUntilIdleAsync(waitCts.Token)
                : Task.Delay(QuietPoll, waitCts.Token);
            if (await Task.WhenAny(wait, interrupt) == interrupt) {
                waitCts.Cancel();
                try { await wait; } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                return false;
            }
            await wait;
        }
        return interrupt is not { IsCompleted: true };
    }

    private Releaser Converting(int fileId, string path) {
        lock (_sync) {
            _working = (path, DateTime.UtcNow);
            _workingFileId = fileId;
        }
        return new Releaser(this);
    }

    private readonly struct Releaser(PageConversionWorker worker) : IDisposable {
        public void Dispose() {
            lock (worker._sync) {
                worker._working = null;
                worker._workingFileId = null;
            }
        }
    }

    private async Task<bool> SettleQueuedAsync(MakiDbContext db, int fileId, string path, FileConversionStatus status, CancellationToken ct) {
        var now = DateTime.UtcNow;
        switch (status) {
            case FileConversionStatus.Busy:
                _queueRetry[fileId] = (now + BusyRetry, _queueRetry.GetValueOrDefault(fileId).Failures);
                RetryNoLaterThan(now + BusyRetry);
                return false;
            case FileConversionStatus.Failed:
                var failures = _queueRetry.GetValueOrDefault(fileId).Failures + 1;
                if (failures < MaxQueueAttempts) {
                    _queueRetry[fileId] = (now + FailedRetry * failures, failures);
                    RetryNoLaterThan(now + FailedRetry * failures);
                    return false;
                }
                logger.LogWarning("Could not convert {Path} after {Attempts} tries; it is left for the library pass", path, failures);
                break;
        }
        _queueRetry.Remove(fileId);
        await db.ChapterFiles.IgnoreQueryFilters().Where(f => f.Id == fileId)
            .ExecuteUpdateAsync(set => set.SetProperty(f => f.ConversionQueuedAtUtc, (DateTime?)null), ct);
        return true;
    }

    private void Count(FileConversion result) {
        lock (_sync) {
            var c = _current!;
            _current = result.Status switch {
                FileConversionStatus.Converted => c with { Converted = c.Converted + 1, SavedBytes = c.SavedBytes + result.SavedBytes },
                FileConversionStatus.Unchanged => c with { Unchanged = c.Unchanged + 1 },
                FileConversionStatus.Hardlinked => c with { Hardlinked = c.Hardlinked + 1 },
                _ => c with { Failed = c.Failed + 1 }
            };
        }
    }

    private async Task HoldAsync(PageConversionHold hold, CancellationToken ct) {
        lock (_sync) _hold = hold;
        logger.LogInformation("Page conversion paused: {Reason}", hold);
        await settings.SetAsync(SettingKeys.PageConversionPass, "paused", ct);
    }

    private async Task FinishAsync(CancellationToken ct) {
        PageConversionPassTotals totals;
        lock (_sync) {
            totals = _current! with { FinishedAtUtc = DateTime.UtcNow };
            _current = null;
        }
        await settings.SetAsync(SettingKeys.PageConversionLastPass, JsonSerializer.Serialize(totals, Json), ct);
        await settings.SetAsync(SettingKeys.PageConversionPass, null, ct);
        logger.LogInformation(
            "Page conversion pass finished: {Converted} converted, {Unchanged} left as they were, {Hardlinked} hardlinked, {Failed} passed over, {Saved} bytes saved",
            totals.Converted, totals.Unchanged, totals.Hardlinked, totals.Failed, totals.SavedBytes);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static PageConversionPassTotals? LastPass(string? json) {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<PageConversionPassTotals>(json, Json); } catch (JsonException) { return null; }
    }
}
