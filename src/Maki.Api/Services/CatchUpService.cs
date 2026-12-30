using Maki.Api.Controllers;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Home's reading list together with what it was worked out from.</summary>
/// <param name="Next">By series, with <see cref="NextChapter.Run"/> filled.</param>
/// <param name="Passes">The series being read again.</param>
public record HomeReadingList(
    IReadOnlyList<HomeReadingItem> Items, IReadOnlyDictionary<int, NextChapter> Next, IReadOnlySet<int> Passes);

/// <summary>What the button beside Home's reading list says.</summary>
/// <param name="Series">Series "Catch up" has a chapter of.</param>
/// <param name="NewChapters">Chapters that came since the reader was up to date.</param>
/// <param name="NewSeconds">How long those take at the reader's pace. Null when that is unknown.</param>
public record HomeCatchUp(int Series, int NewChapters, int? NewSeconds);

public record CatchUpResponse(IReadOnlyList<CatchUpSeries> Series);

/// <param name="Group">One of <see cref="CatchUpService.New"/>, <see cref="CatchUpService.Partway"/> and
/// <see cref="CatchUpService.Near"/>. The groups come in that order, each newest read first.</param>
public record CatchUpSeries(
    int SeriesId, string SeriesTitle, string? CoverUrl, string Group, IReadOnlyList<CatchUpChapter> Chapters);

/// <param name="EndNumber">The last number of the file, when several chapters are read as one because their file does not say where each begins.</param>
/// <param name="Page">The page it was left at, counted from 0.</param>
/// <param name="Seconds">How long the rest of it takes at the reader's pace. Null when that is unknown.</param>
public record CatchUpChapter(
    int ChapterId, string Label, decimal? Number, decimal? EndNumber, int Page, int PageCount, int? Seconds);

/// <param name="Left">The chapters still to read, with the page each was left at.</param>
/// <param name="Read">The ones read since. A chapter in neither is gone.</param>
public record CatchUpLeft(IReadOnlyList<CatchUpLeftChapter> Left, IReadOnlyList<int> Read);

public record CatchUpLeftChapter(int ChapterId, int Page, int PageCount);

