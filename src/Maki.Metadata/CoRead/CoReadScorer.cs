using Maki.Metadata.Embedding;
using Maki.Metadata.RecoGraph;

namespace Maki.Metadata.CoRead;

/// <summary>
/// Turns a reading history into a co-read score per candidate series. Pure arithmetic over
/// <see cref="PairGraphIndex"/> — no I/O, no index, no dump — so the tuning can be swept and the
/// failure modes tested directly.
/// </summary>
public static class CoReadScorer
{
    /// <summary>
    /// Scores every series the seeds were finished alongside, keyed by MangaBaka id and normalized
    /// to (0, 1].
    ///
    /// <para>
    /// Per candidate <c>n</c>: <c>Σ_seeds seedWeight(s) · strength(s, n)</c>, over edges clearing
    /// <see cref="CoReadTuning.MinStrength"/>. That is the whole of it, and the two terms the vote
    /// graph's scorer has and this one does not are the interesting part.
    /// </para>
    ///
    /// <para>
    /// <b>No <c>log1p</c>.</b> The vote graph needs it because its weights span 1 to 6008 and a
    /// linear sum is decided entirely by whichever mega-title is in range. A strength is a bounded
    /// ratio, and <c>log1p</c> of a number that small is very nearly the number itself.
    /// </para>
    ///
    /// <para>
    /// <b>No degree penalty</b>, though not for the reason it first appears. Each individual
    /// strength is already hub-corrected: the build divides every co-occurrence by
    /// <c>sqrt((users(a)+k) · (users(b)+k))</c>, which is the same idea the vote graph's degree
    /// exponent approximates, with real denominators instead. Dividing again would be the double
    /// normalization measured on that graph at <c>DegreePenalty = 0.5</c>, where the top of the
    /// channel inverted into single-edge obscurities.
    /// </para>
    ///
    /// <para>
    /// <b>That argument is nonetheless incomplete, and the gap is worth knowing about.</b> The sum
    /// above re-introduces popularity by a route the per-edge normalization cannot touch: a famous
    /// title is simply reached from more of the seeds. Measured on a real library, candidates in the
    /// catalogue's top 200 were reached from 2.00 seeds on average against 1.02 for those past rank
    /// 20,000, so the sum favours them however well each term is normalized. A degree penalty does
    /// not fix it either — applied here it moved the top-40 median popularity rank from 117 to 173
    /// at 0.25 and 268 at 0.5, still deep inside the catalogue's top 0.2%, while adding a knob and a
    /// second normalization. The lever that does work is <see cref="CoReadTuning.Weight"/>, which is
    /// why it ships low.
    /// </para>
    /// </summary>
    /// <param name="graph">The loaded co-read graph.</param>
    /// <param name="seedIds">Series the user has read. Never scored as candidates themselves.</param>
    /// <param name="seedWeights">
    /// Per-seed evidence weight from <c>TasteWeights</c>. A seed absent from the map counts 1.0, so
    /// passing null degrades to unweighted rather than to nothing.
    /// </param>
    /// <param name="tuning">Knobs.</param>
    /// <param name="strongestSeed">
    /// When given, filled with the seed that contributed most to each candidate's score, so a card
    /// can name the title the crowd paired it with rather than only saying a crowd did.
    /// </param>
    /// <returns>
    /// Candidate id → score. Empty when no seed is in the graph. Callers read a missing key as "no
    /// co-read evidence", which is why the normalization below divides by the maximum rather than
    /// min-maxing: a min-max would floor the weakest real candidate at 0 and make it
    /// indistinguishable from a series nobody ever finished alongside anything.
    /// </returns>
    public static Dictionary<long, double> Score(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning,
        IDictionary<long, long>? strongestSeed = null)
    {
        var scores = new Dictionary<long, double>();
        var strongest = strongestSeed is null ? null : new Dictionary<long, double>();
        if (seedIds.Count == 0)
        {
            return scores;
        }

        var seeds = new HashSet<long>(seedIds);

        foreach (var seedId in seeds)
        {
            if (!graph.TryGetNode(seedId, out var seedNode))
            {
                continue;
            }

            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w)
                ? w
                : 1.0;

            if (seedWeight <= 0)
            {
                continue;
            }

            var edges = graph.EdgesAt(seedNode);

            for (var i = 0; i < edges.Length; i++)
            {
                var strength = edges.Weight(i);
                if (strength < tuning.MinStrength)
                {
                    continue;
                }

                var id = graph.IdAt(edges.Neighbour(i));

                // A seed being read alongside another seed is not something the user can act on.
                if (seeds.Contains(id))
                {
                    continue;
                }

                var contribution = seedWeight * strength;
                scores[id] = scores.GetValueOrDefault(id) + contribution;

                if (strongest is not null && contribution > strongest.GetValueOrDefault(id))
                {
                    strongest[id] = contribution;
                    strongestSeed![id] = seedId;
                }
            }
        }

