using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Quality;

namespace Maki.Api.Services;

/// <summary>
/// The one place that pairs the stored naming formats with the pure formatter in
/// <c>Maki.Core.Naming</c>. Core has no way to read settings and shouldn't grow one, so every
/// caller that needs a real name (add, import, download, rename) comes through here instead of
/// calling <see cref="FileNameBuilder"/> directly.
///
/// <para>
/// Formats are re-read per call rather than cached: they change rarely, but a stale one writes a
/// wrongly named file to disk, and this is already sitting next to database work that costs far
/// more than a settings lookup.
/// </para>
/// </summary>
public class NamingService(IAppSettings settings)
{
    public async Task<string> SeriesFolderFormatAsync(CancellationToken ct = default) =>
        Valid(await settings.GetAsync(SettingKeys.LibrarySeriesFolderFormat, ct))
            ?? NamingDefaults.SeriesFolderFormat;

    public async Task<string> ChapterFormatAsync(CancellationToken ct = default) =>
        Valid(await settings.GetAsync(SettingKeys.LibraryChapterFormat, ct))
            ?? NamingDefaults.ChapterFormat;

    /// <summary>
    /// Configured chapter display title format, or null for Automatic (blank or invalid stored value).
    /// </summary>
    public async Task<string?> ChapterTitleFormatAsync(CancellationToken ct = default) =>
        ValidChapterTitleFormat(await settings.GetAsync(SettingKeys.LibraryChapterTitleFormat, ct));

    /// <summary>
    /// Validates a stored chapter display title format; blank or invalid falls back to null (Automatic).
    /// </summary>
    public static string? ValidChapterTitleFormat(string? format) =>
        !string.IsNullOrWhiteSpace(format) && NamingFormatter.ValidateDisplay(format).Count == 0
            ? format.Trim()
            : null;

    /// <summary>The folder name a series should have under the configured format.</summary>
    public async Task<string> BuildSeriesFolderNameAsync(Series series, CancellationToken ct = default) =>
        FileNameBuilder.BuildSeriesFolderName(series, await SeriesFolderFormatAsync(ct));

    /// <summary>
    /// The chapter's file name, extension included, without any folder. <paramref name="group"/> fills
    /// <c>{Chapter Group}</c>; null renders it empty.
    /// </summary>
    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, CancellationToken ct = default, string? group = null) =>
        FileNameBuilder.BuildChapterFileName(series, chapter, await ChapterFormatAsync(ct), group);

    /// <summary>
    /// The file name for an archive backing a span of chapters (a volume compilation). See
    /// <see cref="FileNameBuilder.BuildChapterFileName(Series, Chapter, Chapter?, bool, string)"/>.
    /// </summary>
    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes,
        CancellationToken ct = default, string? group = null, string? source = null,
        QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildChapterFileName(
            series, chapter, through, wholeVolumes, await ChapterFormatAsync(ct),
            NamingDefaults.ChapterExtension, group, source, tier);

    /// <summary>
    /// Same as above, but keeping <paramref name="extension"/> instead of <c>.cbz</c>, for renaming
    /// a file Maki did not build itself (a placed PDF), whose extension a rename must preserve.
    /// </summary>
    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes, string extension,
        CancellationToken ct = default, string? group = null, string? source = null,
        QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildChapterFileName(
            series, chapter, through, wholeVolumes, await ChapterFormatAsync(ct), extension, group, source, tier);

    /// <summary>
    /// The chapter file's path relative to the root folder. Uses the series' existing
    /// <see cref="Series.FolderName"/>, never the folder format — see <see cref="FileNameBuilder"/>.
    /// </summary>
    public async Task<string> BuildChapterRelativePathAsync(
        Series series, Chapter chapter, CancellationToken ct = default, string? group = null,
        string? source = null, QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildRelativePath(series, chapter, await ChapterFormatAsync(ct), group, source, tier);

    /// <summary>
    /// A stored format that no longer validates (a token removed by an upgrade, a hand-edited
    /// database) falls back to the default rather than producing junk names. Saving is what
    /// enforces validity; this is the safety net behind it.
    /// </summary>
    private static string? Valid(string? format) =>
        !string.IsNullOrWhiteSpace(format) && NamingFormatter.Validate(format).Count == 0 ? format : null;
}
