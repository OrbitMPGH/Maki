using Maki.Metadata.Catalogue;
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
        if (Mixes(table, tuning))
        {
            using var paged = ScorePaged(table, seedIds, seedWeights, tuning);
            var mixed = new Dictionary<long, double>(paged.TouchedCount);
            for (var i = 0; i < paged.TouchedCount; i++)
            {
                mixed[table.ItemIdAt(paged.TouchedAt(i))] = paged.Get(paged.TouchedAt(i));
            }

            return mixed;
        }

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
        Embedding.ChannelNormAudit.RawMax? rawMax = null,
        CancellationToken ct = default)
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
                ct.ThrowIfCancellationRequested();
                if (!table.TryGetSeed(seedId, out var seed))
                {
                    continue;
                }

                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (!(seedWeight > 0))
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

            // One bit an item, filled by the mix so eligibility is asked once a title.
            ulong[]? eligible = null;
            if (Mixes(table, tuning))
            {
                MixFactors(table, table.Factors!, scores, seeds, seedWeights, tuning, isEligible, ref eligible, ct);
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

                if (eligible is not null ? !Has(eligible, item) : isEligible is not null && !isEligible(id))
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
                if (eligible is not null && tuning.FactorPower != 1)
                {
                    scaled = Math.CopySign(Math.Pow(Math.Abs(scaled), tuning.FactorPower), scaled);
                }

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

    /// <summary>Whether the factor model has a say: the file carries one and its share is above 0.</summary>
    private static bool Mixes(EaseTable table, EaseTuning tuning) => tuning.FactorShare > 0 && table.Factors is not null;

    private static bool Has(ulong[] bits, int item) => (bits[item >> 6] & (1UL << (item & 63))) != 0;

    /// <summary>
    /// Turns the weight sums in <paramref name="scores"/> into
    /// <c>(1 - share) · weights / unit + share · factors / unit</c>, each half's unit being the mean of
    /// its best <see cref="EaseTuning.FactorNormTitles"/> titles that may be shown. Every title with a
    /// factor is scored, not only the ones a seed's weights reach, and a title in no weight row takes
    /// <see cref="EaseTuning.FactorStandIn"/> of its factor score as its weight half. Leaves the sums as they are when no
    /// seed has a factor or the factors point at nothing that may be shown.
    /// </summary>
    private static void MixFactors(
        EaseTable table,
        EaseFactors factors,
        PagedScoreBuffer scores,
        HashSet<long> seeds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning tuning,
        Func<long, bool>? isEligible,
        ref ulong[]? eligible,
        CancellationToken ct)
    {
        IEnumerable<(int Row, double Weight)> Rows()
        {
            foreach (var id in seeds)
            {
                if (table.TryGetItem(id, out var item) && factors.TryGetRow(item, out var row))
                {
                    yield return (row, seedWeights is not null && seedWeights.TryGetValue(id, out var w) ? w : 1.0);
                }
            }
        }

        Span<float> shelf = stackalloc float[factors.Dimensions];
        if (!factors.TryFold(Rows(), shelf, ct))
        {
            return;
        }

        var bits = new ulong[(table.ItemCount + 63) >> 6];
        var shown = 0;
        for (var item = 0; item < table.ItemCount; item++)
        {
            var id = table.ItemIdAt(item);
            if (!seeds.Contains(id) && (isEligible is null || isEligible(id)))
            {
                bits[item >> 6] |= 1UL << (item & 63);
                shown++;
            }
        }

        ct.ThrowIfCancellationRequested();
        var titles = Math.Min(shown, Math.Max(1, tuning.FactorNormTitles));
        var best = new TopRowHeap<double>(titles);
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var item = scores.TouchedAt(i);
            if (Has(bits, item))
            {
                best.Offer(scores.Get(item), item);
            }
        }

        var weightUnit = Unit(best, titles);
        // Native rather than pooled: two paged buffers of 40,000 titles outgrow the page pool.
        using var denseBuffer = NativeBuffer.Alloc((long)factors.Count * sizeof(float));
        var dense = denseBuffer.AsSpan<float>(factors.Count);
        factors.Score(shelf, dense);
        for (var row = 0; row < dense.Length; row++)
        {
            if (!tuning.KeepNegative)
            {
                dense[row] = Math.Max(0f, dense[row]);
            }

            var item = factors.ItemAt(row);
            if (Has(bits, item))
            {
                best.Offer(dense[row], item);
            }
        }

        var factorUnit = Unit(best, titles);
        if (!(factorUnit > 0))
        {
            return;
        }

        var plain = tuning.FactorFit && weightUnit > 0 ? new List<double>() : null;
        if (plain is not null)
        {
            for (var item = 0; item < table.ItemCount; item++)
            {
                if (Has(bits, item))
                {
                    plain.Add(scores.Get(item));
                }
            }

            plain.Sort((a, b) => b.CompareTo(a));
        }

        eligible = bits;
        var share = Math.Min(1, tuning.FactorShare);
        var weightScale = weightUnit > 0 ? (1 - share) / weightUnit : 0;
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var item = scores.TouchedAt(i);
            scores.Set(item, scores.Get(item) * weightScale);
        }

        var factorScale = share / factorUnit;
        // With no weight score anywhere the factors already speak for every title alike.
        var standIn = weightUnit > 0 ? factorScale + ((1 - share) * tuning.FactorStandIn / factorUnit) : factorScale;
        for (var row = 0; row < factors.Count; row++)
        {
            var item = factors.ItemAt(row);
            var id = table.ItemIdAt(item);
            if (!seeds.Contains(id))
            {
                var weighted = table.IsTarget(item) || table.TryGetSeed(id, out _);
                scores.Add(item, dense[row] * (weighted ? factorScale : standIn));
            }
        }

        if (plain is not null)
        {
            var order = new List<int>();
            for (var item = 0; item < table.ItemCount; item++)
            {
                if (Has(bits, item))
                {
                    order.Add(item);
                }
            }

            order.Sort((a, b) => scores.Get(b) != scores.Get(a) ? scores.Get(b).CompareTo(scores.Get(a)) : a.CompareTo(b));
            var fitted = order.Select((item, i) => (item, plain[i])).ToList();
            foreach (var (item, value) in fitted)
            {
                scores.Set(item, value);
            }
        }
    }

    /// <summary>The mean of the best <paramref name="titles"/> scores, a title nothing scored counting 0. Empties the heap.</summary>
    private static double Unit(TopRowHeap<double> best, int titles)
    {
        var sum = 0.0;
        foreach (var (_, score) in best.DrainPairsDescending())
        {
            sum += Math.Max(0, score);
        }

        return titles > 0 ? sum / titles : 0;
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
