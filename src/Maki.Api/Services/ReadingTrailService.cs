using Maki.Api.Services.Ocr;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>One page on the Last pages strip.</summary>
/// <param name="Page">Index inside the chapter's slice, from 0, as the thumbnail endpoint takes it.</param>
/// <param name="Here">
/// The page you stopped on (the resume page, or the last page of a finished chapter), or, when that is a
/// credit page left out, the nearest page before it that is shown.
/// </param>
/// <param name="First">The first page of its chapter that is shown, after any credit pages left out.</param>
/// <param name="ClipTop">The share of the page, from its top, that is a credit banner fused into it, 0 for none.</param>
/// <param name="ClipBottom">The share of the page, from its bottom, that is a credit banner fused into it, 0 for none.</param>
public record LastPageDto(
    int ChapterId,
    string ChapterLabel,
    int Page,
    bool Here,
    bool First = false,
    double ClipTop = 0,
    double ClipBottom = 0);

/// <summary>Where you left off in a series and the pages just before it, newest first.</summary>
/// <param name="ChapterId">The chapter you stopped in.</param>
/// <param name="Page">The page you stopped on, from 0, even when it is a credit page the strip leaves out.</param>
/// <param name="Finished">That chapter is finished, so the next one has not been started.</param>
/// <param name="ContentRating">The series' rating, so Home can hide mature pages without the series.</param>
/// <param name="Offset">
/// How far down <paramref name="Page"/> you stopped, 0 to 1: the strip offset the reader saved, or 1
/// for a finished chapter. 0 for a page read whole in a paged layout.
/// </param>
/// <param name="Strip">The series reads as one long strip, so its pages are slices to show joined, not tiles.</param>
public record LastPagesDto(
    int ChapterId,
    string ChapterLabel,
    int Page,
    int PageCount,
    bool Finished,
    string? ContentRating,
    IReadOnlyList<LastPageDto> Pages,
    double Offset,
    bool Strip);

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
/// <param name="text">
/// Whether the OCR models can be read decides which stored credit answers still count
/// (<see cref="CreditStore.CurrentVersions"/>). Null in tests: every stored answer of the current versions counts.
/// </param>
public class ReadingTrailService(MakiDbContext db, ContinueReadingService continueReading, IPageTextReader? text = null)
{
    public const int MaxPages = 12;

    /// <summary>
    /// Height over width at which a page counts as a webtoon slice, as the reader's webtoon guess
    /// (<c>TALL_RATIO</c> in <c>pageShape.ts</c>) has it. Print pages sit near 1.4 to 1.6.
    /// </summary>
    public const double TallRatio = 2;

    /// <summary>
    /// The last <paramref name="count"/> pages read, newest first. Starts where Continue reading
    /// resumes (the newest part-read chapter on disk), else at the end of the newest finished chapter
    /// on disk, and walks back into earlier chapters only while they are finished, so no tile shows a
    /// page you have not read. Rows ticked off without reading (<c>Watched</c>, <c>BulkMarked</c>)
    /// never count as read here: their pages were never seen. Null when nothing qualifies.
    /// <para>
    /// Credit, ad and notice pages a chapter's stored credit answer names (<see cref="ChapterCredits"/>,
    /// what the reader leaves out when it hides credit pages) are left out, and a banner fused into the
    /// first or last page shown is marked to clip. Only stored answers are read, never searched for here:
    /// a chapter without a current one shows every page. Page numbers stay the chapter's own.
    /// </para>
    /// </summary>
    /// <param name="sliceLength">
    /// The chapter's page count from its archive. Null or 0 means the archive is missing or unreadable,
    /// so its thumbnails would 404 and the chapter is skipped.
    /// </param>
    /// <param name="layout">
    /// The series' resolved reader prefs. It reads as a strip when the reader would draw it as one:
    /// its layout is Continuous, or webtoon detection is on and the stopping chapter's median page is
    /// at least <see cref="TallRatio"/> times as tall as it is wide.
    /// </param>
    public async Task<LastPagesDto?> LastPagesAsync(
        int seriesId,
        int count,
        Func<int, CancellationToken, Task<int?>> sliceLength,
        ReaderPrefsSpec layout,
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
            .Select(p => new { p.ChapterId, p.PageIndex, p.PageOffset, p.PageCount, p.Completed, p.CompletedAt, p.UpdatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return null;
        }

        if (await RereadPass.StartAsync(db, seriesId, ct) is { } reread)
        {
            rows = [.. rows.Select(p => RereadPass.IsPartRead(p.Completed, p.CompletedAt, p.PageIndex, p.PageCount, p.UpdatedAt, reread)
                ? p with { Completed = false }
                : p)];
        }

        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size })
            .ToListAsync(ct);
        var onDisk = chapters.ToDictionary(c => c.Id);
        var ocrAvailable = text?.Available ?? false;
        var credits = (await db.ChapterCredits
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(c => c.SeriesId == seriesId && !c.Failed && !c.Skipped)
                .ToListAsync(ct))
            .Where(c => CreditStore.CurrentVersions(c, ocrAvailable))
            .ToDictionary(c => c.ChapterId);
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

        // The pages the reader shows when it hides credit pages, as the window `creditWindow.ts` keeps.
        // A stored answer counts only while it was found in this file as it is now; the edge key would
        // need the archive opened, so the file id, size and page count stand in for it.
        Shown ShownOf(int chapterId, int length)
        {
            var whole = new Shown(0, length - 1, 0, 0);
            if (!credits.TryGetValue(chapterId, out var row) || row.ChapterFileId != onDisk[chapterId].FileId ||
                row.FileSize != onDisk[chapterId].Size || row.PageCount != length)
            {
                return whole;
            }

            var (first, last) = (row.HeadPages, length - 1 - row.TailPages);
            if (first < 0 || first > last)
            {
                return whole;
            }

            var top = row.HeadOffset is > 0 and < 1 ? row.HeadOffset : 0;
            var bottom = row.TailOffset is > 0 and < 1 ? row.TailOffset : 0;
            // One page shown with banners at both ends that meet: keep the page whole rather than clip it away.
            return first == last && top + bottom >= 1 ? new Shown(first, last, 0, 0) : new Shown(first, last, top, bottom);
        }

