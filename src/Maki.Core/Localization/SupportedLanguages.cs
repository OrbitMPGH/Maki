namespace Maki.Core.Localization;

public static class SupportedLanguages {
    public const string Default = "en";
    public static readonly string[] All = ["en", "de", "fr", "es", "pt-BR", "pl", "ru", "tr", "ja", "zh-Hans", "ko",];
    public static string? Match(string? code) {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var wanted = code.Trim();
        var exact = All.FirstOrDefault(c => string.Equals(c, wanted, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var primary = wanted.Split('-')[0];
        return All.FirstOrDefault(c => string.Equals(c.Split('-')[0], primary, StringComparison.OrdinalIgnoreCase));
    }

    public static string Resolve(string? code) => Match(code) ?? Default;
}
