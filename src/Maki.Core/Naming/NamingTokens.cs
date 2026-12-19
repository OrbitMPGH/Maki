using Maki.Core.Quality;

namespace Maki.Core.Naming;

public sealed record NamingContext(
    Series Series, Chapter? Chapter = null, Chapter? Through = null, bool WholeVolumes = false,
    string? Group = null, string? Source = null, QualityTier Tier = QualityTier.Unknown,
    bool ForDisplay = false);

public static class NamingTokenCategory
{
    public const string Series = "naming.category.series";
    public const string Chapter = "naming.category.chapter";
    public const string SeriesId = "naming.category.seriesId";
}

public sealed record NamingToken(
    string Display,
    string Key,
    string Category,
    string DescriptionKey,
    bool SupportsPadding,
    Func<NamingContext, string?, string?> Resolve,
    bool AllowInDisplay = false,
    bool IsChapterIdentifier = false);

public static class NamingTokens
{
    public static readonly char[] Separators = [' ', '.', '_', '-'];

    public static string NormalizeKey(string name) =>
        string.Concat(name.Where(c => !Separators.Contains(c))).ToLowerInvariant();

    public static readonly IReadOnlyList<NamingToken> All =
    [
        // Series
        Token("{Series Title}", NamingTokenCategory.Series, (c, _) => c.Series.Title, display: true),
        Token("{Series TitleYear}", NamingTokenCategory.Series,
            (c, _) => c.Series.Year is int y ? $"{c.Series.Title} ({y})" : c.Series.Title, display: true),
        Token("{Series CleanTitle}", NamingTokenCategory.Series, (c, _) => CleanTitle(c.Series.Title), display: true),
        Token("{Series SortTitle}", NamingTokenCategory.Series, (c, _) => c.Series.SortTitle, display: true),
        Token("{Series OriginalTitle}", NamingTokenCategory.Series, (c, _) => c.Series.OriginalTitle, display: true),
        Token("{Series Year}", NamingTokenCategory.Series,
            (c, _) => c.Series.Year?.ToString(CultureInfo.InvariantCulture), display: true),
        Token("{Series Type}", NamingTokenCategory.Series, (c, _) => c.Series.Type, display: true),
        Token("{Series Status}", NamingTokenCategory.Series,
            (c, _) => c.Series.Status == SeriesStatus.Unknown ? null : c.Series.Status.ToString(), display: true),
        Token("{Series Author}", NamingTokenCategory.Series,
            (c, _) => Names(c.Series.AuthorStory) ?? Names(c.Series.AuthorArt), display: true),
        Token("{Series Publisher}", NamingTokenCategory.Series, (c, _) => SplitNames(c.Series.Publisher).FirstOrDefault(), display: true),

        // Chapter
        Token("{Chapter VolChap}", NamingTokenCategory.Chapter, (c, _) => VolChap(c), display: true, chapterIdentifier: true),
        Token("{Chapter Number}", NamingTokenCategory.Chapter, NumberSpan, padding: true, display: true, chapterIdentifier: true),
        Token("{Chapter Volume}", NamingTokenCategory.Chapter, VolumeSpan, padding: true, display: true, chapterIdentifier: true),
        Token("{Chapter Title}", NamingTokenCategory.Chapter, (c, _) => ChapterTitle(c), display: true, chapterIdentifier: true),
        Token("{Chapter OneShotSuffix}", NamingTokenCategory.Chapter,
            (c, _) => IsOneShot(c.Chapter) && ChapterTitle(c) is { Length: > 0 } t ? $" - {t}" : null),
        Token("{Chapter Language}", NamingTokenCategory.Chapter, (c, _) => c.Chapter?.Language, display: true),
        Token("{Chapter Group}", NamingTokenCategory.Chapter,
            (c, _) => string.IsNullOrWhiteSpace(c.Group) ? null : c.Group.Trim()),
        Token("{Chapter Source}", NamingTokenCategory.Chapter,
            (c, _) => c.Chapter is null || string.IsNullOrWhiteSpace(c.Source) ? null : c.Source.Trim()),
        Token("{Chapter ReleaseDate}", NamingTokenCategory.Chapter,
            (c, _) => c.Chapter?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), display: true),
        Token("{Quality Tier}", NamingTokenCategory.Chapter,
            (c, _) => c.Chapter is null || c.Tier == QualityTier.Unknown ? null : c.Tier.ToString()),

