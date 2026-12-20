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
        if (Blank(language) || Blank(wanted)) return false;
        if (language.Equals(wanted, OrdinalIgnoreCase)) return true;
        if (wanted.IndexOf('-') >= 0 || language.Length <= wanted.Length || language[wanted.Length] != '-' ||
            !language.AsSpan(0, wanted.Length).Equals(wanted, OrdinalIgnoreCase))
            return false;
        var rest = language.AsSpan(wanted.Length + 1);
        var nextDash = rest.IndexOf('-');
        var firstSubtag = nextDash >= 0 ? rest[..nextDash] : rest;
        return firstSubtag.Length != 4;
    }

    public static IReadOnlyList<string> ParsePreference(string? setting) =>
        Blank(setting)
            ? []
            : [.. setting.Split(',', RemoveEmptyEntries | TrimEntries)];
}
