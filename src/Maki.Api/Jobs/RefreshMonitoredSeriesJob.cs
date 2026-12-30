using System.Globalization;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Io;
using Maki.Core.Notifications;
using Maki.Data;
using Maki.Sources.Common;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Periodically refreshes chapter lists and queues downloads for new monitored chapters. Only
/// series that are due are synced, most overdue first, so one slow or broken source doesn't keep
/// starving the same tail of the library.
/// <para>
/// Only a series that is <see cref="SeriesStatus.Completed"/> <em>and</em> already has every
/// chapter MangaBaka knows about is skipped — there is nothing left for it to discover. Anything
/// still running (or of unknown status, or behind MangaBaka's count) is refreshed.
/// </para>
/// <para>
/// Note the asymmetry: "behind MangaBaka" alone is not enough to decide. MangaBaka's total lags
/// the sources on active titles — several series here are already <em>ahead</em> of it (e.g. 195
/// chapters against a reported 187) — so gating purely on that count would stall exactly the
/// ongoing series that need refreshing, until MangaBaka caught back up.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class RefreshMonitoredSeriesJob(
    IServiceScopeFactory scopeFactory,
    DownloadQueueService queue,
    NotificationService notifications,
    InboxService inbox,
    DownloadBatchNotifier batches,
    SourceAvailability sourceAvailability,
    IMessageCatalog localizer,
    IUserLocaleResolver locales,
    ILogger<RefreshMonitoredSeriesJob> logger,
    VolumeFirstDeferrals? deferrals = null,
    IEnumerable<IIdleBrowser>? browsers = null) : IJob
{
    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;

        await ReleaseDeferredAsync(ct);

        List<int> seriesIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            seriesIds = await DueSeriesIdsAsync(
                db, await sourceAvailability.DisabledAsync(ct), DateTime.UtcNow + DueSlack, ct);
        }

        var done = 0;
        try
        {
            // Each source has its own rate limiter, so a few series at once only overlap their waits.
            // Most overdue first, so one slow or broken source can't keep starving the same tail.
            await Parallel.ForEachAsync(
                seriesIds,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSeries, CancellationToken = ct },
                async (seriesId, token) =>
                {
                    try
                    {
                        await RefreshSeriesAsync(seriesId, token, ChapterListingDepth.NewestFirst);
                        Interlocked.Increment(ref done);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Refresh failed for series {SeriesId}", seriesId);
                    }
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown, not a broken series: end the pass rather than walking the rest of the library.
            logger.LogInformation("Refresh cancelled after {Done} of {Total} series", done, seriesIds.Count);
        }
        finally
        {
            if (seriesIds.Count > 0)
            {
                await ReleaseBrowsersIfIdleAsync();
            }
        }
    }

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(
            Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));

    internal async Task ReleaseBrowsersIfIdleAsync()
    {
        if (browsers is null || queue.Busy)
        {
            return;
        }

        if (ResolveBrowserIdleMinutes() <= 0)
        {
            return;
        }

        var closed = false;
        foreach (var browser in browsers)
        {
            if (!browser.IsRunning)
            {
                continue;
            }

            try
            {
                closed |= await browser.ReleaseIfIdleAsync(TimeSpan.Zero);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not close the {Browser} browser after monitored refresh", browser.BrowserName);
            }
        }

        if (closed)
        {
            NativeHeap.Trim();
        }
    }

    /// <summary>
    /// Queues the chapters a volume hold kept back once nothing holds them any more: the proposal was
    /// answered or lapsed, or the release finished without bringing them. A chapter that got a file,
    /// is no longer wanted or is already queued is just forgotten.
    /// </summary>
    internal async Task ReleaseDeferredAsync(CancellationToken ct)
    {
        if (deferrals is null)
        {
            return;
        }

        foreach (var seriesId in deferrals.SeriesIds)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var ids = deferrals.For(seriesId);
                var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
                    .Select(s => new { s.Title, s.MonitorNewItems, s.ArchivedAt, s.PendingImportLink })
                    .FirstOrDefaultAsync(ct);
                if (series is null || series.ArchivedAt is not null ||
                    series.MonitorNewItems is NewChapterMonitorMode.Smart or NewChapterMonitorMode.None)
                {
                    deferrals.Settle(seriesId, ids);
                    continue;
                }

                if (series.PendingImportLink != PendingImportLink.None)
                {
                    continue;
                }

                var hold = await scope.ServiceProvider.GetRequiredService<VolumeFirstGate>().CheckAsync(seriesId, ct);
                var chapters = await db.Chapters.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
                var gone = ids.Except(chapters.Where(Chapter.IsMissing).Select(c => c.Id)).ToList();
                var due = chapters.Where(c => Chapter.IsMissing(c) && !hold.Holds(c)).Select(c => c.Id).ToList();
                deferrals.Settle(seriesId, gone);
                if (due.Count == 0)
                {
                    continue;
                }

                var result = await queue.EnqueueChaptersAsync(due, DownloadOrigin.MonitorRefresh, null, ct);
                if (result.Error is not null && result.Queued.Count == 0)
                {
                    logger.LogWarning("Series {SeriesId}: could not queue chapters after the volume hold: {Error}",
                        seriesId, result.Error);
                    continue;
                }

                // Already queued counts as settled: the enqueue drops a chapter with a live row.
                deferrals.Settle(seriesId, due);
                logger.LogInformation("Series {SeriesId}: queued {Count} chapter(s) the volume hold had kept back",
                    seriesId, result.Queued.Count);
                if (result.Queued.Count > 0)
                {
                    await batches.QueuedAsync(seriesId, series.Title, [.. result.Queued.Select(item => item.Id)],
                        DownloadOrigin.MonitorRefresh);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not release the volume hold of series {SeriesId}", seriesId);
            }
        }
    }

    private const int MaxParallelSeries = 3;

    /// <summary>
    /// One series, in its own DI scope. The scope is per-series and not per-job on purpose: a single
    /// <see cref="MakiDbContext"/> held across the whole pass accumulates every chapter row it loads
    /// in the change tracker, and each per-series <c>SaveChangesAsync</c> then runs DetectChanges over
    /// all of them. Cost per series grows with how many came before it, so a large library turned the
    /// refresh quadratic - burning CPU and holding SQLite's writer long enough to stall live requests.
    /// Only the scheduled pass lists newest-first sources partially; recovery and restore walk it all.
    /// </summary>
    internal async Task RefreshSeriesAsync(
        int seriesId, CancellationToken ct, ChapterListingDepth depth = ChapterListingDepth.Full,
        IReadOnlyCollection<int>? mappingIds = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // Checked here as well as in RefreshableSeriesIdsAsync, since health recovery calls this
        // directly: until a library import links its files, every chapter it has reads as missing.
        if (await db.Series.AnyAsync(s => s.Id == seriesId && s.PendingImportLink != PendingImportLink.None, ct))
        {
            return;
        }

        var chapterSync = scope.ServiceProvider.GetRequiredService<ChapterSyncService>();

        var newChapterIds = mappingIds is null
            ? await chapterSync.SyncSeriesAsync(seriesId, depth, ct)
            : await chapterSync.SyncMappingsAsync(seriesId, mappingIds, ct);
        await QueueNewChaptersAsync(scope.ServiceProvider, db, seriesId, newChapterIds, ct);
    }

    /// <summary>
    /// Queues the wanted ones among <paramref name="newChapterIds"/> and announces them, under the same
    /// rules wherever they were found: Smart keeps its own pace, a burst over the bulk hold threshold
    /// waits, and a pending volume release holds what it covers. Source discovery uses this for the
    /// chapters a newly linked source brought.
    /// </summary>
    internal async Task QueueNewChaptersAsync(
        IServiceProvider services, MakiDbContext db, int seriesId, List<int> newChapterIds, CancellationToken ct)
    {
        var wanted = await db.Chapters
            .Where(c => newChapterIds.Contains(c.Id) && c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null)
            .Select(c => c.Id)
            .ToListAsync(ct);

        if (wanted.Count == 0)
        {
            return;
        }

        var series = await db.Series.Where(s => s.Id == seriesId)
            .Select(s => new { s.Title, s.RootFolderId, s.MonitorNewItems }).FirstOrDefaultAsync(ct);

        // Smart drip-feeds against reading progress, so it must own its own queueing — bulk-grabbing
        // everything the moment it is listed is the exact behaviour it exists to avoid. New chapters
        // are still synced and still count toward the series total; SmartDownloadJob picks them up
        // when the reader gets close. This gate used to be implicit: Chapter.MonitoredUnder returned
        // false for Smart, so the predicate above simply never matched. It matches now.
        var smart = series?.MonitorNewItems == NewChapterMonitorMode.Smart;

        // A burst this size is almost never a release. It is a source renumbering or backfilling its
        // list, and queueing it downloads the whole series in one go. The chapters stay wanted, so
        // "Search missing" still gets them once someone has looked.
        var threshold = smart ? 0 : await BulkHoldThresholdAsync(services.GetRequiredService<IAppSettings>(), ct);
        var held = threshold > 0 && wanted.Count > threshold;

        // With volume first on, chapters a pending volume release covers wait for it. They stay wanted,
        // anything past the release's last volume is queued as usual, and the held ones are tried again
        // once the hold ends (ReleaseDeferredAsync).
        var volumeHold = false;
        if (!smart && !held && await services.GetRequiredService<IAppSettings>()
                .GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true")
        {
            var hold = await services.GetRequiredService<VolumeFirstGate>().CheckAsync(seriesId, ct);
            if (hold.Active)
            {
                var chapters = await db.Chapters.AsNoTracking().Where(c => wanted.Contains(c.Id)).ToListAsync(ct);
                var heldIds = chapters.Where(hold.Holds).Select(c => c.Id).ToHashSet();
                deferrals?.Add(seriesId, heldIds);
                volumeHold = heldIds.Count == wanted.Count;
                if (heldIds.Count > 0 && !volumeHold)
                {
                    logger.LogInformation(
                        "Series {SeriesId}: {Count} new chapter(s) wait for a volume release ({Reason})",
                        seriesId, heldIds.Count, hold.Reason);
                    wanted = wanted.Where(id => !heldIds.Contains(id)).ToList();
                }
            }
        }

        var deferred = smart || volumeHold;

        var queuedItemIds = new List<int>();
        string? enqueueError = null;
        if (!deferred && !held)
        {
            var result = await queue.EnqueueChaptersAsync(wanted, DownloadOrigin.MonitorRefresh, null, ct);
            queuedItemIds.AddRange(result.Queued.Select(item => item.Id));
            if (result.Error is not null)
            {
                if (queuedItemIds.Count == 0)
                {
                    throw new InvalidOperationException(result.Error);
                }

                enqueueError = result.Error;
            }
        }

        // A partial enqueue announces only what actually went into the queue.
        var announced = enqueueError is null ? wanted.Count : queuedItemIds.Count;

        if (held)
        {
            logger.LogWarning(
                "Series {SeriesId}: found {Count} new chapter(s), more than the bulk hold threshold of {Threshold}; not queued",
                seriesId, wanted.Count, threshold);
        }
        else
        {
            logger.LogInformation(
                volumeHold ? "Series {SeriesId}: found {Count} new chapter(s), waiting for its volume release"
                : smart ? "Series {SeriesId}: found {Count} new chapter(s), left to Smart Download"
                      : "Series {SeriesId}: queued {Count} new chapter(s)",
                seriesId, announced);
        }

        var locale = await locales.DefaultAsync();
        var title = series?.Title ?? localizer.GetFor(locale, "inbox.unknownSeries");

        // Two messages rather than one with a `select`, because "available" and "queued for
        // download" are different sentences, not two words in the same one.
        var bodyKey = held ? "notify.chapters.held.body"
            : deferred ? "notify.chapters.available.body"
            : "notify.chapters.queued.body";
        notifications.Dispatch(NotificationEventType.NewChapterAvailable, new NotificationMessage(
            NotificationEventType.NewChapterAvailable,
            Title: localizer.GetFor(locale, "notify.chapters.available.title"),
            Body: localizer.GetFor(locale, bodyKey, new { series = title, count = announced }),
            SeriesTitle: title,
            SeriesId: seriesId));

        if (series is not null)
        {
            // {series} is filled at read time from SeriesId, not from `title` here, so somebody
            // whose ui.titlelanguage is Japanese reads the Japanese title in their bell.
            inbox.Raise(InboxEventType.NewChapterAvailable, new InboxMessage(
                    Key: held ? "inbox.chapters.held" : deferred ? "inbox.chapters.available" : "inbox.chapters.queued",
                    Params: InboxMessage.Args(new { count = announced }),
                    SeriesId: seriesId,
                    Url: $"/series/{seriesId}"),
                InboxAudience.SeriesTrackers(seriesId, series.RootFolderId));
        }

        if (queuedItemIds.Count > 0)
        {
            // The message above already announced the count, so the batch only owes a
            // summary once every one of those chapters has finished (or failed).
            await batches.QueuedAsync(seriesId, title, queuedItemIds, DownloadOrigin.MonitorRefresh, announce: false);
        }

        if (enqueueError is not null)
        {
            throw new InvalidOperationException(enqueueError);
        }
    }

    /// <summary>Queues the chapters <see cref="ChapterFoldService"/> made and found newly wanted, series by series.</summary>
    internal static async Task QueueJoinedAsync(
        IServiceProvider services, MakiDbContext db, IReadOnlyCollection<(int SeriesId, int ChapterId)> joined, ILogger logger,
        CancellationToken ct)
    {
        foreach (var series in joined.GroupBy(j => j.SeriesId))
        {
            try
            {
                await ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(services)
                    .QueueNewChaptersAsync(services, db, series.Key, [.. series.Select(j => j.ChapterId)], ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not queue the joined chapters of series {SeriesId}", series.Key);
            }
        }
    }

    internal const int DefaultBulkHoldThreshold = 5;

    /// <summary><see cref="SettingKeys.MonitoringBulkHoldThreshold"/>; 0 means never hold.</summary>
    internal static async Task<int> BulkHoldThresholdAsync(IAppSettings settings, CancellationToken ct) =>
        int.TryParse(await settings.GetAsync(SettingKeys.MonitoringBulkHoldThreshold, ct),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold) && threshold >= 0
            ? threshold
            : DefaultBulkHoldThreshold;

    /// <summary>
    /// Ids of series worth refreshing: any with an enabled source mapping that is either not
    /// Completed, has no known chapter total, or does not yet hold a chapter whose number reaches
    /// that total. Compared against the highest chapter number we hold, not the count — sources
    /// list specials and one-shots MangaBaka doesn't count, so a count comparison reads as "ahead"
    /// (244 vs 240) on a series that is actually exactly in step.
    /// <paramref name="disabledSources"/> are the globally switched-off sources; their mappings
    /// don't count as enabled, so a series left with none is not refreshed. A library import still
    /// owing its link stage waits too: until it links, every chapter it already has reads as missing.
    /// </summary>
    internal static Task<List<int>> RefreshableSeriesIdsAsync(
        MakiDbContext db, List<string> disabledSources, CancellationToken ct = default) =>
        Refreshable(db, disabledSources).Select(s => s.Id).ToListAsync(ct);

    /// <summary>How often the job wakes. It only picks up series that are due, so a tick is cheap.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A series due within half a tick goes now, so a 30-minute plan lands on every second tick
    /// instead of slipping to the third.
    /// </summary>
    private static readonly TimeSpan DueSlack = Tick / 2;

    /// <summary>The trigger of the job's schedule (Program.cs).</summary>
    internal const string TriggerName = "refresh-monitored";

    /// <summary>The first run, counted from the next one on, that checks a series due at <paramref name="dueAt"/>.</summary>
    internal static DateTime FirstRunFor(DateTime dueAt, DateTime nextRun) =>
        dueAt <= nextRun + DueSlack ? nextRun : nextRun + Tick * Math.Ceiling((dueAt - DueSlack - nextRun) / Tick);

    /// <summary>
    /// <see cref="RefreshableSeriesIdsAsync"/> narrowed to series whose <see cref="Series.NextCheckAt"/>
    /// has come (or was never set), most overdue first.
    /// </summary>
    internal static async Task<List<int>> DueSeriesIdsAsync(
        MakiDbContext db, List<string> disabledSources, DateTime dueBy, CancellationToken ct = default)
    {
        var due = await Refreshable(db, disabledSources)
            .Where(s => s.NextCheckAt == null || s.NextCheckAt <= dueBy)
            .Select(s => new { s.Id, s.NextCheckAt })
            .ToListAsync(ct);
        return due.OrderBy(s => s.NextCheckAt ?? DateTime.MinValue).Select(s => s.Id).ToList();
    }

    internal static IQueryable<Series> Refreshable(MakiDbContext db, List<string> disabledSources) =>
        db.Series
            .Active()
            .Where(s => s.SourceMappings.Any(m => m.Enabled && !disabledSources.Contains(m.SourceName)))
            .Where(s => s.PendingImportLink == PendingImportLink.None)
            .Where(s => s.Status != SeriesStatus.Completed
                        || s.TotalChapters == null
                        || !db.Chapters.Where(c => c.SeriesId == s.Id).Any(c => c.Number >= s.TotalChapters));
}
