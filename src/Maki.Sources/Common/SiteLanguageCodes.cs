namespace Maki.Sources.Common;

internal static class SiteLanguageCodes {
    public static IReadOnlyList<string> Parse(string? filter) => SourceLanguages.Parse(filter).Select(ToSite).Distinct().ToList();
    public static string ToSite(string code) => code == "zh-hans" ? "zh" : code;
}
