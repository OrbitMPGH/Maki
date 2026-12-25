using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;

namespace Maki.Metadata.Ease;

/// <summary>What a scoring pass learned about the shelf, for the caller that weighs the channel.</summary>
internal sealed class EaseShelf
{
    /// <summary>
    /// Whether the factor model took part: the table has one, and knows
    /// <see cref="EaseTuning.FullCoverage"/> of the shelf and <see cref="EaseTuning.MinSeeds"/> titles on it.
    /// </summary>
    public bool UsesFactors { get; set; }

    /// <summary>
    /// The share of the shelf, by seed weight, that what scored it knows: seeds with weights, and where
    /// <see cref="UsesFactors"/> is true also seeds with only a vector.
    /// </summary>
    public double Covered { get; set; }
}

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
    /// <paramref name="isEligible"/> is asked from several threads at once.
    /// </summary>
    internal static PagedScoreBuffer ScorePaged(
        EaseTable table,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning tuning,
        Func<long, bool>? isEligible = null,
        Embedding.ChannelNormAudit.RawMax? rawMax = null,
        CancellationToken ct = default,
        EaseShelf? shelf = null)
    {
        if (seedIds.Count == 0 || table.ItemCount == 0)
        {
            return PagedScoreBuffer.Empty;
        }

        var scores = PagedScoreBuffer.Rent(table.ItemCount);
        try
        {
            var seeds = new HashSet<long>(seedIds);
            var mixes = Mixes(table, tuning);
            double total = 0, weighted = 0, vectorsOnly = 0;
            var known = 0;
            foreach (var seedId in seeds)
            {
                ct.ThrowIfCancellationRequested();
                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (!(seedWeight > 0))
                {
                    continue;
                }

                total += seedWeight;
                if (!table.TryGetSeed(seedId, out var seed))
                {
                    if (mixes && table.TryGetItem(seedId, out var item) && table.Factors!.TryGetRow(item, out _))
                    {
                        vectorsOnly += seedWeight;
                        known++;
                    }

                    continue;
                }

                weighted += seedWeight;
                known++;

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
            var mixed = mixes
                && known >= tuning.MinSeeds
                && weighted + vectorsOnly >= tuning.FullCoverage * total
                && MixFactors(table, table.Factors!, scores, seeds, seedWeights, tuning, isEligible, ref eligible, ct);
            if (shelf is not null)
            {
                shelf.UsesFactors = mixed;
                shelf.Covered = total > 0 ? (mixed ? weighted + vectorsOnly : weighted) / total : 0;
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

    /// <summary>
    /// Runs <paramref name="work"/> on every range of <paramref name="count"/>, some at a time. A range
    /// starts on a multiple of 64, so two of them never write the same word of a bit set.
    /// </summary>
    private static void InBlocks(int count, CancellationToken ct, Action<int, int> work) =>
        Parallel.For(0, (count + BlockSize - 1) / BlockSize, new ParallelOptions { CancellationToken = ct },
            block => work(block * BlockSize, Math.Min((block + 1) * BlockSize, count)));

    private const int BlockSize = 4096;

    private static bool Has(ulong[] bits, int item) => (bits[item >> 6] & (1UL << (item & 63))) != 0;

    /// <summary>
    /// Turns the weight sums in <paramref name="scores"/> into
    /// <c>(1 - share) · weights / unit + share · factors / unit</c>, each half's unit being the mean of
    /// its best <see cref="EaseTuning.FactorNormTitles"/> titles that may be shown. Every title with a
    /// factor is scored, not only the ones a seed's weights reach, and a title in no weight row takes
    /// <see cref="EaseTuning.FactorStandIn"/> of its factor score as its weight half. Leaves the sums as
    /// they are, and returns false, when no seed has a factor or the factors point at nothing that may
    /// be shown.
    /// </summary>
    private static bool MixFactors(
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
            return false;
        }

        var seedBits = new ulong[(table.ItemCount + 63) >> 6];
        foreach (var id in seeds)
        {
            if (table.TryGetItem(id, out var item))
            {
                seedBits[item >> 6] |= 1UL << (item & 63);
            }
        }

        var bits = new ulong[seedBits.Length];
        var shown = 0;
        InBlocks(table.ItemCount, ct, (first, end) =>
        {
            var found = 0;
            for (var item = first; item < end; item++)
            {
                if (!Has(seedBits, item) && (isEligible is null || isEligible(table.ItemIdAt(item))))
                {
                    bits[item >> 6] |= 1UL << (item & 63);
                    found++;
                }
            }

            Interlocked.Add(ref shown, found);
        });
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
        var vector = shelf.ToArray();
        InBlocks(factors.Count, ct, (first, end) => factors.Score(vector, first, denseBuffer.AsSpan<float>(factors.Count)[first..end]));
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
            return false;
        }

        // The weight scores that may be shown, best first: the values the mixed order takes below.
        using var spreadBuffer = tuning.FactorFit && weightUnit > 0
            ? NativeBuffer.Alloc((long)scores.TouchedCount * sizeof(double))
            : null;
        var spread = spreadBuffer is null ? [] : spreadBuffer.AsSpan<double>(scores.TouchedCount);
        if (spreadBuffer is not null)
        {
            var positive = 0;
            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var item = scores.TouchedAt(i);
                if (Has(bits, item) && scores.Get(item) is > 0 and var value)
                {
                    spread[positive++] = value;
                }
            }

            spread = spread[..positive];
            spread.Sort();
            spread.Reverse();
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
            if (!Has(seedBits, item))
            {
                scores.Add(item, dense[row] * (table.IsWeighted(item) ? factorScale : standIn));
            }
        }

        if (spread.Length > 0)
        {
            Spread(scores, spread, bits, table.ItemCount);
        }

        return true;
    }

    /// <summary>
    /// Keeps the mixed order and gives it the spread of the weight scores. The mix is flat (hundreds of
    /// titles near the best one, where the weights leave a dozen), and the blend's weight for this
    /// channel, the injection floor and the ranker were all set on the steeper scores. The best title
    /// takes the best weight score, the second the second, and so on. Titles past the last weight score
    /// keep their mixed score, scaled to carry on from there, so none of them tie.
    /// </summary>
    private static void Spread(PagedScoreBuffer scores, ReadOnlySpan<double> values, ulong[] shown, int itemCount)
    {
        using var buffer = NativeBuffer.Alloc((long)itemCount * sizeof(ulong));
        var order = buffer.AsSpan<ulong>(itemCount);
        var count = 0;
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var item = scores.TouchedAt(i);
            if (Has(shown, item) && (float)scores.Get(item) is > 0 and var value)
            {
                // Sorts by falling score, then by item, so equal scores always land the same way.
                order[count++] = ((ulong)(uint.MaxValue - BitConverter.SingleToUInt32Bits(value)) << 32) | (uint)item;
            }
        }

        if (count == 0)
        {
            return;
        }

        order = order[..count];
        var fitted = Math.Min(count, values.Length);
        order[..MoveBestFirst(order, fitted)].Sort();
        // On the mixed scale, so titles left out here (seeds, titles that may not be shown) stay comparable.
        var scale = scores.Get((int)(uint)order[0]) / values[0];
        var tail = values[fitted - 1] * scale / scores.Get((int)(uint)order[fitted - 1]);
        for (var i = 0; i < count; i++)
        {
            var item = (int)(uint)order[i];
            scores.Set(item, i < fitted ? values[i] * scale : scores.Get(item) * tail);
        }
    }

    /// <summary>
    /// Moves the smallest <paramref name="wanted"/> keys to the front, with some others and in no
    /// order, so the long tail need not be sorted. Returns how many now lead.
    /// </summary>
    private static int MoveBestFirst(Span<ulong> keys, int wanted)
    {
        const int shift = 52;
        Span<int> buckets = stackalloc int[1 << (64 - shift)];
        buckets.Clear();
        foreach (var key in keys)
        {
            buckets[(int)(key >> shift)]++;
        }

        var last = 0;
        for (var seen = buckets[0]; seen < wanted; seen += buckets[last])
        {
            last++;
        }

        var lead = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            if ((int)(keys[i] >> shift) <= last)
            {
                (keys[lead], keys[i]) = (keys[i], keys[lead]);
                lead++;
            }
        }

        return lead;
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
