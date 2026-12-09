using System.Globalization;
using Maki.Core.Entities;
using Maki.Core.Reading;

namespace Maki.Core.Naming;

/// <summary>
/// A rendered custom display title plus which disambiguating tokens actually contributed to the
/// chosen output (so optional blocks or <c>&lt;A|B&gt;</c> branches that did not render do not
/// suppress a language suffix or series prefix).
/// </summary>
public readonly record struct ResolvedDisplayTitle(string Text, bool IncludesLanguage, bool IncludesSeriesTitle);

/// <summary>
/// Resolves a chapter's human-facing display title for external catalogues (Komga, OPDS) and
/// embedded <c>ComicInfo.xml</c>.
/// <para>
/// Blank or null <paramref name="format"/> is Automatic mode: each surface keeps its default
/// behavior while release-group junk titles (such as <c>"(1r0n)"</c>) are filtered out through
/// <see cref="ChapterTitles.Meaningful(Chapter, string?, string?, string?)"/>.
/// </para>
/// </summary>
public static class ChapterDisplayTitle
{
    /// <summary>
    /// Formats a chapter under a custom display template, or returns null when in Automatic mode,
    /// for one-shots/unnumbered rows, or when no chapter-identifying token resolved.
    /// </summary>
    public static ResolvedDisplayTitle? Resolve(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(format) || chapter.IsOneShot || chapter.Number is null)
        {
            return null;
        }

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        var effectiveChapter = string.Equals(meaningful, chapter.Title, StringComparison.Ordinal)
            ? chapter
            : new Chapter
            {
                Number = chapter.Number,
                NumberRaw = chapter.NumberRaw,
                Volume = chapter.Volume,
                Title = meaningful,
                IsOneShot = chapter.IsOneShot,
                Language = chapter.Language,
                ReleaseDate = chapter.ReleaseDate,
                EditedAt = chapter.EditedAt
            };

        var context = new NamingContext(series, effectiveChapter, Group: group, ForDisplay: true);
        return NamingFormatter.TryFormatDisplay(format, context, out var rendered, out var hasLanguage, out var hasSeriesTitle)
            ? new ResolvedDisplayTitle(rendered, hasLanguage, hasSeriesTitle)
            : null;
    }

    /// <summary>
    /// Komga's <c>metadata.title</c>. Automatic preserves a meaningful title and falls back to
    /// <see cref="ChapterLabel"/>; a custom format renders through <see cref="Resolve"/> and falls
    /// back to <see cref="ChapterLabel"/>.
    /// </summary>
    public static string ForKomga(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (Resolve(format, series, chapter, group, releaseName, filePath) is { } formatted)
        {
            return formatted.Text;
        }

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        if (!chapter.IsOneShot && chapter.Number is not null && meaningful is not null)
        {
            return meaningful;
        }

        return ChapterLabel.For(chapter.Number, chapter.Volume, meaningful, chapter.IsOneShot);
    }

    /// <summary>
    /// OPDS entry title (without series prefix). Automatic keeps <see cref="ChapterLabel"/>; a custom
    /// format renders through <see cref="Resolve"/> and falls back to <see cref="ChapterLabel"/>.
    /// </summary>
    public static string ForOpds(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (Resolve(format, series, chapter, group, releaseName, filePath) is { } formatted)
        {
            return formatted.Text;
        }

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        return ChapterLabel.For(chapter.Number, chapter.Volume, meaningful, chapter.IsOneShot);
    }

    /// <summary>
    /// <c>ComicInfo.xml</c>'s <c>&lt;Title&gt;</c> for a single chapter. Automatic preserves a
    /// meaningful title and falls back to <c>Chapter N</c>, <c>Volume V</c>, or the series title
    /// (also honouring parsed filename numbering when the linked chapter row has none).
    /// </summary>
    public static string ForComicInfo(
        string? format, Series series, Chapter chapter,
        string? group = null, string? releaseName = null, string? filePath = null,
        decimal? fallbackNumber = null, int? fallbackVolume = null)
    {
        if (Resolve(format, series, chapter, group, releaseName, filePath) is { } formatted)
        {
            return formatted.Text;
        }

        var meaningful = ChapterTitles.Meaningful(chapter, group, releaseName, filePath);
        if (meaningful is not null)
        {
            return meaningful;
        }

        if ((chapter.Number ?? fallbackNumber) is decimal n)
        {
            return $"Chapter {n.ToString("0.###", CultureInfo.InvariantCulture)}";
        }

        if ((chapter.Volume ?? fallbackVolume) is int v)
        {
            return $"Volume {v}";
        }

        return series.Title;
    }
}
