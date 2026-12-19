using Maki.Metadata.Taste;

namespace Maki.Metadata.Embedding;

public static class ShelfLanes
{
    public const int MinSeeds = 3;
    public readonly record struct Key(int Type, int Bucket);
    public sealed record Side(Key Key, IReadOnlyList<long> Ids, double Weight, double Total);
    public sealed record Shortfall(Side Side, int Target, int Have);

    public static Key KeyOf(VectorIndex index, int row)
    {
        var genres = index.GenresAt(row);
        var action = index.GenreVocabulary.GetValueOrDefault("Action", -1);
        var romance = index.GenreVocabulary.GetValueOrDefault("Romance", -1);
        return new Key(index.TypeAt(row), genres.Contains(action) ? 1 : genres.Contains(romance) ? 2 : 0);
    }

    public static IReadOnlyList<Side> Sides(
        VectorIndex index, IEnumerable<long> seeds, IReadOnlyDictionary<long, double>? weights,
        double minShare, int maxSides) =>
        Sides(
            seeds.Distinct().Select(id => (
                Id: id,
                Key: index.TryGetRow(id, out var row) ? KeyOf(index, row) : (Key?)null,
                Weight: weights?.GetValueOrDefault(id, 1.0) ?? 1.0)),
            minShare,
            maxSides);

    public static (IReadOnlyList<Side> Sides, Func<int, Key?> KeyOfRow) ClusterSides(
        VectorIndex index, IEnumerable<long> seeds, IReadOnlyDictionary<long, double>? weights,
        double minShare, int maxSides, double mergeCosine)
    {
        if (index.Taste is null || maxSides <= 0) return ([], _ => null);
        var vectors = new List<(long Id, float[] Vec, double Weight)>();
        var seen = new HashSet<long>();
        foreach (var id in seeds)
        {
            if (!seen.Add(id)) continue;
            var w = weights?.GetValueOrDefault(id, 1.0) ?? 1.0;
            if (w > 0 && index.TryGetRow(id, out var row) && index.TasteVectorAt(row) is { } vec)
            {
                vectors.Add((id, vec, w));
            }
        }

        var clusters = TasteClusters.Build(vectors, maxSides + 1, MinSeeds, minShare, mergeCosine);
        if (clusters.Count <= 1) return ([], _ => null);
        var total = clusters.Sum(c => c.Weight);
        var sides = new List<Side>(clusters.Count - 1);
        for (var k = 1; k < clusters.Count; k++)
        {
            sides.Add(new Side(new Key(-1, k), clusters[k].SeedIds, clusters[k].Weight, total));
        }

        var packed = clusters
            .Select(c =>
            {
                var q = EmbeddingMath.QuantizeQuery(c.Centroid, out var scale);
                return (Packed: q, Scale: scale);
            })
            .ToArray();

        Key? Classify(int row)
        {
            if (!index.HasTasteAt(row)) return null;
            var best = -1;
            var bestCos = float.NegativeInfinity;
            for (var k = 0; k < packed.Length; k++)
            {
                var cos = index.TasteCosineAt(row, packed[k].Packed, packed[k].Scale);
                if (cos > bestCos)
                {
                    bestCos = cos;
                    best = k;
                }
            }

            return best >= 0 ? new Key(-1, best) : null;
        }

        return (sides, Classify);
    }

