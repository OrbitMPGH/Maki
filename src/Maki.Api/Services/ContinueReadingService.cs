using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// What to read next in a series, and how much of it is left.
/// </summary>
/// <param name="ChapterId">The next downloaded, wanted chapter that has not been read.</param>
/// <param name="Label">Rendered server-side — see <see cref="ChapterLabel"/> for why.</param>
/// <param name="UnreadChapters">Downloaded, wanted chapters in the series still unread, this one included.</param>
public record NextChapter(int ChapterId, string Label, int UnreadChapters)
{
    private IReadOnlySet<int>? _unreadChapterIds;

    internal int[] Unread { private get; init; } = [];

    /// <summary>The chapters <see cref="UnreadChapters"/> counts, by id. Made into a set when first asked for: most callers want the count.</summary>
    public IReadOnlySet<int> UnreadChapterIds => _unreadChapterIds ??= Unread.ToHashSet();
}

/// <summary>
/// Resolves "what do I read next" for a <em>set</em> of series in a fixed number of queries.
/// <para>
/// The per-series reader endpoint used to load every chapter row of the series and order them in
/// memory. That is fine for one series behind a detail page and quadratic behind a dashboard rail,
/// so both callers now come through here. The in-memory ordering itself stays: <c>Chapter.Number</c>
/// is a decimal stored as REAL and one-shots sort last on a null, neither of which SQLite can
/// express in an ORDER BY.
/// </para>
/// <para>
/// Reads <see cref="Maki.Core.Entities.ChapterProgress"/> and nothing else. <c>ReadingState</c> is
/// deliberately never joined here: <c>MaxChapter</c> is a forward-only mark that reports chapters
/// read which were never opened, and that table legally holds duplicate rows per <c>SeriesId</c>
/// (two Kavita series can resolve to one local series), so a join would also multiply rows.
/// </para>
/// </summary>
public class ContinueReadingService(MakiDbContext db)
{
    /// <summary>
    /// The next unread downloaded chapter per series. Series with nothing left to read are absent
    /// from the result rather than present with a null — callers drop them from their rails.
    /// </summary>
    public async Task<Dictionary<int, NextChapter>> NextForAsync(
        IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        if (seriesIds.Count == 0)
        {
            return [];
        }

        // A tombstone (explicitly marked unread) is Completed = false, so it correctly falls out of
        // this set and the chapter is offered again as next-to-read.
        var completed = (await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => seriesIds.Contains(p.SeriesId) && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();

        var unmonitoredSeries = (await db.Series
                .AsNoTracking()
                .Where(s => seriesIds.Contains(s.Id) && s.MonitorNewItems == NewChapterMonitorMode.None)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        // Every chapter, not just downloaded ones: a volume's chapter 0 sorts by where the rest of
        // its volume sits, and those chapters may not be on disk. A chapter with Wanted off is never
        // offered, though it can be on disk (specials inside a volume file); a None series has every
        // switch off, so there they mean nothing. Title is omitted here and fetched only for the
        // winning next chapter per series below. Read one series at a time: a rail of a hundred
        // series would otherwise hold every chapter of them at once.
        var chapters = db.Chapters
            .AsNoTracking()
            .Where(c => seriesIds.Contains(c.SeriesId))
            .OrderBy(c => c.SeriesId)
            .Select(c => new Row(c.Id, c.SeriesId, c.Number, c.Volume, c.IsOneShot, c.ChapterFileId != null, c.Wanted))
            .AsAsyncEnumerable();

        var winners = new List<(int SeriesId, Row Next, int[] Unread)>();
        var series = new List<Row>();
        await foreach (var chapter in chapters.WithCancellation(ct))
        {
            if (series.Count > 0 && series[0].SeriesId != chapter.SeriesId)
            {
                Pick();
                series.Clear();
            }

            series.Add(chapter);
        }

        if (series.Count > 0)
        {
            Pick();
        }

        void Pick()
        {
            if (Next(series, completed, unmonitoredSeries.Contains(series[0].SeriesId)) is { } found)
            {
                winners.Add((series[0].SeriesId, found.Next, found.Unread));
            }
        }

        if (winners.Count == 0)
        {
            return [];
        }

        var winnerIds = winners.Select(w => w.Next.Id).ToList();
        var titles = await db.Chapters
            .AsNoTracking()
            .Where(c => winnerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Title })
            .ToDictionaryAsync(c => c.Id, c => c.Title, ct);

        var result = new Dictionary<int, NextChapter>(winners.Count);
        foreach (var w in winners)
        {
            result[w.SeriesId] = new NextChapter(
                w.Next.Id,
                ChapterLabel.For(w.Next.Number, w.Next.Volume, titles.GetValueOrDefault(w.Next.Id), w.Next.IsOneShot),
                w.Unread.Length)
            {
                Unread = w.Unread,
            };
        }

        return result;
    }

    private readonly record struct Row(
        int Id, int SeriesId, decimal? Number, int? Volume, bool IsOneShot, bool HasFile, bool Wanted);

    /// <summary>The chapter to read next in one series and every unread one in reading order, or null with nothing left.</summary>
    private static (Row Next, int[] Unread)? Next(List<Row> chapters, HashSet<int> completed, bool unmonitored)
    {
        HashSet<(decimal, int?)>? readSlots = null;
        foreach (var c in chapters)
        {
            if (completed.Contains(c.Id) && SlotOf(c.Number, c.Volume) is { } slot)
            {
                (readSlots ??= []).Add(slot);
            }
        }

        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.Id);
        var read = new bool[ordered.Count];
        var unread = new List<int>();
        var firstUnread = -1;
        for (var i = 0; i < read.Length; i++)
        {
            var c = ordered[i];
            read[i] = completed.Contains(c.Id) ||
                      (readSlots is not null && SlotOf(c.Number, c.Volume) is { } slot && readSlots.Contains(slot));
            if (IsUnread(i))
            {
                firstUnread = firstUnread < 0 ? i : firstUnread;
                unread.Add(c.Id);
            }
        }

        if (firstUnread < 0)
        {
            return null;
        }

        bool IsUnread(int i) => !read[i] && ordered[i].HasFile && (ordered[i].Wanted || unmonitored);

        static bool Whole(decimal? number) => number is { } n && n >= 0 && n % 1 == 0;
        bool FollowsARead(int index)
        {
            var number = ordered[index].Number;
            for (var i = index - 1; i >= 0; i--)
            {
                var p = ordered[i].Number;
                if (Whole(p) && p > 0 && p != number)
                {
                    return read[i];
                }
            }

            return true;
        }

        var furthestRead = -1;
        var furthestAny = -1;
        for (var i = readSlots is null ? -1 : ordered.Count - 1; i >= 0; i--)
        {
            if (!read[i] || !Whole(ordered[i].Number) || ordered[i].Number == 0)
            {
                continue;
            }

            if (furthestAny < 0)
            {
                furthestAny = i;
            }

            if (FollowsARead(i))
            {
                furthestRead = i;
                break;
            }
        }

        if (furthestRead < 0)
        {
            furthestRead = furthestAny;
        }

        var next = firstUnread;
        for (var i = furthestRead + 1; i < ordered.Count; i++)
        {
            if (IsUnread(i) && (furthestRead < 0 || ordered[i].Number != ordered[furthestRead].Number))
            {
                next = i;
                break;
            }
        }

        return (ordered[next], [.. unread]);
    }

    /// <summary>
    /// A chapter read in one language is read: another language's copy of the same number is not
    /// something left to read, or a series with two languages downloaded would never drop off the
    /// rail. Sources can disagree on the volume, so the number alone identifies it; only a volume's
    /// chapter 0 repeats across volumes and keeps the volume in its key.
    /// </summary>
    internal static (decimal Number, int? Volume)? SlotOf(decimal? number, int? volume) =>
        number is { } n ? (n, n > 0 ? null : volume) : null;

    /// <summary>Convenience wrapper for the single-series reader endpoint.</summary>
    public async Task<NextChapter?> NextForAsync(int seriesId, CancellationToken ct) =>
        (await NextForAsync(new[] { seriesId }, ct)).GetValueOrDefault(seriesId);
}
