namespace Maki.Core.Recommendations;

public record CatalogueCredit(string Name, string? Role = null);

public static class CatalogueCredits {
    public const string Author = "author";
    public const string Artist = "artist";
    public const string Studio = "studio";
    private const int MaxCredits = 200;
    private const int MaxNameLength = 200;
    public static IReadOnlyList<CatalogueCredit>? Normalize(IReadOnlyList<CatalogueCredit>? credits) {
        if (credits is null) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<CatalogueCredit>();
        foreach (var credit in credits) {
            var name = credit?.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength) continue;
            var role = NormalizeRole(credit!.Role);
            if (seen.Add($"{role}/{name}")) kept.Add(new CatalogueCredit(name, role));
            if (kept.Count == MaxCredits) break;
        }
        return kept.Count == 0 ? null : kept;
    }

    public static string? NormalizeRole(string? role) =>
        role?.Trim().ToLowerInvariant() switch {
            Author => Author,
            Artist => Artist,
            Studio or "publisher" => Studio,
            _ => null,
        };
    public static string Key(IReadOnlyList<CatalogueCredit>? credits) =>
        credits is null
            ? string.Empty
            : string.Join(',', credits.Select(c => $"{c.Role}/{KeyPart.Of(c.Name.ToLowerInvariant())}"));
}
