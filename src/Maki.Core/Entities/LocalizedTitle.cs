namespace Maki.Core.Entities;

public record LocalizedTitle(string Title, string? Language) {
    public static string? Pick(IEnumerable<LocalizedTitle> titles, IReadOnlyList<string> preferred) {
        var candidates = titles as IReadOnlyCollection<LocalizedTitle> ?? [.. titles];
        foreach (var want in preferred) {
            var hit = candidates.FirstOrDefault(t => Matches(t.Language, want));
            if (hit is not null) return hit.Title;
        }
        return null;
    }

    public static bool Matches(string? language, string? wanted) {
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(wanted)) return false;
        if (language.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
        if (wanted.IndexOf('-') >= 0 || language.Length <= wanted.Length || language[wanted.Length] != '-' ||
            !language.AsSpan(0, wanted.Length).Equals(wanted, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = language.AsSpan(wanted.Length + 1);
        var nextDash = rest.IndexOf('-');
        var firstSubtag = nextDash >= 0 ? rest[..nextDash] : rest;
        return firstSubtag.Length != 4;
    }

    public static IReadOnlyList<string> ParsePreference(string? setting) =>
        string.IsNullOrWhiteSpace(setting)
            ? []
            : [.. setting.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