        if (scores.Count == 0)
        {
            return scores;
        }

        var max = 0.0;
        foreach (var value in scores.Values)
        {
            if (value > max)
            {
                max = value;
            }
        }

        if (max <= 0)
        {
            return [];
        }

        foreach (var id in scores.Keys.ToArray())
        {
            scores[id] /= max;
        }

        return scores;
    }

    /// <summary>
    /// SOH-paged counterpart of <see cref="Score"/> indexed by <paramref name="graph"/> node id,
    /// avoiding LOH dictionary allocations on concurrent recommendation scans.
    /// </summary>
    internal static PagedScoreBuffer ScorePaged(
        PairGraphIndex graph,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CoReadTuning tuning,
        Func<long, bool>? isEligible = null,
        Embedding.ChannelNormAudit.RawMax? rawMax = null)
    {
        if (seedIds.Count == 0 || graph.Count == 0)
        {
            return PagedScoreBuffer.Empty;
        }

        var scores = PagedScoreBuffer.Rent(graph.Count);
        try
        {
            var seeds = new HashSet<long>(seedIds);
            foreach (var seedId in seeds)
            {
                if (!graph.TryGetNode(seedId, out var seedNode))
                {
                    continue;
                }

                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (seedWeight <= 0)
                {
                    continue;
                }

                var edges = graph.EdgesAt(seedNode);
                for (var i = 0; i < edges.Length; i++)
                {
                    var strength = edges.Weight(i);
                    if (strength < tuning.MinStrength)
                    {
                        continue;
                    }

                    var neighbour = edges.Neighbour(i);
                    if (seeds.Contains(graph.IdAt(neighbour)))
                    {
                        continue;
                    }

                    scores.Add(neighbour, seedWeight * strength);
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
                var node = scores.TouchedAt(i);
                var value = scores.Get(node);
                var id = graph.IdAt(node);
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
                var node = scores.TouchedAt(i);
                var scaled = scores.Get(node) / max;
                scores.Set(node, isEligible is not null ? Math.Min(1.0, scaled) : scaled);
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
    /// Every seed that earned each of <paramref name="candidates"/> a share of its <see cref="Score"/>,
    /// strongest first, over the same edges and weights. Only for the handful of picks a page
    /// returns, so a card whose strongest seed is already named elsewhere can name its next one.
    /// </summary>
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
        if (candidates.Count == 0)
        {
            return [];
        }

        var seeds = new HashSet<long>(seedIds);
        foreach (var seedId in seeds)
        {
            if (!graph.TryGetNode(seedId, out var seedNode))
            {
                continue;
            }

            var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
            if (seedWeight <= 0)
            {
                continue;
            }

            var edges = graph.EdgesAt(seedNode);
            for (var i = 0; i < edges.Length; i++)
            {
                var strength = edges.Weight(i);
                if (strength < tuning.MinStrength)
                {
                    continue;
                }

                var id = graph.IdAt(edges.Neighbour(i));
                if (!candidates.Contains(id) || seeds.Contains(id))
                {
                    continue;
                }

                var contribution = seedWeight * strength;
                if (!found.TryGetValue(id, out var list))
                {
                    found[id] = list = [];
                }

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
