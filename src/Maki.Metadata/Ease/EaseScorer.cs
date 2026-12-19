using Maki.Metadata.Embedding;

namespace Maki.Metadata.Ease;

public static class EaseScorer
{
    public static Dictionary<long, double> Score(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning tuning)
    {
        var scores = new Dictionary<long, double>();
        var seeds = new HashSet<long>(seedIds);
        foreach (var seedId in seeds)
        {
            if (!table.TryGetSeed(seedId, out var seed)) continue;
            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0) continue;
            var targets = table.TargetsAt(seed);
            var weights = table.WeightsAt(seed);
            for (var i = 0; i < targets.Length; i++)
            {
                if (weights[i] < 0 && !tuning.KeepNegative) continue;
                var target = targets[i];
                if (seeds.Contains(target)) continue;
                scores[target] = scores.GetValueOrDefault(target) + (seedWeight * weights[i]);
            }
        }

        var max = 0.0;
        foreach (var value in scores.Values) max = Math.Max(max, value);

        if (max <= 0) return [];
        foreach (var id in scores.Keys.ToArray()) scores[id] = Math.Max(-1, scores[id] / max);

        return scores;
    }

    internal static PagedScoreBuffer ScorePaged(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning tuning)
    {
        if (seedIds.Count == 0 || table.ItemCount == 0) return PagedScoreBuffer.Empty;
        var scores = PagedScoreBuffer.Rent(table.ItemCount);
        try
        {
            var seeds = new HashSet<long>(seedIds);
            foreach (var seedId in seeds)
            {
                if (!table.TryGetSeed(seedId, out var seed)) continue;
                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (seedWeight <= 0) continue;
                var targets = table.TargetsAt(seed);
                var weights = table.WeightsAt(seed);
                for (var i = 0; i < targets.Length; i++)
                {
                    if (weights[i] < 0 && !tuning.KeepNegative) continue;
                    var itemIndex = targets.ItemIndexAt(i);
                    if (seeds.Contains(table.ItemIdAt(itemIndex))) continue;
                    scores.Add(itemIndex, seedWeight * weights[i]);
                }
            }

            if (scores.TouchedCount == 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            var max = 0.0;
            for (var i = 0; i < scores.TouchedCount; i++) max = Math.Max(max, scores.Get(scores.TouchedAt(i)));

            if (max <= 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var item = scores.TouchedAt(i);
                scores.Set(item, Math.Max(-1, scores.Get(item) / max));
            }

            return scores;
        }
        catch
        {
            scores.Dispose();
            throw;
        }
    }

    public static Dictionary<long, List<long>> SeedsFor(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlySet<long> candidates,
        double minShare = 0)
    {
        var found = new Dictionary<long, List<(long Seed, double Contribution)>>();
        if (candidates.Count == 0) return [];
        foreach (var seedId in new HashSet<long>(seedIds))
        {
            if (!table.TryGetSeed(seedId, out var seed)) continue;
            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0) continue;
            foreach (var candidate in candidates)
            {
                var weight = table.WeightOf(seed, candidate);
                if (weight <= 0 || candidate == seedId) continue;
                if (!found.TryGetValue(candidate, out var list)) found[candidate] = list = [];

                list.Add((seedId, seedWeight * weight));
            }
        }

        return found.ToDictionary(kv => kv.Key, kv => ReasonShare.Keep(kv.Value, minShare));
    }
}
