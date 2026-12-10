using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>One page on the Last pages strip.</summary>
/// <param name="Page">Index inside the chapter's slice, from 0, as the thumbnail endpoint takes it.</param>
/// <param name="Here">The page you stopped on: the resume page, or the last page of a finished chapter.</param>
public record LastPageDto(int ChapterId, string ChapterLabel, int Page, bool Here);

/// <summary>Where you left off in a series and the pages just before it, newest first.</summary>
/// <param name="ChapterId">The chapter you stopped in.</param>
/// <param name="Page">The page you stopped on, from 0.</param>
/// <param name="Finished">That chapter is finished, so the next one has not been started.</param>
/// <param name="ContentRating">The series' rating, so Home can hide mature pages without the series.</param>
public record LastPagesDto(
    int ChapterId,
    string ChapterLabel,
    int Page,
    int PageCount,
    bool Finished,
    string? ContentRating,
    IReadOnlyList<LastPageDto> Pages);

/// <summary>A chapter on Home's reading map.</summary>
/// <param name="Read">Finished, here or in another language's copy. Otherwise it is on disk and left to read.</param>
/// <param name="Number">The chapter number, null for a one-shot or a volume entry; the cell shows it.</param>
/// <param name="OnDisk">Its file is present, so the reader can open it. A read chapter can have lost its file.</param>
public record ReadingMapCellDto(int Id, string Label, decimal? Number, int? Volume, bool Read, bool OnDisk);

/// <summary>The chapters you can read in a series, in reading order: read ones and the ones on disk still to read.</summary>
public record ReadingMapDto(IReadOnlyList<ReadingMapCellDto> Chapters);

/// <summary>
/// The two hero views of what you have read: the last pages before where you stopped, and the map of
/// readable chapters Home draws. Both read <c>ChapterProgress</c> only, never the forward-only
/// <c>ReadingState</c> mark, for the reason <see cref="ContinueReadingService"/> gives.
/// </summary>
public class ReadingTrailService(MakiDbContext db, ContinueReadingService continueReading)
{
    public const int MaxPages = 12;

