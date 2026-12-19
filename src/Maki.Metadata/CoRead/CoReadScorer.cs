using Maki.Metadata.Embedding;
using Maki.Metadata.RecoGraph;

namespace Maki.Metadata.CoRead;

public static class CoReadScorer
{
    public static Dictionary<long, double> Score(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning,
        IDictionary<long, long>? strongestSeed = null)
    {
        var scores = new Dictionary<long, double>();
        var strongest = strongestSeed is null ? null : new Dictionary<long, double>();
        if (seedIds.Count == 0) return scores;
        var seeds = new HashSet<long>(seedIds);

        foreach (var seedId in seeds)
        {
            if (!graph.TryGetNode(seedId, out var seedNode)) continue;
            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w)
                ? w
                : 1.0;

            if (seedWeight <= 0) continue;
            var edges = graph.EdgesAt(seedNode);

            for (var i = 0; i < edges.Length; i++)
            {
                var strength = edges.Weight(i);
                if (strength < tuning.MinStrength) continue;
                var id = graph.IdAt(edges.Neighbour(i));

                // A seed being read alongside another seed is not something the user can act on.
                if (seeds.Contains(id)) continue;
                var contribution = seedWeight * strength;
                scores[id] = scores.GetValueOrDefault(id) + contribution;

                if (strongest is not null && contribution > strongest.GetValueOrDefault(id))
                {
                    strongest[id] = contribution;
                    strongestSeed![id] = seedId;
                }
            }
        }

        if (scores.Count == 0) return scores;
        var max = 0.0;
        foreach (var value in scores.Values)
        {
            if (value > max) max = value;
        }

        if (max <= 0) return [];
        foreach (var id in scores.Keys.ToArray()) scores[id] /= max;

        return scores;
    }

    internal static PagedScoreBuffer ScorePaged(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning)
    {
        if (seedIds.Count == 0 || graph.Count == 0) return PagedScoreBuffer.Empty;
        var scores = PagedScoreBuffer.Rent(graph.Count);
        try
        {
            var seeds = new HashSet<long>(seedIds);
            foreach (var seedId in seeds)
            {
                if (!graph.TryGetNode(seedId, out var seedNode)) continue;
                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (seedWeight <= 0) continue;
                var edges = graph.EdgesAt(seedNode);
                for (var i = 0; i < edges.Length; i++)
                {
                    var strength = edges.Weight(i);
                    if (strength < tuning.MinStrength) continue;
                    var neighbour = edges.Neighbour(i);
                    if (seeds.Contains(graph.IdAt(neighbour))) continue;
                    scores.Add(neighbour, seedWeight * strength);
                }
            }

            if (scores.TouchedCount == 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            var max = 0.0;
            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var value = scores.Get(scores.TouchedAt(i));
                if (value > max) max = value;
            }

            if (max <= 0)
            {
                scores.Dispose();
                return PagedScoreBuffer.Empty;
            }

            for (var i = 0; i < scores.TouchedCount; i++)
            {
                var node = scores.TouchedAt(i);
                scores.Set(node, scores.Get(node) / max);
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
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning,
        IReadOnlySet<long> candidates,
        double minShare = 0) =>
        SeedsAndStrongestFor(graph, seedIds, seedWeights, tuning, candidates, minShare, strongestSeed: null);

    internal static Dictionary<long, List<long>> SeedsAndStrongestFor(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning,
        IReadOnlySet<long> candidates,
        double minShare,
        IDictionary<long, long>? strongestSeed)
    {
        var found = new Dictionary<long, List<(long Seed, double Contribution)>>();
        var strongest = strongestSeed is null ? null : new Dictionary<long, double>();
        if (candidates.Count == 0) return [];
        var seeds = new HashSet<long>(seedIds);
        foreach (var seedId in seeds)
        {
            if (!graph.TryGetNode(seedId, out var seedNode)) continue;
            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0) continue;
            var edges = graph.EdgesAt(seedNode);
            for (var i = 0; i < edges.Length; i++)
            {
                var strength = edges.Weight(i);
                if (strength < tuning.MinStrength) continue;
                var id = graph.IdAt(edges.Neighbour(i));
                if (!candidates.Contains(id) || seeds.Contains(id)) continue;
                var contribution = seedWeight * strength;
                if (!found.TryGetValue(id, out var list)) found[id] = list = [];

                list.Add((seedId, contribution));
                if (strongest is not null && contribution > strongest.GetValueOrDefault(id))
                {
                    strongest[id] = contribution;
                    strongestSeed![id] = seedId;
                }
            }
        }

        return found.ToDictionary(kv => kv.Key, kv => ReasonShare.Keep(kv.Value, minShare));
    }
}
