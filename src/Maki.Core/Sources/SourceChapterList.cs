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
            ? Normalize(NumberRepeats([.. chapters]), c => c, g => g.First())
            : Normalize(chapters, c => c, preferred);

    /// <summary>
    /// Gives each further unnumbered chapter listed under a title its own ("Bonus", then "Bonus (2)"), oldest
    /// first, so they are not taken for one. Uploads of different groups are the same chapter, and one id
    /// listed twice is one chapter.
    /// </summary>
    internal static List<SourceChapter> NumberRepeats(IReadOnlyList<SourceChapter> chapters)
    {
        var repeats = chapters
            .Select((c, at) => (Chapter: ChapterIdentity.Labelled(c), At: at))
            .Where(x => x.Chapter.Number is null && !string.IsNullOrWhiteSpace(x.Chapter.Title))
            .GroupBy(x => (Title: x.Chapter.Title!.Trim().ToUpperInvariant(), x.Chapter.Volume,
                Language: SourceLanguages.Canonical(x.Chapter.Language), Group: x.Chapter.Group?.ToUpperInvariant()))
            .Select(g => g.DistinctBy(x => x.Chapter.SourceChapterId, StringComparer.Ordinal).ToList())
            .Where(g => g.Count > 1)
            .ToList();
        var result = chapters.ToList();
        if (repeats.Count == 0)
        {
            return result;
        }

        var numbers = chapters.Select(c => c.Number).OfType<decimal>().ToList();
        var newestFirst = numbers.Count > 1 && numbers[0] > numbers[^1];
        foreach (var same in repeats)
        {
            if (newestFirst)
            {
                same.Reverse();
            }

            var ids = same.Select((x, n) => (x.Chapter.SourceChapterId, Title: n == 0 ? x.Chapter.Title : $"{x.Chapter.Title} ({n + 1})"))
                .ToDictionary(x => x.SourceChapterId, x => x.Title, StringComparer.Ordinal);
            for (var i = 0; i < result.Count; i++)
            {
                if (result[i].Number is null && ids.TryGetValue(result[i].SourceChapterId, out var title))
                {
                    result[i] = result[i] with { Title = title };
                }
            }
        }

        return result;
    }

    /// <summary>
    /// As <see cref="Normalize(IEnumerable{SourceChapter}, Func{IEnumerable{SourceChapter}, SourceChapter}?)"/>,
    /// for sources that carry extra per-chapter data needed to choose between duplicates (and so
    /// can't group over bare <see cref="SourceChapter"/>).
    /// </summary>
    public static List<SourceChapter> Normalize<T>(
        IEnumerable<T> items,
        Func<T, SourceChapter> toChapter,
        Func<IEnumerable<T>, T> preferred) =>
        items
            .GroupBy(item => Key(Prepared(toChapter(item))))
            .Select(group => Prepared(toChapter(preferred(group))))
            .OrderBy(c => c.Number)
            .ToList();

    private static SourceChapter Prepared(SourceChapter chapter) =>
        ChapterIdentity.Labelled(chapter) with { Language = SourceLanguages.Canonical(chapter.Language) };

    private static (decimal? Number, int? Volume, string Language, string? Title) Key(SourceChapter c) =>
        (c.Number, c.Volume, c.Language, c.Number is null ? c.Title?.ToUpperInvariant() : null);
}
