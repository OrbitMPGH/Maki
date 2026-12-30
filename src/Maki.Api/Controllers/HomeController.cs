using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Controllers;

/// <summary>One poster on the Home dashboard's Continue reading list.</summary>
/// <param name="ChapterLabel">Rendered server-side so the client never has to hold a series' whole
/// chapter list just to turn a chapter id into "Vol.3 Ch.12".</param>
/// <param name="Page">Resume position inside the chapter's slice; 0 means start from the beginning.</param>
/// <param name="LastReadAt">When anything in the series was last read, which is what orders the list.</param>
/// <param name="PageCount">Slice length snapshotted on the progress row. 0 on Kavita-imported rows,
/// which is what the UI keys off to hide the resume bar.</param>
/// <param name="UnreadChapters">Downloaded chapters in this series still unread.</param>
/// <param name="CoverAccent">The colour the cover lends to the card's bar and button, as
/// <c>#rrggbb</c>; null when the art has none to lend, and the card keeps the theme accent.</param>
/// <param name="ContentRating">The series' content rating, so the card can hide mature pages.</param>
/// <param name="ArrivedAt">When the chapter's file first came into the library, so the card can tell a new
/// chapter from the next one. Null when that is unknown: a relinked file, or one downloaded again.</param>
/// <param name="PreviousChapterId">The read chapter before this one, while its file is still there to reread.</param>
public record HomeReadingItem(
    int SeriesId,
    string SeriesTitle,
    string? CoverUrl,
    int ChapterId,
    string ChapterLabel,
    int Page,
    int PageCount,
    DateTime LastReadAt,
    int UnreadChapters,
    string? CoverAccent,
    string? ContentRating = null,
    DateTime? ArrivedAt = null,
    int? PreviousChapterId = null,
    string? PreviousChapterLabel = null);

/// <param name="CatchUp">Null when "Catch up" has nothing to play.</param>
public record HomeReadingResponse(IReadOnlyList<HomeReadingItem> ContinueReading, HomeCatchUp? CatchUp = null);

/// <summary>A series that recently gained chapter files it still has unread.</summary>
/// <param name="AddedAt">Newest <c>ChapterFile.DateAdded</c> for this series.</param>
/// <param name="NewChapterCount">Unread chapters in the series' latest batch, the "4 new" badge.</param>
/// <param name="NewestChapterLabel">The highest-numbered of those chapters.</param>
/// <param name="ReadChapterId">Next unread downloaded chapter, for the card's Read affordance.</param>
public record HomeRecentSeriesItem(
    int SeriesId,
    string SeriesTitle,
    string? CoverUrl,
    DateTime AddedAt,
    int NewChapterCount,
    string? NewestChapterLabel,
    int? ReadChapterId,
    string? CoverAccent = null);

