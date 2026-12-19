using Maki.Core.Reading;

namespace Maki.Core.Naming;

public readonly record struct ResolvedDisplayTitle(string Text, bool IncludesLanguage, bool IncludesSeriesTitle);

public static class ChapterDisplayTitle
{
    public static ResolvedDisplayTitle? Resolve(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(format) || chapter.IsOneShot || chapter.Number is null)
            return null;

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        var effective = string.Equals(meaningful, chapter.Title, StringComparison.Ordinal)
            ? chapter
            : new Chapter
            {
                Number = chapter.Number, NumberRaw = chapter.NumberRaw, Volume = chapter.Volume,
                Title = meaningful, IsOneShot = chapter.IsOneShot, Language = chapter.Language,
                ReleaseDate = chapter.ReleaseDate, EditedAt = chapter.EditedAt
            };

        return NamingFormatter.TryFormatDisplay(
            format, new(series, effective, Group: group, ForDisplay: true),
            out var rendered, out var hasLanguage, out var hasSeriesTitle)
            ? new ResolvedDisplayTitle(rendered, hasLanguage, hasSeriesTitle)
            : null;
    }

    public static string ForKomga(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (Resolve(format, series, chapter, group, releaseName, filePath) is { } formatted)
            return formatted.Text;

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        return !chapter.IsOneShot && chapter.Number is not null && meaningful is not null
            ? meaningful
            : ChapterLabel.For(chapter.Number, chapter.Volume, meaningful, chapter.IsOneShot);
    }

    public static string ForOpds(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null) =>
        Resolve(format, series, chapter, group, releaseName, filePath)?.Text
        ?? ChapterLabel.For(chapter.Number, chapter.Volume,
            ChapterTitles.Meaningful(chapter, group, releaseName, filePath), chapter.IsOneShot);

    public static string ForComicInfo(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null,
        decimal? fallbackNumber = null, int? fallbackVolume = null)
    {
        if (Resolve(format, series, chapter, group, releaseName, filePath) is { } formatted)
            return formatted.Text;

        if (ChapterTitles.Meaningful(chapter, group, releaseName, filePath) is { } meaningful)
            return meaningful;

        if ((chapter.Number ?? fallbackNumber) is decimal n)
            return $"Chapter {n.ToString("0.###", CultureInfo.InvariantCulture)}";

        return (chapter.Volume ?? fallbackVolume) is int v ? $"Volume {v}" : series.Title;
    }
}