        LastPageDto PageOf(int chapterId, int page, Shown shown) => new(
            chapterId,
            LabelOf(chapterId),
            page,
            false,
            page == shown.First,
            page == shown.First ? shown.Top : 0,
            page == shown.Last ? shown.Bottom : 0);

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
        var anchorOffset = 0d;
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
            anchorOffset = done || row.PageIndex > anchorPage ? 1 : Math.Clamp(row.PageOffset, 0, 1);
            break;
        }

        if (!found)
        {
            return null;
        }

        var take = Math.Clamp(count, 1, MaxPages);
        var pages = new List<LastPageDto>(take);
        var anchorShown = ShownOf(anchorId, anchorLength);
        // Stopped on a credit page: the strip ends on the nearest page shown before it, here or in an
        // earlier chapter.
        for (var p = Math.Min(anchorPage, anchorShown.Last); p >= anchorShown.First && pages.Count < take; p--)
        {
            pages.Add(PageOf(anchorId, p, anchorShown));
        }

        // Earlier chapters in reading order, one step per chapter number so other languages' copies
        // count as one chapter. A step takes its newest finished copy that can be read and stops the
        // walk when no copy qualifies.
        var byVolume = await SeriesFinishRule.NumbersRestartAsync(db, seriesId, ct);
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume);
        var anchorIndex = ordered.FindIndex(c => c.Id == anchorId);
        var walked = new HashSet<(decimal, int?)>();
        if (ContinueReadingService.SlotOf(onDisk[anchorId].Number, onDisk[anchorId].Volume, byVolume) is { } anchorSlot)
        {
            walked.Add(anchorSlot);
        }

        for (var i = anchorIndex - 1; i >= 0 && pages.Count < take; i--)
        {
            var c = ordered[i];
            var slot = ContinueReadingService.SlotOf(c.Number, c.Volume, byVolume);
            if (slot is { } s && !walked.Add(s))
            {
                continue;
            }

            var copies = slot is null
                ? [c]
                : ordered.Take(anchorIndex).Where(o => ContinueReadingService.SlotOf(o.Number, o.Volume, byVolume) == slot).ToList();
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

            var shown = ShownOf(id, chosenLength);
            for (var p = shown.Last; p >= shown.First && pages.Count < take; p--)
            {
                pages.Add(PageOf(id, p, shown));
            }
        }

        if (pages.Count == 0)
        {
            return null;
        }

        pages[0] = pages[0] with { Here = true };

        return new LastPagesDto(
            anchorId,
            LabelOf(anchorId),
            anchorPage,
            anchorLength,
            finished,
            series.ContentRating,
            pages,
            anchorOffset,
            await ReadsAsStripAsync(anchorId, layout, ct));
    }

    /// <summary>A chapter's pages that are shown, and the shares of the first and last cut off as banners.</summary>
    private readonly record struct Shown(int First, int Last, double Top, double Bottom);

    private async Task<bool> ReadsAsStripAsync(int chapterId, ReaderPrefsSpec layout, CancellationToken ct)
    {
        if (layout.Mode == ReaderPrefsSpec.ModeVertical)
        {
            return true;
        }

        if (layout.AutoWebtoon != true)
        {
            return false;
        }

        var size = await db.Chapters
            .AsNoTracking()
            .Where(c => c.Id == chapterId)
            .Select(c => new { c.ChapterFile!.MedianWidth, c.ChapterFile.MedianHeight })
            .FirstOrDefaultAsync(ct);
        return size?.MedianWidth is int width and > 0
               && size.MedianHeight is int height
               && (double)height / width >= TallRatio;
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

        // Read again: the map starts over with the count beside it.
        var pass = await RereadPass.StartAsync(db, seriesId, ct);
        var completed = (await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.Completed && p.UnreadAt == null && (pass == null || p.CompletedAt > pass))
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();
        var unread = (await continueReading.NextForAsync(seriesId, ct, followPass: true))?.UnreadChapterIds ?? new HashSet<int>();

        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && (completed.Contains(c.Id) || unread.Contains(c.Id)))
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, OnDisk = c.ChapterFileId != null })
            .ToListAsync(ct);

        var byVolume = await SeriesFinishRule.NumbersRestartAsync(db, seriesId, ct);
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume);

        // One cell per read chapter number, drawn from a copy on disk when there is one so the cell opens.
        var readCopy = ordered
            .Where(c => completed.Contains(c.Id) && ContinueReadingService.SlotOf(c.Number, c.Volume, byVolume) is not null)
            .GroupBy(c => ContinueReadingService.SlotOf(c.Number, c.Volume, byVolume)!.Value)
            .ToDictionary(g => g.Key, g => (g.FirstOrDefault(c => c.OnDisk) ?? g.First()).Id);
        var cells = new List<ReadingMapCellDto>(ordered.Count);
        foreach (var c in ordered)
        {
            var read = completed.Contains(c.Id);
            if (read && ContinueReadingService.SlotOf(c.Number, c.Volume, byVolume) is { } slot && readCopy[slot] != c.Id)
            {
                continue;
            }

            cells.Add(new ReadingMapCellDto(c.Id, ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot), c.Number, c.Volume, read, c.OnDisk));
        }

        return new ReadingMapDto(cells);
    }
}