        // Series ID
        Token("{MangaBakaId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MangaBakaId?.ToString(CultureInfo.InvariantCulture)),
        Token("{MalId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MalId?.ToString(CultureInfo.InvariantCulture)),
        Token("{AniListId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.AniListId?.ToString(CultureInfo.InvariantCulture)),
        Token("{MangaDexId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MangaDexUuid),
        Token("{MangaUpdatesId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MangaUpdatesId),
        Token("{KitsuId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.KitsuId?.ToString(CultureInfo.InvariantCulture))
    ];

    private static readonly Dictionary<string, NamingToken> ByKey = All.ToDictionary(t => t.Key, StringComparer.Ordinal);

    public static NamingToken? Find(string name) => ByKey.GetValueOrDefault(NormalizeKey(name));

    private static NamingToken Token(
        string displayText, string category, Func<NamingContext, string?, string?> resolve,
        bool padding = false, bool display = false, bool chapterIdentifier = false)
    {
        var key = NormalizeKey(displayText.Trim('{', '}'));
        return new(displayText, key, category, $"naming.token.{key}.description", padding, resolve, display, chapterIdentifier);
    }

    private static string? Names(string? joined) =>
        SplitNames(joined) is { Count: > 0 } names ? string.Join(", ", names) : null;

    private static List<string> SplitNames(string? joined) =>
        [.. (joined ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => n.Length > 0)];

    private static bool IsOneShot(Chapter? chapter) =>
        chapter is not null && (chapter.IsOneShot || (chapter.Number is null && chapter.Volume is null));

    private static string? ChapterTitle(NamingContext c) => c.Chapter is null
        ? null
        : c.ForDisplay
            ? Reading.ChapterTitles.Meaningful(c.Chapter, c.Group)
            : !string.IsNullOrWhiteSpace(c.Chapter.Title) && c.Chapter.Title != c.Series.Title ? c.Chapter.Title : null;

    private static string? Number(decimal? number, string? pad) =>
        number?.ToString($"{pad ?? "0"}.###", CultureInfo.InvariantCulture);

    private static string VolChap(NamingContext c)
    {
        if (c.Chapter is not { } chapter || IsOneShot(chapter))
            return string.Empty;

        var volumes = VolumeSpan(c, null);
        if (Through(c) is null)
        {
            if (chapter.Number is null)
                return volumes is null ? string.Empty : $"Vol.{volumes}";
            var number = Number(chapter.Number, null);
            return volumes is null ? $"Ch.{number}" : $"Vol.{volumes} Ch.{number}";
        }

        // Whole-volume compilations use "Vol.N" so they don't parse back as chapter 1.
        if (volumes is not null && c.WholeVolumes)
            return $"Vol.{volumes}";

        var chapters = $"Ch.{NumberSpan(c, null)}";
        return volumes is null ? chapters : $"Vol.{volumes} {chapters}";
    }

    private static Chapter? Through(NamingContext c) =>
        c.Through is { } through && c.Chapter is { } chapter && through.Number != chapter.Number ? through : null;

    private static string? NumberSpan(NamingContext c, string? pad)
    {
        var from = Number(c.Chapter?.Number, pad);
        var to = Number(Through(c)?.Number, pad);
        return to is null || from is null ? from : $"{from}-{to}";
    }

    private static string? VolumeSpan(NamingContext c, string? pad)
    {
        if (c.Chapter?.Volume is not int from)
            return null;

        var formatted = from.ToString(pad ?? "0", CultureInfo.InvariantCulture);
        if (Through(c) is not { } through)
            return formatted;

        return through.Volume is int to && to != from
            ? $"{formatted}-{to.ToString(pad ?? "0", CultureInfo.InvariantCulture)}"
            : through.Volume is null ? null : formatted;
    }

    private static string CleanTitle(string title) =>
        string.Concat(title
            .Where(c => c is not ('\'' or '’' or '"' or '`'))
            .Select(c => char.IsLetterOrDigit(c) || c == ' ' ? c : ' '));
}
