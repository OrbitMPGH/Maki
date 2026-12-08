using System.Globalization;
using Maki.Core.Entities;
using Maki.Core.Quality;

namespace Maki.Core.Naming;

/// <summary>Everything a naming token can be resolved against.</summary>
/// <param name="Series">The series being named. Always present.</param>
/// <param name="Chapter">
/// The chapter being named, or null when a series folder is being built — chapter tokens then
/// resolve to empty rather than erroring, so one catalogue serves both formats.
/// </param>
/// <param name="Through">
/// The last chapter of the span when one file backs several (a volume compilation), so the
/// chapter tokens can render "Ch.1-6" instead of naming the file after its first chapter and
/// colliding with the real Ch.1. Null for the ordinary one-chapter-one-file case.
/// </param>
/// <param name="Group">
/// The scanlation group behind the file, or null when it has none or none is known yet; the
/// {Chapter Group} token then renders empty.
/// </param>
/// <param name="WholeVolumes">
/// Whether that span is every chapter Maki knows of in the volumes it covers. Only then is
/// "Vol.1" an honest name for it; a partial volume keeps its chapter range, which is also what
/// stops two halves of one volume wanting the same name.
/// </param>
/// <param name="Source">The display name of the source the file came from, or null for an import.</param>
/// <param name="Tier">The file's quality tier; <see cref="QualityTier.Unknown"/> renders empty.</param>
/// <param name="ForDisplay">
/// True when rendering a human-facing display title (Komga, OPDS, ComicInfo) rather than a file
/// name: <c>{Chapter Title}</c> keeps a meaningful title even when it matches the series title.
/// </param>
public sealed record NamingContext(
    Series Series, Chapter? Chapter = null, Chapter? Through = null, bool WholeVolumes = false,
    string? Group = null, string? Source = null, QualityTier Tier = QualityTier.Unknown,
    bool ForDisplay = false);

/// <summary>
/// Catalogue keys for the group headings the token picker shows. Core has no <c>ILocalizer</c>, so
/// these name a <c>naming.category.*</c> entry rather than the heading text itself; Maki.Api renders
/// them with the request's own localizer before the token list reaches the client.
/// </summary>
public static class NamingTokenCategory
{
    public const string Series = "naming.category.series";
    public const string Chapter = "naming.category.chapter";
    public const string SeriesId = "naming.category.seriesId";
}

/// <param name="Display">Canonical spelling shown in the UI, e.g. <c>{Series Title}</c>.</param>
/// <param name="Key">Normalized lookup key — separators dropped, lowercased.</param>
/// <param name="Category">A <see cref="NamingTokenCategory"/> catalogue key.</param>
/// <param name="DescriptionKey">
/// The catalogue key for this token's explanation in the token picker. Derived from
/// <paramref name="Key"/> rather than carrying English text here, for the same reason
/// <paramref name="Category"/> does not: Core has no <c>ILocalizer</c> to render it with.
/// </param>
/// <param name="SupportsPadding">Whether <c>{Token:000}</c> means anything for this token.</param>
/// <param name="Resolve">
/// Renders the token. Second argument is the zero-padding pattern (<c>"000"</c>) or null.
/// A null or empty return is a legitimately absent value, not an error.
/// </param>
public sealed record NamingToken(
    string Display,
    string Key,
    string Category,
    string DescriptionKey,
    bool SupportsPadding,
    Func<NamingContext, string?, string?> Resolve,
    bool AllowInDisplay = false,
    bool IsChapterIdentifier = false);

/// <summary>
/// The single catalogue behind the formatter, the save-time validator and the token-picker
/// endpoint. Adding a token here is all that's needed for it to work in all three.
/// </summary>
public static class NamingTokens
{
    /// <summary>Characters allowed to separate the words inside a token, e.g. <c>{Series.Title}</c>.</summary>
    public static readonly char[] Separators = [' ', '.', '_', '-'];

    public static string NormalizeKey(string name)
    {
        var chars = name.Where(c => !Separators.Contains(c)).ToArray();
        return new string(chars).ToLowerInvariant();
    }

