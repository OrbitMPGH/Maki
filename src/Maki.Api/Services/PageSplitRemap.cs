namespace Maki.Api.Services;

public static class PageSplitRemap {
    public static async Task<int> ApplyAsync(MakiDbContext db, int fileId, IReadOnlyList<string> pages, PageSplitMap map, bool undo, CancellationToken ct) {
        if (map.IsEmpty || pages.Count == 0) return 0;
        var chapters = await db.Chapters.IgnoreQueryFilters().Where(c => c.ChapterFileId == fileId).Select(c => new { c.Id, c.Number })
            .ToListAsync(ct);
        var info = new ReaderArchiveCache.ArchiveInfo(pages, VolumeChapterScanner.BoundariesInNames(pages));
        var moved = 0;
        foreach (var chapter in chapters) {
            var (start, count) = ReaderService.SliceBounds(info, chapter.Number, chapters.Count > 1);
            if (count == 0) continue;
            var slice = new Slice(map, start, count, undo);
            var progress = await db.ChapterProgress.IgnoreQueryFilters().Where(p => p.ChapterId == chapter.Id)
                .Select(p => new { p.Id, p.PageIndex, p.PageOffset, p.PageCount })
                .ToListAsync(ct);
            foreach (var row in progress) {
                var (page, offset) = slice.Move(row.PageIndex, row.PageOffset);
                var pageCount = row.PageCount > 0 ? slice.NewCount : row.PageCount;
                if ((page, offset, pageCount) == (row.PageIndex, row.PageOffset, row.PageCount)) continue;
                moved += await db.ChapterProgress.IgnoreQueryFilters().Where(p => p.Id == row.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.PageIndex, page).SetProperty(p => p.PageOffset, offset)
                        .SetProperty(p => p.PageCount, pageCount), ct);
            }
            var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => b.ChapterId == chapter.Id).OrderBy(b => b.Id)
                .Select(b => new { b.Id, b.UserId, b.PageIndex })
                .ToListAsync(ct);
            var landed = new HashSet<(int UserId, int Page)>();
            var drop = new List<int>();
            var moves = new List<(int Id, int Page)>();
            foreach (var row in bookmarks) {
                var page = slice.Move(row.PageIndex, 0).Page;
                if (!landed.Add((row.UserId, page))) drop.Add(row.Id);
                else if (page != row.PageIndex) moves.Add((row.Id, page));
            }
            moved += await MoveBookmarksAsync(db, drop, moves, ct);
            var notes = await db.ChapterNotes.IgnoreQueryFilters().Where(n => n.ChapterId == chapter.Id && n.PageIndex != null)
                .Select(n => new { n.Id, PageIndex = n.PageIndex!.Value })
                .ToListAsync(ct);
            foreach (var row in notes) {
                var page = slice.Move(row.PageIndex, 0).Page;
                if (page != row.PageIndex)
                    moved += await db.ChapterNotes.IgnoreQueryFilters().Where(n => n.Id == row.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(n => n.PageIndex, (int?)page), ct);
            }
        }
        return moved;
    }

    private static async Task<int> MoveBookmarksAsync(MakiDbContext db, List<int> drop, List<(int Id, int Page)> moves, CancellationToken ct) {
        var changed = 0;
        if (drop.Count > 0)
            changed += await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => drop.Contains(b.Id)).ExecuteDeleteAsync(ct);
        foreach (var (id, _) in moves)
            await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => b.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(b => b.PageIndex, -1 - id), ct);
        foreach (var (id, page) in moves)
            changed += await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => b.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(b => b.PageIndex, page), ct);
        return changed;
    }

    internal readonly struct Slice(PageSplitMap map, int start, int count, bool undo) {
        private int NewStart => undo ? map.OldIndex(start) : map.NewStart(start);
        public int NewCount => undo
            ? map.OldIndex(start + count - 1) + 1 - map.OldIndex(start)
            : map.NewStart(start + count) - map.NewStart(start);
        public (int Page, double Offset) Move(int page, double offset) {
            if (page < 0) return (page, offset);
            if (page >= count) return (page - count + NewCount, offset);
            var (moved, movedOffset) = undo ? map.Backward(start + page, offset) : map.Forward(start + page, offset);
            return (moved - NewStart, movedOffset);
        }
    }
}
