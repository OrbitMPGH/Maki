using Maki.Metadata.Embedding;

namespace Maki.Metadata.RecoGraph;

public static class RecoGraphScorer
{
    public static Dictionary<long, double> Score(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        RecoGraphTuning tuning)
    {
        var scores = new Dictionary<long, double>();
        if (seedIds.Count == 0) return scores;
        var seeds = new HashSet<long>(seedIds);

        // Degrees are shared across seeds, and a popular candidate is reached from many of them, so
        // the penalty is worth memoizing rather than recomputing Math.Pow per edge.
        var penaltyByNode = new Dictionary<int, double>();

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
                var votes = edges.Weight(i);
                if (votes < tuning.MinVotes) continue;
                var node = edges.Neighbour(i);
                var id = graph.IdAt(node);

                // A seed recommending another seed is not a recommendation the user can act on.
                if (seeds.Contains(id)) continue;
                if (!penaltyByNode.TryGetValue(node, out var penalty))
                {
                    penalty = tuning.DegreePenalty == 0
                        ? 1.0
                        : Math.Pow(
                            Math.Max(1, graph.DegreeAt(node)) + tuning.DegreeSmoothing,
                            tuning.DegreePenalty);
                    penaltyByNode[node] = penalty;
                }

                var contribution = seedWeight * Math.Log(1 + votes) / penalty;
                scores[id] = scores.GetValueOrDefault(id) + contribution;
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
        RecoGraphTuning tuning)
    {
        if (seedIds.Count == 0 || graph.Count == 0) return PagedScoreBuffer.Empty;
        var scores = PagedScoreBuffer.Rent(graph.Count);
        var penalties = tuning.DegreePenalty == 0 ? PagedScoreBuffer.Empty : PagedScoreBuffer.Rent(graph.Count);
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
                    var votes = edges.Weight(i);
                    if (votes < tuning.MinVotes) continue;
                    var node = edges.Neighbour(i);
                    if (seeds.Contains(graph.IdAt(node))) continue;
                    double penalty;
                    if (tuning.DegreePenalty == 0) penalty = 1.0;
                    else
                    {
                        penalty = penalties.Get(node);
                        if (penalty == 0)
                        {
                            penalty = Math.Pow(
                                Math.Max(1, graph.DegreeAt(node)) + tuning.DegreeSmoothing,
                                tuning.DegreePenalty);
                            penalties.Set(node, penalty);
                        }
                    }

                    scores.Add(node, seedWeight * Math.Log(1 + votes) / penalty);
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
        finally { penalties.Dispose(); }
    }
}
