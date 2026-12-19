using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Catalogue;

public static class CreditFilter
{
    public static RecommendationFilters Resolve(RecommendationFilters filters, CreditIndex? index, int maxDistance)
    {
        if (filters.Credits is not { Count: > 0 } credits)
        {
            return filters.CreditIds is null ? filters : filters with { CreditIds = null };
        }

        return filters with { CreditIds = WorksOf(credits, index, maxDistance) };
    }

    private static long[] WorksOf(
        IReadOnlyList<Maki.Core.Recommendations.CatalogueCredit> credits, CreditIndex? index, int maxDistance)
    {
        if (index is null || index.IsEmpty) return [];
        var seen = new HashSet<long>();
        var works = new List<long>();
        foreach (var credit in credits)
        {
            var role = CreditIndex.ParseRole(credit.Role);
            if (!index.TryResolveFuzzy(credit.Name, role, maxDistance, out var nameId)) continue;
            foreach (var id in index.WorksOf(nameId, role))
            {
                if (seen.Add(id)) works.Add(id);
            }
        }

        return [.. works];
    }
}
