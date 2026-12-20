namespace Maki.Api.Services;

public record NextChapter(int ChapterId, string Label, int UnreadChapters, IReadOnlySet<int> UnreadChapterIds);

public class ContinueReadingService(MakiDbContext db) {
    public async Task<Dictionary<int, NextChapter>> NextForAsync(IReadOnlyCollection<int> seriesIds, CancellationToken ct) {
        if (seriesIds.Count == 0) return [];
        // A tombstone (explicitly marked unread) is Completed = false, so it correctly falls out of
        // this set and the chapter is offered again as next-to-read.
        var completed = (await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
                .Where(p => seriesIds.Contains(p.SeriesId) && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();
        var unmonitoredSeries = (await db.Series.AsNoTracking()
                .Where(s => seriesIds.Contains(s.Id) && s.MonitorNewItems == NewChapterMonitorMode.None)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();
        // Every chapter, not just downloaded ones: a volume's chapter 0 sorts by where the rest of
        // its volume sits, and those chapters may not be on disk. A chapter with Wanted off is never
        // offered, though it can be on disk (specials inside a volume file); a None series has every
        // switch off, so there they mean nothing. Title is omitted here and fetched only for the
        // winning next chapter per series below.
        var chapters = await db.Chapters.AsNoTracking().Where(c => seriesIds.Contains(c.SeriesId))
            .Select(c => new { c.Id, c.SeriesId, c.Number, c.Volume, c.IsOneShot, HasFile = c.ChapterFileId != null, c.Wanted, })
            .ToListAsync(ct);
        var winners = new List<(int SeriesId, int ChapterId, decimal? Number, int? Volume, bool IsOneShot, int UnreadCount, HashSet<int> UnreadIds)>();
        foreach (var group in chapters.GroupBy(c => c.SeriesId)) {
            var unmonitored = unmonitoredSeries.Contains(group.Key);
            bool IsReadable(bool hasFile, bool wanted) => hasFile && (wanted || unmonitored);
            var readSlots = group.Where(c => completed.Contains(c.Id) && SlotOf(c.Number, c.Volume) is not null)
                .Select(c => SlotOf(c.Number, c.Volume)!.Value)
                .ToHashSet();
            bool IsRead(int id, decimal? number, int? volume) =>
                completed.Contains(id) || (SlotOf(number, volume) is { } slot && readSlots.Contains(slot));
            var ordered = ChapterOrder.Sort(group, c => c.Number, c => c.Volume, c => c.Id);
            var unread = ordered.Where(c => IsReadable(c.HasFile, c.Wanted) && !IsRead(c.Id, c.Number, c.Volume)).ToList();
            if (unread.Count == 0) continue;
            static bool Whole(decimal? number) => number is { } n && n >= 0 && n % 1 == 0;
            bool FollowsARead(int index) {
                var number = ordered[index].Number;
                for (var i = index - 1; i >= 0; i--) {
                    var p = ordered[i];
                    if (Whole(p.Number) && p.Number > 0 && p.Number != number) return IsRead(p.Id, p.Number, p.Volume);
                }
                return true;
            }
            var furthestRead = -1;
            var furthestAny = -1;
            for (var i = ordered.Count - 1; i >= 0; i--) {
                var c = ordered[i];
                if (!Whole(c.Number) || c.Number == 0 || !IsRead(c.Id, c.Number, c.Volume)) continue;
                if (furthestAny < 0) furthestAny = i;
                if (FollowsARead(i)) {
                    furthestRead = i;
                    break;
                }
            }
            if (furthestRead < 0) furthestRead = furthestAny;
            var furthestNumber = furthestRead < 0 ? null : ordered[furthestRead].Number;
            var next = ordered.Skip(furthestRead + 1)
                           .FirstOrDefault(c => IsReadable(c.HasFile, c.Wanted) && !IsRead(c.Id, c.Number, c.Volume) && (furthestRead < 0 || c.Number != furthestNumber))
                       ?? unread[0];
            winners.Add((group.Key, next.Id, next.Number, next.Volume, next.IsOneShot, unread.Count, unread.Select(c => c.Id).ToHashSet()));
        }
        if (winners.Count == 0) return [];
        var winnerIds = winners.Select(w => w.ChapterId).ToList();
        var titles = await db.Chapters.AsNoTracking().Where(c => winnerIds.Contains(c.Id)).Select(c => new { c.Id, c.Title })
            .ToDictionaryAsync(c => c.Id, c => c.Title, ct);
        var result = new Dictionary<int, NextChapter>(winners.Count);
        foreach (var w in winners)
            result[w.SeriesId] = new NextChapter(
                w.ChapterId, ChapterLabel.For(w.Number, w.Volume, titles.GetValueOrDefault(w.ChapterId), w.IsOneShot),
                w.UnreadCount, w.UnreadIds);
        return result;
    }

    internal static (decimal Number, int? Volume)? SlotOf(decimal? number, int? volume) =>
        number is { } n ? (n, n > 0 ? null : volume) : null;
    public async Task<NextChapter?> NextForAsync(int seriesId, CancellationToken ct) =>
        (await NextForAsync(new[] { seriesId }, ct)).GetValueOrDefault(seriesId);
}
