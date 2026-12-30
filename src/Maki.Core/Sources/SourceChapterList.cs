using Maki.Core.Parsing;

namespace Maki.Core.Sources;

/// <summary>
/// The dedupe + ordering every <see cref="ISource"/> applies before returning a chapter list.
/// <para>
/// Sources list the same chapter more than once — different scanlation groups on MangaDex,
/// official and unofficial rips on MangaFire — so each keeps one entry per
/// (Number, Volume, Language) and returns them ascending by number. Unnumbered chapters also key on
/// their title, since that is what tells specials apart, and an untitled one takes its label as that
/// title (see <see cref="ChapterIdentity.Labelled"/>). Only the choice of *which*
/// duplicate wins is source-specific; that's <c>preferred</c>. This lived as four near-identical
/// LINQ chains, where a fix to one never reached the others.
/// </para>
/// </summary>
public static class SourceChapterList
{
    /// <summary>
    /// Dedupes by (Number, Volume, Language), plus Title when Number is null, and orders ascending by number.
    /// Every chapter leaves with its language in <see cref="SourceLanguages.Canonical"/> form.
    /// <paramref name="preferred"/> picks the winner among duplicates; omit it to keep the first
    /// one the source listed.
    /// </summary>
    public static List<SourceChapter> Normalize(
        IEnumerable<SourceChapter> chapters,
        Func<IEnumerable<SourceChapter>, SourceChapter>? preferred = null) =>
        preferred is null
            ? Normalize(chapters, c => c, g => g.First(), numberRepeats: true)
            : Normalize(chapters, c => c, preferred);

    /// <summary>
    /// A season stands in for the volume only where the numbers start over with it. "S2 - Chapter 51" after
    /// "Chapter 50" is chapter 51 and nothing else, and beside "S2 - Chapter 1" a plain "Chapter 1" is season 1:
    /// left without one, it is the same chapter as every season's. A volume on another numbered chapter means the
    /// source tells real volumes apart; one on an extra ("Vol. 2 Extra") says nothing about the numbers.
    /// </summary>
    private static List<SourceChapter> Seasons(List<SourceChapter> chapters)
    {
        bool HasSeason(SourceChapter c) => c.Number is not null && c.Volume is { } volume && ChapterNumberParser.Season(c.NumberRaw) == volume;
        var marked = chapters.Select(HasSeason).ToList();
        if (!marked.Contains(true) || chapters.Where((c, i) => !marked[i] && c.Number is not null && c.Volume is not null).Any())
        {
            return chapters;
        }

        var startsOver = chapters.Where((c, i) => marked[i] && c.Volume > 1 && c.Number <= 1).Any() ||
                         chapters.Where(c => c.Number is not null)
                             .GroupBy(c => (c.Number, SourceLanguages.Canonical(c.Language)))
                             .Any(same => same.Select(c => c.Volume).Distinct().Count() > 1);
        var firstIsSecond = chapters.Where((_, i) => marked[i]).Min(c => c.Volume) == 2;
        return [.. chapters.Select((c, i) =>
            marked[i] ? startsOver ? c : c with { Volume = null }
            : startsOver && firstIsSecond && c.Number is not null ? c with { Volume = 1 }
            : c)];
    }

    /// <summary>
    /// Gives each further unnumbered chapter listed under a title its own ("Bonus", then "Bonus (2)"), oldest
    /// first, so they are not taken for one. Uploads of different groups are the same chapter, and one id
    /// listed twice is one chapter.
    /// </summary>
    internal static List<SourceChapter> NumberRepeats(IReadOnlyList<SourceChapter> chapters)
    {
        var result = chapters.ToList();
        var buckets = chapters
            .Select((c, at) => (Chapter: ChapterIdentity.Labelled(c), At: at))
            .Where(x => x.Chapter.Number is null && !string.IsNullOrWhiteSpace(x.Chapter.Title))
            .GroupBy(x => (x.Chapter.Volume, Language: SourceLanguages.Canonical(x.Chapter.Language),
                Group: x.Chapter.Group?.ToUpperInvariant()));
        bool? newestFirst = null;
        foreach (var bucket in buckets)
        {
            var titles = bucket.ToLookup(x => x.Chapter.Title!.Trim(), StringComparer.OrdinalIgnoreCase);
            foreach (var same in titles)
            {
                var ids = same.Select(x => x.Chapter.SourceChapterId).Distinct(StringComparer.Ordinal).ToList();
                if (ids.Count < 2)
                {
                    continue;
                }

                if (newestFirst ??= NewestFirst(chapters))
                {
                    ids.Reverse();
                }

                var named = new Dictionary<string, int>(StringComparer.Ordinal);
                var n = 2;
                foreach (var id in ids.Skip(1))
                {
                    while (titles.Contains($"{same.Key} ({n})"))
                    {
                        n++;
                    }

                    named[id] = n++;
                }

                foreach (var (chapter, at) in same)
                {
                    if (named.TryGetValue(chapter.SourceChapterId, out var place))
                    {
                        result[at] = result[at] with { Title = $"{chapter.Title} ({place})" };
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Told by neighbours of one volume, since numbers that start over make the ends of a list say nothing,
    /// and by the dates when no numbers do.
    /// </summary>
    private static bool NewestFirst(IReadOnlyList<SourceChapter> chapters)
    {
        var steps = chapters.Where(c => c.Number is not null)
            .GroupBy(c => (c.Volume, SourceLanguages.Canonical(c.Language)))
            .SelectMany(g => g.Zip(g.Skip(1), (a, b) => Math.Sign(b.Number!.Value - a.Number!.Value)))
            .Sum();
        if (steps != 0)
        {
            return steps < 0;
        }

        var dates = chapters.Select(c => c.ReleaseDate).OfType<DateTime>().ToList();
        return dates.Count > 1 && dates[0] > dates[^1];
    }

    /// <summary>
    /// As <see cref="Normalize(IEnumerable{SourceChapter}, Func{IEnumerable{SourceChapter}, SourceChapter}?)"/>,
    /// for sources that carry extra per-chapter data needed to choose between duplicates (and so
    /// can't group over bare <see cref="SourceChapter"/>).
    /// </summary>
    /// <param name="numberRepeats">Unnumbered chapters under one title are chapters of their own, not copies to choose from.</param>
    public static List<SourceChapter> Normalize<T>(
        IEnumerable<T> items,
        Func<T, SourceChapter> toChapter,
        Func<IEnumerable<T>, T> preferred,
        bool numberRepeats = false)
    {
        var listed = items.ToList();
        var chapters = Seasons([.. listed.Select(toChapter)]);
        if (numberRepeats)
        {
            chapters = NumberRepeats(chapters);
        }

        // By volume within a number, so a chapter stored before the seasons told themselves apart stays season 1's.
        return listed.Zip(chapters, (item, chapter) => (Item: item, Chapter: Prepared(chapter)))
            .GroupBy(x => Key(x.Chapter))
            .Select(group =>
            {
                var best = preferred(group.Select(x => x.Item));
                return group.First(x => EqualityComparer<T>.Default.Equals(x.Item, best)).Chapter;
            })
            .OrderBy(c => c.Number)
            .ThenBy(c => c.Volume)
            .ToList();
    }

    private static SourceChapter Prepared(SourceChapter chapter) =>
        ChapterIdentity.Labelled(chapter) with { Language = SourceLanguages.Canonical(chapter.Language) };

    private static (decimal? Number, int? Volume, string Language, string? Title) Key(SourceChapter c) =>
        (c.Number, c.Volume, c.Language, c.Number is null ? c.Title?.ToUpperInvariant() : null);
}
