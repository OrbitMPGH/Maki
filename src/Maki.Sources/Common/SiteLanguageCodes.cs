namespace Maki.Sources.Common;

// Maps Maki's stored language codes to site codes (e.g. zh-hans -> zh for MangaDex/MangaFire).
internal static class SiteLanguageCodes
{
    public static IReadOnlyList<string> Parse(string? filter) =>
        SourceLanguages.Parse(filter).Select(ToSite).Distinct().ToList();

    public static string ToSite(string code) => code == "zh-hans" ? "zh" : code;
}
