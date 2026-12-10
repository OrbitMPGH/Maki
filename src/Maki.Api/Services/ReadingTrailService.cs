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
public record ReadingMapCellDto(int Id, string Label, bool Read);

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
    /// page you have not read. Null when nothing in the series has been read.
    /// </summary>
    /// <param name="sliceLength">The chapter's page count from its archive; the progress row's snapshot is the fallback.</param>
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
            .Where(p => p.SeriesId == seriesId && p.UnreadAt == null)
            .Select(p => new { p.ChapterId, p.PageIndex, p.PageCount, p.Completed, p.UpdatedAt })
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

        var partRead = rows
            .Where(r => !r.Completed && r.PageIndex > 0 && onDisk.ContainsKey(r.ChapterId))
            .MaxBy(r => r.UpdatedAt);
        var anchor = partRead ?? rows
            .Where(r => r.Completed && onDisk.ContainsKey(r.ChapterId))
            .MaxBy(r => r.UpdatedAt);
        if (anchor is null)
        {
            return null;
        }

        async Task<int> LengthOf(int chapterId)
        {
            var length = await sliceLength(chapterId, ct);
            if (length is > 0)
            {
                return length.Value;
            }

            return progress.TryGetValue(chapterId, out var row) ? row.PageCount : 0;
        }

        string LabelOf(int chapterId)
        {
            var c = onDisk[chapterId];
            return ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot);
        }

        var finished = partRead is null;
        var anchorLength = await LengthOf(anchor.ChapterId);
        if (anchorLength <= 0)
        {
            return null;
        }

        var anchorPage = finished ? anchorLength - 1 : Math.Min(anchor.PageIndex, anchorLength - 1);
        var take = Math.Clamp(count, 1, MaxPages);
        var pages = new List<LastPageDto>(take);
        for (var p = anchorPage; p >= 0 && pages.Count < take; p--)
        {
            pages.Add(new LastPageDto(anchor.ChapterId, LabelOf(anchor.ChapterId), p, p == anchorPage));
        }

        // Earlier chapters in reading order, skipping another language's copy of a chapter already
        // walked, and stopping at the first one that is not finished.
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        var walked = new HashSet<(decimal, int?)>();
        if (ContinueReadingService.SlotOf(onDisk[anchor.ChapterId].Number, onDisk[anchor.ChapterId].Volume) is { } anchorSlot)
        {
            walked.Add(anchorSlot);
        }

        for (var i = ordered.FindIndex(c => c.Id == anchor.ChapterId) - 1; i >= 0 && pages.Count < take; i--)
        {
            var c = ordered[i];
            var slot = ContinueReadingService.SlotOf(c.Number, c.Volume);
            if (slot is { } s && !walked.Add(s))
            {
                continue;
            }

            if (!progress.TryGetValue(c.Id, out var row) || !row.Completed)
            {
                break;
            }

            var length = await LengthOf(c.Id);
            for (var p = length - 1; p >= 0 && pages.Count < take; p--)
            {
                pages.Add(new LastPageDto(c.Id, LabelOf(c.Id), p, false));
            }
        }

        return new LastPagesDto(
            anchor.ChapterId,
            LabelOf(anchor.ChapterId),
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
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot })
            .ToListAsync(ct);

        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        var readSlots = new HashSet<(decimal, int?)>();
        var cells = new List<ReadingMapCellDto>(ordered.Count);
        foreach (var c in ordered)
        {
            var read = completed.Contains(c.Id);
            if (read && ContinueReadingService.SlotOf(c.Number, c.Volume) is { } slot && !readSlots.Add(slot))
            {
                continue;
            }

            cells.Add(new ReadingMapCellDto(c.Id, ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot), read));
        }

        return new ReadingMapDto(cells);
    }
}
