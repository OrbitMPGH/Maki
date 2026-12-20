namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class RefreshMonitoredSeriesJob(
    IServiceScopeFactory scopeFactory, DownloadQueueService queue, NotificationService notifications, InboxService inbox,
    DownloadBatchNotifier batches, SourceAvailability sourceAvailability, IMessageCatalog localizer, IUserLocaleResolver locales,
    ILogger<RefreshMonitoredSeriesJob> logger, VolumeFirstDeferrals? deferrals = null, IEnumerable<IIdleBrowser>? browsers = null) : IJob {
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        await ReleaseDeferredAsync(ct);
        List<int> seriesIds;
        using (var scope = scopeFactory.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            seriesIds = await DueSeriesIdsAsync(db, await sourceAvailability.DisabledAsync(ct), UtcNow + DueSlack, ct);
        }
        var done = 0;
        try {

            await Parallel.ForEachAsync(
                seriesIds,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSeries, CancellationToken = ct },
                async (seriesId, token) => {
                    try {
                        await RefreshSeriesAsync(seriesId, token, ChapterListingDepth.NewestFirst);
                        Interlocked.Increment(ref done);
                    } catch (Exception ex) when (!token.IsCancellationRequested) {
                        logger.LogWarning(ex, "Refresh failed for series {SeriesId}", seriesId);
                    }
                });
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {

            logger.LogInformation("Refresh cancelled after {Done} of {Total} series", done, seriesIds.Count);
        } finally { if (seriesIds.Count > 0) await ReleaseBrowsersIfIdleAsync(); }
    }

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));
    internal async Task ReleaseBrowsersIfIdleAsync() {
        if (browsers is null || queue.Busy) return;
        if (ResolveBrowserIdleMinutes() <= 0) return;
        var closed = false;
        foreach (var browser in browsers) {
            if (!browser.IsRunning) continue;
            try { closed |= await browser.ReleaseIfIdleAsync(TimeSpan.Zero); } catch (Exception ex) {
                logger.LogWarning(ex, "Could not close the {Browser} browser after monitored refresh", browser.BrowserName);
            }
        }
        if (closed) NativeHeap.Trim();
    }

    internal async Task ReleaseDeferredAsync(CancellationToken ct) {
        if (deferrals is null) return;
        foreach (var seriesId in deferrals.SeriesIds)
            try {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var ids = deferrals.For(seriesId);
                var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
                    .Select(s => new { s.Title, s.MonitorNewItems, s.ArchivedAt, s.PendingImportLink })
                    .FirstOrDefaultAsync(ct);
                if (series is null || series.ArchivedAt is not null ||
                    series.MonitorNewItems is NewChapterMonitorMode.Smart or NewChapterMonitorMode.None) {
                    deferrals.Settle(seriesId, ids);
                    continue;
                }
                if (series.PendingImportLink != PendingImportLink.None) continue;
                var hold = await scope.ServiceProvider.GetRequiredService<VolumeFirstGate>().CheckAsync(seriesId, ct);
                var chapters = await db.Chapters.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
                var gone = ids.Except(chapters.Where(Chapter.IsMissing).Select(c => c.Id)).ToList();
                var due = chapters.Where(c => Chapter.IsMissing(c) && !hold.Holds(c)).Select(c => c.Id).ToList();
                deferrals.Settle(seriesId, gone);
                if (due.Count == 0) continue;
                var result = await queue.EnqueueChaptersAsync(due, DownloadOrigin.MonitorRefresh, null, ct);
                if (result.Error is not null && result.Queued.Count == 0) {
                    logger.LogWarning("Series {SeriesId}: could not queue chapters after the volume hold: {Error}", seriesId, result.Error);
                    continue;
                }

                deferrals.Settle(seriesId, due);
                logger.LogInformation("Series {SeriesId}: queued {Count} chapter(s) the volume hold had kept back", seriesId, result.Queued.Count);
                if (result.Queued.Count > 0)
                    await batches.QueuedAsync(seriesId, series.Title, [.. result.Queued.Select(item => item.Id)], DownloadOrigin.MonitorRefresh);
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                logger.LogWarning(ex, "Could not release the volume hold of series {SeriesId}", seriesId);
            }
    }

    const int MaxParallelSeries = 3;
    internal async Task RefreshSeriesAsync(int seriesId, CancellationToken ct, ChapterListingDepth depth = ChapterListingDepth.Full) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        if (await db.Series.AnyAsync(s => s.Id == seriesId && s.PendingImportLink != PendingImportLink.None, ct)) return;
        var chapterSync = scope.ServiceProvider.GetRequiredService<ChapterSyncService>();
        var newChapterIds = await chapterSync.SyncSeriesAsync(seriesId, depth, ct);
        var wanted = await db.Chapters
            .Where(c => newChapterIds.Contains(c.Id) && c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null)
            .Select(c => c.Id)
            .ToListAsync(ct);
        if (wanted.Count == 0) return;
        var series = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.Title, s.RootFolderId, s.MonitorNewItems }).FirstOrDefaultAsync(ct);

        var smart = series?.MonitorNewItems == NewChapterMonitorMode.Smart;

        var threshold = smart ? 0 : await BulkHoldThresholdAsync(scope.ServiceProvider.GetRequiredService<IAppSettings>(), ct);
        var held = threshold > 0 && wanted.Count > threshold;

        var volumeHold = false;
        if (!smart && !held && await scope.ServiceProvider.GetRequiredService<IAppSettings>().GetAsync(DownloadsVolumeFirst, ct) == "true") {
            var hold = await scope.ServiceProvider.GetRequiredService<VolumeFirstGate>().CheckAsync(seriesId, ct);
            if (hold.Active) {
                var chapters = await db.Chapters.AsNoTracking().Where(c => wanted.Contains(c.Id)).ToListAsync(ct);
                var heldIds = chapters.Where(hold.Holds).Select(c => c.Id).ToHashSet();
                deferrals?.Add(seriesId, heldIds);
                volumeHold = heldIds.Count == wanted.Count;
                if (heldIds.Count > 0 && !volumeHold) {
                    logger.LogInformation(
                        "Series {SeriesId}: {Count} new chapter(s) wait for a volume release ({Reason})",
                        seriesId, heldIds.Count, hold.Reason);
                    wanted = wanted.Where(id => !heldIds.Contains(id)).ToList();
                }
            }
        }
        var deferred = smart || volumeHold;
        List<int> queuedItemIds = [];
        string? enqueueError = null;
        if (!deferred && !held) {
            var result = await queue.EnqueueChaptersAsync(wanted, DownloadOrigin.MonitorRefresh, null, ct);
            queuedItemIds.AddRange(result.Queued.Select(item => item.Id));
            if (result.Error is not null) {
                if (queuedItemIds.Count == 0) throw new InvalidOperationException(result.Error);
                enqueueError = result.Error;
            }
        }

        var announced = enqueueError is null ? wanted.Count : queuedItemIds.Count;
        if (held)
            logger.LogWarning(
                "Series {SeriesId}: found {Count} new chapter(s), more than the bulk hold threshold of {Threshold}; not queued",
                seriesId, wanted.Count, threshold);
        else
            logger.LogInformation(
                volumeHold ? "Series {SeriesId}: found {Count} new chapter(s), waiting for its volume release" : smart ? "Series {SeriesId}: found {Count} new chapter(s), left to Smart Download" : "Series {SeriesId}: queued {Count} new chapter(s)",
                seriesId, announced);
        var locale = await locales.DefaultAsync();
        var title = series?.Title ?? localizer.GetFor(locale, "inbox.unknownSeries");

        var bodyKey = held ? "notify.chapters.held.body"
            : deferred ? "notify.chapters.available.body" : "notify.chapters.queued.body";
        notifications.Dispatch(
        NotificationEventType.NewChapterAvailable,
        new NotificationMessage(
            NotificationEventType.NewChapterAvailable, Title: localizer.GetFor(locale, "notify.chapters.available.title"),
            Body: localizer.GetFor(locale, bodyKey, new { series = title, count = announced }), SeriesTitle: title,
            SeriesId: seriesId));
        if (series is not null) {

            inbox.Raise(InboxEventType.NewChapterAvailable, new InboxMessage(
                Key: held ? "inbox.chapters.held" : deferred ? "inbox.chapters.available" : "inbox.chapters.queued",
                Params: InboxMessage.Args(new { count = announced }), SeriesId: seriesId, Url: $"/series/{seriesId}"),
                InboxAudience.SeriesTrackers(seriesId, series.RootFolderId));
        }
        if (queuedItemIds.Count > 0) {

            await batches.QueuedAsync(seriesId, title, queuedItemIds, DownloadOrigin.MonitorRefresh, announce: false);
        }
        if (enqueueError is not null) throw new InvalidOperationException(enqueueError);
    }

    internal const int DefaultBulkHoldThreshold = 5;
    internal static async Task<int> BulkHoldThresholdAsync(IAppSettings settings, CancellationToken ct) =>
        int.TryParse(await settings.GetAsync(MonitoringBulkHoldThreshold, ct),
            Integer, Inv, out var threshold) && threshold >= 0
            ? threshold
            : DefaultBulkHoldThreshold;
    internal static Task<List<int>> RefreshableSeriesIdsAsync(MakiDbContext db, List<string> disabledSources, CancellationToken ct = default) =>
        Refreshable(db, disabledSources).Select(s => s.Id).ToListAsync(ct);
    public static readonly TimeSpan Tick = Mins(15);
    static readonly TimeSpan DueSlack = Tick / 2;
    internal static async Task<List<int>> DueSeriesIdsAsync(MakiDbContext db, List<string> disabledSources, DateTime dueBy, CancellationToken ct = default) {
        var due = await Refreshable(db, disabledSources).Where(s => s.NextCheckAt == null || s.NextCheckAt <= dueBy)
            .Select(s => new { s.Id, s.NextCheckAt })
            .ToListAsync(ct);
        return due.OrderBy(s => s.NextCheckAt ?? DateTime.MinValue).Select(s => s.Id).ToList();
    }

    internal static IQueryable<Series> Refreshable(MakiDbContext db, List<string> disabledSources) =>
        db.Series.Active().Where(s => s.SourceMappings.Any(m => m.Enabled && !disabledSources.Contains(m.SourceName)))
            .Where(s => s.PendingImportLink == PendingImportLink.None)
            .Where(s => s.Status != SeriesStatus.Completed || s.TotalChapters == null
                        || !db.Chapters.Where(c => c.SeriesId == s.Id).Any(c => c.Number >= s.TotalChapters));
}
