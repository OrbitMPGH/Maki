using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Quality;

namespace Maki.Api.Services;

public class NamingService(IAppSettings settings)
{
    public async Task<string> SeriesFolderFormatAsync(CancellationToken ct = default) =>
        Valid(await settings.GetAsync(SettingKeys.LibrarySeriesFolderFormat, ct))
            ?? NamingDefaults.SeriesFolderFormat;

    public async Task<string> ChapterFormatAsync(CancellationToken ct = default) =>
        Valid(await settings.GetAsync(SettingKeys.LibraryChapterFormat, ct)) ?? NamingDefaults.ChapterFormat;

    public async Task<string?> ChapterTitleFormatAsync(CancellationToken ct = default) =>
        ValidChapterTitleFormat(await settings.GetAsync(SettingKeys.LibraryChapterTitleFormat, ct));

    public static string? ValidChapterTitleFormat(string? format) =>
        !string.IsNullOrWhiteSpace(format) && NamingFormatter.ValidateDisplay(format).Count == 0
            ? format.Trim()
            : null;

    public async Task<string> BuildSeriesFolderNameAsync(Series series, CancellationToken ct = default) =>
        FileNameBuilder.BuildSeriesFolderName(series, await SeriesFolderFormatAsync(ct));

    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, CancellationToken ct = default, string? group = null) =>
        FileNameBuilder.BuildChapterFileName(series, chapter, await ChapterFormatAsync(ct), group);

    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes,
        CancellationToken ct = default, string? group = null, string? source = null,
        QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildChapterFileName(
            series, chapter, through, wholeVolumes, await ChapterFormatAsync(ct),
            NamingDefaults.ChapterExtension, group, source, tier);

    public async Task<string> BuildChapterFileNameAsync(
        Series series, Chapter chapter, Chapter? through, bool wholeVolumes, string extension,
        CancellationToken ct = default, string? group = null, string? source = null,
        QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildChapterFileName(
            series, chapter, through, wholeVolumes, await ChapterFormatAsync(ct), extension, group, source, tier);

    public async Task<string> BuildChapterRelativePathAsync(
        Series series, Chapter chapter, CancellationToken ct = default, string? group = null,
        string? source = null, QualityTier tier = QualityTier.Unknown) =>
        FileNameBuilder.BuildRelativePath(series, chapter, await ChapterFormatAsync(ct), group, source, tier);

    private static string? Valid(string? format) =>
        !string.IsNullOrWhiteSpace(format) && NamingFormatter.Validate(format).Count == 0 ? format : null;
}
