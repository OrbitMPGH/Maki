using Maki.Metadata.Embedding;

namespace Maki.Metadata.Taste;

/// <summary>
/// Multi-interest clustering over a reader's unit-normalized behavioural taste vectors and
/// von Mises-Fisher (vMF) mixture scoring across clusters. Keeps a reader's minority tastes
/// from being washed out by a single shelf-wide centroid.
/// </summary>
public static class TasteClusters
{
    public sealed record Cluster(
        float[] Centroid,
        IReadOnlyList<long> SeedIds,
        double Weight,
        double Share);

    /// <summary>
    /// Partitions weighted unit vectors into up to <paramref name="maxClusters"/> distinct taste
    /// clusters using deterministic weighted spherical k-means. Clusters below
    /// <paramref name="minSeeds"/> or <paramref name="minShare"/> are folded into their nearest
    /// surviving cluster, and cluster pairs whose centroids sit at or above
    /// <paramref name="mergeCosine"/> are merged so a single-taste shelf collapses cleanly to one
    /// cluster.
    /// </summary>
    public static IReadOnlyList<Cluster> Build(
        IReadOnlyList<(long Id, float[] Vec, double Weight)> seeds,
        int maxClusters,
        int minSeeds = 3,
        double minShare = 0.08,
        double mergeCosine = 0.85)
    {
        var usable = seeds
            .Where(s => s.Weight > 0 && s.Vec.Length > 0)
            .OrderByDescending(s => s.Weight)
            .ThenBy(s => s.Id)
            .ToList();
        if (usable.Count == 0)
        {
            return [];
        }

        var totalWeight = usable.Sum(s => s.Weight);
        var k = Math.Min(maxClusters, usable.Count / Math.Max(1, minSeeds));
        if (k <= 1)
        {
            return Single(usable, totalWeight);
        }

        // Deterministic farthest-point initialization from the heaviest seed.
        var centres = new List<float[]>(k) { (float[])usable[0].Vec.Clone() };
        var maxSim = new double[usable.Count];
        for (var i = 0; i < usable.Count; i++)
        {
            maxSim[i] = EmbeddingMath.Cosine(usable[i].Vec, centres[0]);
        }

        while (centres.Count < k)
        {
            var best = -1;
            var bestDist = double.NegativeInfinity;
            for (var i = 0; i < usable.Count; i++)
            {
                var dist = 1.0 - maxSim[i];
                if (dist > bestDist)
                {
                    bestDist = dist;
                    best = i;
                }
            }

            if (best < 0 || bestDist <= 1e-6)
            {
                break;
            }

            var chosen = (float[])usable[best].Vec.Clone();
            centres.Add(chosen);
            for (var i = 0; i < usable.Count; i++)
            {
                maxSim[i] = Math.Max(maxSim[i], EmbeddingMath.Cosine(usable[i].Vec, chosen));
            }
        }

        if (centres.Count <= 1)
        {
            return Single(usable, totalWeight);
        }

        const int Iterations = 10;
        var assignment = new int[usable.Count];
        for (var pass = 0; pass < Iterations; pass++)
        {
            var moved = false;
            for (var i = 0; i < usable.Count; i++)
            {
                var best = Nearest(usable[i].Vec, centres);
                if (assignment[i] != best)
                {
                    assignment[i] = best;
                    moved = true;
                }
            }

            if (pass > 0 && !moved)
            {
                break;
            }

            for (var c = 0; c < centres.Count; c++)
            {
                var members = new List<(float[] Vec, double Weight)>();
                for (var i = 0; i < usable.Count; i++)
                {
                    if (assignment[i] == c)
                    {
                        members.Add((usable[i].Vec, usable[i].Weight));
                    }
                }

                if (EmbeddingMath.WeightedMean(members) is { } mean)
                {
                    centres[c] = mean;
                }
            }
        }

        // Group members per cluster and prune/merge small or near-duplicate clusters.
        var groups = new List<List<int>>();
        for (var c = 0; c < centres.Count; c++)
        {
            var g = new List<int>();
            for (var i = 0; i < usable.Count; i++)
            {
                if (assignment[i] == c)
                {
                    g.Add(i);
                }
            }

            if (g.Count > 0)
            {
                groups.Add(g);
            }
        }

        // Fold clusters under minSeeds or minShare into their nearest surviving cluster.
        while (groups.Count > 1)
        {
            var smallest = -1;
            var smallestWeight = double.PositiveInfinity;
            for (var g = 0; g < groups.Count; g++)
            {
                var w = groups[g].Sum(i => usable[i].Weight);
                if ((groups[g].Count < minSeeds || w / totalWeight < minShare) && w < smallestWeight)
                {
                    smallestWeight = w;
                    smallest = g;
                }
            }

            if (smallest < 0)
            {
                break;
            }

            var smallMembers = groups[smallest];
            groups.RemoveAt(smallest);
            var groupCentres = groups.Select(g => MeanOf(usable, g)).ToList();
            foreach (var idx in smallMembers)
            {
                var target = Nearest(usable[idx].Vec, groupCentres);
                groups[target].Add(idx);
            }
        }

        // Merge cluster pairs whose centroids sit at or above mergeCosine.
        while (groups.Count > 1)
        {
            var groupCentres = groups.Select(g => MeanOf(usable, g)).ToList();
            var bestA = -1;
            var bestB = -1;
            var bestCos = double.NegativeInfinity;
            for (var a = 0; a < groups.Count; a++)
            {
                for (var b = a + 1; b < groups.Count; b++)
                {
                    var cos = EmbeddingMath.Cosine(groupCentres[a], groupCentres[b]);
                    if (cos > bestCos)
                    {
                        bestCos = cos;
                        bestA = a;
                        bestB = b;
                    }
                }
            }

            if (bestCos < mergeCosine || bestA < 0)
            {
                break;
            }

            groups[bestA].AddRange(groups[bestB]);
            groups.RemoveAt(bestB);
        }

        if (groups.Count <= 1)
        {
            return Single(usable, totalWeight);
        }

        return groups
            .Select(g =>
            {
                var weight = g.Sum(i => usable[i].Weight);
                var ids = g.Select(i => usable[i].Id).OrderBy(id => id).ToList();
                return new Cluster(MeanOf(usable, g), ids, weight, weight / totalWeight);
            })
            .OrderByDescending(c => c.Weight)
            .ThenBy(c => c.SeedIds[0])
            .ToList();
    }

