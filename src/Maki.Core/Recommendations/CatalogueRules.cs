namespace Maki.Core.Recommendations;

public record CatalogueTerm(string Kind, string Name, bool Subtags = false, bool Central = false, string? Level = null);
public record CatalogueRule(string Mode, IReadOnlyList<CatalogueTerm> Terms);

public static class CatalogueRules {
    public const string Genre = "genre";
    public const string Tag = "tag";
    public const string All = "all";
    public const string Any = "any";
    public const string None = "none";
    public const string Defining = "defining";
    public const string Core = "core";
    private const int MaxRules = 20;
    private const int MaxTerms = 60;
    public static IReadOnlyList<CatalogueRule>? Normalize(IReadOnlyList<CatalogueRule>? rules) {
        if (rules is null) return null;
        var kept = new List<CatalogueRule>();
        foreach (var rule in rules) {
            var mode = rule?.Mode?.ToLowerInvariant();
            if (mode is not (All or Any or None)) continue;
            var terms = NormalizeTerms(rule!.Terms);
            if (terms is not null) kept.Add(new CatalogueRule(mode, terms));
            if (kept.Count == MaxRules) break;
        }
        return kept.Count == 0 ? null : kept;
    }

    public static IReadOnlyList<CatalogueTerm>? NormalizeTerms(IReadOnlyList<CatalogueTerm>? terms) {
        if (terms is null) return null;
        var kept = new List<CatalogueTerm>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in terms) {
            var kind = term?.Kind?.ToLowerInvariant();
            if (kind is not (Genre or Tag) || string.IsNullOrWhiteSpace(term!.Name)) continue;
            var name = term.Name.Trim();
            if (!seen.Add($"{kind}:{name}")) continue;
            var level = LevelOf(term);
            kept.Add(
                kind == Genre ? new CatalogueTerm(kind, name) : new CatalogueTerm(kind, name, term.Subtags, level is not null, level));
            if (kept.Count == MaxTerms) break;
        }
        return kept.Count == 0 ? null : kept;
    }

    public static string? LevelOf(CatalogueTerm term) =>
        term.Level?.ToLowerInvariant() switch {
            Core => Core,
            Defining => Defining,
            _ => term.Central ? Defining : null,
        };
    public static string Key(IReadOnlyList<CatalogueRule>? rules) =>
        rules is null ? string.Empty : string.Join('|', rules.Select(r => $"{r.Mode}:{TermsKey(r.Terms)}"));
    public static string TermsKey(IReadOnlyList<CatalogueTerm>? terms) =>
        terms is null
            ? string.Empty
            : string.Join(',', terms.Select(t => $"{t.Kind}/{KeyPart.Of(t.Name)}/{(t.Subtags ? 1 : 0)}{LevelKey(t)}"));
    private static int LevelKey(CatalogueTerm term) => LevelOf(term) switch {
        Core => 2,
        Defining => 1,
        _ => 0,
    };
}
