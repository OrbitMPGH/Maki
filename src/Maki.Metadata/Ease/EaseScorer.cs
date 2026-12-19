using Maki.Metadata.Embedding;

namespace Maki.Metadata.Ease;

/// <summary>
/// Turns a seed set into an EASE score per candidate. Pure arithmetic over <see cref="EaseTable"/>.
/// </summary>
public static class EaseScorer
{
    /// <summary>
    /// Per candidate <c>n</c>: <c>Σ_seeds seedWeight(s) · B[s, n]</c>, divided by the best
    /// candidate's sum so the top is 1. Negative sums stay negative, floored at -1, so the channel
    /// can push a row down as well as up.
    /// </summary>
    /// <param name="seedWeights">Per-seed weight; a seed absent from the map counts 1.0.</param>
    /// <returns>
    /// Candidate id to score. Empty when no seed is in the table or no candidate sums above zero.
    /// Seeds are never candidates.
    /// </returns>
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
            if (!table.TryGetSeed(seedId, out var seed))
            {
                continue;
            }

            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0)
            {
                continue;
            }

            var targets = table.TargetsAt(seed);
            var weights = table.WeightsAt(seed);
            for (var i = 0; i < targets.Length; i++)
            {
                if (weights[i] < 0 && !tuning.KeepNegative)
                {
                    continue;
                }

                var target = targets[i];
                if (seeds.Contains(target))
                {
                    continue;
                }

                scores[target] = scores.GetValueOrDefault(target) + (seedWeight * weights[i]);
            }
        }

        var max = 0.0;
        foreach (var value in scores.Values)
        {
            max = Math.Max(max, value);
        }

        if (max <= 0)
        {
            return [];
        }

        foreach (var id in scores.Keys.ToArray())
        {
            scores[id] = Math.Max(-1, scores[id] / max);
        }

        return scores;
    }

    /// <summary>
    /// SOH-paged counterpart of <see cref="Score"/> indexed by <paramref name="table"/> item index,
    /// avoiding LOH dictionary allocations on concurrent recommendation scans.
    /// </summary>
    internal static PagedScoreBuffer ScorePaged(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning tuning,
        Func<long, bool>? isEligible = null,
        Embedding.ChannelNormAudit.RawMax? rawMax = null)
    {
        if (seedIds.Count == 0 || table.ItemCount == 0)
        {
            return PagedScoreBuffer.Empty;
        }

        var scores = PagedScoreBuffer.Rent(table.ItemCount);
        try
        {
            var seeds = new HashSet<long>(seedIds);
            foreach (var seedId in seeds)
            {
                if (!table.TryGetSeed(seedId, out var seed))
                {
                    continue;
                }

                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (seedWeight <= 0)
                {
                    continue;
                }

                var targets = table.TargetsAt(seed);
                var weights = table.WeightsAt(seed);
                for (var i = 0; i < targets.Length; i++)
                {
                    if (weights[i] < 0 && !tuning.KeepNegative)
                    {
                        continue;
                    }

                    var itemIndex = targets.ItemIndexAt(i);
                    if (seeds.Contains(table.ItemIdAt(itemIndex)))
                    {
                        continue;
                    }

                    scores.Add(itemIndex, seedWeight * weights[i]);
                }
            }

            if (scores.TouchedCount == 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            var max = 0.0;
            var globalMax = 0.0;
            var globalMaxId = -1L;
            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var item = scores.TouchedAt(i);
                var value = scores.Get(item);
                var id = table.ItemIdAt(item);
                if (rawMax is not null && value > globalMax)
                {
                    globalMax = value;
                    globalMaxId = id;
                }

                if (isEligible is not null && !isEligible(id))
                {
                    continue;
                }

                if (value > max)
                {
                    max = value;
                }
            }

            if (rawMax is not null)
            {
                rawMax.GlobalMax = globalMax;
                rawMax.GlobalMaxId = globalMaxId;
                rawMax.EligibleMax = max;
                rawMax.Divisor = max;
            }

            if (max <= 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var item = scores.TouchedAt(i);
                var scaled = scores.Get(item) / max;
                scores.Set(item, isEligible is not null ? Math.Clamp(scaled, -1.0, 1.0) : Math.Max(-1, scaled));
            }

            return scores;
        }
        catch
        {
            scores.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The seeds that pushed each of <paramref name="candidates"/> up, strongest weighted
    /// contribution first. Only positive contributions count: a seed that weighs a pick down is not
    /// a reason for it. For the handful of picks a page returns, so a card can name a seed.
    /// </summary>
    public static Dictionary<long, List<long>> SeedsFor(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlySet<long> candidates,
        double minShare = 0)
    {
        var found = new Dictionary<long, List<(long Seed, double Contribution)>>();
        if (candidates.Count == 0)
        {
            return [];
        }

        foreach (var seedId in new HashSet<long>(seedIds))
        {
            if (!table.TryGetSeed(seedId, out var seed))
            {
                continue;
            }

            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                var weight = table.WeightOf(seed, candidate);
                if (weight <= 0 || candidate == seedId)
                {
                    continue;
                }

                if (!found.TryGetValue(candidate, out var list))
                {
                    found[candidate] = list = [];
                }

                list.Add((seedId, seedWeight * weight));
            }
        }

        return found.ToDictionary(kv => kv.Key, kv => ReasonShare.Keep(kv.Value, minShare));
    }
}