    /// <summary>
    /// Combines per-cluster cosine channels into one behavioural score per row via the log-density
    /// of a von Mises-Fisher mixture: <c>tau * log(sum_k share_k * exp(cos_k / tau))</c>.
    /// Strictly bounded in [0, 1] (floored at 0 like <c>BestPerRow</c>), exact identity for a
    /// single cluster or an uncovered row (all zeros -> 0), and preserves <c>-inf</c> for filtered
    /// rows. When <paramref name="temperature"/> is non-positive, falls back to the plain maximum.
    /// </summary>
    public static float[] CombineMixture(
        float[][] channels, IReadOnlyList<double> shares, int rows, double temperature)
    {
        if (channels.Length == 0)
        {
            return [];
        }

        var result = new float[rows];
        if (channels.Length == 1 || temperature <= 0)
        {
            for (var row = 0; row < rows; row++)
            {
                var top = float.NegativeInfinity;
                for (var q = 0; q < channels.Length; q++)
                {
                    if (channels[q][row] > top)
                    {
                        top = channels[q][row];
                    }
                }

                result[row] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Math.Max(0f, top);
            }

            return result;
        }

        var k = Math.Min(channels.Length, shares.Count);
        var invTemp = 1.0 / temperature;
        var logShares = PrepareLogShares(shares, k);

        Span<float> rowBuf = k <= 64 ? stackalloc float[k] : new float[k];
        for (var row = 0; row < rows; row++)
        {
            var first = channels[0][row];
            if (float.IsNegativeInfinity(first))
            {
                result[row] = float.NegativeInfinity;
                continue;
            }

            for (var q = 0; q < k; q++)
            {
                rowBuf[q] = channels[q][row];
            }

            result[row] = CombineRow(rowBuf, logShares, temperature, invTemp);
        }

        return result;
    }

    internal static double[] PrepareLogShares(IReadOnlyList<double> shares, int k)
    {
        var logShares = new double[k];
        var shareSum = 0.0;
        for (var q = 0; q < k; q++)
        {
            shareSum += Math.Max(1e-12, shares[q]);
        }

        for (var q = 0; q < k; q++)
        {
            logShares[q] = Math.Log(Math.Max(1e-12, shares[q]) / shareSum);
        }

        return logShares;
    }

    internal static float CombineRow(
        ReadOnlySpan<float> rowCosines, ReadOnlySpan<double> logShares, double temperature, double invTemp)
    {
        var k = logShares.Length;
        var maxArg = double.NegativeInfinity;
        var allZero = true;
        for (var q = 0; q < k; q++)
        {
            var c = rowCosines[q];
            if (c != 0f)
            {
                allZero = false;
            }

            var arg = (c * invTemp) + logShares[q];
            if (arg > maxArg)
            {
                maxArg = arg;
            }
        }

        if (allZero)
        {
            return 0f;
        }

        var sumExp = 0.0;
        for (var q = 0; q < k; q++)
        {
            sumExp += Math.Exp(((rowCosines[q] * invTemp) + logShares[q]) - maxArg);
        }

        var combined = temperature * (maxArg + Math.Log(sumExp));
        return combined <= 0 ? 0f : (float)combined;
    }

    private static IReadOnlyList<Cluster> Single(
        List<(long Id, float[] Vec, double Weight)> usable, double totalWeight)
    {
        var mean = EmbeddingMath.WeightedMean(usable.Select(s => (s.Vec, s.Weight)).ToList());
        if (mean is null)
        {
            return [];
        }

        return [new Cluster(mean, usable.Select(s => s.Id).OrderBy(id => id).ToList(), totalWeight, 1.0)];
    }

    private static float[] MeanOf(List<(long Id, float[] Vec, double Weight)> usable, List<int> indices) =>
        EmbeddingMath.WeightedMean(indices.Select(i => (usable[i].Vec, usable[i].Weight)).ToList())
        ?? (float[])usable[indices[0]].Vec.Clone();

    private static int Nearest(float[] vec, List<float[]> centres)
    {
        var best = 0;
        var bestSim = float.NegativeInfinity;
        for (var c = 0; c < centres.Count; c++)
        {
            var sim = EmbeddingMath.Cosine(vec, centres[c]);
            if (sim > bestSim)
            {
                bestSim = sim;
                best = c;
            }
        }

        return best;
    }
}
