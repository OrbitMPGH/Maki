using Maki.Core.Configuration;
using System.Linq.Expressions;
using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace Maki.Api.Services;

/// <summary>
/// The Library list's rows, built one way for every caller: <c>GET series</c>, <c>GET series/summary</c>
/// and the custom rails that evaluate a saved Library filter on the server. Every per-series
/// aggregate is one grouped query, never one per series.
/// </summary>
internal static class LibraryListRows
{
    private const int OverviewMaxChars = 240;

    private sealed record SeriesListRow(
        int Id,
        string Title,
        string SortTitle,
        string? OriginalTitle,
        List<LocalizedTitle> AltTitles,
        SeriesStatus Status,
        string? Type,
        string? Overview,
        int? Year,
        List<string> Genres,
        List<string> Tags,
        string? ContentRating,
        NewChapterMonitorMode MonitorNewItems,
        int RootFolderId,
        string FolderName,
        string? CoverPath,
        DateTime? LastMetadataRefresh,
        int? TotalChapters,
        string? AuthorStory,
        string? AuthorArt,
        string? Publisher,
        int? MangaBakaId,
        string? NumberingClash,
        DateTime Added,
        bool HasAnime,
        bool SourceMatchPending,
        PendingImportLink PendingImportLink,
        IncognitoMode Incognito,
        int? UpgradeProfileId,
        DateTime? ArchivedAt,
        int? ArchivedByUserId,
        ReadFileCleanup ReadFileCleanup,
        PageConversionOverride PageConversion,
        SeriesMetadataField LockedFields,
        DateTime? LastUpgradeScanUtc,
        int? LastUpgradeScanProbed,
        int? LastUpgradeScanQueued,
        int? LastUpgradeScanChecked,
        string? LastUpgradeScanSkipsJson,
        DateTime? NextCheckAt,
        DateTime? LastCheckAt);

    /// <param name="ids">The series to build, or null for every series the caller can see.</param>
    /// <param name="newChapters"><see cref="NewChapterCountsAsync"/> for the same series, when the caller reads it on another context meanwhile.</param>
    public static async Task<List<SeriesDto>> BuildAsync(
        MakiDbContext db, SourceAvailability sourceAvailability, MangaBakaLocalStore mangaBakaStore,
        IAppSettings appSettings, string? titleLanguage, ILogger logger, int[]? ids, CancellationToken ct,
        CoverAccentCache? accents = null, Task<Dictionary<int, int>>? newChapters = null)
    {
        var series = await ForSeries(db.Series.AsNoTracking(), ids, s => s.Id)
            .OrderBy(s => s.SortTitle)
            .Select(s => new SeriesListRow(
                s.Id,
                s.Title,
                s.SortTitle,
                s.OriginalTitle,
                s.AltTitles,
                s.Status,
                s.Type,
                s.Overview == null ? null : s.Overview.Substring(0, OverviewMaxChars + 1),
                s.Year,
                s.Genres,
                s.Tags,
                s.ContentRating,
                s.MonitorNewItems,
                s.RootFolderId,
                s.FolderName,
                s.CoverPath,
                s.LastMetadataRefresh,
                s.TotalChapters,
                s.AuthorStory,
                s.AuthorArt,
                s.Publisher,
                s.MangaBakaId,
                s.NumberingClash,
                s.Added,
                s.HasAnime,
                s.SourceMatchPending,
                s.PendingImportLink,
                s.Incognito,
                s.UpgradeProfileId,
                s.ArchivedAt,
                s.ArchivedByUserId,
                s.ReadFileCleanup,
                s.PageConversion,
                s.LockedFields,
                s.LastUpgradeScanUtc,
                s.LastUpgradeScanProbed,
                s.LastUpgradeScanQueued,
                s.LastUpgradeScanChecked,
                s.LastUpgradeScanSkipsJson,
                s.NextCheckAt,
                s.LastCheckAt))
            .ToListAsync(ct);
        var communityRatingsTask = CommunityRatingsAsync(mangaBakaStore, logger, series, ct);
        var switchesOff = series.Where(s => s.MonitorNewItems == NewChapterMonitorMode.None).Select(s => s.Id).ToHashSet();
        var chapterCounts = await ChapterTalliesAsync(
            ForSeries(db.Chapters, ids, c => c.SeriesId), ReadCounts.Read(db), switchesOff.Contains, ct,
            wholeLibrary: ids is null);

        // Active download work per series, so cards can show "queued"/"downloading" at a glance.
        var queueCounts = await ForSeries(db.DownloadQueue, ids, q => q.SeriesId)
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                        q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting)
            .GroupBy(q => q.SeriesId)
            .Select(g => new
            {
                SeriesId = g.Key,
                Queued = g.Count(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited),
                Downloading = g.Count(q => q.Status != QueueStatus.Queued && q.Status != QueueStatus.RateLimited),
            })
            .ToDictionaryAsync(x => x.SeriesId, ct);