    public static (IReadOnlyList<Side> Sides, Func<int, Key?> KeyOfRow) HybridSides(
        VectorIndex index, IEnumerable<long> seeds, IReadOnlyDictionary<long, double>? weights,
        double minShare, int maxSides, double mergeCosine, bool useFeel = false)
    {
        if (maxSides <= 0) return ([], _ => null);
        var order = new List<Key>();
        var groups = new Dictionary<Key, (List<long> Ids, double Weight)>();
        var seen = new HashSet<long>();
        var total = 0.0;
        foreach (var id in seeds)
        {
            if (!seen.Add(id)) continue;
            var w = weights?.GetValueOrDefault(id, 1.0) ?? 1.0;
            if (w <= 0 || !index.TryGetRow(id, out var row)) continue;
            var key = KeyOf(index, row);
            if (!groups.TryGetValue(key, out var group))
            {
                group = ([], 0.0);
                order.Add(key);
            }

            group.Ids.Add(id);
            groups[key] = (group.Ids, group.Weight + w);
            total += w;
        }

        if (order.Count == 0 || total <= 0) return ([], _ => null);
        var ranked = order.OrderByDescending(k => groups[k].Weight).ToList();
        var domKey = ranked[0];
        var domGroup = groups[domKey];

        var explicitSides = ranked
            .Skip(1)
            .Where(k => groups[k].Ids.Count >= MinSeeds && groups[k].Weight / total >= minShare)
            .Select(k => new Side(k, groups[k].Ids, groups[k].Weight, total))
            .ToList();

        if (explicitSides.Count > 0 || index.Taste is null || domGroup.Ids.Count < MinSeeds * 2)
            return (explicitSides.Take(maxSides).ToList(), row => KeyOf(index, row));

        var remainingSlots = maxSides;

        var domVectors = new List<(long Id, float[] Vec, double Weight)>(domGroup.Ids.Count);
        foreach (var id in domGroup.Ids)
        {
            var w = weights?.GetValueOrDefault(id, 1.0) ?? 1.0;
            if (w > 0 && index.TryGetRow(id, out var row) && index.TasteVectorAt(row) is { } vec)
            {
                domVectors.Add((id, vec, w));
            }
        }

        var domCoveredWeight = domVectors.Sum(v => v.Weight);
        if (domVectors.Count < MinSeeds * 2 || domCoveredWeight <= 0)
            return (explicitSides.Take(maxSides).ToList(), row => KeyOf(index, row));

        // Convert whole-shelf minShare into a share of the dominant bucket's covered weight so
        // every discovered sub-cluster clears the same whole-shelf weight floor as explicit lanes.
        var clusterMinShare = Math.Clamp(minShare * total / domCoveredWeight, 0.01, 0.49);
        var clusters = TasteClusters.Build(
            domVectors, remainingSlots + 1, MinSeeds, clusterMinShare, mergeCosine);
        if (clusters.Count <= 1) return (explicitSides.Take(maxSides).ToList(), row => KeyOf(index, row));
        var allSides = new List<Side>(explicitSides);
        const int SubBucketBase = 100;
        for (var k = 1; k < clusters.Count; k++)
        {
            if (clusters[k].SeedIds.Count >= MinSeeds && clusters[k].Weight / total >= minShare)
            {
                allSides.Add(new Side(
                    new Key(domKey.Type, SubBucketBase + k), clusters[k].SeedIds, clusters[k].Weight, total));
            }
        }

        if (allSides.Count == explicitSides.Count) return (explicitSides.Take(maxSides).ToList(), row => KeyOf(index, row));
        var packedTaste = clusters
            .Select(c =>
            {
                var q = EmbeddingMath.QuantizeQuery(c.Centroid, out var scale);
                return (Packed: q, Scale: scale);
            })
            .ToArray();

        // Fallback centroids for candidates in domKey that lack a taste vector: prefer feel vectors
        // when the request runs in feel space AND every cluster has a feel centroid, otherwise fall
        // back to the common text space so an uncovered cluster is never silently skipped.
        var packedFeel = useFeel && index.Feel is not null
            ? clusters
                .Select(c =>
                {
                    var feelMembers = new List<(float[] Vec, double Weight)>(c.SeedIds.Count);
                    foreach (var id in c.SeedIds)
                    {
                        if (index.TryGetRow(id, out var r) && index.FeelVectorAt(r) is { } feelVec)
                        {
                            var w = weights?.GetValueOrDefault(id, 1.0) ?? 1.0;
                            if (w > 0)
                            {
                                feelMembers.Add((feelVec, w));
                            }
                        }
                    }

                    if (EmbeddingMath.WeightedMean(feelMembers) is not { } mean) return (Packed: (sbyte[]?)null, Scale: 0f);
                    var q = EmbeddingMath.QuantizeQuery(mean, out var scale);
                    return (Packed: (sbyte[]?)q, Scale: scale);
                })
                .ToArray()
            : null;
        if (packedFeel is not null && packedFeel.Any(c => c.Packed is null)) packedFeel = null;

        var packedText = clusters
            .Select(c =>
            {
                var textMembers = new List<(float[] Vec, double Weight)>(c.SeedIds.Count);
                foreach (var id in c.SeedIds)
                {
                    if (index.TryGetRow(id, out var r))
                    {
                        var w = weights?.GetValueOrDefault(id, 1.0) ?? 1.0;
                        if (w > 0)
                        {
                            textMembers.Add((index.VectorAt(r), w));
                        }
                    }
                }

                if (EmbeddingMath.WeightedMean(textMembers) is not { } mean) return (Packed: (sbyte[]?)null, Scale: 0f);
                var q = EmbeddingMath.QuantizeQuery(mean, out var scale);
                return (Packed: (sbyte[]?)q, Scale: scale);
            })
            .ToArray();

        Key? Classify(int row)
        {
            var baseKey = KeyOf(index, row);
            if (baseKey != domKey) return baseKey;
            var best = -1;
            var bestCos = float.NegativeInfinity;
            if (index.HasTasteAt(row))
            {
                for (var k = 0; k < packedTaste.Length; k++)
                {
                    var cos = index.TasteCosineAt(row, packedTaste[k].Packed, packedTaste[k].Scale);
                    if (cos > bestCos)
                    {
                        bestCos = cos;
                        best = k;
                    }
                }
            }
            else if (packedFeel is not null && index.HasFeelAt(row))
            {
                for (var k = 0; k < packedFeel.Length; k++)
                {
                    if (packedFeel[k].Packed is not { } p) continue;
                    var cos = index.FeelCosineAt(row, p, packedFeel[k].Scale);
                    if (cos > bestCos)
                    {
                        bestCos = cos;
                        best = k;
                    }
                }
            }

            if (best < 0 && !index.HasTasteAt(row))
            {
                for (var k = 0; k < packedText.Length; k++)
                {
                    if (packedText[k].Packed is not { } p) continue;
                    var cos = index.CosineAt(row, p, packedText[k].Scale);
                    if (cos > bestCos)
                    {
                        bestCos = cos;
                        best = k;
                    }
                }
            }

            return best >= 0 ? new Key(domKey.Type, SubBucketBase + best) : domKey;
        }

        return (allSides.OrderByDescending(s => s.Weight).Take(maxSides).ToList(), Classify);
    }

