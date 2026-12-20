namespace Maki.Api.Services;

public record LastPageDto(int ChapterId, string ChapterLabel, int Page, bool Here, bool First = false, double ClipTop = 0, double ClipBottom = 0);

public record LastPagesDto(
    int ChapterId, string ChapterLabel, int Page, int PageCount, bool Finished, string? ContentRating,
    IReadOnlyList<LastPageDto> Pages, double Offset, bool Strip);

public record ReadingMapCellDto(int Id, string Label, decimal? Number, int? Volume, bool Read, bool OnDisk);
public record ReadingMapDto(IReadOnlyList<ReadingMapCellDto> Chapters);

public class ReadingTrailService(MakiDbContext db, ContinueReadingService continueReading, IPageTextReader? text = null) {
    public const int MaxPages = 12;
    public const double TallRatio = 2;
    public async Task<LastPagesDto?> LastPagesAsync(
        int seriesId, int count, Func<int, CancellationToken, Task<int?>> sliceLength, ReaderPrefsSpec layout,
        CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.ContentRating })
            .FirstOrDefaultAsync(ct);
        if (series is null) return null;
        var rows = await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
            .Where(p => p.SeriesId == seriesId && p.UnreadAt == null && !p.Watched && !p.BulkMarked)
            .Select(p => new { p.ChapterId, p.PageIndex, p.PageOffset, p.Completed, p.UpdatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0) return null;
        var chapters = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size })
            .ToListAsync(ct);
        var onDisk = chapters.ToDictionary(c => c.Id);
        var ocrAvailable = text?.Available ?? false;
        var credits = (await db.ChapterCredits.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.SeriesId == seriesId && !c.Failed && !c.Skipped)
                .ToListAsync(ct))
            .Where(c => CreditStore.CurrentVersions(c, ocrAvailable))
            .ToDictionary(c => c.ChapterId);
        var progress = rows.GroupBy(r => r.ChapterId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.UpdatedAt).First());
        var lengths = new Dictionary<int, int?>();
        async Task<int?> LengthOf(int chapterId) {
            if (!lengths.TryGetValue(chapterId, out var length)) {
                length = await sliceLength(chapterId, ct) is > 0 and var n ? n : null;
                lengths[chapterId] = length;
            }
            return length;
        }
        string LabelOf(int chapterId) {
            var c = onDisk[chapterId];
            return ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot);
        }
        // The pages the reader shows when it hides credit pages, as the window `creditWindow.ts` keeps.
        // A stored answer counts only while it was found in this file as it is now; the edge key would
        // need the archive opened, so the file id, size and page count stand in for it.
        Shown ShownOf(int chapterId, int length) {
            var whole = new Shown(0, length - 1, 0, 0);
            if (!credits.TryGetValue(chapterId, out var row) || row.ChapterFileId != onDisk[chapterId].FileId ||
                row.FileSize != onDisk[chapterId].Size || row.PageCount != length)
                return whole;
            var (first, last) = (row.HeadPages, length - 1 - row.TailPages);
            if (first < 0 || first > last) return whole;
            var top = row.HeadOffset is > 0 and < 1 ? row.HeadOffset : 0;
            var bottom = row.TailOffset is > 0 and < 1 ? row.TailOffset : 0;
            // One page shown with banners at both ends that meet: keep the page whole rather than clip it away.
            return first == last && top + bottom >= 1 ? new Shown(first, last, 0, 0) : new Shown(first, last, top, bottom);
        }
        LastPageDto PageOf(int chapterId, int page, Shown shown) => new(
            chapterId, LabelOf(chapterId), page, false, page == shown.First, page == shown.First ? shown.Top : 0,
            page == shown.Last ? shown.Bottom : 0);
        // Where Continue reading resumes first, then the newest finished chapter; the first one whose
        // archive can be read anchors the strip.
        var candidates = progress.Values.Where(r => !r.Completed && r.PageIndex > 0 && onDisk.ContainsKey(r.ChapterId))
            .OrderByDescending(r => r.UpdatedAt)
            .Select(r => (Row: r, Finished: false))
            .Concat(progress.Values.Where(r => r.Completed && onDisk.ContainsKey(r.ChapterId)).OrderByDescending(r => r.UpdatedAt)
                .Select(r => (Row: r, Finished: true)));
        int anchorId = 0, anchorPage = 0, anchorLength = 0;
        var anchorOffset = 0d;
        var finished = false;
        var found = false;
        foreach (var (row, done) in candidates) {
            if (await LengthOf(row.ChapterId) is not { } length) continue;
            (anchorId, anchorLength, finished, found) = (row.ChapterId, length, done, true);
            anchorPage = done ? length - 1 : Math.Min(row.PageIndex, length - 1);
            anchorOffset = done || row.PageIndex > anchorPage ? 1 : Math.Clamp(row.PageOffset, 0, 1);
            break;
        }
        if (!found) return null;
        var take = Math.Clamp(count, 1, MaxPages);
        var pages = new List<LastPageDto>(take);
        var anchorShown = ShownOf(anchorId, anchorLength);
        // Stopped on a credit page: the strip ends on the nearest page shown before it, here or in an
        // earlier chapter.
        for (var p = Math.Min(anchorPage, anchorShown.Last); p >= anchorShown.First && pages.Count < take; p--)
            pages.Add(PageOf(anchorId, p, anchorShown));
        // Earlier chapters in reading order, one step per chapter number so other languages' copies
        // count as one chapter. A step takes its newest finished copy that can be read and stops the
        // walk when no copy qualifies.
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        var anchorIndex = ordered.FindIndex(c => c.Id == anchorId);
        var walked = new HashSet<(decimal, int?)>();
        if (ContinueReadingService.SlotOf(onDisk[anchorId].Number, onDisk[anchorId].Volume) is { } anchorSlot)
            walked.Add(anchorSlot);
        for (var i = anchorIndex - 1; i >= 0 && pages.Count < take; i--) {
            var c = ordered[i];
            var slot = ContinueReadingService.SlotOf(c.Number, c.Volume);
            if (slot is { } s && !walked.Add(s)) continue;
            var copies = slot is null
                ? [c]
                : ordered.Take(anchorIndex).Where(o => ContinueReadingService.SlotOf(o.Number, o.Volume) == slot).ToList();
            int? chosen = null;
            var chosenLength = 0;
            foreach (var copy in copies.Where(o => progress.TryGetValue(o.Id, out var r) && r.Completed)
                         .OrderByDescending(o => progress[o.Id].UpdatedAt))
                if (await LengthOf(copy.Id) is { } length) {
                    (chosen, chosenLength) = (copy.Id, length);
                    break;
                }
            if (chosen is not { } id) break;
            var shown = ShownOf(id, chosenLength);
            for (var p = shown.Last; p >= shown.First && pages.Count < take; p--) pages.Add(PageOf(id, p, shown));
        }
        if (pages.Count == 0) return null;
        pages[0] = pages[0] with { Here = true };
        return new LastPagesDto(
            anchorId, LabelOf(anchorId), anchorPage, anchorLength, finished, series.ContentRating, pages, anchorOffset,
            await ReadsAsStripAsync(anchorId, layout, ct));
    }

    private readonly record struct Shown(int First, int Last, double Top, double Bottom);
    private async Task<bool> ReadsAsStripAsync(int chapterId, ReaderPrefsSpec layout, CancellationToken ct) {
        if (layout.Mode == ReaderPrefsSpec.ModeVertical) return true;
        if (layout.AutoWebtoon != true) return false;
        var size = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId)
            .Select(c => new { c.ChapterFile!.MedianWidth, c.ChapterFile.MedianHeight })
            .FirstOrDefaultAsync(ct);
        return size?.MedianWidth is int width and > 0 && size.MedianHeight is int height && (double)height / width >= TallRatio;
    }

    public async Task<ReadingMapDto?> ReadingMapAsync(int seriesId, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return null;
        var completed = (await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.Completed && p.UnreadAt == null)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();
        var unread = (await continueReading.NextForAsync(seriesId, ct))?.UnreadChapterIds ?? new HashSet<int>();
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && (completed.Contains(c.Id) || unread.Contains(c.Id)))
            .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot, OnDisk = c.ChapterFileId != null })
            .ToListAsync(ct);
        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        // One cell per read chapter number, drawn from a copy on disk when there is one so the cell opens.
        var readCopy = ordered.Where(c => completed.Contains(c.Id) && ContinueReadingService.SlotOf(c.Number, c.Volume) is not null)
            .GroupBy(c => ContinueReadingService.SlotOf(c.Number, c.Volume)!.Value)
            .ToDictionary(g => g.Key, g => (g.FirstOrDefault(c => c.OnDisk) ?? g.First()).Id);
        var cells = new List<ReadingMapCellDto>(ordered.Count);
        foreach (var c in ordered) {
            var read = completed.Contains(c.Id);
            if (read && ContinueReadingService.SlotOf(c.Number, c.Volume) is { } slot && readCopy[slot] != c.Id) continue;
            cells.Add(new ReadingMapCellDto(c.Id, ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot), c.Number, c.Volume, read, c.OnDisk));
        }
        return new ReadingMapDto(cells);
    }
}
