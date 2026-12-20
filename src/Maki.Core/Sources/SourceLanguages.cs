namespace Maki.Core.Sources;

public static class SourceLanguages {
    public const string Default = "en";

    public static IReadOnlyList<string> Parse(string? filter) {
        if (Blank(filter)) return [Default];
        var codes = filter.Split(',', RemoveEmptyEntries | TrimEntries)
            .Select(raw => raw.ToLowerInvariant())
            .Distinct(Ord)
            .ToList();
        return codes.Count > 0 ? codes : [Default];
    }

    public static string Canonical(string? code) {
        if (Blank(code)) return "";
        var trimmed = code.Trim();
        if (trimmed.Equals("zh", OrdinalIgnoreCase)) return "zh-Hans";
        var shipped = Localization.SupportedLanguages.All.FirstOrDefault(c => c.Equals(trimmed, OrdinalIgnoreCase));
        if (shipped is not null) return shipped;
        var parts = trimmed.ToLowerInvariant().Split('-');
        for (var i = 1; i < parts.Length; i++)
            if (parts[i].Length == 4 && parts[i].All(char.IsAsciiLetter))
                parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
        return string.Join('-', parts);
    }

    public static bool Same(string? a, string? b) =>
        Eq(a, b) ||
        string.Equals(Canonical(a), Canonical(b), Ordinal);
    public static string? Serialize(IReadOnlyList<string> codes) =>
        codes.Count == 1 && codes[0].Equals(Default, OrdinalIgnoreCase)
            ? null
            : string.Join(',', codes);
    public static bool Includes(IReadOnlyList<string> wanted, string? language) =>
        !Blank(language) && wanted.Any(w => LocalizedTitle.Matches(language, w));
}
