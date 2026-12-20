namespace Maki.Core.Quality;

public enum SourceQualityRating { Low, Fair, Good, High }
public static class SourceQualityBaseline {
    public static IReadOnlyDictionary<string, double> BitsPerPixel { get; } =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) {
        ["mangadex"] = 2.6, ["webtoons"] = 2.15, ["mangapill"] = 1.73, ["asura"] = 1.13, ["weebcentral"] = 0.92,
        ["mangafire"] = 0.85, ["atsumaru"] = 0.71, ["topmanhua"] = 0.66};
    public const string DefaultPriorityOrder =
        "mangadex,mangaplus,webtoons,tcbscans,asura,flamecomics,mangapill,weebcentral,mangafire,mangakatana,mangakakalot,atsumaru,topmanhua";
    public static SourceQualityRating Rate(double jpgEquivalentBitsPerPixel) => jpgEquivalentBitsPerPixel switch {
        >= 2.0 => SourceQualityRating.High,
        >= 1.2 => SourceQualityRating.Good,
        >= 0.8 => SourceQualityRating.Fair,
        _ => SourceQualityRating.Low
    };
}