    public static readonly IReadOnlyList<NamingToken> All =
    [
        // ---- Series -------------------------------------------------------------------------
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
        Token("{Series Publisher}", NamingTokenCategory.Series, (c, _) => FirstName(c.Series.Publisher), display: true),

        // ---- Chapter ------------------------------------------------------------------------
        Token("{Chapter VolChap}", NamingTokenCategory.Chapter, (c, _) => VolChap(c),
            display: true, chapterIdentifier: true),
        Token("{Chapter Number}", NamingTokenCategory.Chapter,
            (c, pad) => NumberSpan(c, pad), padding: true, display: true, chapterIdentifier: true),
        Token("{Chapter Volume}", NamingTokenCategory.Chapter,
            (c, pad) => VolumeSpan(c, pad), padding: true, display: true, chapterIdentifier: true),
        Token("{Chapter Title}", NamingTokenCategory.Chapter, (c, _) => ChapterTitle(c),
            display: true, chapterIdentifier: true),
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

        // ---- Series ID ----------------------------------------------------------------------
        Token("{MangaBakaId}", NamingTokenCategory.SeriesId,
            (c, _) => c.Series.MangaBakaId?.ToString(CultureInfo.InvariantCulture)),
        Token("{MalId}", NamingTokenCategory.SeriesId,
            (c, _) => c.Series.MalId?.ToString(CultureInfo.InvariantCulture)),
        Token("{AniListId}", NamingTokenCategory.SeriesId,
            (c, _) => c.Series.AniListId?.ToString(CultureInfo.InvariantCulture)),
        Token("{MangaDexId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MangaDexUuid),
        Token("{MangaUpdatesId}", NamingTokenCategory.SeriesId, (c, _) => c.Series.MangaUpdatesId),
        Token("{KitsuId}", NamingTokenCategory.SeriesId,
            (c, _) => c.Series.KitsuId?.ToString(CultureInfo.InvariantCulture))
    ];

    private static readonly Dictionary<string, NamingToken> ByKey =
        All.ToDictionary(t => t.Key, StringComparer.Ordinal);

    /// <summary>Resolves a token name as written in a format, ignoring separators and case.</summary>
    public static NamingToken? Find(string name) => ByKey.GetValueOrDefault(NormalizeKey(name));

    private static NamingToken Token(
        string displayText, string category,
        Func<NamingContext, string?, string?> resolve, bool padding = false,
        bool display = false, bool chapterIdentifier = false)
    {
        var key = NormalizeKey(displayText.Trim('{', '}'));
        return new(displayText, key, category, $"naming.token.{key}.description", padding, resolve,
            display, chapterIdentifier);
    }

    /// <summary>A stored comma-separated credit list, each name trimmed, joined with ", ".</summary>
    private static string? Names(string? joined)
    {
        var names = SplitNames(joined);
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>
    /// Only the first publisher: the provider lists every licensee in every country, which would
    /// turn a folder name into a paragraph. The original publisher comes first.
    /// </summary>
    private static string? FirstName(string? joined) => SplitNames(joined).FirstOrDefault();

    private static List<string> SplitNames(string? joined) =>
        (joined ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0)
            .ToList();

    /// <summary>
    /// A chapter Maki names as a one-shot. A missing number counts as one too: there's nothing to
    /// build a "Ch.x" out of either way, and that's the rule the hardcoded builder always used.
    /// </summary>
    private static bool IsOneShot(Chapter? chapter) =>
        chapter is not null && (chapter.IsOneShot || (chapter.Number is null && chapter.Volume is null));

    private static string? ChapterTitle(NamingContext c)
    {
        if (c.Chapter is null)
        {
            return null;
        }

        if (c.ForDisplay)
        {
            return Reading.ChapterTitles.Meaningful(c.Chapter, c.Group);
        }

        return !string.IsNullOrWhiteSpace(c.Chapter.Title) && c.Chapter.Title != c.Series.Title
            ? c.Chapter.Title
            : null;
    }

    private static string? Number(decimal? number, string? pad)
    {
        if (number is null)
        {
            return null;
        }

        // "0.###" is what the hardcoded builder always used: no trailing zeros, sub-chapters kept
        // intact. A padding pattern only widens the integer part.
        return number.Value.ToString($"{pad ?? "0"}.###", CultureInfo.InvariantCulture);
    }

    private static string VolChap(NamingContext c)
    {
        if (c.Chapter is not { } chapter || IsOneShot(chapter))
        {
            return string.Empty;
        }

        var volumes = VolumeSpan(c, null);
        if (Through(c) is null)
        {
            if (chapter.Number is null)
            {
                return volumes is null ? string.Empty : $"Vol.{volumes}";
            }

            var number = Number(chapter.Number, null);
            return volumes is null ? $"Ch.{number}" : $"Vol.{volumes} Ch.{number}";
        }

        // A compilation covering entire volumes says so and stops there: "Vol.1 Ch.1-6" would
        // parse back as plain chapter 1, and "Vol.1" is what the file actually is.
        if (volumes is not null && c.WholeVolumes)
        {
            return $"Vol.{volumes}";
        }

        var chapters = $"Ch.{NumberSpan(c, null)}";
        return volumes is null ? chapters : $"Vol.{volumes} {chapters}";
    }

    /// <summary>The end of the span, or null when this file backs a single chapter.</summary>
    private static Chapter? Through(NamingContext c) =>
        c.Through is { } through && c.Chapter is { } chapter && through.Number != chapter.Number
            ? through
            : null;

    private static string? NumberSpan(NamingContext c, string? pad)
    {
        var from = Number(c.Chapter?.Number, pad);
        var to = Number(Through(c)?.Number, pad);
        return to is null || from is null ? from : $"{from}-{to}";
    }

    private static string? VolumeSpan(NamingContext c, string? pad)
    {
        if (c.Chapter?.Volume is not int from)
        {
            return null;
        }

        var formatted = from.ToString(pad ?? "0", CultureInfo.InvariantCulture);

        // A span whose far end carries no volume is not a volume range — the chapter tokens
        // carry it instead, rather than claiming a volume the file only partly covers.
        if (Through(c) is not { } through)
        {
            return formatted;
        }

        return through.Volume is int to && to != from
            ? $"{formatted}-{to.ToString(pad ?? "0", CultureInfo.InvariantCulture)}"
            : through.Volume is null ? null : formatted;
    }

    /// <summary>
    /// Apostrophes and quotes are dropped outright while other punctuation becomes a space:
    /// "The Series Title's!" reads as "The Series Titles", not "The Series Title s".
    /// </summary>
    private static string CleanTitle(string title) =>
        new(title
            .Where(c => c is not ('\'' or '’' or '"' or '`'))
            .Select(c => char.IsLetterOrDigit(c) || c == ' ' ? c : ' ')
            .ToArray());
}
