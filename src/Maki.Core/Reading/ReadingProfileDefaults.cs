namespace Maki.Core.Reading;

public record ReadingProfileSeed(string Name, ReaderPrefsSpec Prefs, string[] Types);

/// <summary>Default reading profiles for new accounts (intentionally separate from historical migration SQL).</summary>
public static class ReadingProfileDefaults
{
    public static readonly ReadingProfileSeed[] All =
    [
        new("Manga", new(Mode: ReaderPrefsSpec.ModePaged, Direction: ReaderPrefsSpec.DirectionRtl, Fit: ReaderPrefsSpec.FitHeight), [SeriesTypes.Manga]),
        // 1:1 avoids upscaling fixed-width webtoon panels on desktop viewports.
        new("Webtoon", new(Mode: ReaderPrefsSpec.ModeVertical, Direction: ReaderPrefsSpec.DirectionLtr, Fit: ReaderPrefsSpec.FitOriginal), [SeriesTypes.Manhwa, SeriesTypes.Manhua]),
        new("Comic", new(Mode: ReaderPrefsSpec.ModePaged, Direction: ReaderPrefsSpec.DirectionLtr, Fit: ReaderPrefsSpec.FitHeight), [SeriesTypes.Oel]),
    ];
}