        var readCounts = await ReadChapterCountsBySeriesAsync(db, ids, ct);

        // Flat join-table read; the SeriesTag query filter keeps it to series the caller can see.
        var tagIdsBySeries = (await ForSeries(db.SeriesTags, ids, x => x.SeriesId)
                .AsNoTracking()
                .ToListAsync(ct))
            .GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TagId).ToList());

        // One query for the caller's own per-series state — the query filter narrows it to their
        // rows, so a shared library shows each reader their own score and their own notification
        // mode with no per-series lookup. Unfiltered on Rating now that a row can exist for the
        // mode alone: filtering on it would report every muted-but-unrated series as Default.
        var userStates = await ForSeries(db.UserSeriesStates.OwnedByScopeUser(db), ids, x => x.SeriesId)
            .Select(x => new
            {
                x.SeriesId, x.Rating, x.ProvisionalRating, x.ProvisionalAtChapter, x.NotificationMode, x.Status,
                x.StatusAuto,
            })
            .ToDictionaryAsync(x => x.SeriesId, x => x, ct);
        var finishedIds = (await ForSeries(db.ReadingStates.OwnedByScopeUser(db), ids, r => r.SeriesId)
            .Where(r => r.Finished)
            .Select(r => r.SeriesId)
            .ToListAsync(ct)).ToHashSet();

        // Which sources each series is linked to, and which of those actually run. Two flat reads
        // grouped in memory rather than Include(s => s.SourceMappings) on the materialized list
        // above: the same shape as the tag read, and one query instead of one per series.
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var mappingsBySeries = (await ForSeries(db.SourceMappings, ids, m => m.SeriesId)
                .Select(m => new { m.SeriesId, m.SourceName, m.Enabled })
                .ToListAsync(ct))
            .GroupBy(m => m.SeriesId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // One grouped scan of ChapterFiles produces both distinct source names and per-series
        // size / newest-file totals. The query filter scopes it to visible series.
        var fileRollups = await ForSeries(db.ChapterFiles.AsNoTracking(), ids, f => f.SeriesId)
            .GroupBy(f => new { f.SeriesId, f.SourceName })
            .Select(g => new
            {
                g.Key.SeriesId,
                g.Key.SourceName,
                LastAdded = g.Max(f => f.DateAdded),
                Bytes = g.Sum(f => f.Size),
            })
            .ToListAsync(ct);
        var fileSourcesBySeries = new Dictionary<int, List<string>>();
        var fileStatsBySeries = new Dictionary<int, (DateTime LastAdded, long Bytes)>();
        foreach (var row in fileRollups)
        {
            if (!string.IsNullOrEmpty(row.SourceName))
            {
                if (!fileSourcesBySeries.TryGetValue(row.SeriesId, out var list))
                {
                    list = [];
                    fileSourcesBySeries[row.SeriesId] = list;
                }

                list.Add(row.SourceName);
            }

            if (fileStatsBySeries.TryGetValue(row.SeriesId, out var stats))
            {
                fileStatsBySeries[row.SeriesId] = (
                    row.LastAdded > stats.LastAdded ? row.LastAdded : stats.LastAdded,
                    stats.Bytes + row.Bytes);
            }
            else
            {
                fileStatsBySeries[row.SeriesId] = (row.LastAdded, row.Bytes);
            }
        }

        foreach (var list in fileSourcesBySeries.Values)
        {
            list.Sort();
        }

        // One grouped read. Only genuine reads date a series: watched ticks, bulk mark-reads
        // and Kavita syncs say nothing about when anyone read, mark-unread tombstones are the
        // opposite of a read, and a fully incognito series keeps no reading history. The series
        // join also keeps the aggregate to series the caller can see.
        var lastReadBySeries = await ForSeries(db.ChapterProgress.AsNoTracking(), ids, p => p.SeriesId)
            .Where(p => !p.Watched && !p.BulkMarked && p.UnreadAt == null)
            .Where(p => db.Series.Any(s => s.Id == p.SeriesId && s.Incognito != IncognitoMode.Full))
            .OwnedByScopeUser(db)
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, At = g.Max(p => p.UpdatedAt) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);

        // The same set the monitored refresh picks from, so the table's "Next check" never names a
        // time for a series the job will pass over.
        var refreshable = (await ForSeries(RefreshMonitoredSeriesJob.Refreshable(db, disabledSources), ids, s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(ct)).ToHashSet();

        // Only the archived rows show it, so a list without any asks nothing.
        var archivedAndRead = series.Where(s => s.ArchivedAt != null && readCounts.ContainsKey(s.Id)).Select(s => s.Id).ToArray();
        var skippedCounts = archivedAndRead.Length == 0 ? [] : await SkippedCountsAsync(db, archivedAndRead, ct);

        var newChapterCounts = await (newChapters ?? NewChapterCountsAsync(db, ids, ct));

        var communityRatings = await communityRatingsTask;

        return [.. series.Select(s =>
        {
            chapterCounts.TryGetValue(s.Id, out var counts);
            queueCounts.TryGetValue(s.Id, out var queue);
            // Nullable on purpose: absent means nothing has ever been read, which the UI hides
            // rather than drawing an empty "0 read" bar. `out var` would type this as int and
            // silently turn every untouched series into a reported zero.
            int? readCount = readCounts.TryGetValue(s.Id, out var read) ? read : null;
            var mappings = mappingsBySeries.GetValueOrDefault(s.Id) ?? [];
            var userState = userStates.GetValueOrDefault(s.Id);
            var hasFileStats = fileStatsBySeries.TryGetValue(s.Id, out var fileStats);
            var progress = ProgressTotals(counts, readCount);
            return new SeriesDto(
                s.Id,
                s.Title,
                SeriesDto.DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage),
                s.SortTitle,
                s.OriginalTitle,
                AltTitles: null,
                s.Status.ToString(),
                s.Type,
                TruncateOverview(s.Overview, OverviewMaxChars),
                s.Year,
                s.Genres,
                s.Tags,
                s.ContentRating,
                tagIdsBySeries.GetValueOrDefault(s.Id) ?? [],
                s.MonitorNewItems != NewChapterMonitorMode.None,
                s.MonitorNewItems.ToString(),
                s.RootFolderId,
                s.FolderName,
                RootFolderPath: null,
                SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh),
                s.TotalChapters,
                TotalVolumes: null,
                s.AuthorStory,
                s.AuthorArt,
                s.Publisher,
                userState?.Rating,
                s.MangaBakaId,
                AniListId: null,
                MalId: null,
                KitsuId: null,
                Links: null,
                s.NumberingClash,
                s.Added,
                counts?.Wanted ?? 0,
                counts?.WithFile ?? 0,
                counts?.Known ?? 0,
                queue?.Queued ?? 0,
                queue?.Downloading ?? 0,
                s.HasAnime,
                AnimeName: null,
                AnimeStart: null,
                AnimeEnd: null,
                readCount,
                s.SourceMatchPending,
                s.PendingImportLink != PendingImportLink.None,
                s.Incognito.ToString(),
                (userState?.NotificationMode ?? SeriesNotificationMode.Default).ToString())
            {
                UpgradeProfileId = s.UpgradeProfileId,
                ArchivedAt = s.ArchivedAt,
                ArchivedByUserId = s.ArchivedByUserId,
                ReadFileCleanup = s.ReadFileCleanup.ToString(),
                PageConversion = s.PageConversion.ToString(),
                LockedFields = SeriesDto.LockedFieldNames(s.LockedFields),
                LastUpgradeScan = s.LastUpgradeScanUtc is { } at
                    ? new LastUpgradeScanDto(at, s.LastUpgradeScanProbed ?? 0, s.LastUpgradeScanQueued ?? 0,
                        s.LastUpgradeScanChecked, LastUpgradeScanDto.ParseSkips(s.LastUpgradeScanSkipsJson))
                    : null,
                AltTitleNames = [.. s.AltTitles.Select(t => t.Title)],
                RemovedChapterCount = counts?.Removed ?? 0,
                ProgressTotal = progress.Total,
                ProgressHave = progress.Have,
                ProgressReadable = progress.Readable,
                ProgressRead = progress.Read,
                ListedSpecials = progress.ListedSpecials,
                ProgressSkipped = progress.Skipped,
                ProvisionalRating = userState?.ProvisionalRating,
                ProvisionalAtChapter = userState?.ProvisionalAtChapter,
                Finished = finishedIds.Contains(s.Id),
                ReadingStatus = (userState?.Status ?? ReadingStatus.PlanToRead).ToString(),
                ReadingStatusAuto = userState?.StatusAuto ?? false,
                Sources = [.. mappings.Select(m => m.SourceName).Distinct().Order()],
                EnabledSources =
                [
                    .. mappings
                        .Where(m => m.Enabled && !disabledSources.Contains(m.SourceName, StringComparer.OrdinalIgnoreCase))
                        .Select(m => m.SourceName)
                        .Distinct()
                        .Order(),
                ],
                FileSources = fileSourcesBySeries.GetValueOrDefault(s.Id) ?? [],
                LastReadAt = lastReadBySeries.TryGetValue(s.Id, out var lastRead) ? lastRead : null,
                LastDownloadedAt = hasFileStats ? fileStats.LastAdded : null,
                NewChapterCount = newChapterCounts.GetValueOrDefault(s.Id),
                CoverAccent = accents?.CachedAccentFor(s.Id),
                LatestChapterAt = counts?.LatestReleaseAt,
                CommunityRating = s.MangaBakaId is int bakaId && communityRatings.TryGetValue(bakaId, out var score)
                    ? Math.Round(score / 10.0, 1)
                    : null,
                SizeOnDisk = hasFileStats ? fileStats.Bytes : null,
                SkippedChapterCount = skippedCounts.GetValueOrDefault(s.Id),
                // A series that is due (no plan yet) carries a time already past, so the client reads
                // it as due and two builds of the same row stay equal.
                NextCheckAt = refreshable.Contains(s.Id) ? s.NextCheckAt ?? s.LastCheckAt ?? s.Added : null,
            };
        })];
    }

    /// <summary>Narrows a list query to <paramref name="ids"/>, or leaves it whole when that is null.</summary>
    private static IQueryable<T> ForSeries<T>(IQueryable<T> query, int[]? ids, Expression<Func<T, int>> seriesId) =>
        ids is null ? query : Where(query, seriesId, id => ids.Contains(id));

    private static IQueryable<T> ForSeries<T>(IQueryable<T> query, int[]? ids, Expression<Func<T, int?>> seriesId) =>
        ids is null ? query : Where(query, seriesId, id => id != null && ids.Contains(id.Value));

    private static IQueryable<T> Where<T, TKey>(
        IQueryable<T> query, Expression<Func<T, TKey>> seriesId, Expression<Func<TKey, bool>> contains)
    {
        var body = Microsoft.EntityFrameworkCore.Query.ReplacingExpressionVisitor.Replace(
            contains.Parameters[0], seriesId.Body, contains.Body);
        return query.Where(Expression.Lambda<Func<T, bool>>(body, seriesId.Parameters));
    }

    /// <summary>
    /// MangaBaka scores (0–100) keyed by MangaBaka id, read live from the dump rather than stored on
    /// the series so they follow each nightly refresh. Empty when the dump is off or unreadable: the
    /// library has to load without it.
    /// </summary>
    private static async Task<IReadOnlyDictionary<long, double>> CommunityRatingsAsync(
        MangaBakaLocalStore mangaBakaStore, ILogger logger, List<SeriesListRow> series, CancellationToken ct)
    {
        var ids = series.Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).ToHashSet();
        if (ids.Count == 0 || !await mangaBakaStore.IsAvailableAsync(ct))
        {
            return new Dictionary<long, double>();
        }

        try
        {
            return await mangaBakaStore.GetRatingsAsync(ids, ct);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not read MangaBaka ratings for the library list");
            return new Dictionary<long, double>();
        }
    }

    /// <summary>
    /// Per series, the caller's <see cref="NewChapterBatch"/> count, the same "N new" Home's
    /// Recently added rail shows. Series with nothing new are absent.
    /// <para>
    /// Decides unread for the batch chapters only, by the rule
    /// <see cref="ContinueReadingService.NextForAsync(IReadOnlyCollection{int}, CancellationToken, bool)"/>
    /// applies (completed, or another chapter of the series in the same
    /// <see cref="ContinueReadingService.SlotOf"/> completed), rather than resolving "what's next"
    /// over every chapter of every series. After an import a batch is a whole series, so the chapters
    /// of a series the caller has read nothing of are counted in SQL and never loaded.
    /// </para>
    /// </summary>
    internal static async Task<Dictionary<int, int>> NewChapterCountsAsync(
        MakiDbContext db, int[]? ids, CancellationToken ct)
    {
        var batches = await LatestBatchesAsync(db, ids, ct);
        if (batches.Count == 0)
        {
            return [];
        }

        var started = (await ForSeries(
                    db.ChapterProgress.OwnedByScopeUser(db).Where(p => p.Completed)
                        .Join(db.Chapters, p => p.ChapterId, c => c.Id, (p, c) => c),
                    ids, c => c.SeriesId)
                .Select(c => c.SeriesId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var restarting = await SeriesFinishRule.RestartingAsync(db, batches.Keys, ct);

        // Id lists go as one JSON array parameter, since a batch can be the whole library after an
        // import. The batch files are the caller's to see and their chapters are of the same series,
        // so the reads below that start from them skip the visibility filter.
        var counts = new Dictionary<int, int>();
        var unstarted = batches.Where(b => !started.Contains(b.Key)).SelectMany(b => b.Value).ToArray();
        if (unstarted.Length > 0)
        {
            var slots = await BatchChapters(db, unstarted)
                .GroupBy(c => c.SeriesId)
                .Select(g => new
                {
                    SeriesId = g.Key,
                    Numbers = g.Where(c => c.Number > 0).Select(c => c.Number).Distinct().Count(),
                    Unnumbered = g.Count(c => c.Number == null),
                    Zeros = g.Count(c => c.Number <= 0),
                })
                .ToListAsync(ct);
            foreach (var row in slots)
            {
                // Chapter 0 is one slot per volume, which the count above does not tell apart, and so is every
                // chapter where the numbers start over.
                if (row.Zeros > 1 || restarting.Contains(row.SeriesId))
                {
                    started.Add(row.SeriesId);
                }
                else
                {
                    counts[row.SeriesId] = row.Numbers + row.Unnumbered + row.Zeros;
                }
            }
        }

        var startedFiles = batches.Where(b => started.Contains(b.Key)).SelectMany(b => b.Value).ToArray();
        var batchChapters = startedFiles.Length == 0
            ? []
            : await BatchChapters(db, startedFiles)
                .Select(c => new BatchChapter(c.Id, c.SeriesId, c.ChapterFileId!.Value, c.Number, c.Volume))
                .ToListAsync(ct);
        if (batchChapters.Count == 0)
        {
            return counts;
        }

        // The caller's completed rows that can decide a batch chapter: the chapter itself, or another
        // of the series with its number (another language's copy). The slot is checked below. This
        // lookup only narrows the progress read, which keeps every filter, so it may skip them: the
        // visibility filter on the joined chapters stops SQLite from using the (SeriesId, Number) index.
        var batchChapterIds = batchChapters.Select(c => c.Id).ToArray();
        var deciders = batchChapterIds.Concat(await (
                from b in db.Chapters.IgnoreQueryFilters()
                where EF.Parameter(batchChapterIds).Contains(b.Id) && b.Number != null
                join c in db.Chapters.IgnoreQueryFilters() on b.SeriesId equals c.SeriesId
                where c.Number != null && c.Number == b.Number && c.Id != b.Id
                select c.Id)
            .ToListAsync(ct)).Distinct().ToArray();
        var reads = (await db.ChapterProgress.AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.Completed && EF.Parameter(deciders).Contains(p.ChapterId))
                .Join(db.Chapters, p => p.ChapterId, c => c.Id,
                    (p, c) => new { ProgressSeriesId = p.SeriesId, c.Id, c.SeriesId, c.Number, c.Volume })
                .ToListAsync(ct))
            .Where(r => batches.ContainsKey(r.ProgressSeriesId))
            .ToList();
        var completed = reads.Select(r => r.Id).ToHashSet();
        var readSlots = reads
            .Select(r => (r.SeriesId, Slot: ContinueReadingService.SlotOf(r.Number, r.Volume, restarting.Contains(r.SeriesId))))
            .Where(r => r.Slot is not null)
            .Select(r => (r.SeriesId, r.Slot!.Value))
            .ToHashSet();

        var chaptersByFile = batchChapters.ToLookup(c => c.FileId, c => new NewChapterBatch.Chapter(c.Id, c.Number, c.Volume));
        var unreadBySeries = batchChapters
            .Where(c => !completed.Contains(c.Id) &&
                        !(ContinueReadingService.SlotOf(c.Number, c.Volume, restarting.Contains(c.SeriesId)) is { } slot &&
                          readSlots.Contains((c.SeriesId, slot))))
            .GroupBy(c => c.SeriesId)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(c => c.Id).ToHashSet());

        foreach (var (seriesId, unread) in unreadBySeries)
        {
            var count = NewChapterBatch.UnreadChapters(batches[seriesId], id => chaptersByFile[id], unread, restarting.Contains(seriesId)).Count;
            if (count > 0)
            {
                counts[seriesId] = count;
            }
        }

        return counts;
    }

    /// <summary>
    /// Per series, the chapters the caller read past, by the rule <c>isSkipped</c> in the frontend's
    /// <c>chapterTable.ts</c> applies on the series page: numbered, wanted and unread, its number not
    /// finished in any language, and below the highest finished number of its own language, both volume by
    /// volume where the numbers start over in each. Series with none are absent.
    /// </summary>
    internal static async Task<Dictionary<int, int>> SkippedCountsAsync(MakiDbContext db, int[] seriesIds, CancellationToken ct)
    {
        var finished = (await db.ChapterProgress.AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.Completed && p.UnreadAt == null)
                .Join(db.Chapters, p => p.ChapterId, c => c.Id, (p, c) => c)
                .Where(c => seriesIds.Contains(c.SeriesId) && !c.IsOneShot && c.Number != null)
                .Select(c => new { c.Id, c.SeriesId, c.Language, c.Volume, Number = c.Number!.Value })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId);
        if (finished.Count == 0)
        {
            return [];
        }

        var restarting = await SeriesFinishRule.RestartingAsync(db, seriesIds, ct);
        var candidates = await db.Chapters.AsNoTracking()
            .Where(c => seriesIds.Contains(c.SeriesId) && !c.IsOneShot && c.Number != null && c.Wanted)
            .Select(c => new { c.Id, c.SeriesId, c.Language, c.Volume, Number = c.Number!.Value })
            .ToListAsync(ct);

        var counts = new Dictionary<int, int>();
        foreach (var group in candidates.GroupBy(c => c.SeriesId))
        {
            var byVolume = restarting.Contains(group.Key);
            (int Volume, decimal Number) Place(int? volume, decimal number) => (VolumeNumbering.PartOf(number, volume, byVolume), number);
            var read = finished[group.Key].ToList();
            var places = read.Select(c => Place(c.Volume, c.Number)).ToHashSet();
            var highest = read
                .GroupBy(c => c.Language, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Max(c => Place(c.Volume, c.Number)), StringComparer.OrdinalIgnoreCase);
            // A finished chapter's own number is in the set, so it never counts itself.
            var skipped = group.Count(c =>
                !places.Contains(Place(c.Volume, c.Number)) && highest.TryGetValue(c.Language, out var top) &&
                Place(c.Volume, c.Number).CompareTo(top) < 0);
            if (skipped > 0)
            {
                counts[group.Key] = skipped;
            }
        }

        return counts;
    }

    private readonly record struct BatchChapter(int Id, int SeriesId, int FileId, decimal? Number, int? Volume);

    /// <summary>The chapters <paramref name="fileIds"/> back, leaving out any that belong to another series than their file.</summary>
    private static IQueryable<Chapter> BatchChapters(MakiDbContext db, int[] fileIds) =>
        from f in db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
        where EF.Parameter(fileIds).Contains(f.Id)
        join c in db.Chapters.IgnoreQueryFilters().AsNoTracking() on (int?)f.Id equals c.ChapterFileId
        where c.SeriesId == f.SeriesId
        select c;

    private readonly record struct FileAdded(int Id, int SeriesId, DateTime DateAdded);

    /// <summary>
    /// The file ids of each series' <see cref="NewChapterBatch.Latest"/>. Read in the order of the
    /// (SeriesId, DateAdded) index, so a series' batch is its rows up to the first gap.
    /// </summary>
    private static async Task<Dictionary<int, List<int>>> LatestBatchesAsync(MakiDbContext db, int[]? ids, CancellationToken ct)
    {
        var files = ForSeries(db.ChapterFiles.AsNoTracking(), ids, f => f.SeriesId)
            .Where(ChapterFile.IsNewContent)
            .OrderByDescending(f => f.SeriesId)
            .ThenByDescending(f => f.DateAdded)
            .ThenByDescending(f => f.Id)
            .Select(f => new FileAdded(f.Id, f.SeriesId, f.DateAdded))
            .AsAsyncEnumerable();

        var batches = new Dictionary<int, List<int>>();
        List<int>? batch = null;
        FileAdded last = default;
        await foreach (var file in files.WithCancellation(ct))
        {
            if (file.SeriesId != last.SeriesId)
            {
                batches[file.SeriesId] = batch = [];
            }
            else if (batch is not null && !NewChapterBatch.SameBatch(last.DateAdded, file.DateAdded))
            {
                batch = null;
            }

            batch?.Add(file.Id);
            last = file;
        }

        return batches;
    }

    internal sealed record ChapterTallies(
        int SeriesId, int Wanted, int WithFile, int Known, int Removed, int Specials, int SpecialsHad, double? HighestMain,
        double? HighestKeptMain = null, int SwitchedOff = 0, int SwitchedOffSpecials = 0, double? HighestSpecial = null,
        int UnwantedHad = 0, DateTime? LatestReleaseAt = null, int ReadHad = 0, int ReadOff = 0,
        int ReadOffSpecials = 0);

    /// <summary>
    /// The chapter counts every series surface reports, keyed by series id. The list and detail
    /// endpoints must agree on these, so they share one expression rather than each spelling it out.
    /// <para>
    /// <c>Wanted</c> counts what the user asked for plus anything already on disk: a chapter they
    /// don't want and don't have (a skipped special) is excluded so a fully-downloaded series reads
    /// 39/39 rather than 39/40, while one they don't want but already have still counts on both
    /// sides. Chapters merely waiting to download are wanted, so deferring never shrinks this. A
    /// chapter whose file was removed on purpose counts too, so clearing read files never shrinks it.
    /// </para>
    /// <para>
    /// <c>SwitchedOff</c> is the complement: Wanted off, no file, never had one.
    /// <c>HighestKeptMain</c> leaves those out, so switching off the last chapter lowers the
    /// progress total too. <c>HighestSpecial</c> is the highest decimal chapter, switched off or not.
    /// </para>
    /// <para>
    /// A chapter in <paramref name="reads"/> is never switched off here: it moves to <c>Wanted</c>, so
    /// the series length counts what was read. <c>ReadOff</c> keeps those chapters apart, because the
    /// bars must not count them: a season ticked off from the anime marks specials with Wanted off as
    /// read, and On disk would then count chapters nobody will download.
    /// </para>
    /// <para>
    /// <c>ReadHad</c> is the read chapters that have or had a file, which is what Read counts.
    /// </para>
    /// <para>
    /// <c>UnwantedHad</c> is what Read leaves out of its total: numbered chapters with Wanted off that
    /// have or had a file and are not read, such as specials that came inside a volume. A None series
    /// has every switch off, so it has none (<see cref="UnwantedHad"/>).
    /// </para>
    /// </summary>
    /// <param name="unmonitored">Whether a series is a None series.</param>
    /// <param name="wholeLibrary">Read every read chapter once instead of asking per chapter, which only pays off for all series.</param>
    /// <param name="length">
    /// Also fill what only <see cref="SeriesLength"/> reads: <c>SpecialsHad</c>, <c>HighestMain</c>,
    /// <c>HighestKeptMain</c> and <c>HighestSpecial</c>.
    /// </param>
    internal static async Task<Dictionary<int, ChapterTallies>> ChapterTalliesAsync(
        IQueryable<Chapter> chapters, IQueryable<ChapterProgress> reads, Func<int, bool> unmonitored,
        CancellationToken ct, bool wholeLibrary = false, bool length = false)
    {
        // The one read of every chapter row, so it asks for as little as it can: what a chapter is not
        // (had or switched off) follows from the total.
        var tallies = (await chapters
                .GroupBy(c => c.SeriesId)
                .Select(g => new
                {
                    SeriesId = g.Key,
                    Known = g.Count(),
                    WithFile = g.Count(c => c.ChapterFileId != null),
                    Removed = g.Count(c => c.ChapterFileId == null && c.FileRemovedAt != null),
                    SwitchedOff = g.Count(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null),
                    UnwantedHad = g.Count(c => !c.Wanted && (c.ChapterFileId != null || c.FileRemovedAt != null) && c.Number != null),
                    LatestReleaseAt = g.Max(c => c.ReleaseDate),
                })
                .ToListAsync(ct))
            .ToDictionary(x => x.SeriesId, x => new ChapterTallies(
                x.SeriesId, x.Known - x.SwitchedOff, x.WithFile, x.Known, x.Removed, Specials: 0, SpecialsHad: 0, HighestMain: null,
                SwitchedOff: x.SwitchedOff, UnwantedHad: unmonitored(x.SeriesId) ? 0 : x.UnwantedHad, LatestReleaseAt: x.LatestReleaseAt));

        // Chapter.IsSpecial in SQL: Number is stored as REAL, and the cast round trip is what EF
        // translates (CAST(CAST(Number AS INTEGER) AS REAL)).
        var specials = await chapters
            .Where(c => c.Number != null && c.Number != (decimal)(long)c.Number)
            .GroupBy(c => c.SeriesId)
            .Select(g => new
            {
                SeriesId = g.Key,
                Count = g.Count(),
                Had = g.Count(c => c.ChapterFileId != null || c.FileRemovedAt != null),
                SwitchedOff = g.Count(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null),
                Highest = g.Max(c => (double?)c.Number),
            })
            .ToListAsync(ct);
        foreach (var row in specials)
        {
            if (tallies.TryGetValue(row.SeriesId, out var t))
            {
                tallies[row.SeriesId] = t with
                {
                    Specials = row.Count,
                    SwitchedOffSpecials = row.SwitchedOff,
                    SpecialsHad = length ? row.Had : 0,
                    HighestSpecial = length ? row.Highest : null,
                };
            }
        }

        if (length)
        {
            var highest = await chapters
                .Where(c => c.Number != null && c.Number == (decimal)(long)c.Number)
                .GroupBy(c => c.SeriesId)
                .Select(g => new
                {
                    SeriesId = g.Key,
                    Main = g.Max(c => (double?)(long)c.Number!.Value),
                    KeptMain = g.Where(c => c.Wanted || c.ChapterFileId != null || c.FileRemovedAt != null)
                        .Max(c => (double?)(long)c.Number!.Value),
                })
                .ToListAsync(ct);
            foreach (var row in highest)
            {
                if (tallies.TryGetValue(row.SeriesId, out var t))
                {
                    tallies[row.SeriesId] = t with { HighestMain = row.Main, HighestKeptMain = row.KeptMain };
                }
            }
        }

        var read = await (wholeLibrary
                ? chapters.Where(c => reads.Select(p => p.ChapterId).Contains(c.Id))
                : chapters.Where(c => reads.Any(p => p.ChapterId == c.Id)))
            .GroupBy(c => c.SeriesId)
            .Select(g => new
            {
                SeriesId = g.Key,
                Had = g.Count(c => c.ChapterFileId != null || c.FileRemovedAt != null),
                UnwantedHad = g.Count(c => !c.Wanted && (c.ChapterFileId != null || c.FileRemovedAt != null) && c.Number != null),
                Off = g.Count(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null),
                OffSpecials = g.Count(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null &&
                                           c.Number != null && c.Number != (decimal)(long)c.Number),
                OffHighestMain = g.Where(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null &&
                                              c.Number != null && c.Number == (decimal)(long)c.Number)
                    .Max(c => (double?)(long)c.Number!.Value),
            })
            .ToListAsync(ct);
        foreach (var row in read)
        {
            if (!tallies.TryGetValue(row.SeriesId, out var t))
            {
                continue;
            }

            tallies[row.SeriesId] = t with
            {
                Wanted = t.Wanted + row.Off,
                SwitchedOff = t.SwitchedOff - row.Off,
                SwitchedOffSpecials = t.SwitchedOffSpecials - row.OffSpecials,
                HighestKeptMain = length ? new[] { t.HighestKeptMain, row.OffHighestMain }.Max() : null,
                UnwantedHad = unmonitored(row.SeriesId) ? 0 : t.UnwantedHad - row.UnwantedHad,
                ReadHad = row.Had,
                ReadOff = row.Off,
                ReadOffSpecials = row.OffSpecials,
            };
        }

        return tallies;
    }

    /// <summary>
    /// Chapters on disk (or removed on purpose) that Read leaves out: Wanted off, numbered, not read,
    /// in a series whose switches mean something. Volume entries and one-shots have no number and stay.
    /// </summary>
    internal static IQueryable<Chapter> UnwantedHad(IQueryable<Chapter> chapters, IQueryable<ChapterProgress> reads) =>
        chapters.Where(c => !c.Wanted && (c.ChapterFileId != null || c.FileRemovedAt != null) &&
                            c.Number != null &&
                            c.Series!.MonitorNewItems != NewChapterMonitorMode.None &&
                            !reads.Any(p => p.ChapterId == c.Id));

    /// <summary>
    /// What Reading and Downloads count against (<see cref="SeriesProgressScope.Wanted"/>). Read
    /// counts only chapters that have or had a file, the set its total is drawn from, and chapters
    /// read with Wanted off and no file stay switched off. <paramref name="read"/> only says whether
    /// anything was read at all.
    /// </summary>
    internal static SeriesProgressScope.Totals ProgressTotals(ChapterTallies? counts, int? read) =>
        SeriesProgressScope.Wanted(
            (counts?.Wanted ?? 0) - (counts?.ReadOff ?? 0), (counts?.WithFile ?? 0) + (counts?.Removed ?? 0),
            read is null ? null : counts?.ReadHad ?? 0,
            counts?.Specials ?? 0, (counts?.SwitchedOff ?? 0) + (counts?.ReadOff ?? 0),
            (counts?.SwitchedOffSpecials ?? 0) + (counts?.ReadOffSpecials ?? 0),
            counts?.UnwantedHad ?? 0);

    /// <summary>How long the series is (<see cref="SeriesProgressScope.Compute"/>), for the automatic Completed only.</summary>
    internal static SeriesProgressScope.Totals SeriesLength(
        Series series, ChapterTallies? counts, int? read, int readSpecials, bool unmonitorSpecials) =>
        SeriesProgressScope.Compute(
            series, counts?.Known ?? 0, (counts?.WithFile ?? 0) + (counts?.Removed ?? 0),
            counts?.Specials ?? 0, counts?.SpecialsHad ?? 0, counts?.HighestMain,
            read, readSpecials, unmonitorSpecials,
            new SeriesProgressScope.SwitchedOff(
                counts?.SwitchedOff ?? 0, counts?.SwitchedOffSpecials ?? 0, counts?.HighestKeptMain),
            counts?.HighestSpecial);

    internal static async Task<bool> UnmonitorSpecialsAsync(IAppSettings appSettings, CancellationToken ct) =>
        await appSettings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";

    private static string? TruncateOverview(string? overview, int maxChars)
    {
        if (string.IsNullOrEmpty(overview) || overview.Length <= maxChars)
        {
            return overview;
        }

        var cut = overview.LastIndexOf(' ', maxChars);
        if (cut < maxChars / 2)
        {
            cut = maxChars;
        }

        return string.Concat(overview.AsSpan(0, cut).TrimEnd(), "…");
    }

    /// <summary>
    /// Per series, how many of its downloaded chapters are read — a straight count of completed
    /// <see cref="ChapterProgress"/> rows, which is the ground truth for read state from both
    /// sources (the built-in reader, and Kavita through <see cref="ExternalReadSyncService"/>).
    /// Series with no rows at all are absent from the result, so the UI can hide the stat rather
    /// than claiming "0 read".
    /// <para>
    /// Deliberately <b>not</b> derived from <see cref="ReadingState.MaxChapter"/> any more. That
    /// mark is forward-only and covers every chapter numbered below it, so a single stale or
    /// mis-attributed Kavita read left a series permanently reporting chapters read that had never
    /// been opened — and nothing could clear it, because the mark may not be lowered.
    /// </para>
    /// </summary>
    private static async Task<Dictionary<int, int>> ReadChapterCountsBySeriesAsync(
        MakiDbContext db, int[]? ids, CancellationToken ct) =>
        await ForSeries(ReadCounts.Read(db), ids, p => p.SeriesId)
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);
}
