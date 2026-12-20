namespace Maki.Api.Services;

public static class RecommendationReasons {
    internal const int Window = 20;
    internal const int MaxPerWindow = 2;
    public static IReadOnlyList<MangaBakaRecommendation> Balance(IReadOnlyList<MangaBakaRecommendation> ranked) {
        if (ranked.Count < 2) return ranked;
        var named = new string?[ranked.Count];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var balanced = new List<MangaBakaRecommendation>(ranked.Count);
        for (var i = 0; i < ranked.Count; i++) {
            if (i >= Window && named[i - Window] is { } leaving) counts[leaving]--;
            var pick = ranked[i];
            var (feel, seeds) = Candidates(pick);
            if (seeds is null) {
                balanced.Add(pick);
                continue;
            }
            var chosen = seeds.FirstOrDefault(s => counts.GetValueOrDefault(Key(s)) < MaxPerWindow) ?? seeds[0];
            var key = Key(chosen);
            named[i] = key;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            balanced.Add(
                feel ? pick with { BecauseOfTitle = chosen.Title, BecauseOfId = chosen.Id, BecauseOfThumbUrl = chosen.ThumbUrl } : pick with { CoReadWithTitle = chosen.Title, CoReadWithId = chosen.Id, CoReadWithThumbUrl = chosen.ThumbUrl });
        }
        return balanced;
    }

    public static IReadOnlyList<RankedRecommendationPick> BalanceSlice(IReadOnlyList<RankedRecommendationPick> ranked, int skip, int take) {
        if (take <= 0 || skip >= ranked.Count) return [];
        var start = Math.Max(0, skip);
        var end = Math.Min(ranked.Count, start + take);
        if (end <= 1) return start < end ? [ranked[start]] : [];
        var named = new long?[end];
        var counts = new Dictionary<long, int>();
        var slice = new List<RankedRecommendationPick>(end - start);
        for (var i = 0; i < end; i++) {
            if (i >= Window && named[i - Window] is { } leaving) counts[leaving]--;
            var pick = ranked[i];
            var (feel, seeds) = CompactCandidates(pick);
            if (seeds is null) {
                if (i >= start) slice.Add(pick);
                continue;
            }
            var chosen = seeds[0];
            for (var s = 0; s < seeds.Count; s++)
                if (counts.GetValueOrDefault(seeds[s]) < MaxPerWindow) {
                    chosen = seeds[s];
                    break;
                }
            named[i] = chosen;
            counts[chosen] = counts.GetValueOrDefault(chosen) + 1;
            if (i >= start)
                slice.Add(feel ? pick with { BalancedFeelSeedId = chosen } : pick with { BalancedCoReadSeedId = chosen });
        }
        return slice;
    }

    private static (bool Feel, IReadOnlyList<long>? Seeds) CompactCandidates(RankedRecommendationPick pick) {
        if (pick.FeelSeedIds is { Count: > 0 } feel) return (true, feel);
        if (pick.AuthorMatch) return (false, null);
        return pick.CoRead && pick.CoReadSeedIds is { Count: > 0 } coRead ? (false, coRead) : (false, null);
    }

    private static (bool Feel, IReadOnlyList<ReasonSeed>? Seeds) Candidates(MangaBakaRecommendation pick) {
        if (pick.RelationKind is not null && pick.RelatedToTitle is not null) return (false, null);
        if (pick.BecauseOfTitle is not null) return (true, pick.FeelSeeds is { Count: > 0 } feel ? feel : null);
        if (pick.AuthorMatch) return (false, null);
        return pick.CoRead && pick.CoReadWithTitle is not null && pick.CoReadSeeds is { Count: > 0 } coRead
            ? (false, coRead)
            : (false, null);
    }

    private static string Key(ReasonSeed seed) => seed.Id ?? $"t:{seed.Title}";
}
