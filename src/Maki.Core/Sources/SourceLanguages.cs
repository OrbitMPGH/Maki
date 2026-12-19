namespace Maki.Core.Sources;

public static class SourceLanguages
{
    public const string Default = "en";

    // Blank filter defaults to English, not all languages.
    public static IReadOnlyList<string> Parse(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return [Default];
        var codes = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(raw => raw.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return codes.Count > 0 ? codes : [Default];
    }

    // Normalizes source language tags to one spelling (shipped casing, plain "zh" -> "zh-Hans", 4-letter script TitleCase).
    public static string Canonical(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        var trimmed = code.Trim();
        if (trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase)) return "zh-Hans";

        var shipped = Localization.SupportedLanguages.All
            .FirstOrDefault(c => c.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (shipped is not null) return shipped;

        var parts = trimmed.ToLowerInvariant().Split('-');
        for (var i = 1; i < parts.Length; i++)
            if (parts[i].Length == 4 && parts[i].All(char.IsAsciiLetter))
                parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];

        return string.Join('-', parts);
    }

    public static bool Same(string? a, string? b) =>
        string.Equals(a, b, StringComparison.Ordinal) ||
        string.Equals(Canonical(a), Canonical(b), StringComparison.Ordinal);

    public static string? Serialize(IReadOnlyList<string> codes) =>
        codes.Count == 1 && codes[0].Equals(Default, StringComparison.OrdinalIgnoreCase)
            ? null
            : string.Join(',', codes);

    public static bool Includes(IReadOnlyList<string> wanted, string? language) =>
        !string.IsNullOrWhiteSpace(language) && wanted.Any(w => LocalizedTitle.Matches(language, w));
}
