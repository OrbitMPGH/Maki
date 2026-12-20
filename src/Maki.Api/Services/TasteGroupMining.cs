namespace Maki.Api.Services;

public static class TasteGroupMining {
    public const int MinPoints = 8;
    public const int MinMembers = 3;
    public const int MaxGroups = 12;
    const double MaxShare = 0.45;
    internal const double MinSingleSpecificity = 2.0;
    internal static readonly double MaxSpecificity = Log(1 / 0.005);
    const int MaxFacetsPerWork = 12;
    const double PairMinorWeight = 0.5;
    const double MaxOverlap = 0.6;
    const bool PairsNeedAnUnselectedHalf = true;
    const int MaxGroupsPerFacet = 2;
    const int SelectionPool = 800;
    public readonly record struct Facet(int Key, double Specificity);
    public sealed record Group(IReadOnlyList<int> Keys, IReadOnlyList<int> Members, double Score);
    public static IReadOnlyList<Group> Mine(IReadOnlyList<IReadOnlyList<Facet>> works, int maxGroups = MaxGroups) {
        if (works.Count < MinPoints) return [];
        Dictionary<int, double> specificity = [];
        var singles = new Dictionary<int, List<int>>();
        for (var i = 0; i < works.Count; i++)
            foreach (var facet in works[i].DistinctBy(f => f.Key)) {
                specificity[facet.Key] = Min(facet.Specificity, MaxSpecificity);
                if (!singles.TryGetValue(facet.Key, out var members)) singles[facet.Key] = members = [];
                members.Add(i);
            }

        var frequent = singles.Where(kv => kv.Value.Count >= MinMembers).ToDictionary(kv => kv.Key, kv => kv.Value);
        var ceiling = works.Count * MaxShare;
        List<Group> candidates = [];
        foreach (var (key, members) in frequent) {
            if (members.Count > ceiling || specificity[key] < MinSingleSpecificity) continue;
            candidates.Add(new Group([key], members, Score(members.Count, specificity[key])));
        }
        foreach (var (pair, members) in Pairs(works, frequent, specificity)) {
            var (a, b) = pair;
            if (members.Count > ceiling) continue;
            candidates.Add(
        new Group(
                [a, b], members,
                Score(members.Count, PairSpecificity(specificity[a], specificity[b], members.Count, Min(frequent[a].Count, frequent[b].Count)))));
        }
        return Select(candidates, maxGroups);
    }

    static Dictionary<(int, int), List<int>> Pairs(IReadOnlyList<IReadOnlyList<Facet>> works, Dictionary<int, List<int>> frequent, Dictionary<int, double> specificity) {
        var pairs = new Dictionary<(int, int), List<int>>();
        for (var i = 0; i < works.Count; i++) {
            var keys = works[i].Select(f => f.Key).Distinct().Where(frequent.ContainsKey).OrderByDescending(k => specificity[k])
                .ThenBy(k => k)
                .Take(MaxFacetsPerWork)
                .Order()
                .ToList();
            for (var a = 0; a < keys.Count; a++)
                for (var b = a + 1; b < keys.Count; b++) {
                    var key = (keys[a], keys[b]);
                    if (!pairs.TryGetValue(key, out var members)) pairs[key] = members = [];
                    members.Add(i);
                }
        }
        return pairs.Where(kv => kv.Value.Count >= MinMembers).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    static List<Group> Select(List<Group> candidates, int maxGroups) {
        List<Group> selected = [];
        Dictionary<int, int> facetUses = [];
        HashSet<int> namedAlone = [];
        foreach (var candidate in candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Members.Count).ThenBy(c => c.Keys.Count)
                     .ThenBy(c => c.Keys[0])
                     .ThenBy(c => c.Keys[^1])
                     .Take(SelectionPool)) {
            if (candidate.Keys.Any(k => facetUses.GetValueOrDefault(k) >= MaxGroupsPerFacet)) continue;
            if (PairsNeedAnUnselectedHalf && candidate.Keys.Count > 1 && candidate.Keys.All(namedAlone.Contains)) continue;
            if (selected.Any(s => Jaccard(s.Members, candidate.Members) > MaxOverlap)) continue;
            selected.Add(candidate);
            foreach (var key in candidate.Keys) facetUses[key] = facetUses.GetValueOrDefault(key) + 1;
            if (candidate.Keys.Count == 1) namedAlone.Add(candidate.Keys[0]);
            if (selected.Count == maxGroups) break;
        }
        return selected;
    }

    static double PairSpecificity(double a, double b, int members, int narrowest) {
        var narrowing = narrowest <= 0 ? 0 : 1 - ((double)members / narrowest);
        return Max(a, b) + (PairMinorWeight * Min(a, b) * narrowing);
    }

    static double Score(int members, double specificity) => Sqrt(members) * specificity;
    static double Jaccard(IReadOnlyList<int> a, IReadOnlyList<int> b) {
        int i = 0, j = 0, both = 0;
        while (i < a.Count && j < b.Count)
            if (a[i] == b[j]) {
                both++;
                i++;
                j++;
            } else if (a[i] < b[j]) i++;
            else j++;
        return both == 0 ? 0 : (double)both / (a.Count + b.Count - both);
    }
}
