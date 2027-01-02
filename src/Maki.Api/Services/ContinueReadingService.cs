using Maki.Api.Controllers;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// What to read next in a series, and how much of it is left.
/// </summary>
/// <param name="ChapterId">The next downloaded, wanted chapter that has not been read.</param>
/// <param name="Label">Rendered server-side — see <see cref="ChapterLabel"/> for why.</param>
/// <param name="UnreadChapters">Downloaded, wanted chapters in the series still unread, this one included.</param>
/// <param name="Previous">The last read chapter before this one, when it was really read (not only watched) and is still on disk.</param>
public record NextChapter(int ChapterId, string Label, int UnreadChapters, PreviousChapter? Previous = null)
{
    private IReadOnlySet<int>? _unreadChapterIds;

    internal int[] Unread { private get; init; } = [];

    /// <summary>The numbers of the series start over in each volume, so <see cref="ContinueReadingService.SlotOf"/> needs the volume.</summary>
    internal bool ByVolume { get; init; }

    /// <summary>The chapters <see cref="UnreadChapters"/> counts, by id. Made into a set when first asked for: most callers want the count.</summary>
    public IReadOnlySet<int> UnreadChapterIds => _unreadChapterIds ??= Unread.ToHashSet();

    /// <summary>
    /// From this chapter on, in reading order, up to the first number that is missing: one copy of each, in
    /// this one's language. Empty when a chapter is missing right before this one, or when it was not asked for.
    /// </summary>
    internal int[] Run { get; init; } = [];

    /// <summary>Every unread chapter from this one on, past a missing number too.</summary>
    internal IEnumerable<int> UnreadFromHere => Unread.SkipWhile(id => id != ChapterId);

    /// <summary>The chapters <see cref="Run"/> was worked out against as read, with when each was finished.</summary>
    internal IReadOnlyList<(int ChapterId, DateTime? CompletedAt)> Read { get; init; } = [];
}

/// <summary>The read chapter before the next one, for reading it again.</summary>
public record PreviousChapter(int ChapterId, string Label);

