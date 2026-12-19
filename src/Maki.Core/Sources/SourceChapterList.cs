namespace Maki.Core.Sources;

// Shared dedupe + ascending-number normalization applied by ISource chapter listings.
public static class SourceChapterList
{
    public static List<SourceChapter> Normalize(
        IEnumerable<SourceChapter> chapters, Func<IEnumerable<SourceChapter>, SourceChapter>? preferred = null) =>
        Normalize(chapters, c => c, preferred ?? (g => g.First()));

    public static List<SourceChapter> Normalize<T>(
        IEnumerable<T> items, Func<T, SourceChapter> toChapter, Func<IEnumerable<T>, T> preferred) =>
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