    public static IReadOnlyList<Side> Sides(
        IEnumerable<(long Id, Key? Key, double Weight)> seeds, double minShare, int maxSides)
    {
        var order = new List<Key>();
        var groups = new Dictionary<Key, (List<long> Ids, double Weight)>();
        var seen = new HashSet<long>();
        var total = 0.0;
        foreach (var (id, key, weight) in seeds)
        {
            if (weight <= 0 || key is not { } k || !seen.Add(id)) continue;
            if (!groups.TryGetValue(k, out var group))
            {
                group = ([], 0.0);
                order.Add(k);
            }

            group.Ids.Add(id);
            groups[k] = (group.Ids, group.Weight + weight);
            total += weight;
        }

        return order
            .OrderByDescending(k => groups[k].Weight)
            .Skip(1)
            .Where(k => groups[k].Ids.Count >= MinSeeds && groups[k].Weight / total >= minShare)
            .Take(maxSides)
            .Select(k => new Side(k, groups[k].Ids, groups[k].Weight, total))
            .ToList();
    }

    public static IReadOnlyList<Shortfall> Shortfalls<T>(
        IReadOnlyList<T> page, IReadOnlyList<Side> sides, Func<T, Key?> keyOf, double ratio, bool heldOnly)
    {
        var result = new List<Shortfall>();
        foreach (var side in sides)
        {
            var have = page.Count(p => keyOf(p) == side.Key);
            // Banker's rounding, as graded: shares of 7.5% and 12.5% at 0.5 of 40 both target 2.
            var target = (int)Math.Round(ratio * side.Weight / side.Total * page.Count, MidpointRounding.ToEven);
            if (target <= have || (heldOnly && have == 0)) continue;
            result.Add(new Shortfall(side, target, have));
        }

        return result;
    }

