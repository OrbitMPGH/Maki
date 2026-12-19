using Maki.Core.Quality;

namespace Maki.Core.Naming;

public static class FileNameBuilder
{
    public const string DefaultLanguage = "en";
    private const string LanguageToken = "{Chapter Language}";

    public static string BuildChapterFileName(Series series, Chapter chapter) =>
        BuildChapterFileName(series, chapter, NamingDefaults.ChapterFormat);

    public static string BuildChapterFileName(Series series, Chapter chapter, string format, string? group = null) =>
        BuildChapterFileName(series, chapter, null, false, format, NamingDefaults.ChapterExtension, group);

    public static string BuildChapterFileName(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes, string format) =>
        BuildChapterFileName(series, chapter, through, wholeVolumes, format, NamingDefaults.ChapterExtension);

    public static string BuildChapterFileName(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes, string format,
        string extension, string? group = null, string? source = null, QualityTier tier = QualityTier.Unknown) =>
        NamingFormatter.Format(format, new(series, chapter, through, wholeVolumes, group, source, tier))
        + LanguageSuffix(chapter, format)
        + extension;

    // Suffix only non-default languages when the format omits {Chapter Language}, avoiding renames of existing English files.
    private static string LanguageSuffix(Chapter chapter, string format) =>
        string.IsNullOrWhiteSpace(chapter.Language)
        || chapter.Language.Equals(DefaultLanguage, StringComparison.OrdinalIgnoreCase)
        || NamingFormatter.UsesToken(format, LanguageToken)
            ? string.Empty
            : $" [{chapter.Language}]";

    public static string BuildRelativePath(Series series, Chapter chapter) =>
        BuildRelativePath(series, chapter, NamingDefaults.ChapterFormat);

    // Uses stored Series.FolderName rather than re-deriving from the current folder format.
    public static string BuildRelativePath(
        Series series, Chapter chapter, string format, string? group = null, string? source = null,
        QualityTier tier = QualityTier.Unknown) =>
        Path.Combine(series.FolderName, BuildChapterFileName(
            series, chapter, null, false, format, NamingDefaults.ChapterExtension, group, source, tier));

    public static string BuildSeriesFolderName(Series series) =>
        BuildSeriesFolderName(series, NamingDefaults.SeriesFolderFormat);

    public static string BuildSeriesFolderName(Series series, string format) =>
        NamingFormatter.Format(format, new(series));
}