/// <summary>The chapter a typed number names in one series, whether it is on disk or not.</summary>
/// <param name="Page">Where the reader stopped in it, 0 when it was never opened or is finished.</param>
/// <param name="UnreadUpTo">The unread chapters on disk up to and including it, when asked for.</param>
public record NumberedChapter(
    int ChapterId, string Label, bool OnDisk, bool Read, int Page, int PageCount, IReadOnlyList<int>? UnreadUpTo);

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
    /// <para>
    /// <paramref name="followPass"/> is for whatever offers the reader a chapter to go on with: while a
    /// series is being read again (<see cref="RereadPass"/>) only the chapters finished since then count
    /// as read. Everything that asks what was never read leaves it off.
    /// </para>
    /// <para><paramref name="withRun"/> also fills <see cref="NextChapter.Run"/> and <see cref="NextChapter.Read"/>.</para>
    /// </summary>
    public Task<Dictionary<int, NextChapter>> NextForAsync(
        IReadOnlyCollection<int> seriesIds, CancellationToken ct, bool followPass = false, bool withRun = false) =>
        NextForAsync(seriesIds, ct, followPass, withRun, knownUnmonitored: null, knownRereads: null);

    /// <summary>
    /// Overload that reuses pre-loaded <c>Series.MonitorNewItems</c> and <see cref="RereadPass"/> starts.
    /// </summary>
    internal async Task<Dictionary<int, NextChapter>> NextForAsync(
        IReadOnlyCollection<int> seriesIds,
        CancellationToken ct,
        bool followPass,
        bool withRun,
        IReadOnlySet<int>? knownUnmonitored,
        IReadOnlyDictionary<int, DateTime>? knownRereads)
    {
        if (seriesIds.Count == 0)
        {
            return [];
        }

        // A tombstone (explicitly marked unread) is Completed = false, so it correctly falls out of
        // this set and the chapter is offered again as next-to-read.
        var completedRows = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => seriesIds.Contains(p.SeriesId) && p.Completed)
            .Select(p => new { p.SeriesId, p.ChapterId, p.Watched, p.CompletedAt })
            .ToListAsync(ct);
        if (followPass)
        {
            var rereads = knownRereads ?? await RereadPass.StartsAsync(db, ct, seriesIds);
            if (rereads.Count > 0)
            {
                completedRows.RemoveAll(p => rereads.TryGetValue(p.SeriesId, out var start) && !RereadPass.Counts(p.CompletedAt, start));
            }
        }

        var completed = completedRows.Select(p => p.ChapterId).ToHashSet();
        var watched = completedRows.Where(p => p.Watched).Select(p => p.ChapterId).ToHashSet();
        var readRows = withRun ? completedRows.Where(p => !p.Watched).ToLookup(p => p.SeriesId, p => (p.ChapterId, p.CompletedAt)) : null;

        var unmonitoredSeries = knownUnmonitored ?? (await db.Series
                .AsNoTracking()
                .Where(s => seriesIds.Contains(s.Id) && s.MonitorNewItems == NewChapterMonitorMode.None)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        // Every chapter, not just downloaded ones: a volume's chapter 0 sorts by where the rest of
        // its volume sits, and those chapters may not be on disk. A chapter with Wanted off is never
        // offered, though it can be on disk (specials inside a volume file), except a whole volume; a None series has every
        // switch off, so there they mean nothing. Title is omitted here and fetched only for the
        // winning next chapter per series, and the one before it, below. Read one series at a time: a rail of a hundred
        // series would otherwise hold every chapter of them at once.
        var chapters = db.Chapters
            .AsNoTracking()
            .Where(c => seriesIds.Contains(c.SeriesId))
            .OrderBy(c => c.SeriesId)
            .Select(c => new Row(c.Id, c.SeriesId, c.Number, c.Volume, c.IsOneShot, c.ChapterFileId != null, c.Wanted, c.Language))
            .AsAsyncEnumerable();

        var winners = new List<(int SeriesId, Row Next, int[] Unread, Row? Previous, int[] Run, bool ByVolume)>();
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
            if (Next(series, completed, watched, unmonitoredSeries.Contains(series[0].SeriesId), withRun) is { } found)
            {
                winners.Add((series[0].SeriesId, found.Next, found.Unread, found.Previous, found.Run, found.ByVolume));
            }
        }

        if (winners.Count == 0)
        {
            return [];
        }

        var winnerIds = winners.Select(w => w.Next.Id)
            .Concat(winners.Where(w => w.Previous is not null).Select(w => w.Previous!.Value.Id))
            .ToList();
        var titles = await db.Chapters
            .AsNoTracking()
            .Where(c => winnerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Title })
            .ToDictionaryAsync(c => c.Id, c => c.Title, ct);

        string LabelOf(Row c) => ChapterLabel.For(c.Number, c.Volume, titles.GetValueOrDefault(c.Id), c.IsOneShot);

        var result = new Dictionary<int, NextChapter>(winners.Count);
        foreach (var w in winners)
        {
            result[w.SeriesId] = new NextChapter(
                w.Next.Id,
                LabelOf(w.Next),
                w.Unread.Length,
                w.Previous is { } previous ? new PreviousChapter(previous.Id, LabelOf(previous)) : null)
            {
                Unread = w.Unread,
                ByVolume = w.ByVolume,
                Run = w.Run,
                Read = readRows is null ? [] : [.. readRows[w.SeriesId]],
            };
        }

        return result;
    }

    /// <summary>
    /// The id <see cref="NextForAsync(IReadOnlyCollection{int}, CancellationToken, bool, bool)"/> would answer with, for
    /// several readers at once and without the labels. Two queries however many there are of either.
    /// </summary>
    public async Task<Dictionary<(int UserId, int SeriesId), int>> NextIdsForAsync(
        IReadOnlyCollection<int> seriesIds, IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        var next = new Dictionary<(int UserId, int SeriesId), int>();
        if (seriesIds.Count == 0 || userIds.Count == 0)
        {
            return next;
        }

        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => seriesIds.Contains(c.SeriesId))
            .Select(c => new
            {
                Row = new Row(c.Id, c.SeriesId, c.Number, c.Volume, c.IsOneShot, c.ChapterFileId != null, c.Wanted, c.Language),
                Unmonitored = c.Series!.MonitorNewItems == NewChapterMonitorMode.None,
            })
            .ToListAsync(ct);
        var completed = (await db.ChapterProgress
                .AsNoTracking()
                .Where(p => userIds.Contains(p.UserId) && seriesIds.Contains(p.SeriesId) && p.Completed)
                .Select(p => new { p.UserId, p.SeriesId, p.ChapterId })
                .ToListAsync(ct))
            .ToLookup(p => (p.UserId, p.SeriesId), p => p.ChapterId);

        foreach (var series in chapters.GroupBy(c => c.Row.SeriesId))
        {
            var rows = series.Select(c => c.Row).ToList();
            var unmonitored = series.First().Unmonitored;
            foreach (var userId in userIds)
            {
                if (Next(rows, completed[(userId, series.Key)].ToHashSet(), [], unmonitored) is { } found)
                {
                    next[(userId, series.Key)] = found.Next.Id;
                }
            }
        }

        return next;
    }

    internal readonly record struct Row(
        int Id, int SeriesId, decimal? Number, int? Volume, bool IsOneShot, bool HasFile, bool Wanted, string Language);

    /// <summary>Resolves the next unread chapter id from pre-loaded chapter rows, completed ids, and watched ids.</summary>
    internal static int? NextChapterIdForKnown(
        List<Row> chapters, HashSet<int> completed, HashSet<int> watched, bool unmonitored) =>
        chapters.Count == 0 ? null : Next(chapters, completed, watched, unmonitored)?.Next.Id;

    /// <summary>
    /// The chapter to read next in one series, every unread one in reading order and the read one just
    /// before it, or null with nothing left.
    /// </summary>
    private static (Row Next, int[] Unread, Row? Previous, int[] Run, bool ByVolume)? Next(
        List<Row> chapters, HashSet<int> completed, HashSet<int> watched, bool unmonitored, bool withRun = false)
    {
        var byVolume = VolumeNumbering.Restarts(chapters.Select(c => (c.Number, c.Volume, c.Language)));
        (decimal, int?)? SlotOf(Row c) => ContinueReadingService.SlotOf(c, byVolume);
        HashSet<(decimal, int?)>? readSlots = null;
        foreach (var c in chapters)
        {
            if (completed.Contains(c.Id) && SlotOf(c) is { } slot)
            {
                (readSlots ??= []).Add(slot);
            }
        }

        var ordered = ChapterOrder.Sort(chapters, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume);
        var read = new bool[ordered.Count];
        var unread = new List<int>();
        var firstUnread = -1;
        for (var i = 0; i < read.Length; i++)
        {
            var c = ordered[i];
            read[i] = completed.Contains(c.Id) ||
                      (readSlots is not null && SlotOf(c) is { } slot && readSlots.Contains(slot));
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

        // A whole volume with no chapters listed always has the switch off: nothing can download it.
        bool IsUnread(int i) => !read[i] && ordered[i].HasFile &&
            (ordered[i].Wanted || unmonitored || IsWholeVolume(ordered[i]));

        static bool Whole(decimal? number) => number is { } n && n >= 0 && n % 1 == 0;
        bool FollowsARead(int index)
        {
            var slot = SlotOf(ordered[index]);
            for (var i = index - 1; i >= 0; i--)
            {
                var p = ordered[i].Number;
                if (Whole(p) && p > 0 && SlotOf(ordered[i]) != slot)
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

        // Started at volume 5 of a series on disk as whole volumes: volume 6 is next, not volume 1. One read
        // past chapters that are not does not mark the place.
        for (var i = 0; readSlots is not null && furthestAny < 0 && i < ordered.Count; i++)
        {
            if (IsWholeVolume(ordered[i]))
            {
                furthestRead = read[i] ? i : furthestRead;
            }
            else if (IsUnread(i))
            {
                break;
            }
        }

        var next = firstUnread;
        for (var i = furthestRead + 1; i < ordered.Count; i++)
        {
            if (IsUnread(i) && (furthestRead < 0 || SlotOf(ordered[i]) != SlotOf(ordered[furthestRead])))
            {
                next = i;
                break;
            }
        }

        next = InTheLanguageRead(next);
        return (ordered[next], [.. unread], Previous(), withRun ? Run() : [], byVolume);

        // The unread chapters that follow on from it with nothing missing between them. A chapter on disk but
        // switched off, or read without a file, is not missing. x.1 is x's first part, as the reader counts it.
        int[] Run()
        {
            var numbers = new HashSet<(int? Volume, decimal)>();
            var volumes = new HashSet<int>();
            for (var i = 0; i < ordered.Count; i++)
            {
                if (!read[i] && !(ordered[i].HasFile && InLanguage(i)))
                {
                    continue;
                }

                if (ordered[i].Number is { } n)
                {
                    numbers.Add((byVolume ? ordered[i].Volume : null, WithParts(n)));
                }
                else if (IsWholeVolume(ordered[i]))
                {
                    volumes.Add(ordered[i].Volume!.Value);
                }
            }

            Row? before = null;
            for (var i = next - 1; i >= 0 && before is null; i--)
            {
                before = read[i] ? ordered[i] : null;
            }

            var run = new List<int>();
            var taken = new HashSet<(decimal, int?)>();
            for (var i = next; i < ordered.Count; i++)
            {
                if (read[i])
                {
                    before = ordered[i];
                    continue;
                }

                if (!IsUnread(i) || !InLanguage(i) || (SlotOf(ordered[i]) is { } slot && !taken.Add(slot)))
                {
                    continue;
                }

                if (before is { } last && Misses(last, ordered[i]))
                {
                    break;
                }

                run.Add(ordered[i].Id);
                before = ordered[i];
            }

            return [.. run];

            bool InLanguage(int i) => SourceLanguages.Same(ordered[i].Language, ordered[next].Language);

            static decimal WithParts(decimal n) => n % 1 <= 0.1m ? Math.Floor(n) : n;

            bool Misses(Row last, Row c)
            {
                if (last.Number is { } a && c.Number is { } b)
                {
                    if (byVolume && last.Volume != c.Volume)
                    {
                        // The numbers say nothing across volumes. A chapter listed between the two and not there does.
                        var (from, to) = (VolumeNumbering.PartOf(a, last.Volume), VolumeNumbering.PartOf(b, c.Volume));
                        return ordered.Any(r => r.Number is { } n && n >= 1 && !numbers.Contains((r.Volume, WithParts(n))) &&
                                                ((r.Volume == last.Volume && n > a) || (r.Volume == c.Volume && n < b) ||
                                                 (VolumeNumbering.PartOf(n, r.Volume) is var part && part > from && part < to)));
                    }

                    var end = b % 1 > 0.1m ? Math.Floor(b) : Math.Floor(b) - 1;
                    for (var n = Math.Floor(a) + 1; n <= end; n++)
                    {
                        if (!numbers.Contains((byVolume ? c.Volume : null, n)))
                        {
                            return true;
                        }
                    }
                }
                else if (IsWholeVolume(last) && IsWholeVolume(c))
                {
                    for (var v = last.Volume!.Value + 1; v < c.Volume; v++)
                    {
                        if (!volumes.Contains(v))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        // With a chapter downloaded in several languages, the copy in the one last read.
        int InTheLanguageRead(int index)
        {
            var before = ordered.FindLastIndex(Math.Max(index - 1, 0), WasRead);
            var last = before >= 0 ? before : ordered.FindLastIndex(WasRead);
            if (last < 0 || SourceLanguages.Same(ordered[index].Language, ordered[last].Language) || SlotOf(ordered[index]) is not { } slot)
            {
                return index;
            }

            for (var i = 0; i < ordered.Count; i++)
            {
                if (SourceLanguages.Same(ordered[i].Language, ordered[last].Language) && IsUnread(i) && SlotOf(ordered[i]) == slot)
                {
                    return i;
                }
            }

            return index;

            bool WasRead(Row c) => completed.Contains(c.Id) && !watched.Contains(c.Id);
        }

        // The last read chapter before it, skipping what was never read. Any copy of it will do, so another
        // language's read counts for the one on disk. Ticked off from an anime is not read.
        Row? Previous()
        {
            var last = next - 1;
            while (last >= 0 && !read[last])
            {
                last--;
            }

            if (last < 0)
            {
                return null;
            }

            Row? copy = null;
            var readHere = false;
            var slot = SlotOf(ordered[last]);
            for (var i = last; i >= 0 && (i == last || (slot is not null && SlotOf(ordered[i]) == slot)); i--)
            {
                if (watched.Contains(ordered[i].Id))
                {
                    continue;
                }

                readHere |= completed.Contains(ordered[i].Id);
                if (ordered[i].HasFile)
                {
                    copy ??= ordered[i];
                }
            }

            return readHere ? copy : null;
        }
    }

    /// <summary>
    /// A chapter read in one language is read: another language's copy of the same number is not
    /// something left to read, or a series with two languages downloaded would never drop off the
    /// rail. Sources can disagree on the volume, so the number alone identifies it; only a volume's
    /// chapter 0 repeats across volumes and keeps the volume in its key. Where the numbers start over in
    /// each volume (<paramref name="byVolume"/>) every chapter keeps it.
    /// </summary>
    internal static (decimal Number, int? Volume)? SlotOf(decimal? number, int? volume, bool byVolume) =>
        number is { } n ? (n, n > 0 && !byVolume ? null : volume) : null;

    /// <summary>As above, and a whole volume with no chapters listed is one volume in every language too.</summary>
    internal static (decimal Number, int? Volume)? SlotOf(decimal? number, int? volume, bool isOneShot, bool byVolume) =>
        SlotOf(number, volume, byVolume) ?? (IsWholeVolume(number, volume, isOneShot) ? (decimal.MinValue, volume) : null);

    private static (decimal Number, int? Volume)? SlotOf(Row c, bool byVolume) => SlotOf(c.Number, c.Volume, c.IsOneShot, byVolume);

    private static bool IsWholeVolume(Row c) => IsWholeVolume(c.Number, c.Volume, c.IsOneShot);

    private static bool IsWholeVolume(decimal? number, int? volume, bool isOneShot) =>
        number is null && !isOneShot && volume is not null;

    /// <summary>Convenience wrapper for the single-series reader endpoint.</summary>
    public async Task<NextChapter?> NextForAsync(int seriesId, CancellationToken ct, bool followPass = false) =>
        (await NextForAsync(new[] { seriesId }, ct, followPass)).GetValueOrDefault(seriesId);

    /// <summary>
    /// The chapter "54" names in a series, or null without one. In a series that starts over in every volume
    /// it is the one in <paramref name="volume"/>, else in the volume the reader is in. Anywhere else the
    /// volume isn't looked at, because sources disagree on it. A series on disk as whole volumes answers with
    /// the volume of that number. Of several copies, the one on disk in the language being read.
    /// </summary>
    public async Task<NumberedChapter?> ByNumberAsync(
        int seriesId, decimal number, int? volume, bool upTo, CancellationToken ct)
    {
        var chapters = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .Select(c => new { c.Id, c.Number, c.Volume, c.IsOneShot, c.ChapterFileId, c.Language })
            .ToListAsync(ct);
        var restarts = VolumeNumbering.Restarts(chapters.Select(c => (c.Number, c.Volume)));
        var named = chapters.Where(c => c.Number == number).ToList();
        if (named.Count > 0 && restarts && volume is not null)
        {
            named.RemoveAll(c => c.Volume != volume);
        }
        else if (named.Count == 0)
        {
            named = chapters.Where(c => c is { Number: null, IsOneShot: false, Volume: not null } && c.Volume == number).ToList();
        }

        if (named.Count == 0)
        {
            return null;
        }

        var place = named.Count > 1 && await NextForAsync(seriesId, ct, followPass: true) is { } next
            ? chapters.Find(c => c.Id == next.ChapterId)
            : null;
        var current = named.Count > 1 && restarts ? await VolumeBeingReadAsync() : null;
        var chapter = named
            .OrderByDescending(c => current is not null && c.Volume == current)
            .ThenByDescending(c => c.ChapterFileId != null)
            .ThenByDescending(c => place is not null && SourceLanguages.Same(c.Language, place.Language))
            .ThenBy(c => c.Volume ?? int.MaxValue)
            .ThenBy(c => c.Id)
            .First();

        var progress = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => p.ChapterId == chapter.Id && p.UnreadAt == null)
            .Select(p => new { p.Completed, p.PageIndex, p.PageCount })
            .FirstOrDefaultAsync(ct);

        List<int>? unread = null;
        if (upTo)
        {
            unread = await UnreadUpToAsync();
        }

        return new NumberedChapter(
            chapter.Id,
            ChapterLabel.For(chapter.Number, chapter.Volume, null, chapter.IsOneShot),
            chapter.ChapterFileId is not null,
            progress?.Completed ?? false,
            progress is { Completed: false } ? progress.PageIndex : 0,
            progress?.PageCount ?? 0,
            unread);

        // The last volume with something read in it, or the one after it once every chapter of it is.
        async Task<int?> VolumeBeingReadAsync()
        {
            var opened = await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.UnreadAt == null)
                .Select(p => new { p.ChapterId, p.Completed })
                .ToDictionaryAsync(p => p.ChapterId, p => p.Completed, ct);
            var last = chapters.Where(c => opened.ContainsKey(c.Id)).Max(c => c.Volume);
            return last is not null && chapters.Where(c => c.Volume == last && c.ChapterFileId is not null).All(c => opened.GetValueOrDefault(c.Id))
                ? chapters.Where(c => c.Volume > last).Min(c => c.Volume) ?? last
                : last;
        }

        // The rule of the chapter table's own menu (chaptersUpTo in readUpTo.ts): by number, and by volume first
        // where a number comes back in another volume. For a whole volume, everything up to that volume.
        async Task<List<int>> UnreadUpToAsync()
        {
            var finished = await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.Completed && p.UnreadAt == null)
                .Select(p => p.ChapterId)
                .ToHashSetAsync(ct);
            if (chapter.Number is null)
            {
                return chapters
                    .Where(c => c.ChapterFileId is not null && c.Volume <= chapter.Volume && !finished.Contains(c.Id))
                    .Select(c => c.Id)
                    .ToList();
            }

            var paths = await db.ChapterFiles
                .AsNoTracking()
                .Where(f => f.SeriesId == seriesId)
                .Select(f => new { f.Id, f.RelativePath })
                .ToDictionaryAsync(f => f.Id, f => f.RelativePath, ct);
            var rows = chapters
                .Where(c => c.Number is not null)
                .Select(c => (c.Id, Number: c.Number!.Value, c.ChapterFileId, c.Language, Volume: c.Volume ?? VolumeOfFile(c.ChapterFileId)))
                .ToList();
            var repeats = rows
                .Where(c => c.Volume is not null)
                .GroupBy(c => (c.Language.ToLowerInvariant(), c.Number))
                .Any(g => g.Select(c => c.Volume).Distinct().Skip(1).Any());
            var last = repeats ? chapter.Volume ?? VolumeOfFile(chapter.ChapterFileId) : null;

            return rows
                .Where(c => c.ChapterFileId is not null && !finished.Contains(c.Id) &&
                            (last is null || c.Volume is null || c.Volume == last ? c.Number <= chapter.Number : c.Volume < last))
                .Select(c => c.Id)
                .ToList();

            int? VolumeOfFile(int? file) =>
                file is { } id && int.TryParse(ChapterController.VolumeFileLabel(paths.GetValueOrDefault(id))?.Split('-')[0], out var named)
                    ? named
                    : null;
        }
    }
}