    /// <summary>
    /// The last <paramref name="count"/> pages read, newest first. Starts where Continue reading
    /// resumes (the newest part-read chapter on disk), else at the end of the newest finished chapter
    /// on disk, and walks back into earlier chapters only while they are finished, so no tile shows a
    /// page you have not read. Rows ticked off without reading (<c>Watched</c>, <c>BulkMarked</c>)
    /// never count as read here: their pages were never seen. Null when nothing qualifies.
    /// </summary>
    /// <param name="sliceLength">
    /// The chapter's page count from its archive. Null or 0 means the archive is missing or unreadable,
    /// so its thumbnails would 404 and the chapter is skipped.
    /// </param>
    public async Task<LastPagesDto?> LastPagesAsync(
        int seriesId,
        int count,
        Func<int, CancellationToken, Task<int?>> sliceLength,
        CancellationToken ct)
    {
        var series = await db.Series
            .AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.ContentRating })
            .FirstOrDefaultAsync(ct);
        if (series is null)
        {
            return null;
        }

        var rows = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => p.SeriesId == seriesId && p.UnreadAt == null && !p.Watched && !p.BulkMarked)
            .Select(p => new { p.ChapterId, p.PageIndex, p.Completed, p.UpdatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return null;
        }

        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot })
            .ToListAsync(ct);
        var onDisk = chapters.ToDictionary(c => c.Id);
        var progress = rows
            .GroupBy(r => r.ChapterId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.UpdatedAt).First());

        var lengths = new Dictionary<int, int?>();
        async Task<int?> LengthOf(int chapterId)
        {
            if (!lengths.TryGetValue(chapterId, out var length))
            {
                length = await sliceLength(chapterId, ct) is > 0 and var n ? n : null;
                lengths[chapterId] = length;
            }

            return length;
        }

        string LabelOf(int chapterId)
        {
            var c = onDisk[chapterId];
            return ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot);
        }

        // Where Continue reading resumes first, then the newest finished chapter; the first one whose
        // archive can be read anchors the strip.
        var candidates = progress.Values
            .Where(r => !r.Completed && r.PageIndex > 0 && onDisk.ContainsKey(r.ChapterId))
            .OrderByDescending(r => r.UpdatedAt)
            .Select(r => (Row: r, Finished: false))
            .Concat(progress.Values
                .Where(r => r.Completed && onDisk.ContainsKey(r.ChapterId))
                .OrderByDescending(r => r.UpdatedAt)
                .Select(r => (Row: r, Finished: true)));
        int anchorId = 0, anchorPage = 0, anchorLength = 0;
        var finished = false;
        var found = false;
        foreach (var (row, done) in candidates)
        {
            if (await LengthOf(row.ChapterId) is not { } length)
            {
                continue;
            }

            (anchorId, anchorLength, finished, found) = (row.ChapterId, length, done, true);
            anchorPage = done ? length - 1 : Math.Min(row.PageIndex, length - 1);
            break;
        }

        if (!found)
        {
            return null;
        }

        var take = Math.Clamp(count, 1, MaxPages);
        var pages = new List<LastPageDto>(take);
        for (var p = anchorPage; p >= 0 && pages.Count < take; p--)
        {
            pages.Add(new LastPageDto(anchorId, LabelOf(anchorId), p, p == anchorPage));
        }

        // Earlier chapters in reading order, one step per chapter number so other languages' copies
        // count as one chapter. A step takes its newest finished copy that can be read and stops the
        // walk when no copy qualifies.
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        var anchorIndex = ordered.FindIndex(c => c.Id == anchorId);
        var walked = new HashSet<(decimal, int?)>();
        if (ContinueReadingService.SlotOf(onDisk[anchorId].Number, onDisk[anchorId].Volume) is { } anchorSlot)
        {
            walked.Add(anchorSlot);
        }

        for (var i = anchorIndex - 1; i >= 0 && pages.Count < take; i--)
        {
            var c = ordered[i];
            var slot = ContinueReadingService.SlotOf(c.Number, c.Volume);
            if (slot is { } s && !walked.Add(s))
            {
                continue;
            }

            var copies = slot is null
                ? [c]
                : ordered.Take(anchorIndex).Where(o => ContinueReadingService.SlotOf(o.Number, o.Volume) == slot).ToList();
            int? chosen = null;
            var chosenLength = 0;
            foreach (var copy in copies
                         .Where(o => progress.TryGetValue(o.Id, out var r) && r.Completed)
                         .OrderByDescending(o => progress[o.Id].UpdatedAt))
            {
                if (await LengthOf(copy.Id) is { } length)
                {
                    (chosen, chosenLength) = (copy.Id, length);
                    break;
                }
            }

            if (chosen is not { } id)
            {
                break;
            }

            for (var p = chosenLength - 1; p >= 0 && pages.Count < take; p--)
            {
                pages.Add(new LastPageDto(id, LabelOf(id), p, false));
            }
        }

        return new LastPagesDto(
            anchorId,
            LabelOf(anchorId),
            anchorPage,
            anchorLength,
            finished,
            series.ContentRating,
            pages);
    }

    /// <summary>
    /// Every chapter you can read, in reading order: the finished ones (one per chapter number, so two
    /// languages' copies make one cell) and the ones on disk still to read. The unread set is
    /// <see cref="NextChapter.UnreadChapterIds"/>, the same set Home's "N left" counts, so the map's
    /// counts always add up to it. Null when the series is not visible to the caller.
    /// </summary>
    public async Task<ReadingMapDto?> ReadingMapAsync(int seriesId, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return null;
        }

        var completed = (await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.Completed && p.UnreadAt == null)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();
        var unread = (await continueReading.NextForAsync(seriesId, ct))?.UnreadChapterIds ?? new HashSet<int>();

        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && (completed.Contains(c.Id) || unread.Contains(c.Id)))
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, OnDisk = c.ChapterFileId != null })
            .ToListAsync(ct);

        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);

        // One cell per read chapter number, drawn from a copy on disk when there is one so the cell opens.
        var readCopy = ordered
            .Where(c => completed.Contains(c.Id) && ContinueReadingService.SlotOf(c.Number, c.Volume) is not null)
            .GroupBy(c => ContinueReadingService.SlotOf(c.Number, c.Volume)!.Value)
            .ToDictionary(g => g.Key, g => (g.FirstOrDefault(c => c.OnDisk) ?? g.First()).Id);
        var cells = new List<ReadingMapCellDto>(ordered.Count);
        foreach (var c in ordered)
        {
            var read = completed.Contains(c.Id);
            if (read && ContinueReadingService.SlotOf(c.Number, c.Volume) is { } slot && readCopy[slot] != c.Id)
            {
                continue;
            }

            cells.Add(new ReadingMapCellDto(c.Id, ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot), c.Number, c.Volume, read, c.OnDisk));
        }

        return new ReadingMapDto(cells);
    }
}
