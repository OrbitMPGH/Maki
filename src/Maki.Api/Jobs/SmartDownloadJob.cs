using System.Collections.Concurrent;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Runs on its own five-minute trigger. Reading progress that feeds
/// <see cref="SeriesNeedingTopUpAsync"/> comes from the built-in reader as much as from Kavita, so
/// this must not depend on a scrobble sync having just run, Kavita/tracker-less installs would
/// never top up.
/// <para>
/// The scan is bounded to Smart-monitored series and takes three queries however many there are.
/// It still starts with a single existence check: most installs use Smart on nothing at all, and
/// without that check they pay for a settings read and the scan on every tick forever.
/// </para>
/// <para>
/// This job writes no chapter state. It used to rewrite every <see cref="Chapter.Wanted"/> flag in a
/// series on each top-up so only its current window stayed set, which meant the user's own choices
/// never survived a tick and every count surface read the window instead of the series. The window
/// is now just <see cref="Chapter.NextWanted"/>, evaluated here and thrown away; re-running is safe
/// because <c>DownloadQueueService.EnqueueChaptersAsync</c> already drops an already-queued chapter
/// and a downloaded one leaves the candidate set on its own.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class SmartDownloadJob(
    MakiDbContext db,
    VolumeSubstitution downloads,
    SettingsService settings,
    SourceScoutService scout,
    VolumeFirstGate volumeFirst,
    ChapterFoldChecks foldChecks,
    ILogger<SmartDownloadJob> logger) : IJob
{
    public static readonly JobKey Key = new("smart-download");

    // Series already reported as skipped, with why. The job is built per run, so this is static: a
    // series that stays unmapped would otherwise be warned about every five minutes.
    private static readonly ConcurrentDictionary<int, string> Skipped = new();

    public const int MinChapters = 1, MaxChaptersLeft = 10, MaxChaptersPerBatch = 20;

    /// <summary>A stored 0 (from before the save was validated) would queue nothing, so reads clamp it.</summary>
    public static int ClampChaptersLeft(int value) => Math.Clamp(value, MinChapters, MaxChaptersLeft);

    public static int ClampBatchSize(int value) => Math.Clamp(value, MinChapters, MaxChaptersPerBatch);

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;

        // Nothing is Smart-monitored, so there is no work this tick and no reason to read settings
        // or walk the table. One indexed-free scan that stops at the first match, against a job that
        // otherwise fires 288 times a day on an install that never opted in.
        if (!await db.Series.AnyAsync(s => s.MonitorNewItems == NewChapterMonitorMode.Smart, ct))
        {
            return;
        }

        var limit = ClampChaptersLeft(
            int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersLeft, ct), out var l) ? l : 5);
        var batchSize = ClampBatchSize(
            int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var n) ? n : 10);
        var maxAttempts = int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var m)
            ? m
            : 5;

        var scoutOnMatch = await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true";

        var dueSeries = await SeriesNeedingTopUpAsync(db, limit, ct);

        foreach (var (series, after, afterVolume, read) in dueSeries)
        {
            var chapters = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == series.Id).ToListAsync(ct);
            var ahead = Ahead(chapters, after, afterVolume, read).ToList();

            // Caught up: every batch below is drawn from the missing wanted chapters past the reader,
            // so with none there is nothing to queue. A series with nothing on disk (no chapters listed
            // yet, say) may still need its scout started for when chapters arrive.
            if (!ahead.Any(Chapter.IsMissing))
            {
                if (!chapters.Any(c => c.ChapterFileId != null))
                {
                    await WaitsForMeasurementAsync(db, scout, series.Id, chapters, scoutOnMatch, ct);
                }

                continue;
            }

            if (foldChecks.Running(series.Id) || await WaitsForMeasurementAsync(db, scout, series.Id, chapters, scoutOnMatch, ct))
            {
                logger.LogDebug("Smart Download is waiting for the sources of series {SeriesId} to be measured or its split chapters checked", series.Id);
                continue;
            }

            if (await PreviousBatchPendingAsync(db, chapters, maxAttempts, DateTime.UtcNow, ct))
            {
                continue;
            }

            var hold = await volumeFirst.CheckAsync(series.Id, ct);
            var latest = await LatestRowsAsync(db, chapters, ct);
            var backingOff = BackingOff(latest, maxAttempts, DateTime.UtcNow);
            var walls = WaitingOnManualRetry(latest);
            var byVolume = Chapter.NumbersRestart(chapters);
            var missing = Chapter.NextWanted(BeforeWall(ahead, walls, byVolume), batchSize, backingOff, byVolume);
            if (hold.Active)
            {
                // Smart reads in order, so a volume release covering the next chapter holds the whole batch.
                var byId = chapters.ToDictionary(c => c.Id);
                missing = missing.TakeWhile(id => !hold.Holds(byId[id])).ToList();
            }

            if (missing.Count == 0)
            {
                continue;
            }

            var queued = await downloads.QueueAsync(series.Id, series.Title, missing, DownloadOrigin.SmartDownload, null, ct);
            if (queued.Error is EnqueueRefusedException.NoMapping or EnqueueRefusedException.HealthReview)
            {
                if (Skipped.TryGetValue(series.Id, out var reported) && reported == queued.Error)
                {
                    logger.LogDebug("Smart Download still skipping series {SeriesId}: {Reason}", series.Id, queued.Error);
                }
                else
                {
                    Skipped[series.Id] = queued.Error;
                    logger.LogWarning("Smart Download skipped series {SeriesId}: {Reason}", series.Id, queued.Error);
                }
            }

            if (queued is { Chapters: 0, Volumes: 0 })
            {
                continue;
            }

            Skipped.TryRemove(series.Id, out _);
            logger.LogInformation("Smart Download queued {Chapters} chapters and {Volumes} volumes for series {SeriesId}",
                queued.Chapters, queued.Volumes, series.Id);
        }
    }

    /// <summary>Queues a run without waiting for it. Never throws: a missed trigger waits for the next tick.</summary>
    public static async Task TriggerAsync(ISchedulerFactory schedulerFactory, ILogger logger)
    {
        try
        {
            var scheduler = await schedulerFactory.GetScheduler();
            await scheduler.TriggerJob(Key);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not trigger Smart Download");
        }
    }

    /// <summary>
    /// Whether the series has to wait for its sources to be measured. A batch takes its source when it is
    /// queued, so one queued while <see cref="SourceScoutService"/> is still sampling goes to a source
    /// ranked on guesses. Any running scout holds the series. With scout-on-match on, a series with
    /// nothing on disk and no measurement at all gets a scout started here, which covers a restart that
    /// lost the run started after matching. A scout that already finished in this process never holds it
    /// again, even when it measured nothing, or a source that cannot be sampled would block the series.
    /// </summary>
    internal static async Task<bool> WaitsForMeasurementAsync(
        MakiDbContext db, SourceScoutService scout, int seriesId, IEnumerable<Chapter> chapters, bool scoutOnMatch,
        CancellationToken ct)
    {
        var run = scout.Snapshot(seriesId);
        if (run is { Running: true })
        {
            return true;
        }

        if (!scoutOnMatch || run is not null || chapters.Any(c => c.ChapterFileId != null) ||
            await SourceQualitySamples.OfChapters(db).AnyAsync(s => s.SeriesId == seriesId, ct))
        {
            return false;
        }

        scout.Start(seriesId);
        return true;
    }

    /// <summary>
    /// Wanted, missing chapters whose latest queue row failed and is not due again: still inside its
    /// retry backoff, out of attempts, or failed for a reason only a manual retry may revisit (a
    /// paywall). A chapter waiting out early access is skipped too. Enqueueing only dedupes against active rows, so without this every tick queued a
    /// fresh row for a failing chapter, bypassing both the backoff and the cap, and a chapter no
    /// source carries held its place in the window forever.
    /// </summary>
    internal static async Task<HashSet<int>> BackingOffAsync(
        MakiDbContext db, IEnumerable<Chapter> chapters, int maxAttempts, DateTime now, CancellationToken ct) =>
        BackingOff(await LatestRowsAsync(db, chapters, ct), maxAttempts, now);

    private static HashSet<int> BackingOff(List<LatestRow> latest, int maxAttempts, DateTime now) =>
        latest
            .Where(r => r.Status == QueueStatus.Waiting ||
                        (r.Status == QueueStatus.Failed &&
                         (r.RetryCount >= maxAttempts || r.NextAttempt > now || r.WaitsOnManualRetry)))
            .Select(r => r.ChapterId)
            .ToHashSet();

    /// <summary>Wanted, missing chapters whose latest row is a plain download only a manual retry may revisit.</summary>
    internal static async Task<HashSet<int>> WaitingOnManualRetryAsync(
        MakiDbContext db, IEnumerable<Chapter> chapters, CancellationToken ct) =>
        WaitingOnManualRetry(await LatestRowsAsync(db, chapters, ct));

    private static HashSet<int> WaitingOnManualRetry(List<LatestRow> latest) =>
        latest
            .Where(r => r.Status == QueueStatus.Failed && r.WaitsOnManualRetry)
            .Select(r => r.ChapterId)
            .ToHashSet();

    /// <summary>
    /// The chapters up to the lowest one waiting on a manual retry. Smart downloads for reading in
    /// order, and the reader has to buy that chapter before going on anyway, so walking a paywalled
    /// tail would only fail every chapter in it, a batch per tick. One-shots have no number and stay in.
    /// </summary>
    /// <param name="byVolume">Whether the numbers start over in each volume.</param>
    internal static IEnumerable<Chapter> BeforeWall(
        IEnumerable<Chapter> chapters, IReadOnlySet<int> walls, bool byVolume = false)
    {
        var list = chapters.ToList();
        if (byVolume)
        {
            var places = list.Where(c => c.Number is not null && walls.Contains(c.Id)).Select(Chapter.PlaceByVolume).ToList();
            return places.Count == 0 ? list : list.Where(c => c.Number is null || Chapter.PlaceByVolume(c).CompareTo(places.Min()) <= 0);
        }

        var wall = list.Where(c => c.Number is not null && walls.Contains(c.Id)).Min(c => c.Number);
        return wall is null ? list : list.Where(c => c.Number is null || c.Number <= wall);
    }

    private sealed record LatestRow(
        int ChapterId, QueueStatus Status, int RetryCount, DateTime? NextAttempt, bool WaitsOnManualRetry);

    private static async Task<List<LatestRow>> LatestRowsAsync(
        MakiDbContext db, IEnumerable<Chapter> chapters, CancellationToken ct)
    {
        var candidates = chapters.Where(Chapter.IsMissing).Select(c => c.Id).ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        return
        [
            .. (await RowsAsync(db.DownloadQueue, candidates, ct))
                .GroupBy(r => r.ChapterId)
                .Select(g => g.MaxBy(r => r.Row.Id)!)
                .Select(r => new LatestRow(r.ChapterId, r.Row.Status, r.Row.RetryCount, r.Row.NextAttempt,
                    r.Row.Plain && ManualRetryOnly(r.Row.ErrorKey)))
        ];
    }

    private sealed record Row(
        int Id, int? ChapterId, QueueStatus Status, int RetryCount, DateTime? NextAttempt, string? ErrorKey, bool Plain,
        string? ReleaseInfoJson);

    private sealed record ChapterRow(int ChapterId, Row Row);

    /// <summary>
    /// The queue rows of these chapters. A volume taken in place of some of them counts as a row of each, until it
    /// settles: from then on what became of them is up to their own rows.
    /// </summary>
    private static async Task<List<ChapterRow>> RowsAsync(
        IQueryable<DownloadQueueItem> queue, List<int> chapterIds, CancellationToken ct)
    {
        var wanted = chapterIds.ToHashSet();
        var rows = await Select(queue.Where(q => q.ChapterId != null && chapterIds.Contains(q.ChapterId.Value)));
        var volumes = await Select(DirectReleaseService.StandingIn(queue)
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled));
        return
        [
            .. rows.Select(r => new ChapterRow(r.ChapterId!.Value, r)),
            .. volumes.SelectMany(r => DirectReleaseService.RequestedIn(r.ReleaseInfoJson).Where(wanted.Contains)
                .Select(id => new ChapterRow(id, r)))
        ];

        Task<List<Row>> Select(IQueryable<DownloadQueueItem> from) => from
            .Select(q => new Row(q.Id, q.ChapterId, q.Status, q.RetryCount, q.NextAttempt, q.ErrorKey,
                q.UpgradeInfoJson == null && q.Origin != DownloadOrigin.Upgrade, q.ReleaseInfoJson))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Whether an earlier Smart batch is still being worked on: one of its chapters is queued or
    /// downloading, or failed and waiting out its backoff. A series whose downloads all fail stays
    /// due, and queueing the next batch past the backing-off one would walk the whole series a batch
    /// per tick. A chapter out of attempts no longer holds the series back, and neither does one
    /// parked for early access (that waits hours or days without spending an attempt) or one only a
    /// manual retry may revisit.
    /// </summary>
    internal static async Task<bool> PreviousBatchPendingAsync(
        MakiDbContext db, IEnumerable<Chapter> chapters, int maxAttempts, DateTime now, CancellationToken ct)
    {
        var candidates = chapters.Where(Chapter.IsMissing).Select(c => c.Id).ToList();
        if (candidates.Count == 0)
        {
            return false;
        }

        return (await RowsAsync(db.DownloadQueue.Where(q => q.Origin == DownloadOrigin.SmartDownload), candidates, ct))
            .GroupBy(r => r.ChapterId)
            .Select(g => g.MaxBy(r => r.Row.Id)!.Row)
            .Any(r => r.Status is not (QueueStatus.Completed or QueueStatus.Failed or QueueStatus.Cancelled or QueueStatus.Waiting) ||
                      (r.Status == QueueStatus.Failed && !ManualRetryOnly(r.ErrorKey) &&
                       r.RetryCount < maxAttempts && r.NextAttempt > now));
    }

    private static bool ManualRetryOnly(string? errorKey) =>
        errorKey is not null && DownloadQueueService.ManualRetryOnlyErrorKeys.Contains(errorKey);

    /// <summary>
    /// The chapters past the reader's position. A batch starts there rather than at the lowest missing
    /// chapter: a series read up to 40 on a tracker with nothing on disk would otherwise download
    /// 1-10, which nobody is going to read. One-shots have no number and stay in, sorted last.
    /// </summary>
    /// <param name="afterVolume">The last volume read, for a series without chapter numbers.</param>
    /// <param name="read">The chapters up to the reader's place, for a series whose numbers start over in each volume.</param>
    internal static IEnumerable<Chapter> Ahead(
        IEnumerable<Chapter> chapters, decimal? after, double? afterVolume = null, IReadOnlySet<int>? read = null) =>
        read is not null ? chapters.Where(c => !read.Contains(c.Id))
        : afterVolume is { } volume ? chapters.Where(c => !Chapter.IsVolumeEntry(c) || c.Volume > volume)
        : after is { } position ? chapters.Where(c => c.Number is null || c.Number > position)
        : chapters;

    /// <summary>What the job reads of a Smart series.</summary>
    /// <param name="VolumesOnly">It has whole volumes and no numbered chapter, so reading is measured in volumes.</param>
    internal sealed record SmartSeries(int Id, string Title, bool VolumesOnly);

    internal sealed record TopUp(
        SmartSeries Series, decimal? After, double? AfterVolume = null, IReadOnlySet<int>? Read = null);

    /// <summary>
    /// Smart-monitored series due for a top-up, with the position the batch starts after.
    /// <list type="bullet">
    /// <item>Nobody has read it yet: due only while nothing wanted is on disk, so a new series gets
    /// its first batch on its own and then waits for someone to start reading.</item>
    /// <item>Someone has: due once the downloaded, unread chapters past the furthest reader number
    /// <paramref name="limit"/> or fewer, including none at all. A series without chapter numbers counts
    /// whole volumes past the last one read instead, and one whose numbers start over in each volume goes by the
    /// chapters read, since its mark stands still from the second volume on.</item>
    /// </list>
    /// A library import still owing its link stage is never due: its files are on disk but no
    /// chapter points at them yet, so it reads as an empty series and would download what it has.
    /// </summary>
    internal static async Task<List<TopUp>> SeriesNeedingTopUpAsync(
        MakiDbContext db, int limit, CancellationToken ct)
    {
        var smartSeries = await db.Series
            .AsNoTracking()
            .Active()
            .Where(s => s.MonitorNewItems == NewChapterMonitorMode.Smart && s.PendingImportLink == PendingImportLink.None)
            .Select(s => new SmartSeries(s.Id, s.Title,
                db.Chapters.Any(c => c.SeriesId == s.Id && c.Number == null && !c.IsOneShot && c.Volume != null) &&
                !db.Chapters.Any(c => c.SeriesId == s.Id && c.Number != null)))
            .ToListAsync(ct);
        if (smartSeries.Count == 0)
        {
            return [];
        }

        var ids = smartSeries.Select(s => s.Id).ToList();

        // Wanted is the whole eligibility rule, so a chapter the user doesn't want must not count as
        // backlog either, or an unwanted special sitting unread would hold the series permanently
        // "not due" and top-ups would stop.
        var downloaded = (await db.Chapters
                .Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null && c.Wanted)
                .Select(c => new { c.SeriesId, c.Number, c.Volume, c.IsOneShot })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId);

        // The furthest mark across every reader: the files are shared, and pre-downloading for the
        // furthest reader covers everyone behind them. A series can also carry more than one state
        // (two Kavita series resolving to one local series). No user filter belongs here; this job
        // runs unrestricted on purpose.
        var positions = await db.ReadingStates
            .Where(s => s.SeriesId != null && ids.Contains(s.SeriesId.Value))
            .GroupBy(s => s.SeriesId!.Value)
            .Select(g => new { SeriesId = g.Key, Max = g.Max(s => s.MaxChapter), MaxVolume = g.Max(s => s.MaxVolume) })
            .ToDictionaryAsync(x => x.SeriesId, ct);

        var restarting = (await db.Chapters
                .Where(c => ids.Contains(c.SeriesId) && c.Number == 1 && c.Volume != null)
                .Select(c => new { c.SeriesId, c.Number, c.Volume, c.Language })
                .ToListAsync(ct))
            .GroupBy(c => c.SeriesId)
            .Where(g => VolumeNumbering.Restarts(g.Select(c => (c.Number, c.Volume, c.Language))))
            .Select(g => g.Key)
            .ToHashSet();

        var due = new List<TopUp>();
        foreach (var series in smartSeries)
        {
            var onDisk = downloaded[series.Id].ToList();
            if (!positions.TryGetValue(series.Id, out var max))
            {
                if (onDisk.Count == 0)
                {
                    due.Add(new TopUp(series, null));
                }

                continue;
            }

            if (series.VolumesOnly)
            {
                if (onDisk.Count(c => !c.IsOneShot && c.Volume > max.MaxVolume) <= limit)
                {
                    due.Add(new TopUp(series, null, max.MaxVolume));
                }

                continue;
            }

            if (restarting.Contains(series.Id))
            {
                var chapters = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == series.Id).ToListAsync(ct);
                var read = await ReadByVolumeAsync(db, series.Id, chapters, max.Max, max.MaxVolume, ct);
                if (chapters.Count(c => c.ChapterFileId != null && c.Wanted && c.Number != null && !read.Contains(c.Id)) <= limit)
                {
                    due.Add(new TopUp(series, null, Read: read));
                }

                continue;
            }

            // A mark outside decimal's range (a bad import) would fail the whole run for every series.
            decimal after;
            try
            {
                after = (decimal)max.Max;
            }
            catch (OverflowException)
            {
                continue;
            }

            if (onDisk.Count(c => c.Number > after) <= limit)
            {
                due.Add(new TopUp(series, after));
            }
        }

        return due;
    }

    /// <summary>
    /// The chapters behind the readers: in each volume those up to the furthest one anybody finished, and the whole of
    /// a volume nobody began that comes before one they did. Not everything before the furthest place, since older
    /// versions read and downloaded chapter 1 of every volume before chapter 2 of any. With none finished here
    /// (progress from a tracker), the marks say how far: the whole volumes, or without any the chapters of the first
    /// one. A chapter mark beside whole volumes may belong to any of them, so it is not used.
    /// </summary>
    private static async Task<HashSet<int>> ReadByVolumeAsync(
        MakiDbContext db, int seriesId, List<Chapter> chapters, double maxChapter, double maxVolume, CancellationToken ct)
    {
        var finished = (await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => p.SeriesId == seriesId && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();
        var placed = chapters.Where(c => c.Number is not null || Chapter.IsVolumeEntry(c)).ToList();
        var read = placed.Where(c => finished.Contains(c.Id)).ToList();
        var furthest = read.GroupBy(c => Chapter.PlaceByVolume(c).Volume)
            .ToDictionary(g => g.Key, g => g.Max(c => Chapter.PlaceByVolume(c).Number));
        // A prologue or an extra listed without a volume says nothing about the volumes.
        var reached = read.Where(c => c.Volume is not null || (c.Number >= 1 && !Chapter.IsSpecial(c.Number)))
            .Max(c => (int?)Chapter.PlaceByVolume(c).Volume);
        var first = placed.Min(c => c.Volume);
        return [.. placed.Where(Behind).Select(c => c.Id)];

        bool Behind(Chapter c)
        {
            var (volume, number) = Chapter.PlaceByVolume(c);
            if (furthest.TryGetValue(volume, out var upTo))
            {
                return number <= upTo;
            }

            return reached is not null
                ? volume < reached
                : c.Volume is not null && (maxVolume >= 1 ? c.Volume <= maxVolume : c.Volume == first && (double?)c.Number <= maxChapter);
        }
    }
}
