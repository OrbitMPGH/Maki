namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class SmartDownloadJob(
    MakiDbContext db, DownloadQueueService queue, DownloadBatchNotifier batches, SettingsService settings,
    SourceScoutService scout, VolumeFirstGate volumeFirst, ChapterFoldChecks foldChecks, ILogger<SmartDownloadJob> logger) : IJob {
    public static readonly JobKey Key = new("smart-download");
    // Series already reported as skipped, with why. The job is built per run, so this is static: a
    // series that stays unmapped would otherwise be warned about every five minutes.
    private static readonly ConcurrentDictionary<int, string> Skipped = new();
    public const int MinChapters = 1, MaxChaptersLeft = 10, MaxChaptersPerBatch = 20;
    public static int ClampChaptersLeft(int value) => Math.Clamp(value, MinChapters, MaxChaptersLeft);
    public static int ClampBatchSize(int value) => Math.Clamp(value, MinChapters, MaxChaptersPerBatch);
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        // Nothing is Smart-monitored, so there is no work this tick and no reason to read settings
        // or walk the table. One indexed-free scan that stops at the first match, against a job that
        // otherwise fires 288 times a day on an install that never opted in.
        if (!await db.Series.AnyAsync(s => s.MonitorNewItems == NewChapterMonitorMode.Smart, ct)) return;
        var limit = ClampChaptersLeft(int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersLeft, ct), out var l) ? l : 5);
        var batchSize = ClampBatchSize(int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var n) ? n : 10);
        var maxAttempts = int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var m) ? m : 5;
        var scoutOnMatch = await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true";
        var dueSeries = await SeriesNeedingTopUpAsync(db, limit, ct);
        foreach (var (series, after) in dueSeries) {
            var chapters = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == series.Id).ToListAsync(ct);
            var ahead = Ahead(chapters, after).ToList();
            // Caught up: every batch below is drawn from the missing wanted chapters past the reader,
            // so with none there is nothing to queue. A series with nothing on disk (no chapters listed
            // yet, say) may still need its scout started for when chapters arrive.
            if (!ahead.Any(Chapter.IsMissing)) {
                if (!chapters.Any(c => c.ChapterFileId != null))
                    await WaitsForMeasurementAsync(db, scout, series.Id, chapters, scoutOnMatch, ct);
                continue;
            }
            if (foldChecks.Running(series.Id) || await WaitsForMeasurementAsync(db, scout, series.Id, chapters, scoutOnMatch, ct)) {
                logger.LogDebug("Smart Download is waiting for the sources of series {SeriesId} to be measured or its split chapters checked", series.Id);
                continue;
            }
            if (await PreviousBatchPendingAsync(db, chapters, maxAttempts, DateTime.UtcNow, ct)) continue;
            var hold = await volumeFirst.CheckAsync(series.Id, ct);
            var latest = await LatestRowsAsync(db, chapters, ct);
            var backingOff = BackingOff(latest, maxAttempts, DateTime.UtcNow);
            var walls = WaitingOnManualRetry(latest);
            var missing = Chapter.NextWanted(BeforeWall(ahead, walls), batchSize, backingOff);
            if (hold.Active) {
                // Smart reads in order, so a volume release covering the next chapter holds the whole batch.
                var byId = chapters.ToDictionary(c => c.Id);
                missing = missing.TakeWhile(id => !hold.Holds(byId[id])).ToList();
            }
            if (missing.Count == 0) continue;
            var queuedItemIds = new List<int>();
            foreach (var chapterId in missing)
                try {
                    if (await queue.EnqueueChapterAsync(chapterId, ct, DownloadOrigin.SmartDownload) is { } item)
                        queuedItemIds.Add(item.Id);
                } catch (EnqueueRefusedException ex) when (ex.Key is EnqueueRefusedException.NoMapping or EnqueueRefusedException.HealthReview) {
                    if (Skipped.TryGetValue(series.Id, out var reported) && reported == ex.Key)
                        logger.LogDebug("Smart Download still skipping series {SeriesId}: {Reason}", series.Id, ex.Key);
                    else {
                        Skipped[series.Id] = ex.Key;
                        logger.LogWarning("Smart Download skipped series {SeriesId}: {Reason}", series.Id, ex.Key);
                    }
                    break;
                } catch (InvalidOperationException ex) {
                    logger.LogWarning(ex, "Smart Download could not queue chapter {ChapterId} of series {SeriesId}", chapterId, series.Id);
                }
            if (queuedItemIds.Count == 0) continue;
            Skipped.TryRemove(series.Id, out _);
            await batches.QueuedAsync(series.Id, series.Title, queuedItemIds, DownloadOrigin.SmartDownload);
            logger.LogInformation("Smart Download queued {Added} chapters for series {SeriesId}", queuedItemIds.Count, series.Id);
        }
    }

    public static async Task TriggerAsync(ISchedulerFactory schedulerFactory, ILogger logger) {
        try {
            var scheduler = await schedulerFactory.GetScheduler();
            await scheduler.TriggerJob(Key);
        } catch (Exception ex) { logger.LogDebug(ex, "Could not trigger Smart Download"); }
    }

    internal static async Task<bool> WaitsForMeasurementAsync(
        MakiDbContext db, SourceScoutService scout, int seriesId, IEnumerable<Chapter> chapters, bool scoutOnMatch,
        CancellationToken ct) {
        var run = scout.Snapshot(seriesId);
        if (run is { Running: true }) return true;
        if (!scoutOnMatch || run is not null || chapters.Any(c => c.ChapterFileId != null) ||
            await db.SourceQualitySamples.AnyAsync(s => s.SeriesId == seriesId, ct))
            return false;
        scout.Start(seriesId);
        return true;
    }

    internal static async Task<HashSet<int>> BackingOffAsync(MakiDbContext db, IEnumerable<Chapter> chapters, int maxAttempts, DateTime now, CancellationToken ct) =>
        BackingOff(await LatestRowsAsync(db, chapters, ct), maxAttempts, now);
    private static HashSet<int> BackingOff(List<LatestRow> latest, int maxAttempts, DateTime now) =>
        latest
            .Where(
        r => r.Status == QueueStatus.Waiting || (r.Status == QueueStatus.Failed && (r.RetryCount >= maxAttempts || r.NextAttempt > now || r.WaitsOnManualRetry)))
            .Select(r => r.ChapterId)
            .ToHashSet();
    internal static async Task<HashSet<int>> WaitingOnManualRetryAsync(MakiDbContext db, IEnumerable<Chapter> chapters, CancellationToken ct) =>
        WaitingOnManualRetry(await LatestRowsAsync(db, chapters, ct));
    private static HashSet<int> WaitingOnManualRetry(List<LatestRow> latest) =>
        latest.Where(r => r.Status == QueueStatus.Failed && r.WaitsOnManualRetry).Select(r => r.ChapterId).ToHashSet();
    internal static IEnumerable<Chapter> BeforeWall(IEnumerable<Chapter> chapters, IReadOnlySet<int> walls) {
        var list = chapters.ToList();
        var wall = list.Where(c => c.Number is not null && walls.Contains(c.Id)).Min(c => c.Number);
        return wall is null ? list : list.Where(c => c.Number is null || c.Number <= wall);
    }

    private sealed record LatestRow(int ChapterId, QueueStatus Status, int RetryCount, DateTime? NextAttempt, bool WaitsOnManualRetry);
    private static async Task<List<LatestRow>> LatestRowsAsync(MakiDbContext db, IEnumerable<Chapter> chapters, CancellationToken ct) {
        var candidates = chapters.Where(Chapter.IsMissing).Select(c => c.Id).ToList();
        if (candidates.Count == 0) return [];
        var rows = await db.DownloadQueue.Where(q => q.ChapterId != null && candidates.Contains(q.ChapterId.Value))
            .Select(
        q => new { ChapterId = q.ChapterId!.Value, q.Id, q.Status, q.RetryCount, q.NextAttempt, q.ErrorKey, Plain = q.UpgradeInfoJson == null && q.Origin != DownloadOrigin.Upgrade})
            .ToListAsync(ct);
        return
        [
            .. rows.GroupBy(r => r.ChapterId).Select(g => g.MaxBy(r => r.Id)!)
                .Select(r => new LatestRow(r.ChapterId, r.Status, r.RetryCount, r.NextAttempt, r.Plain && ManualRetryOnly(r.ErrorKey)))
        ];
    }

    internal static async Task<bool> PreviousBatchPendingAsync(MakiDbContext db, IEnumerable<Chapter> chapters, int maxAttempts, DateTime now, CancellationToken ct) {
        var candidates = chapters.Where(Chapter.IsMissing).Select(c => c.Id).ToList();
        if (candidates.Count == 0) return false;
        var rows = await db.DownloadQueue
            .Where(q => q.ChapterId != null && candidates.Contains(q.ChapterId.Value) && q.Origin == DownloadOrigin.SmartDownload)
            .Select(q => new { ChapterId = q.ChapterId!.Value, q.Id, q.Status, q.RetryCount, q.NextAttempt, q.ErrorKey })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.ChapterId).Select(g => g.MaxBy(r => r.Id)!)
            .Any(r => r.Status is not (QueueStatus.Completed or QueueStatus.Failed or QueueStatus.Cancelled or QueueStatus.Waiting) ||
                      (r.Status == QueueStatus.Failed && !ManualRetryOnly(r.ErrorKey) && r.RetryCount < maxAttempts && r.NextAttempt > now));
    }

    private static bool ManualRetryOnly(string? errorKey) =>
        errorKey is not null && DownloadQueueService.ManualRetryOnlyErrorKeys.Contains(errorKey);
    internal static IEnumerable<Chapter> Ahead(IEnumerable<Chapter> chapters, decimal? after) =>
        after is { } position ? chapters.Where(c => c.Number is null || c.Number > position) : chapters;
    internal sealed record SmartSeries(int Id, string Title);
    internal sealed record TopUp(SmartSeries Series, decimal? After);
    internal static async Task<List<TopUp>> SeriesNeedingTopUpAsync(MakiDbContext db, int limit, CancellationToken ct) {
        var smartSeries = await db.Series.AsNoTracking().Active()
            .Where(s => s.MonitorNewItems == NewChapterMonitorMode.Smart && s.PendingImportLink == PendingImportLink.None)
            .Select(s => new SmartSeries(s.Id, s.Title))
            .ToListAsync(ct);
        if (smartSeries.Count == 0) return [];
        var ids = smartSeries.Select(s => s.Id).ToList();
        // Wanted is the whole eligibility rule, so a chapter the user doesn't want must not count as
        // backlog either, or an unwanted special sitting unread would hold the series permanently
        // "not due" and top-ups would stop.
        var downloaded = (await db.Chapters.Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null && c.Wanted)
                .Select(c => new { c.SeriesId, c.Number })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId, c => c.Number);
        // The furthest mark across every reader: the files are shared, and pre-downloading for the
        // furthest reader covers everyone behind them. A series can also carry more than one state
        // (two Kavita series resolving to one local series). No user filter belongs here; this job
        // runs unrestricted on purpose.
        var positions = await db.ReadingStates.Where(s => s.SeriesId != null && ids.Contains(s.SeriesId.Value))
            .GroupBy(s => s.SeriesId!.Value)
            .Select(g => new { SeriesId = g.Key, Max = g.Max(s => s.MaxChapter) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Max, ct);
        var due = new List<TopUp>();
        foreach (var series in smartSeries) {
            var onDisk = downloaded[series.Id].ToList();
            if (!positions.TryGetValue(series.Id, out var max)) {
                if (onDisk.Count == 0) due.Add(new TopUp(series, null));
                continue;
            }
            // A mark outside decimal's range (a bad import) would fail the whole run for every series.
            decimal after;
            try { after = (decimal)max; } catch (OverflowException) { continue; }
            if (onDisk.Count(n => n > after) <= limit) due.Add(new TopUp(series, after));
        }
        return due;
    }
}