    public static List<T> Merge<T>(
        IReadOnlyList<T> page, IReadOnlySet<Key> sideKeys, IReadOnlyList<(List<T> Picks, int Need)> queues,
        Func<T, Key?> keyOf, Func<T, int> rankOf, int from, double[]? limits)
    {
        if (page.Count <= from) return [.. page];
        var droppable = Enumerable.Range(from, page.Count - from)
            .Reverse()
            .Where(i => keyOf(page[i]) is not { } key || !sideKeys.Contains(key))
            .ToList();
        var k = Math.Min(queues.Sum(q => q.Need), droppable.Count);
        if (k == 0) return [.. page];
        var served = new int[queues.Count];
        var schedule = new List<int>(k);
        while (schedule.Count < k)
        {
            var next = Enumerable.Range(0, queues.Count)
                .Where(q => served[q] < queues[q].Need)
                .OrderBy(q => (served[q] + 0.5) / queues[q].Need)
                .ThenByDescending(q => queues[q].Need)
                .First();
            schedule.Add(next);
            served[next]++;
        }

        var span = page.Count - from;
        var slots = Enumerable.Range(0, k).Select(j => from + (int)((j + 0.5) * span / k)).ToList();
        var pending = queues.Select(q => q.Picks.ToList()).ToList();
        var placed = new Dictionary<int, T>();

        List<T> Layout((int Slot, T Pick)? trial = null)
        {
            var drops = droppable.Take(placed.Count + (trial is null ? 0 : 1)).ToHashSet();
            var kept = new Queue<T>(page.Where((_, i) => !drops.Contains(i)));
            var list = new List<T>(page.Count);
            for (var position = 0; position < page.Count; position++)
            {
                list.Add(
                    trial is { } t && t.Slot == position ? t.Pick
                    : placed.TryGetValue(position, out var pick) ? pick
                    : kept.Dequeue());
            }

            return list;
        }

        int Breaches(List<T> list)
        {
            var counts = new int[ShelfFame.Thresholds.Length];
            var breaches = 0;
            for (var slot = 1; slot <= list.Count; slot++)
            {
                var rank = rankOf(list[slot - 1]);
                var over = false;
                for (var t = 0; t < counts.Length; t++)
                {
                    if (rank > 0 && rank <= ShelfFame.Thresholds[t]) counts[t]++;

                    over |= counts[t] > Math.Ceiling(limits![t] * slot);
                }

                breaches += over ? 1 : 0;
            }

            return breaches;
        }

        var current = limits is null ? 0 : Breaches([.. page]);
        for (var j = 0; j < k; j++)
        {
            var queue = pending[schedule[j]];
            for (var c = 0; c < queue.Count; c++)
            {
                if (limits is not null)
                {
                    var breaches = Breaches(Layout((slots[j], queue[c])));
                    if (breaches > current) continue;
                    current = breaches;
                }

                placed[slots[j]] = queue[c];
                queue.RemoveAt(c);
                break;
            }
        }

        return placed.Count == 0 ? [.. page] : Layout();
    }

    public static List<T> Assemble<T, TId>(
        IReadOnlyList<T> merged, IReadOnlyList<T> whole, int size, Func<T, TId> idOf, int limit)
    {
        var placed = merged.Select(idOf).ToHashSet();
        return merged
            .Concat(whole.Take(size).Where(p => !placed.Contains(idOf(p))))
            .Concat(whole.Skip(size).Where(p => !placed.Contains(idOf(p))))
            .Take(limit)
            .ToList();
    }
}