/// <summary>
/// What "Catch up" on Home plays: from the series the reading list offers, the chapters that came since the
/// reader was up to date, then the chapter they stopped in, then the series with little left.
/// </summary>
public class CatchUpService(
    MakiDbContext db, ReadingTimeEstimateService estimates, ReadingProfileService profiles, ReaderService reader)
{
    public const string New = "new";
    public const string Partway = "partway";
    public const string Near = "near";

    /// <summary>The most unread chapters a series may have to be nearly caught up. Home's own "Nearly caught up" filter uses the same number.</summary>
    public const int NearlyCaughtUp = 20;

    private sealed record Part(HomeReadingItem Item, string Group, int[] Chapters);

    /// <summary>
    /// Null when there is nothing to play. Home asks for this on every visit, so it never opens a file:
    /// that would wake the library's disks. The chapters of a file that is read as one are counted each.
    /// </summary>
    public async Task<HomeCatchUp?> CountAsync(HomeReadingList list, CancellationToken ct)
    {
        var parts = await PartsAsync(list, ct);
        if (parts.Count == 0)
        {
            return null;
        }

        var chapters = (await SeriesAsync([.. parts.Where(p => p.Group == New)], openFiles: false, ct)).SelectMany(s => s.Chapters).ToList();
        return new HomeCatchUp(
            parts.Count,
            chapters.Count,
            chapters.Count == 0 || chapters.Any(c => c.Seconds is null) ? null : chapters.Sum(c => c.Seconds!.Value));
    }

    public async Task<CatchUpResponse> ListAsync(HomeReadingList list, CancellationToken ct) =>
        new(await SeriesAsync(await PartsAsync(list, ct), openFiles: true, ct));

    /// <summary>
    /// What is left of a list made earlier, perhaps on another day or read on another device since. Only
    /// chapters of series the reading list could still offer.
    /// </summary>
    public async Task<CatchUpLeft> LeftAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        var shelved = db.UserSeriesStates.OwnedByScopeUser(db)
            .Where(s => s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped)
            .Select(s => s.SeriesId);
        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => EF.Parameter(chapterIds).Contains(c.Id))
            .Where(c => db.Series.Active().Any(s => s.Id == c.SeriesId) && !shelved.Contains(c.SeriesId))
            .Select(c => new { c.Id, c.SeriesId, OnDisk = c.ChapterFileId != null })
            .ToListAsync(ct);
        var progress = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => EF.Parameter(chapterIds).Contains(p.ChapterId))
            .ToDictionaryAsync(p => p.ChapterId, ct);
        var passes = await RereadPass.StartsAsync(db, ct);

        var left = new List<CatchUpLeftChapter>();
        var read = new List<int>();
        foreach (var chapter in chapters)
        {
            var row = progress.GetValueOrDefault(chapter.Id);
            var start = passes.TryGetValue(chapter.SeriesId, out var at) ? at : (DateTime?)null;
            if (row is { Completed: true } && RereadPass.Counts(row.CompletedAt, start))
            {
                // Its file may have been cleaned up since. It is read all the same.
                read.Add(chapter.Id);
                continue;
            }

            if (!chapter.OnDisk)
            {
                continue;
            }

            var started = row is not null && (row.Completed ? RereadPass.IsPartRead(row, start) : row.UnreadAt is null);
            left.Add(new CatchUpLeftChapter(chapter.Id, started ? row!.PageIndex : 0, started ? row!.PageCount : 0));
        }

        return new CatchUpLeft(left, read);
    }

    private async Task<List<Part>> PartsAsync(HomeReadingList list, CancellationToken ct)
    {
        var caughtUp = await CaughtUpBeforeAsync(list, ct);
        var parts = new List<Part>();
        foreach (var item in list.Items)
        {
            var next = list.Next.GetValueOrDefault(item.SeriesId);
            var run = next?.ChapterId == item.ChapterId ? next.Run : [];
            var near = next is not null && next.UnreadChapters <= NearlyCaughtUp;
            if (run.Length > 0 && caughtUp.Contains(item.SeriesId))
            {
                parts.Add(new Part(item, New, run));
            }
            else if (item.Page > 0)
            {
                parts.Add(new Part(item, Partway, near && run.Length > 0 ? run : [item.ChapterId]));
            }
            else if (near && run.Length > 0)
            {
                parts.Add(new Part(item, Near, run));
            }
        }

        return [.. parts.OrderBy(p => p.Group switch { New => 0, Partway => 1, _ => 2 })];
    }

    /// <summary>The series whose unread chapters all came after the reader had read everything there was.</summary>
    private async Task<HashSet<int>> CaughtUpBeforeAsync(HomeReadingList list, CancellationToken ct)
    {
        // Most series drop out here: their next chapter was already there at the first one finished.
        var candidates = list.Items
            .Where(i => i.ArrivedAt is { } at && !list.Passes.Contains(i.SeriesId) &&
                        list.Next.TryGetValue(i.SeriesId, out var next) && next.ChapterId == i.ChapterId && next.Run.Length > 0 &&
                        next.Read.Any(r => r.CompletedAt < at))
            .Select(i => (i.SeriesId, Next: list.Next[i.SeriesId]))
            .ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var ids = candidates.SelectMany(c => c.Next.UnreadFromHere.Concat(c.Next.Read.Select(r => r.ChapterId))).ToList();
        var arrivedAt = await db.Chapters
            .AsNoTracking()
            .Where(c => EF.Parameter(ids).Contains(c.Id))
            .Join(db.ChapterFiles.Where(ChapterFile.IsNewContent), c => c.ChapterFileId, f => f.Id, (c, f) => new { c.Id, f.DateAdded })
            .ToDictionaryAsync(c => c.Id, c => c.DateAdded, ct);
        DateTime? ArrivedAt(int id) => arrivedAt.TryGetValue(id, out var at) ? at : null;

        return
        [
            .. candidates
                .Where(c => WasCaughtUp(
                    [.. c.Next.UnreadFromHere.Select(ArrivedAt)],
                    [.. c.Next.Read.Where(r => r.CompletedAt is not null).Select(r => (r.CompletedAt!.Value, ArrivedAt(r.ChapterId)))]))
                .Select(c => c.SeriesId),
        ];
    }

    /// <summary>
    /// Whether there was a moment, right after finishing a chapter, with nothing else on disk to read, and
    /// everything unread now came after it. The chapters read since came after it too, so reading the first of
    /// three new ones leaves the other two new. A series read while its older chapters still download was never
    /// caught up: what comes next has to start a batch of its own (<see cref="NewChapterBatch.SameBatch"/>).
    /// </summary>
    /// <param name="unread">When each unread chapter arrived, null when that is unknown.</param>
    /// <param name="read">When each read chapter was finished and when it arrived, null when its file is gone or was replaced.</param>
    internal static bool WasCaughtUp(
        IReadOnlyCollection<DateTime?> unread, IReadOnlyCollection<(DateTime FinishedAt, DateTime? ArrivedAt)> read)
    {
        if (unread.Count == 0 || unread.Any(at => at is null))
        {
            return false;
        }

        var firstAfter = unread.Min()!.Value;
        var newestFirst = read.OrderByDescending(r => r.FinishedAt).ToList();
        // The newest arrival among this chapter and the ones finished before it.
        var lastBefore = new DateTime?[newestFirst.Count];
        for (var i = newestFirst.Count - 1; i >= 0; i--)
        {
            var older = i + 1 < newestFirst.Count ? lastBefore[i + 1] : null;
            lastBefore[i] = newestFirst[i].ArrivedAt is { } at && (older is null || at > older) ? at : older;
        }

        for (var i = 0; i < newestFirst.Count; i++)
        {
            var (finishedAt, arrivedAt) = newestFirst[i];
            // Chapters marked as read in one go share their moment, and the list is only read up after the last of them.
            var sameMoment = i > 0 && newestFirst[i - 1].FinishedAt == finishedAt;
            if (!sameMoment && firstAfter > finishedAt &&
                (lastBefore[i] is not { } before || !NewChapterBatch.SameBatch(firstAfter, before)))
            {
                return true;
            }

            if (arrivedAt is not { } arrived)
            {
                return false;
            }

            firstAfter = arrived < firstAfter ? arrived : firstAfter;
        }

        return false;
    }

    private async Task<List<CatchUpSeries>> SeriesAsync(List<Part> parts, bool openFiles, CancellationToken ct)
    {
        if (parts.Count == 0)
        {
            return [];
        }

        var ids = parts.SelectMany(p => p.Chapters).ToList();
        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => EF.Parameter(ids).Contains(c.Id))
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, c.ChapterFileId })
            .ToDictionaryAsync(c => c.Id, ct);

        // Chapters whose file does not say where each begins open on the same pages, so they are read as one.
        // Only a file with several chapters in it has to be looked into.
        var sharing = openFiles
            ? parts
                .SelectMany(p => p.Chapters.Where(rows.ContainsKey).GroupBy(id => rows[id].ChapterFileId).Where(g => g.Count() > 1).SelectMany(g => g))
                .ToList()
            : [];
        var wholeFile = (await reader.SlicesAsync(sharing, ct)).Where(s => s.Value.IsWholeFile).Select(s => s.Key).ToHashSet();

        var paces = await estimates.PacesAsync(await profiles.ModesAsync([.. parts.Select(p => p.Item.SeriesId)], ct), ct);

        var series = new List<CatchUpSeries>(parts.Count);
        foreach (var part in parts)
        {
            var pace = paces.GetValueOrDefault(part.Item.SeriesId)?.MedianSeconds;
            var chapters = new List<CatchUpChapter>();
            var opened = new Dictionary<int, int>();
            foreach (var row in part.Chapters.Where(rows.ContainsKey).Select(id => rows[id]))
            {
                if (wholeFile.Contains(row.Id) && row.ChapterFileId is { } file && !opened.TryAdd(file, chapters.Count))
                {
                    chapters[opened[file]] = chapters[opened[file]] with { EndNumber = row.Number };
                    continue;
                }

                var (page, pageCount) = row.Id == part.Item.ChapterId ? (part.Item.Page, part.Item.PageCount) : (0, 0);
                var rest = pageCount > 0 ? Math.Clamp(1 - (double)page / pageCount, 0, 1) : 1;
                chapters.Add(new CatchUpChapter(
                    row.Id, ChapterLabel.For(row.Number, row.Volume, row.Title, row.IsOneShot), row.Number, null, page, pageCount,
                    pace is null ? null : (int)Math.Round(pace.Value * rest)));
            }

            if (chapters.Count > 0)
            {
                series.Add(new CatchUpSeries(part.Item.SeriesId, part.Item.SeriesTitle, part.Item.CoverUrl, part.Group, chapters));
            }
        }

        return series;
    }
}