/// <summary>
/// View-shaped queries for the Home dashboard.
/// <para>
/// Two endpoints rather than one aggregate: reading progress and download state change on
/// completely different triggers, and an aggregate would refetch the expensive half on every cheap
/// change. There is deliberately no stats endpoint: the Library page already derives every tile
/// client-side from the series list Home loads anyway, and a server copy could silently disagree
/// with it.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/home")]
public class HomeController(MakiDbContext db, ContinueReadingService continueReading, CoverAccentCache accents)
    : ControllerBase
{
    /// <summary>
    /// How many of the newest chapter files to group for the recently-added rail. An index-ordered
    /// LIMIT: SQLite walks IX_ChapterFiles_DateAdded backwards and stops. A GROUP BY over the whole
    /// table would not use the index at all. Deliberately not a time window (a dormant library
    /// would show an empty rail) and generous enough that one big import can't crowd every other
    /// series out.
    /// </summary>
    private const int RecentFileScan = 1500;

    /// <summary>The smallest later chunk of <see cref="RecentlyAdded"/>, so a nearly full rail is not finished one series at a time.</summary>
    private const int MinRecentChunk = 10;

    /// <summary>
    /// How many of the most recently touched <c>ChapterProgress</c> rows to consider for the
    /// reading rails. Same shape as <see cref="RecentFileScan"/> and for the same reason: an
    /// index-ordered LIMIT off IX_ChapterProgress_UpdatedAt, walked backwards and stopped. A
    /// <c>GROUP BY SeriesId</c> over the unbounded table would not use that index and, after a
    /// Kavita read-status import, means aggregating every read chapter in the library on every
    /// single landing-page load. Generous enough that the newest rows still cover far more
    /// distinct series than either rail can show.
    /// </summary>
    private const int RecentProgressScan = 2000;

    /// <summary>
    /// Most cards one rail returns. The rails scroll, so this is a safety ceiling rather than a
    /// layout choice; the scans above bound what there is to show long before it in practice.
    /// </summary>
    public const int MaxRailItems = 100;

    private sealed record SeriesCardMeta(
        int Id, string Title, string? CoverPath, DateTime? LastMetadataRefresh, string? ContentRating, NewChapterMonitorMode MonitorNewItems);

    private sealed record RecentCandidate(int SeriesId, DateTime AddedAt, IReadOnlyList<int> Batch);

    private sealed class SharedBundleState(
        Dictionary<int, SeriesCardMeta> seriesMeta,
        HashSet<int> unmonitoredSeries,
        Dictionary<int, NextChapter?> nextCache)
    {
        public Dictionary<int, SeriesCardMeta> SeriesMeta { get; } = seriesMeta;
        public HashSet<int> UnmonitoredSeries { get; } = unmonitoredSeries;
        public Dictionary<int, NextChapter?> NextCache { get; } = nextCache;
    }

    /// <summary>
    /// The reading list: every series with something left to read, most recently read first,
    /// whether the reader stopped part-way through a chapter or between two. A series resumes its
    /// part-read chapter when that is the last thing read in it. Otherwise it offers the next
    /// unread chapter, at the page reached if that chapter was started earlier, so an older
    /// part-read chapter the reader has since read past counts as abandoned.
    /// </summary>
    [HttpGet("reading")]
    public async Task<IActionResult> Reading(
        [FromQuery] int limit = MaxRailItems, CancellationToken ct = default, [FromServices] CatchUpService? catchUp = null)
    {
        var list = await ReadingListAsync(Math.Clamp(limit, 1, MaxRailItems), withRun: catchUp is not null, ct);
        return Ok(new HomeReadingResponse(list.Items, catchUp is null ? null : await catchUp.CountAsync(list, ct)));
    }

    /// <summary>What "Catch up" plays, from the series <see cref="Reading"/> offers.</summary>
    [HttpGet("catch-up")]
    public async Task<ActionResult<CatchUpResponse>> CatchUp([FromServices] CatchUpService catchUp, CancellationToken ct) =>
        await catchUp.ListAsync(await ReadingListAsync(MaxRailItems, withRun: true, ct), ct);

    public record CatchUpLeftRequest(List<int>? ChapterIds);

    /// <summary>Which chapters of a list the client holds are still to be read.</summary>
    [HttpPost("catch-up/left")]
    public async Task<ActionResult<CatchUpLeft>> CatchUpLeft(
        [FromBody] CatchUpLeftRequest request, [FromServices] CatchUpService catchUp, CancellationToken ct) =>
        await catchUp.LeftAsync([.. (request.ChapterIds ?? []).Distinct().Take(MaxCatchUpChapters)], ct);

    /// <summary>Far more than a list holds: the most new chapters the client may ask about at once.</summary>
    private const int MaxCatchUpChapters = 5000;

    private async Task<HomeReadingList> ReadingListAsync(
        int limit,
        bool withRun,
        CancellationToken ct,
        SharedBundleState? shared = null,
        IReadOnlyCollection<int>? extraSeriesIds = null,
        IReadOnlyCollection<int>? extraFirstChunkIds = null)
    {
        // One bounded, index-ordered pass over the newest progress rows, grouped in memory. The list
        // is "most recently read first", so the newest RecentProgressScan rows contain every series
        // it could show; see the constant for why this is not a GROUP BY. Watched ticks and chapters
        // marked unread are not reading, so they neither put a series on the list, nor bring back a
        // hidden one, nor use up the scan.
        var recent = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => !p.Watched && (p.Completed || p.UnreadAt == null))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.ChapterId, p.Completed, p.UnreadAt, p.PageIndex, p.PageCount, p.UpdatedAt, p.CompletedAt })
            .ToListAsync(ct);

        // On hold, Dropped, hidden-from-home, and active reread passes in one pass over UserSeriesStates.
        var stateRows = await db.UserSeriesStates
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(s => s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped ||
                        s.HiddenFromHomeAt != null || s.RereadStartedAt != null)
            .Select(s => new { s.SeriesId, s.Status, s.HiddenFromHomeAt, s.RereadStartedAt })
            .ToListAsync(ct);

        // A series being read again resumes the chapter left partway this time, which its row calls finished.
        var rereads = stateRows
            .Where(s => s.RereadStartedAt != null)
            .ToDictionary(s => s.SeriesId, s => s.RereadStartedAt!.Value);
        if (rereads.Count > 0)
        {
            recent = [.. recent.Select(p =>
                rereads.TryGetValue(p.SeriesId, out var start) &&
                RereadPass.IsPartRead(p.Completed, p.CompletedAt, p.PageIndex, p.PageCount, p.UpdatedAt, start)
                    ? p with { Completed = false }
                    : p)];
        }

        var shelved = stateRows
            .Where(s => s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped)
            .Select(s => s.SeriesId)
            .ToHashSet();
        if (shelved.Count > 0)
        {
            recent = recent.Where(p => !shelved.Contains(p.SeriesId)).ToList();
        }

        // A removed series stays off the list until any of its progress rows moves past the
        // removal. The scan is newest-first, so its first row per series is that series' latest.
        var hiddenAt = stateRows
            .Where(s => s.HiddenFromHomeAt != null)
            .ToDictionary(s => s.SeriesId, s => s.HiddenFromHomeAt!.Value);
        if (hiddenAt.Count > 0)
        {
            var lastTouched = recent
                .GroupBy(p => p.SeriesId)
                .ToDictionary(g => g.Key, g => g.First().UpdatedAt);
            recent = recent
                .Where(p => !hiddenAt.TryGetValue(p.SeriesId, out var at) || lastTouched[p.SeriesId] > at)
                .ToList();
        }

        // Tombstones excluded: a chapter the user just marked unread is the most recently touched
        // incomplete row, and resuming into it would hijack the list. It is still unread, so the
        // next-chapter resolver below offers it in its proper place.
        //
        // A part-read chapter whose file is gone (deleted or removed on purpose) has nothing to
        // resume into, so its series moves on to the next chapter that is actually there.
        var partReadIds = recent
            .Where(p => !p.Completed && p.UnreadAt == null && p.PageIndex > 0)
            .Select(p => p.ChapterId)
            .Distinct()
            .ToList();
        var onDiskChapters = partReadIds.Count == 0
            ? []
            : await db.Chapters
                .AsNoTracking()
                .Where(c => partReadIds.Contains(c.Id) && c.ChapterFileId != null)
                .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot })
                .ToListAsync(ct);
        var onDisk = onDiskChapters.Select(c => c.Id).ToHashSet();
        var resumeLabels = onDiskChapters.ToDictionary(
            c => c.Id,
            c => ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot));

        var resumable = recent
            .Where(p => !p.Completed && p.UnreadAt == null && p.PageIndex > 0 && onDisk.Contains(p.ChapterId))
            .GroupBy(p => p.ChapterId)
            .ToDictionary(g => g.Key, g => g.First());

        // Each series' newest reading row. Over-fetched: a candidate is dropped below when every
        // downloaded chapter in it is already read, and a user who finishes series outright would
        // otherwise get a short list. Bounded all the same, since each survivor costs a chapter
        // lookup in NextForAsync below.
        var candidates = recent
            .Where(p => p.Completed || (p.UnreadAt == null && p.PageIndex > 0))
            .GroupBy(p => p.SeriesId)
            .Select(g => g.First())
            .OrderByDescending(p => p.UpdatedAt)
            .Take(limit * 8)
            .ToList();

        if (candidates.Count == 0)
        {
            if (shared is not null && extraSeriesIds is { Count: > 0 })
            {
                await LoadSeriesMetaAsync(extraSeriesIds, shared.SeriesMeta, shared.UnmonitoredSeries, ct);
                if (extraFirstChunkIds is { Count: > 0 })
                {
                    await ResolveRecentNextForAsync(extraFirstChunkIds, shared.UnmonitoredSeries, shared.NextCache, ct);
                }
            }

            return new HomeReadingList([], new Dictionary<int, NextChapter>(), new HashSet<int>());
        }

        var seriesIds = candidates.Select(c => c.SeriesId).ToList();
        Dictionary<int, SeriesCardMeta> titles;
        HashSet<int> unmonitored;
        if (shared is not null)
        {
            titles = shared.SeriesMeta;
            unmonitored = shared.UnmonitoredSeries;
            var toLoad = extraSeriesIds is { Count: > 0 }
                ? seriesIds.Concat(extraSeriesIds).Distinct().Where(id => !titles.ContainsKey(id)).ToList()
                : seriesIds.Where(id => !titles.ContainsKey(id)).ToList();
            if (toLoad.Count > 0)
            {
                await LoadSeriesMetaAsync(toLoad, titles, unmonitored, ct);
            }
        }
        else
        {
            titles = new Dictionary<int, SeriesCardMeta>(seriesIds.Count);
            unmonitored = [];
            await LoadSeriesMetaAsync(seriesIds, titles, unmonitored, ct);
        }

        // Resolved a chunk at a time, in the same newest-first order, so the chapter lists of the
        // later candidates are only read when the list is still short of `limit`.
        var items = new List<HomeReadingItem>();
        var nextBySeries = new Dictionary<int, NextChapter>();
        var firstChunk = true;
        foreach (var chunk in candidates.Chunk(Math.Min(candidates.Count, limit + 24)))
        {
            var chunkIds = chunk.Select(c => c.SeriesId).ToList();
            IReadOnlyCollection<int> resolveIds = firstChunk && shared is not null && extraFirstChunkIds is { Count: > 0 }
                ? chunkIds.Concat(extraFirstChunkIds.Where(id => !rereads.ContainsKey(id))).Distinct().ToList()
                : chunkIds;
            firstChunk = false;

            var next = await continueReading.NextForAsync(
                resolveIds, ct, followPass: true, withRun: withRun,
                knownUnmonitored: unmonitored, knownRereads: rereads);

            // Share results with RecentlyAdded only for series not in an active reread pass, since
            // RecentlyAdded uses followPass: false.
            if (shared is not null)
            {
                foreach (var id in resolveIds)
                {
                    if (!rereads.ContainsKey(id))
                    {
                        shared.NextCache[id] = next.GetValueOrDefault(id);
                    }
                }
            }

            foreach (var latest in chunk)
            {
                if (!titles.TryGetValue(latest.SeriesId, out var series))
                {
                    continue;
                }

                var upNext = next.GetValueOrDefault(latest.SeriesId);
                if (upNext is not null)
                {
                    nextBySeries[latest.SeriesId] = upNext;
                }

                int chapterId;
                string label;
                if (!latest.Completed && resumable.ContainsKey(latest.ChapterId))
                {
                    chapterId = latest.ChapterId;
                    label = resumeLabels.GetValueOrDefault(chapterId, "Ch.?");
                }
                else if (upNext is not null)
                {
                    chapterId = upNext.ChapterId;
                    label = upNext.Label;
                }
                else
                {
                    continue; // nothing left to read in this series
                }

                var started = resumable.GetValueOrDefault(chapterId);
                // Before the address below, which carries the blur this may have to work out first.
                var accent = accents.AccentFor(series.Id);
                items.Add(new HomeReadingItem(
                    series.Id,
                    series.Title,
                    SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                    chapterId,
                    label,
                    started?.PageIndex ?? 0,
                    started?.PageCount ?? 0,
                    latest.UpdatedAt,
                    upNext?.UnreadChapters ?? 0,
                    accent,
                    series.ContentRating,
                    PreviousChapterId: chapterId == upNext?.ChapterId ? upNext.Previous?.ChapterId : null,
                    PreviousChapterLabel: chapterId == upNext?.ChapterId ? upNext.Previous?.Label : null));

                if (items.Count == limit)
                {
                    break;
                }
            }

            if (items.Count == limit)
            {
                break;
            }
        }

        var chapterIds = items.Select(i => i.ChapterId).ToList();
        var arrivedAt = chapterIds.Count == 0
            ? new Dictionary<int, DateTime>()
            : await db.ChapterFiles
                .AsNoTracking()
                .Where(ChapterFile.IsNewContent)
                .Join(db.Chapters.Where(c => chapterIds.Contains(c.Id)), f => f.Id, c => c.ChapterFileId, (f, c) => new { c.Id, f.DateAdded })
                .ToDictionaryAsync(f => f.Id, f => f.DateAdded, ct);

        return new HomeReadingList(
            [.. items.Select(i => arrivedAt.TryGetValue(i.ChapterId, out var at) ? i with { ArrivedAt = at } : i)],
            nextBySeries,
            rereads.Keys.ToHashSet());
    }

    private async Task LoadSeriesMetaAsync(
        IReadOnlyCollection<int> seriesIds,
        Dictionary<int, SeriesCardMeta> target,
        HashSet<int> unmonitored,
        CancellationToken ct)
    {
        var rows = await db.Series
            .AsNoTracking()
            .Active()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new SeriesCardMeta(
                s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.ContentRating, s.MonitorNewItems))
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            target[row.Id] = row;
            if (row.MonitorNewItems == NewChapterMonitorMode.None)
            {
                unmonitored.Add(row.Id);
            }
        }
    }

    private async Task<Dictionary<int, NextChapter>> ResolveRecentNextForAsync(
        IReadOnlyCollection<int> seriesIds,
        HashSet<int> unmonitored,
        Dictionary<int, NextChapter?>? nextCache,
        CancellationToken ct)
    {
        if (nextCache is null)
        {
            return await continueReading.NextForAsync(
                seriesIds, ct, followPass: false, withRun: false, knownUnmonitored: unmonitored, knownRereads: null);
        }

        var missing = new List<int>();
        foreach (var id in seriesIds)
        {
            if (!nextCache.ContainsKey(id))
            {
                missing.Add(id);
            }
        }

        if (missing.Count > 0)
        {
            var fetched = await continueReading.NextForAsync(
                missing, ct, followPass: false, withRun: false, knownUnmonitored: unmonitored, knownRereads: null);
            foreach (var id in missing)
            {
                nextCache[id] = fetched.GetValueOrDefault(id);
            }
        }

        var result = new Dictionary<int, NextChapter>(seriesIds.Count);
        foreach (var id in seriesIds)
        {
            if (nextCache.TryGetValue(id, out var next) && next is not null)
            {
                result[id] = next;
            }
        }

        return result;
    }

    /// <summary>Takes a series off this user's reading rails until they next read it.</summary>
    [HttpPost("reading/{seriesId:int}/hide")]
    public Task<IActionResult> HideFromReading(int seriesId, CancellationToken ct) =>
        SetHiddenFromHomeAsync(seriesId, DateTime.UtcNow, ct);

    /// <summary>Undoes <see cref="HideFromReading"/>.</summary>
    [HttpDelete("reading/{seriesId:int}/hide")]
    public Task<IActionResult> UnhideFromReading(int seriesId, CancellationToken ct) =>
        SetHiddenFromHomeAsync(seriesId, null, ct);

    private async Task<IActionResult> SetHiddenFromHomeAsync(int seriesId, DateTime? at, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        try
        {
            await WriteHiddenFromHomeAsync(seriesId, at, ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            // A double click inserts twice for a series with no state row yet; the loser updates
            // the row the winner created.
            db.ChangeTracker.Clear();
            await WriteHiddenFromHomeAsync(seriesId, at, ct);
        }

        return NoContent();
    }

    private async Task WriteHiddenFromHomeAsync(int seriesId, DateTime? at, CancellationToken ct)
    {
        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
        if (state is null)
        {
            if (at is null)
            {
                return;
            }

            state = new UserSeriesState { SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        state.HiddenFromHomeAt = at;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Series that recently gained chapter files, newest first.
    /// <para>
    /// Sourced from <c>ChapterFile.DateAdded</c>, not <c>StatsEvents</c>: the stats log is
    /// aggregated to one row per series per day so it cannot name the newest chapter, its
    /// <c>SeriesId</c> is set null on delete, and it was itself derived from these timestamps.
    /// </para>
    /// <para>
    /// Caveat worth knowing when the rail looks odd: a first-time adopt/import of an existing
    /// on-disk library stamps <c>DateAdded</c> = now on every file it discovers, so everything
    /// looks freshly added right after one. Rescans do not restamp: only files never seen before
    /// get a row. Relinked files and in-place replacements are left out
    /// (<see cref="ChapterFile.IsNewContent"/>).
    /// </para>
    /// <para>
    /// Only a series' latest batch counts (see <see cref="NewChapterBatch"/>), and only the chapters in it
    /// the user has not read. A series whose latest batch is all read drops off the rail.
    /// </para>
    /// </summary>
    [HttpGet("recently-added")]
    public async Task<IActionResult> RecentlyAdded([FromQuery] int limit = MaxRailItems, CancellationToken ct = default) =>
        Ok(await BuildRecentlyAddedAsync(limit, shared: null, ct));

    private async Task<List<RecentCandidate>> LoadRecentCandidatesAsync(CancellationToken ct)
    {
        // Archived series are left out before the take, or a burst of their files would crowd the rail.
        var recentFiles = await db.ChapterFiles
            .AsNoTracking()
            .Where(ChapterFile.IsNewContent)
            .Where(f => db.Series.Active().Any(s => s.Id == f.SeriesId))
            .OrderByDescending(f => f.DateAdded)
            .Take(RecentFileScan)
            .Select(f => new { f.Id, f.SeriesId, f.DateAdded })
            .ToListAsync(ct);

        return recentFiles
            .GroupBy(f => f.SeriesId)
            .Select(g => new RecentCandidate(
                g.Key,
                g.Max(f => f.DateAdded),
                NewChapterBatch.Latest(g.Select(f => new NewChapterBatch.File(f.Id, f.DateAdded)))))
            .OrderByDescending(g => g.AddedAt)
            .ToList();
    }

    private async Task<List<HomeRecentSeriesItem>> BuildRecentlyAddedAsync(
        int limit, SharedBundleState? shared, CancellationToken ct, List<RecentCandidate>? preloadedCandidates = null)
    {
        limit = Math.Clamp(limit, 1, MaxRailItems);

        var candidates = preloadedCandidates ?? await LoadRecentCandidatesAsync(ct);
        if (candidates.Count == 0)
        {
            return [];
        }

        var seriesIds = candidates.Select(g => g.SeriesId).ToList();
        Dictionary<int, SeriesCardMeta> titles;
        HashSet<int> unmonitored;
        if (shared is not null)
        {
            titles = shared.SeriesMeta;
            unmonitored = shared.UnmonitoredSeries;
            var missingIds = seriesIds.Where(id => !titles.ContainsKey(id)).ToList();
            if (missingIds.Count > 0)
            {
                await LoadSeriesMetaAsync(missingIds, titles, unmonitored, ct);
            }
        }
        else
        {
            titles = new Dictionary<int, SeriesCardMeta>(seriesIds.Count);
            unmonitored = [];
            await LoadSeriesMetaAsync(seriesIds, titles, unmonitored, ct);
        }

        // Resolved a chunk at a time, like Reading: series with nothing new left to read drop out,
        // so later candidates are only looked at while the rail is still short. The first chunk is
        // the rail itself, since most candidates have something unread; each later one covers twice
        // the cards still missing.
        var items = new List<HomeRecentSeriesItem>();
        var start = 0;
        var chunkSize = limit;
        while (start < candidates.Count && items.Count < limit)
        {
            var chunk = candidates.GetRange(start, Math.Min(chunkSize, candidates.Count - start));
            start += chunk.Count;
            var next = await ResolveRecentNextForAsync(chunk.Select(c => c.SeriesId).ToList(), unmonitored, shared?.NextCache, ct);
            var batchFileIds = chunk.SelectMany(c => c.Batch).ToList();
            var batchChapters = await db.Chapters
                .AsNoTracking()
                .Where(c => c.ChapterFileId != null && batchFileIds.Contains(c.ChapterFileId!.Value))
                .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.Number, c.Volume, c.Title, c.IsOneShot })
                .ToListAsync(ct);
            var chaptersByFile = batchChapters.ToLookup(c => c.FileId, c => new NewChapterBatch.Chapter(c.Id, c.Number, c.Volume));
            var chapterById = batchChapters.ToDictionary(c => c.Id);

            foreach (var candidate in chunk)
            {
                if (!titles.TryGetValue(candidate.SeriesId, out var series)
                    || !next.TryGetValue(candidate.SeriesId, out var upNext))
                {
                    continue;
                }

                var unread = NewChapterBatch.UnreadChapters(candidate.Batch, id => chaptersByFile[id], upNext.UnreadChapterIds);
                if (unread.Count == 0)
                {
                    continue;
                }

                var newest = chapterById[unread.OrderBy(c => c.Number is null ? 1 : 0).ThenByDescending(c => c.Number).First().Id];

                var accent = accents.AccentFor(series.Id);
                items.Add(new HomeRecentSeriesItem(
                    series.Id,
                    series.Title,
                    SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                    candidate.AddedAt,
                    unread.Count,
                    ChapterLabel.For(newest.Number, newest.Volume, newest.Title, newest.IsOneShot),
                    upNext.ChapterId,
                    accent));

                if (items.Count == limit)
                {
                    break;
                }
            }

            chunkSize = Math.Max(2 * (limit - items.Count), MinRecentChunk);
        }

        return items;
    }

    /// <summary>
    /// Library series whose anime the reader finished, starting after the last chapter it adapts.
    /// Taken from the action rather than the constructor because only this rail needs it.
    /// </summary>
    [HttpGet("from-anime")]
    public async Task<IActionResult> FromAnime(
        [FromServices] AnimeResumeService animeResume,
        [FromQuery] int limit = AnimeResumeService.RailLimit,
        CancellationToken ct = default)
    {
        return Ok(await animeResume.RailAsync(ct, Math.Clamp(limit, 1, AnimeResumeService.MaxRailLimit)));
    }

    /// <param name="CoveredTo">The frontier the card showed, to bring it back after a new season; null hides it for good.</param>
    public record FromAnimeDismissRequest(decimal? CoveredTo);

    /// <summary>Takes a title off the "Continue from the anime" rail, by MangaBaka id.</summary>
    [HttpPost("from-anime/{mangaBakaId:int}/dismiss")]
    public async Task<IActionResult> DismissFromAnime(
        int mangaBakaId,
        [FromBody] FromAnimeDismissRequest request,
        [FromServices] AnimeResumeService animeResume,
        CancellationToken ct)
    {
        if (mangaBakaId <= 0 || request.CoveredTo is <= 0)
        {
            return BadRequest();
        }

        await animeResume.DismissFromRailAsync(mangaBakaId, request.CoveredTo, ct);
        return NoContent();
    }

    /// <summary>Undoes <see cref="DismissFromAnime"/>.</summary>
    [HttpDelete("from-anime/{mangaBakaId:int}/dismiss")]
    public async Task<IActionResult> RestoreFromAnime(
        int mangaBakaId,
        [FromServices] AnimeResumeService animeResume,
        CancellationToken ct)
    {
        await animeResume.RestoreToRailAsync(mangaBakaId, ct);
        return NoContent();
    }

    /// <summary>
    /// Maximum extra time <see cref="Bundle"/> waits for cold below-the-fold catalogue sections
    /// (Popular, Recommended, Following) once the fast local sections finish. Warm caches answer
    /// in a few milliseconds and stay in the bundle; cold startup builds keep warming in the
    /// background while Continue Reading paints immediately.
    /// </summary>
    internal static readonly TimeSpan SlowSectionBudget = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Aggregates all enabled Home sections in one request, executing independent sections concurrently
    /// while skipping every section disabled in the caller's Home layout.
    /// </summary>
    [HttpGet("bundle")]
    public async Task<IActionResult> Bundle(
        [FromServices] IServiceScopeFactory scopeFactory,
        [FromServices] ICurrentUser currentUser,
        [FromServices] IRequestLocale requestLocale,
        [FromServices] IUserSettings userSettings,
        [FromServices] MangaBakaLocalStore mangaBakaStore,
        [FromServices] IHostApplicationLifetime hostLifetime,
        [FromServices] RewindService rewind,
        CancellationToken ct)
    {
        var locale = requestLocale.Locale;
        // Batch the caller's layout and followed-creators user settings into one query.
        var settingsMap = await userSettings.GetManyAsync(
            [SettingKeys.UiHomeSections, SettingKeys.DiscoverFollowing], ct);
        var layoutJson = settingsMap.GetValueOrDefault(SettingKeys.UiHomeSections);
        var layout = HomeLayoutSpec.Parse(layoutJson);
        if (!layout.Enabled)
        {
            return Ok(new
            {
                reading = (object?)null,
                recentlyAdded = (object?)null,
                fromAnime = (object?)null,
                popular = (object?)null,
                recommended = (object?)null,
                heatmap = (object?)null,
                following = (object?)null,
                followingFeed = (object?)null,
                shortlistIds = (object?)null,
                rewindCard = (object?)null,
            });
        }

        var hasLibrary = await db.Series.Active().AnyAsync(ct);
        if (!hasLibrary)
        {
            return Ok(new
            {
                reading = (object?)null,
                recentlyAdded = (object?)null,
                fromAnime = (object?)null,
                popular = (object?)null,
                recommended = (object?)null,
                heatmap = (object?)null,
                following = (object?)null,
                followingFeed = (object?)null,
                shortlistIds = (object?)null,
                rewindCard = (object?)null,
            });
        }

        var dumpPresentTask = mangaBakaStore.IsAvailableAsync(ct);
        var followingJson = settingsMap.GetValueOrDefault(SettingKeys.DiscoverFollowing);
        var sections = layout.Sections ?? [];
        bool On(string key) => sections.FirstOrDefault(s => s.Key == key)?.Enabled ?? false;
        var continueSection = sections.FirstOrDefault(s => s.Key == HomeSections.ContinueReading);
        var continueOn = continueSection?.Enabled ?? false;
        var recentOn = On(HomeSections.RecentlyAdded);
        var glanceOn = continueOn && (continueSection?.Options?.TryGetValue(HomeHeroOptions.Glance, out var g) == true
            ? g
            : HomeHeroOptions.ContinueDefaults[HomeHeroOptions.Glance]);
        var dumpPresent = await dumpPresentTask;

        var followingSpec = dumpPresent && On(HomeSections.Following)
            ? FollowedCreatorsSpec.Parse(followingJson)
            : null;

        // Cold catalogue/recommendation lanes use ApplicationStopping rather than request cancellation
        // so returning early on the soft deadline leaves them warming the shared caches for the
        // client's immediate follow-up requests to coalesce onto.
        var bgCt = hostLifetime.ApplicationStopping;

        var fromAnimeTask = On(HomeSections.FromAnime)
            ? ScopedBundleRunner.RunAsync<HomeController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, s) => c.FromAnime(s.GetRequiredService<AnimeResumeService>(), AnimeResumeService.RailLimit, ct), ct)
            : Task.FromResult<object?>(null);
        var popularTask = dumpPresent && On(HomeSections.Popular)
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Discover(false, "popular", unowned: true, bgCt), bgCt)
            : Task.FromResult<object?>(null);
        var recommendedTask = dumpPresent && On(HomeSections.Recommended)
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Get(new RecommendationRequest(), bgCt), bgCt)
            : Task.FromResult<object?>(null);
        var followingFeedTask = dumpPresent && followingSpec is { IsEmpty: false }
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, _) => c.DiscoverFeed(
                    new DiscoverFeedRequest(
                        Feed: "Popular",
                        Filters: new RecommendationFilters(Credits: followingSpec.Creators),
                        Limit: 20,
                        Sort: BrowseSort.Newest,
                        ExcludeInteracted: true,
                        ReleasedWithinMonths: 12),
                    bgCt),
                bgCt)
            : Task.FromResult<object?>(null);

        var catchUp = HttpContext.RequestServices.GetService<CatchUpService>();

        // When both Reading and RecentlyAdded run, pre-fetch RecentlyAdded candidates so Series
        // metadata and ContinueReading resolution batch across the union of both rails in one pass.
        HomeReadingResponse? reading = null;
        object? recentlyAdded;
        if (continueOn && recentOn)
        {
            var recentCandidates = await LoadRecentCandidatesAsync(ct);
            var shared = new SharedBundleState([], [], []);
            var extraRecentSeriesIds = recentCandidates.Select(c => c.SeriesId).ToList();
            var extraRecentChunkIds = recentCandidates.Take(MaxRailItems).Select(c => c.SeriesId).ToList();
            var list = await ReadingListAsync(
                MaxRailItems, withRun: catchUp is not null, ct, shared, extraRecentSeriesIds, extraRecentChunkIds);
            reading = new HomeReadingResponse(list.Items, catchUp is null ? null : await catchUp.CountAsync(list, ct));
            recentlyAdded = await BuildRecentlyAddedAsync(MaxRailItems, shared, ct, recentCandidates);
        }
        else
        {
            if (continueOn)
            {
                var list = await ReadingListAsync(MaxRailItems, withRun: catchUp is not null, ct);
                reading = new HomeReadingResponse(list.Items, catchUp is null ? null : await catchUp.CountAsync(list, ct));
            }

            recentlyAdded = recentOn ? await BuildRecentlyAddedAsync(MaxRailItems, shared: null, ct) : null;
        }

        // The lead card's Last pages, so its pill draws with the card instead of a round trip later.
        var lead = reading?.ContinueReading.FirstOrDefault();
        var leadLastPages = lead is null
            ? null
            : new
            {
                lead.SeriesId,
                Pages = await ScopedBundleRunner.RunInlineAsync<ReaderController>(
                    HttpContext, (c, s) => c.LastPages(lead.SeriesId, s.GetRequiredService<ReadingTrailService>(), ct: ct)),
            };
        var heatmap = glanceOn
            ? await ScopedBundleRunner.RunInlineAsync<ProgressController>(HttpContext, (c, _) => c.Heatmap(null, 42, ct))
            : null;
        var shortlistIds = dumpPresent && (On(HomeSections.Popular) || On(HomeSections.Recommended) || On(HomeSections.Following) || On(HomeSections.FromAnime))
            ? await ScopedBundleRunner.RunInlineAsync<ShortlistController>(HttpContext, (c, _) => c.Ids(ct))
            : null;

        // Sent along so the card is there from the first frame and nothing below it moves. Without a
        // time zone of their own a reader's season starts and ends by UTC here.
        var rewindCard = await rewind.CardAsync(currentUser.UserId, 0, ct);

        var fromAnime = await ScopedBundleRunner.OrNullAsync(fromAnimeTask, HttpContext, "fromAnime", ct);

        Task<object?>[] slowTasks = [popularTask, recommendedTask, followingFeedTask];
        var pendingSlow = slowTasks.Where(t => !t.IsCompleted).ToArray();
        if (pendingSlow.Length > 0)
        {
            var allSlow = Task.WhenAll(pendingSlow);
            await Task.WhenAny(allSlow, Task.Delay(SlowSectionBudget, ct));
            ct.ThrowIfCancellationRequested();
            ScopedBundleRunner.ObserveFaults(allSlow);
        }

        static object? CompletedOrNull(Task<object?> task)
        {
            if (task.IsCompletedSuccessfully)
            {
                return task.Result;
            }

            ScopedBundleRunner.ObserveFaults(task);
            return null;
        }

        return Ok(new
        {
            reading,
            leadLastPages,
            recentlyAdded,
            fromAnime,
            popular = CompletedOrNull(popularTask),
            recommended = CompletedOrNull(recommendedTask),
            heatmap,
            following = followingSpec,
            followingFeed = CompletedOrNull(followingFeedTask),
            shortlistIds,
            rewindCard,
        });
    }
}
