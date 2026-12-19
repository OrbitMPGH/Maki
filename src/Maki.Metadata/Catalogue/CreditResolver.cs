namespace Maki.Metadata.Catalogue;

public sealed record ResolvedCredit(string Name, IReadOnlyList<string> Roles, int WorkCount);

public sealed record CreditResolution(
    long[]? SeriesIds, IReadOnlyList<ResolvedCredit> Credits, string ExtraFreeText = "")
{
    public static readonly CreditResolution None = new(null, []);
    public bool Restricts => SeriesIds is not null;
    public bool Impossible => SeriesIds is { Length: 0 };
}

public static class CreditResolver
{
    public static CreditResolution Resolve(CatalogueQuery query, CreditIndex index, CatalogueOptions options)
    {
        if (!query.HasCredits || index.IsEmpty) return CreditResolution.None;
        var credits = new List<ResolvedCredit>(query.Credits.Count);
        var leftover = new List<string>();
        List<long>? intersection = null;

        foreach (var group in query.Credits.GroupBy(c => c.Roles))
        {
            var union = new HashSet<long>();
            var resolvedAny = false;
            var firstNameId = -1;

            foreach (var term in group)
            {
                if (!TryResolveTerm(index, term, group.Key, options, out var nameId, leftover)) continue;
                resolvedAny = true;
                if (firstNameId < 0) firstNameId = nameId;

                credits.Add(new ResolvedCredit(
                    index.NameAt(nameId), index.RoleLabelsAt(nameId), index.WorkCountOf(nameId, group.Key)));
                union.UnionWith(index.WorksOf(nameId, group.Key));
            }

            if (!resolvedAny) return new CreditResolution([], credits, string.Join(' ', leftover));
            if (intersection is null)
            {
                // Keep the first group's order, which is popularity, so a truncated set keeps the
                // works anyone has heard of.
                intersection = [.. Order(index, firstNameId, group.Key, union)];
            }
            else
            {
                intersection.RemoveAll(id => !union.Contains(id));
            }

            if (intersection.Count == 0) return new CreditResolution([], credits, string.Join(' ', leftover));
        }

        if (intersection is null) return CreditResolution.None;
        var capped = intersection.Count > options.CreditSqlIdCap
            ? intersection.Take(options.CreditSqlIdCap)
            : intersection;

        return new CreditResolution([.. capped], credits, string.Join(' ', leftover));
    }

    private static bool TryResolveTerm(
        CreditIndex index, CreditTerm term, CreditRole roles, CatalogueOptions options,
        out int nameId, List<string> leftover)
    {
        if (index.TryResolveFuzzy(term.Name, roles, options.CreditResolveMaxDistance, out nameId)) return true;
        var tokens = CatalogueText.Tokenize(term.Name);
        if (tokens.Length > 1 &&
            index.TryMatchLongestRun(tokens, roles, minRunChars: 2, minRunTokens: 1, out var match, out var start, out var length))
        {
            nameId = match.NameId;
            for (var i = 0; i < tokens.Length; i++)
            {
                if (i < start || i >= start + length) leftover.Add(tokens[i]);
            }

            return true;
        }

        return false;
    }

    private static IEnumerable<long> Order(CreditIndex index, int nameId, CreditRole roles, HashSet<long> union)
    {
        var ordered = new List<long>(union.Count);
        var seen = new HashSet<long>(union.Count);
        foreach (var id in index.WorksOf(nameId, roles))
        {
            if (union.Contains(id) && seen.Add(id)) ordered.Add(id);
        }

        foreach (var id in union)
        {
            if (seen.Add(id)) ordered.Add(id);
        }

        return ordered;
    }
}
