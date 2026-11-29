using System.Globalization;
using System.Text.Json;
using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Recommends series by semantic "feel", scored against the in-memory <see cref="VectorIndex"/>
/// rather than by re-reading every vector out of SQLite: the index already holds the same
/// candidate set (its <c>CandidateWhere</c> is this scan's old WHERE clause), already int8-packed
/// and already filterable, so the pass is a few tens of milliseconds instead of the seconds a
/// BLOB-per-row scan took. Winners are then hydrated from the dump in one query, which is the only
/// part that still needs it.
///
/// <para>
/// Retrieval is <em>multi-seed</em>. A single mean over the whole library is a lie about anybody
/// whose taste is not one thing — the centroid of One Piece and Berserk sits somewhere near
/// neither, and candidates that are an excellent match for one of them score badly against it. So
/// the library is queried once per representative seed <em>and</em> once from the weighted
/// centroid, and the rankings are fused by reciprocal rank fusion to decide who enters the scored
/// pool. The final score keeps the seed↔candidate cosine (the best one across the queries), not
/// the RRF value: every channel here is a cosine on one unit sphere, so they are already
/// calibrated against each other, and collapsing them to ranks would throw away the magnitude
/// <see cref="EmbeddingMath.HybridScore"/>'s weights are tuned against. RRF is doing what it is
/// good at — deciding <em>who is considered</em> — and nothing else.
/// </para>
///
/// <para>
/// Which query's cosine that is comes from <see cref="RecommenderTuning.QueryAttribution"/>. The
/// shipped answer is the largest, which is not the same as the most informative: the centroid's
/// cosines sit on a higher distribution than any single seed's for the reason set out on
/// <see cref="QueryAttribution.RawCosine"/>, so it takes the maximum almost every time and the
/// per-seed queries end up deciding pool membership and nothing else.
/// </para>
///
/// Falls back to nothing when the index isn't built yet (the caller then uses the genre-only
/// scorer).
/// </summary>
public class SemanticRecommender(
    EmbeddingOptions options,
    MangaBakaDumpOptions dumpOptions,
    EmbeddingStore store,
    VectorIndexCache cache,
    RecoGraphCache graphCache,
    RecoGraphTuning graphTuning,
    CoReadCache coReadCache,
    CoReadTuning coReadTuning,
    ILogger<SemanticRecommender> logger,
    RecommenderTuning? tuning = null,
    TasteVectorTuning? tasteTuning = null,
    EaseCache? easeCache = null,
    EaseTuning? easeTuning = null,
    PageFrequency? pageFrequency = null,
    PageShare.PageShareCache? pageShareCache = null,
    PageShare.FeelPageShare? feelPageShare = null)
{
    private static readonly EmbeddingMath.Weights Weights = new();

    /// <summary>
    /// Optional at the end of the constructor rather than required, so the eval harness and the
    /// tests can sweep it without every existing call site having to name the shipped default.
    /// </summary>
    private readonly RecommenderTuning _tuning = tuning ?? RecommenderTuning.Default;

    /// <summary>Optional for the same reason <see cref="_tuning"/> is.</summary>
    private readonly TasteVectorTuning _tasteTuning = tasteTuning ?? TasteVectorTuning.Default;

    /// <summary>Optional for the same reason <see cref="_tuning"/> is.</summary>
    private readonly EaseTuning _easeTuning = easeTuning ?? EaseTuning.Default;


    private long _maxPopularity; // cached global popularity rank ceiling (0 = not computed)
    private long _activeCount; // cached count of active dump series, the N in idf = log(N/df)
    private (long Ticks, long Length) _dumpStamp; // the dump the two figures above were read from

    /// <summary>Forgets the dump-derived figures when the dump file has been replaced since they were read.</summary>
    private void DropStatsIfDumpChanged()
    {
        var info = new FileInfo(dumpOptions.DatabasePath);
        var stamp = info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0L, 0L);
        if (stamp == _dumpStamp)
        {
            return;
        }

        _maxPopularity = 0;
        _activeCount = 0;
        _dumpStamp = stamp;
    }

    /// <summary>
    /// True once embeddings are on and enough vectors exist to recommend from.
    /// <para>
    /// Virtual, along with <see cref="GetSimilarAsync"/>, so a caller that wraps this in a cache can
    /// have its caching tested without standing up a dump and a vector index to answer questions the
    /// test isn't asking.
    /// </para>
    /// </summary>
    public virtual bool IsReady() => options.Enabled && store.Count() >= 1000;

    public virtual bool SupportsCompactPool => cache is not null;

    /// <summary>
    /// Identifies the vector index currently loaded, so a caller holding results computed from one
    /// can tell the index has since been rebuilt. Null while nothing is loaded.
    /// </summary>
    public virtual string? IndexStamp => cache.Stamp;

    /// <summary>
    /// <see cref="VectorIndexCache.Generation"/>: moves with every artifact install or index swap
    /// and stays readable while the index is unloaded. A pool cache captures it before its scan and
    /// counts an entry as stale once it moves.
    /// </summary>
    public virtual long IndexGeneration => cache?.Generation ?? 0;

    /// <summary>
    /// Goes up when the vote graph is installed or replaced, for a caller that caches results the
    /// graph took part in.
    /// </summary>
    public virtual int VoteGraphGeneration => graphCache.Generation;

    /// <summary>
    /// Which same-work component each of <paramref name="ids"/> sits in
    /// (<see cref="MangaBaka.FranchiseGraph"/>). Ids the index does not know, and ids in no
    /// franchise at all, are simply absent from the result rather than mapped to a placeholder:
    /// "in no franchise" is the common case and two such series are unrelated, not siblings.
    ///
    /// <para>
    /// A lookup, not a ranking decision. The scan already carries the component per row for
    /// <see cref="RecommenderTuning.MaxPerFranchise"/>, which ships off because suppressing
    /// franchise members costs relevance; this exposes the same column so a surface can stop one
    /// franchise filling the part of a rail somebody can actually see, without changing what the
    /// recommender picked. Answers empty while the index is still building. The component column
    /// itself is deferred (<c>VectorIndexCache.LoadFranchises</c>), so the first call after an index
    /// load pays for the relation scan that builds it and every call after that is a dictionary hop
    /// per id.
    /// </para>
    ///
    /// <para>Virtual for the same reason <see cref="GetSimilarAsync"/> is.</para>
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, int>> FranchisesAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<long, int>();
        }

        var index = await cache.GetAsync(ct);
        if (index is null || index.Count == 0)
        {
            return new Dictionary<long, int>();
        }

        var map = new Dictionary<long, int>(ids.Count);
        foreach (var id in ids)
        {
            if (!index.TryGetRow(id, out var row))
            {
                continue;
            }

            var franchise = index.FranchiseAt(row);
            if (franchise != VectorIndex.Unknown)
            {
                map[id] = franchise;
            }
        }

        return map;
    }

    /// <summary>
    /// Every indexed id in the same same-work component as <paramref name="id"/>, capped at
    /// <paramref name="max"/>. Empty when the index is unavailable or the id is in no franchise.
    ///
    /// <para>
    /// The reverse of <see cref="FranchisesAsync"/>, and a linear pass over the component column
    /// rather than a second structure, because the only caller acts on one title at a time.
    /// </para>
    /// </summary>
    public virtual async Task<IReadOnlyList<long>> FranchiseMembersAsync(
        long id, int max, CancellationToken ct = default)
    {
        if (max <= 0)
        {
            return [];
        }

        var index = await cache.GetAsync(ct);
        if (index is null || index.Count == 0 || !index.TryGetRow(id, out var row))
        {
            return [];
        }

        var franchise = index.FranchiseAt(row);
        if (franchise == VectorIndex.Unknown)
        {
            return [];
        }

        var members = new List<long>();
        for (var i = 0; i < index.Count && members.Count < max; i++)
        {
            if (index.FranchiseAt(i) == franchise)
            {
                members.Add(index.IdAt(i));
            }
        }

        return members;
    }

    /// <summary>
    /// One query vector, packed for the integer dot path. <see cref="SeedTitle"/> is null for the
    /// centroid, and also for a seed the dump has no title for, which is why
    /// <see cref="IsCentroid"/> is carried separately rather than inferred from it: the attribution
    /// margin compares the best seed against the centroid specifically, and a titleless seed
    /// standing in for the centroid there would silently change what the margin means.
    /// </summary>
    internal sealed record SeedQuery(sbyte[] Packed, float Scale, string? SeedTitle, bool IsCentroid, long? SeedId = null);

    /// <summary>A scored candidate, carrying what hydration would otherwise have to recompute.</summary>
    /// <summary>
    /// <paramref name="BestSeedQuery"/> is the seed query that explains this candidate best, or -1
    /// when no seed query ran at all, and <paramref name="Distinctiveness"/> is how much better it
    /// explains it than the centroid does. Whether that earns the right to name the seed is not
    /// decided here: under <see cref="AttributionScale.PoolRelative"/> the bar depends on the rest
    /// of the pool, which is not known until every candidate has been scored.
    /// </summary>
    /// <param name="Avoided">
    /// Whether the avoid channel actually penalized this row. For the log line only: a pick that
    /// survived a penalty should not announce that it nearly did not, and there is no card text for
    /// it anywhere.
    /// </param>
    private sealed record Candidate(
        int Row, double Score, int BestSeedQuery, double Distinctiveness, bool AuthorMatch,
        bool CoRecommended, bool CoRead, bool TasteMatch, bool Avoided = false);

    /// <summary>Global max popularity rank, used to turn a rank into a percentile. Cached per process.</summary>
    private async Task<long> GetMaxPopularityAsync(SqliteConnection conn, CancellationToken ct)
    {
        if (_maxPopularity > 0)
        {
            return _maxPopularity;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT MAX(popularity_global_current) FROM dump.{MangaBakaDumpService.BrowseSource(conn, "dump")}";
        cmd.CommandTimeout = 600;
        _maxPopularity = await cmd.ExecuteScalarAsync(ct) is long l && l > 0 ? l : 300000;
        return _maxPopularity;
    }

    /// <summary>Count of active dump series — the corpus size N for tag IDF. Cached per process.</summary>
    private async Task<long> GetActiveCountAsync(SqliteConnection conn, CancellationToken ct)
    {
        if (_activeCount > 0)
        {
            return _activeCount;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM dump.{MangaBakaDumpService.BrowseSource(conn, "dump")} WHERE state = 'active'";
        cmd.CommandTimeout = 600;
        _activeCount = await cmd.ExecuteScalarAsync(ct) is long l && l > 0 ? l : 300000;
        return _activeCount;
    }

    /// <param name="diversity">
    /// MMR's diversity weight ∈ [0,1]. 0 is the plain relevance order, so the default changes
    /// nobody's results; higher values trade a little relevance for picks that are not near-copies
    /// of each other.
    /// </param>
    /// <param name="weights">
    /// Overrides the channel weights <see cref="EmbeddingMath.HybridScore"/> combines. Null keeps the
    /// tuned defaults, which is what every caller in the app now passes.
    /// <para>
    /// It used to be load-bearing: the genre channel was a raw sum, so its scale depended on how
    /// concentrated the seed set was, and a single-seed caller had to hand in a reduced Genre weight
    /// or watch genre outrank feel. <see cref="GenreScore"/> is a cosine now and every channel here
    /// is scale-invariant in the seed count, so one weight vector serves one seed and four hundred.
    /// The parameter is kept for the eval harness, which sweeps these coefficients, and for a future
    /// caller with a real reason — <b>not</b> as a place to paper over a calibration bug.
    /// </para>
    /// </param>
    /// <param name="coGraph">
    /// Whether the co-recommendation channel may contribute. False reproduces the pre-channel
    /// behaviour exactly, which is what the instance-wide setting switches and what the eval
    /// harness needs for a baseline.
    /// </param>
    /// <param name="coRead">
    /// Whether the co-read channel may contribute. Separate from <paramref name="coGraph"/> rather
    /// than one "crowd signals" switch: the two are different artifacts with different failure
    /// modes, published and installed independently, and an install can easily have one and not the
    /// other. A single flag would make "turn off the noisy one" impossible to express.
    /// </param>
    /// <param name="ease">
    /// Whether the readers-also-finished table (<see cref="EaseCache"/>) may contribute. Personal
    /// recommendations pass the instance switch; the series page's rail passes false, since it is a
    /// claim about two works rather than about a reader. Off also when no cache was passed or the
    /// tuned weight is 0.
    /// </param>
    /// <param name="demote">
    /// Catalogue id -> score subtracted from that candidate. For titles the caller has a reason to
    /// rank lower without removing, such as a manga whose anime the reader already watched. Changes
    /// order only: pool membership and the reasons are untouched.
    /// </param>
    /// <param name="common">
    /// Whether the page-share penalty (<see cref="RecommenderTuning.CommonWeight"/>) may apply.
    /// Personal recommendations only. The table is the fixed <see cref="PageFrequency"/> the eval and
    /// the tests pass, else the installed one; with neither the penalty does nothing.
    /// </param>
    /// <param name="avoidWeights">
    /// Catalogue id -> avoidance strength in (0, 1]: titles the reader said they wanted less of.
    /// Scanned as extra queries in the same pass, and each candidate's best strength-weighted
    /// resemblance to the set is SUBTRACTED, weighted by <c>EmbeddingMath.Weights.Avoid</c>. These
    /// are deliberately not seeds carrying a negative weight - see that weight's own remarks - and
    /// they never reach <see cref="FuseByRank"/>, attribution or the per-query spread, so at
    /// coefficient 0 the pool is identical to not passing them at all. Ids the embedding store has
    /// no vector for are dropped.
    /// <para>
    /// The same set also builds a CONTRASTIVE tag profile - what the avoided titles carry that the
    /// reader's own seeds do not - and <see cref="RecommenderTuning.AvoidBlend"/> decides how the
    /// two halves combine. Neither half alone is a usable penalty; see <see cref="AvoidBlend"/>.
    /// </para>
    /// <para>
    /// The semantic half is not a raw cosine either: <see cref="RecommenderTuning.AvoidNeutralize"/>
    /// decides what it measures, because a raw cosine in this space follows fame before it follows
    /// resemblance.
    /// </para>
    /// </param>
    /// <param name="lanes">
    /// Whether the reader's side tastes are topped up on the page (<see cref="ShelfLanes"/>,
    /// <see cref="RecommenderTuning.Lanes"/>). Personal recommendations from the whole shelf only;
    /// the series-page rail never passes it. Each side taste that falls short is scored on its own
    /// seeds, so a lane pick's reasons name a seed of its own taste.
    /// </param>
    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, RecommendationFilters? filters = null, double obscurity = 0,
        IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
        EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
        bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
        bool? feel = null,
        CancellationToken ct = default)
    {
        var pool = await GetSimilarPoolAsync(
            seedIds, excludeIds, limit, depth: limit, filters, obscurity, seedWeights, avoidWeights,
            diversity, weights, coGraph, coRead, taste, ease, features, graphWeight, demote, common,
            lanes, stampFranchises: false, feel, ct);
        if (pool.Picks.Count == 0)
        {
            return [];
        }

        using var conn = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return await MangaBakaLocalStore.HydratePicksAsync(conn, pool.Picks, pool.Seeds, ct);
    }

    /// <summary>
    /// Compact ranking path for cached paginated pools. <paramref name="limit"/> pins the fusion
    /// budget (<see cref="FuseByRank"/>), the MMR window (<c>limit * 3</c>), and the
    /// <see cref="AttributionCutoff"/> reference head so raising <paramref name="depth"/> past
    /// <paramref name="limit"/> extends the tail without perturbing the calibrated head. Picks carry
    /// precomputed genres, candidate tags, franchises, and seed ids so per-page hydration only needs
    /// a primary-key lookup against the dump.
    /// </summary>
    public virtual async Task<RankedRecommendationPool> GetSimilarPoolAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFilters? filters = null, double obscurity = 0,
        IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
        EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
        bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
        bool stampFranchises = true, bool? feel = null,
        CancellationToken ct = default)
    {
        var targetDepth = Math.Max(depth, limit);
        // One index for the whole build: a refresh between the scans would otherwise leave the merge
        // unable to place lane picks the lanes found.
        var (whole, index) = await RankAsync(
            seedIds, excludeIds, limit, targetDepth, filters, obscurity, seedWeights, avoidWeights, diversity, weights,
            coGraph, coRead, taste, ease, features, graphWeight, demote, common, stampFranchises, feel, null, ct);
        if (!lanes || _tuning.Lanes <= 0 || seedIds.Count < 2 || whole.Picks.Count <= _tuning.LanesFrom
            || index is null || index.Count == 0)
        {
            return whole;
        }

        var (sides, keyOfRow) = LaneSides(
            index, seedIds, seedWeights, _tuning, taste && _tasteTuning.Weight > 0);

        var size = Math.Min(_tuning.LanesPage, whole.Picks.Count);
        if (sides.Count == 0 || size <= _tuning.LanesFrom)
        {
            return whole;
        }

        ShelfLanes.Key? KeyOf(RankedRecommendationPick pick) =>
            index.TryGetRow(pick.SeriesId, out var row)
                ? keyOfRow(row)
                : null;
        int RankOf(RankedRecommendationPick pick) =>
            index.TryGetRow(pick.SeriesId, out var row)
                ? index.PopularityAt(row)
                : VectorIndex.Unknown;

        var started = DateTime.UtcNow;
        var page = whole.Picks.Take(size).ToList();
        var onPage = page.Select(p => p.SeriesId).ToHashSet();
        var laneExclude = excludeIds.Concat(seedIds).Distinct().ToList();
        var queues = new List<(List<RankedRecommendationPick> Picks, int Need)>();
        var mergedSeeds = new Dictionary<long, ReasonSeed>(whole.Seeds);
        foreach (var shortfall in ShelfLanes.Shortfalls(page, sides, KeyOf, _tuning.Lanes, _tuning.LanesHeldOnly))
        {
            var (lane, _) = await RankAsync(
                shortfall.Side.Ids, laneExclude, _tuning.LanesPage, _tuning.LanesPage, filters, obscurity, seedWeights, avoidWeights,
                diversity, weights, coGraph, coRead, taste, ease, null, graphWeight, demote, common, stampFranchises, feel, index, ct);
            foreach (var (id, seed) in lane.Seeds)
            {
                mergedSeeds.TryAdd(id, seed);
            }

            var candidates = lane.Picks
                .Where(p => KeyOf(p) == shortfall.Side.Key && !onPage.Contains(p.SeriesId))
                .ToList();
            if (candidates.Count > 0)
            {
                queues.Add((candidates, Math.Min(shortfall.Target - shortfall.Have, candidates.Count)));
            }
        }

        if (queues.Count == 0)
        {
            return whole;
        }

        var limits = _tuning.LanesFame && _tuning.FameCapRatio > 0
            ? ShelfFame.Limits(
                seedIds.Distinct().Select(id => (
                    index.TryGetRow(id, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown,
                    seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0)),
                _tuning.FameCapRatio,
                _tuning.FameCapPseudoSeeds)
            : null;
        var merged = ShelfLanes.Merge(
                page, sides.Select(s => s.Key).ToHashSet(), queues, KeyOf, RankOf, _tuning.LanesFrom, limits)
            .Select(p => onPage.Contains(p.SeriesId) ? p : p with { LaneFloor = _tuning.LanesFrom })
            .ToList();
        logger.LogInformation(
            "Topped up {Inserted} picks from {Lanes} side taste(s) in {Elapsed:F0}ms",
            merged.Count(p => p.LaneFloor > 0), queues.Count, (DateTime.UtcNow - started).TotalMilliseconds);
        var assembled = ShelfLanes.Assemble(merged, whole.Picks, size, p => p.SeriesId, targetDepth);
        return new RankedRecommendationPool(assembled, mergedSeeds);
    }

    /// <param name="pinned">The index to rank on, so a lanes build reads one; null fetches it.</param>
    /// <returns>The compact pool and the index it was ranked on, null when none was built.</returns>
    private async Task<(RankedRecommendationPool Pool, VectorIndex? Index)> RankAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFilters? filters, double obscurity,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, double>? avoidWeights, double diversity,
        EmbeddingMath.Weights? weights, bool coGraph, bool coRead,
        bool taste, bool ease, ICollection<EmbeddingMath.CandidateFeatures>? features, double? graphWeight,
        IReadOnlyDictionary<long, double>? demote, bool common, bool stampFranchises, bool? feel, VectorIndex? pinned,
        CancellationToken ct)
    {
        filters ??= RecommendationFilters.None;
        var w = weights ?? Weights;
        obscurity = Math.Clamp(obscurity, -1, 1);
        diversity = Math.Clamp(diversity, 0, 1);
        store.EnsureSchema(); // older DBs predate the tag tables the index build joins
        DropStatsIfDumpChanged();

        // The graphs live in their own files, so after an idle unload they load alongside the
        // vector index instead of after it. The awaits further down join these same loads.
        var graphCoefficient = graphWeight ?? graphTuning.Weight;
        Observe(coGraph && graphCoefficient > 0 ? graphCache.GetAsync(ct) : null);
        Observe(coRead && coReadTuning.Weight > 0 ? coReadCache.GetAsync(ct) : null);
        var easeLive = ease && easeCache is not null && _easeTuning.Weight > 0
            && seedIds.Count >= _easeTuning.MinSeeds;
        Observe(easeLive ? easeCache!.GetAsync(ct) : null);

        var index = pinned ?? await cache.GetAsync(ct);
        if (index is null || index.Count == 0)
        {
            logger.LogInformation("Semantic reco skipped — the vector index isn't built yet");
            return (RankedRecommendationPool.Empty, index);
        }

        var plan = index.Plan(filters);
        if (plan.Impossible)
        {
            return (RankedRecommendationPool.Empty, index);
        }

        var textSeedVectors = store.GetVectors(seedIds);
        var seedVectors = textSeedVectors;
        var useFeel = false;
        if ((feel ?? _tuning.UseFeelVectors) && index.Feel is not null)
        {
            var feelSeedVectors = ReadFeelVectors(index, seedIds);
            if (FeelCoversSeeds(feelSeedVectors.Keys, textSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare))
            {
                useFeel = true;
                seedVectors = feelSeedVectors;
            }
        }

        if (seedVectors.Count == 0)
        {
            logger.LogInformation("Semantic reco skipped — no vectors for the seeds yet");
            return (RankedRecommendationPool.Empty, index);
        }

        // Co-recommendation evidence, keyed by index row so the scan and the scoring loop can both
        // read it without a dictionary hop through ids. Seeded from `seedIds` rather than
        // `seedVectors.Keys`: a seed with no vector yet can still carry graph edges, and dropping it
        // would silently narrow the channel on a freshly added library.
        var graphByRow = coGraph && graphCoefficient > 0
            ? await BuildGraphScoresAsync(index, seedIds, seedWeights, ct)
            : [];

        var (coReadByRow, coReadSeedByRow) = coRead && coReadTuning.Weight > 0
            ? await BuildCoReadScoresAsync(index, seedIds, seedWeights, ct)
            : (new Dictionary<int, double>(), new Dictionary<int, long>());

        // Each weight is set only when its graph actually returned something. A channel whose
        // artifact is absent must not shift the score of every candidate by a constant zero term
        // it would otherwise be carrying.
        if (graphByRow.Count > 0)
        {
            w = w with { Graph = graphCoefficient };
        }

        if (coReadByRow.Count > 0)
        {
            w = w with { CoRead = coReadTuning.Weight };
        }

        var easeByRow = easeLive
            ? await BuildEaseScoresAsync(index, seedIds, seedWeights, ct)
            : [];
        if (easeByRow.Count > 0)
        {
            w = w with { Ease = _easeTuning.Weight };
        }

        SqliteKeeper.For(store.DbPath).Attach();
        using var conn = new SqliteConnection($"Data Source={store.DbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using (var attach = conn.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $dump AS dump";
            attach.Parameters.AddWithValue("$dump", dumpOptions.DatabasePath);
            attach.ExecuteNonQuery();
        }

        // The genre/author profile still comes from the dump rather than the index: a seed can be
        // a series the index doesn't carry (unrated, a novel, a merged row), and its genres should
        // still shape the profile even though it can never be a candidate itself.
        var (genreWeight, authors) = await BuildProfileAsync(conn, seedIds, seedWeights, ct);
        var genreWeightById = new Dictionary<int, double>(genreWeight.Count);
        foreach (var (name, weight) in genreWeight)
        {
            if (index.TryGetGenreId(name, out var id))
            {
                genreWeightById[id] = genreWeightById.GetValueOrDefault(id) + weight;
            }
        }

        // The profile's own magnitude, so the genre channel can be a cosine rather than a sum. See
        // GenreScore: this is the divisor that makes one seed and four hundred comparable.
        var genreNorm = Math.Sqrt(genreWeightById.Values.Sum(w => w * w));

        var authorIds = new HashSet<int>();
        foreach (var name in authors)
        {
            if (index.TryGetAuthorId(name, out var id))
            {
                authorIds.Add(id);
            }
        }

        // Weighted tag channel: sparse IDF-weighted cosine between the seeds' tag profile and
        // each candidate's packed tags (see TagMath). Vocab gives names, spoiler flags, and
        // per-tag document frequency for the IDF.
        var vocab = store.GetVocab();
        var activeCount = await GetActiveCountAsync(conn, ct);
        double Idf(int tagId) =>
            vocab.TryGetValue(tagId, out var info) && info.SeriesCount > 0
                ? Math.Log((double)activeCount / info.SeriesCount)
                : 1.0;
        // Weighted by the same seed weights the centroid is built from — see the overload's remarks
        // for why the tag channel of all of them must not stay a flat mean.
        double CategoryWeight(int tagId) => TagMath.CategoryWeight(
            vocab.TryGetValue(tagId, out var info) ? info.Category : null,
            _tuning.TagStoryCategoryBoost,
            _tuning.TagFormatCategoryBoost);
        // Built once per request from the vocabulary, not per candidate. Empty (and free) whenever
        // the decay is 0 or the index predates the name_path column, in which case every tag scores
        // exactly as it did before this existed.
        var tagTree = TagMath.TagTree.Build(
            vocab, _tuning.TagAncestorDecay, _tuning.TagAncestorIncludesSelf, activeCount);
        var tagProfile = TagMath.BuildProfile(
            [.. store.GetTagBlobs(seedIds)
                .Select(kv => (kv.Value, seedWeights?.GetValueOrDefault(kv.Key, 1.0) ?? 1.0))],
            Idf,
            _tuning.TagProfileSharpening,
            CategoryWeight,
            _tuning.TagConsensusPower,
            tagTree);

        var seedTitles = await GetTitlesAsync(conn, seedVectors.Keys, ct);
        var queries = BuildQueries(seedVectors, seedWeights, seedTitles, _tuning);
        if (queries.Count == 0)
        {
            return (RankedRecommendationPool.Empty, index);
        }

        // Live only when an artifact is actually loaded and the weight is positive, exactly like the
        // two crowd channels: a missing file leaves every result byte-identical to before this
        // channel existed.
        var tasteLive = taste && index.Taste is not null && _tasteTuning.Weight > 0;
        if (tasteLive)
        {
            w = w with { Taste = _tasteTuning.Weight };
        }

        var exclude = new HashSet<long>(seedIds.Concat(excludeIds));
        exclude.UnionWith(await GetDuplicateIdsAsync(conn, seedTitles, exclude, ct));
        // popularity_global_current is a global rank (1 = most popular). Normalize to a percentile
        // for the obscurity term; only needed when the dial is off-centre.
        // Also needed when features are being collected: the percentile is pinned to 0.5 while the
        // obscurity dial is centred, which is right for scoring and useless as a fitting feature -
        // a column with no variance teaches nothing, and the fame diagnostic that column exists for
        // would silently report zero.
        // PopResidual buckets the pool on the same scaled rank, so it needs the real maximum even
        // when the dial is centred and nothing is collecting features.
        var maxPopularity = obscurity != 0 || features is not null
            || _tuning.AvoidNeutralize == AvoidNeutralize.PopResidual
            ? await GetMaxPopularityAsync(conn, ct)
            : 1;
        var logMaxPopularity = Math.Log(Math.Max(2, maxPopularity));

        // Behavioural queries, built from whichever seeds the artifact actually covers. A seed can
        // have a text vector and no behavioural one (nobody on AniList listed it) or the reverse, so
        // the two sets are assembled independently rather than one being filtered by the other.
        var (tasteQueries, tasteClusterShares) = tasteLive
            ? BuildTasteQueries(index, seedIds, seedWeights, _tasteTuning)
            : (new List<SeedQuery>(), (double[]?)null);

        var (avoidQueries, avoidStrengths, avoidTextOnly) = BuildAvoidQueries(store, index, avoidWeights, _tuning, useFeel);
        var bridge = useFeel
            ? BuildFeelBridge(index, queries, seedVectors.Keys, textSeedVectors, seedWeights, avoidQueries, avoidTextOnly, store)
            : null;
        if (avoidWeights is { Count: > 0 } && avoidQueries.Count < avoidWeights.Count)
        {
            logger.LogDebug(
                "Avoid channel dropped {Count} of {Total} avoided titles with no vector or past the query cap",
                avoidWeights.Count - avoidQueries.Count, avoidWeights.Count);
        }

        // The tag half of the avoid channel. Not capped by MaxAvoidQueries the way the vectors are:
        // a tag blob is cheap to read and they all collapse into one dictionary however many
        // dislikes feed it, so there is nothing to spend a cap on.
        var avoidTagProfile = TagMath.Profile.Empty;
        if (avoidWeights is { Count: > 0 })
        {
            avoidTagProfile = TagMath.BuildContrastiveProfile(
                tagProfile,
                [.. store.GetTagBlobs(avoidWeights.Keys.ToList())
                    .Select(kv => (kv.Value, Math.Clamp(avoidWeights.GetValueOrDefault(kv.Key, 1.0), 0, 1)))],
                Idf,
                _tuning.AvoidTagMinSupport,
                _tuning.AvoidTagMargin,
                CategoryWeight,
                tagTree);
        }

        var started = DateTime.UtcNow;
        using var scan = Scan(
            index, plan, queries, tasteQueries, avoidQueries, exclude, useFeel, bridge, ct);
        var cosines = scan.Text;
        // Collapsed to one number per row before anything reads it: the behavioural channel has no
        // attribution to do, so unlike the text channels there is nothing to gain from keeping the
        // per-query breakdown alive through scoring.
        var tasteByRow = tasteClusterShares is { Length: > 1 }
            ? TasteClusters.CombineMixture(scan.Taste, tasteClusterShares, scan.Rows, _tasteTuning.ClusterTemp)
            : BestPerRow(scan.Taste, scan.Rows);
        var pooled = FuseByRank(cosines, scan.Rows, Math.Clamp(limit * 4, 200, 2000));
        // Injected separately and capped separately. Merging the two score maps first would let
        // the denser co-read graph spend the vote graph's budget, and the caps are the dial that
        // actually controls each channel's intensity (see RecoGraphTuning.MaxInjected).
        var injected = InjectGraphCandidates(cosines, pooled, graphByRow, graphTuning);
        var coReadInjected = InjectCoReadCandidates(
            cosines, pooled, injected, coReadByRow, coReadTuning);
        // The coverage win and the risk in one. The artifact reaches rows no text query would rank,
        // which is the whole point, but pool entry lets a row be ranked on genre, tag, author and
        // quality too - so it is gated on corroboration exactly like the two crowd channels.
        var tasteInjected = InjectTasteCandidates(
            cosines, pooled, injected.Concat(coReadInjected), tasteByRow, _tasteTuning);
        var easeInjected = InjectEaseCandidates(
            cosines, pooled, [.. injected, .. coReadInjected, .. tasteInjected], easeByRow, _easeTuning);

        // Which rows got here on crowd evidence rather than on cosine. Only used to decide whether
        // the cosine floor may drop them, and only when the tuning says so.
        var crowdInjected = _tuning.CrowdBypassesCosineFloor
            ? new HashSet<int>(injected.Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected))
            : [];

        // Per-query mean and spread, so the loop below can ask which query finds a row unusually
        // similar rather than which query is scaled highest. Null in RawCosine mode, where nothing
        // reads it and the pass is not worth paying for.
        var scales = _tuning.QueryAttribution == QueryAttribution.RawCosine
            ? null
            : MeasureQueries(cosines, scan.Rows);

        var poolRows = pooled
            .Concat(injected).Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected).ToList();

        // First pass over the pool, before anything is scored: the raw resemblance to the avoided
        // set per row, and whatever the neutralization needs from the pool as a whole. Relative is
        // the one mode finished in the loop below, because it needs the row's own best cosine to
        // the reader's queries and that is computed there.
        // The feel space spreads cosines wider than the text one, so its avoid floor is its own.
        var avoidTuning = useFeel ? _tuning with { AvoidFloor = _tuning.FeelAvoidFloor } : _tuning;
        var rawAvoid = new double[poolRows.Count];
        var neutralAvoid = rawAvoid;
        if (scan.Avoid.Length > 0)
        {
            for (var i = 0; i < poolRows.Count; i++)
            {
                rawAvoid[i] = AvoidScore(scan.Avoid, avoidStrengths, poolRows[i], avoidTuning.AvoidFloor);
            }

            if (_tuning.AvoidNeutralize == AvoidNeutralize.Standardized)
            {
                var avoidScales = MeasureQueries(scan.Avoid, scan.Rows);
                neutralAvoid = new double[poolRows.Count];
                for (var i = 0; i < poolRows.Count; i++)
                {
                    neutralAvoid[i] = StandardizedAvoid(
                        scan.Avoid, avoidStrengths, avoidScales, poolRows[i], _tuning);
                }
            }
            else if (_tuning.AvoidNeutralize == AvoidNeutralize.PopResidual)
            {
                var scaledRanks = new double[poolRows.Count];
                for (var i = 0; i < poolRows.Count; i++)
                {
                    var stored = index.PopularityAt(poolRows[i]);
                    var popRank = stored == VectorIndex.Unknown ? maxPopularity : Math.Max(1, stored);
                    scaledRanks[i] = Math.Clamp(Math.Log(popRank) / logMaxPopularity, 0, 1);
                }

                neutralAvoid = PopResidualAvoid(rawAvoid, scaledRanks, avoidTuning);
            }
        }

        var tasteMissing = tasteLive && tasteQueries.Count > 0 && _tasteTuning.MissingShare > 0
            ? (float)(_tasteTuning.MissingShare * MeanOfBest(tasteByRow, poolRows, 40))
            : 0f;

        var pageShare = common && _tuning.CommonWeight > 0
            ? pageFrequency ?? await PageShareTableAsync(useFeel, ct)
            : null;
        var commonLive = pageShare is not null;
        var scored = new List<Candidate>(poolRows.Count);
        var floored = 0;
        // Reported so a run can tell an empty contrastive profile from one that matched nothing.
        var tagAvoidRows = 0;
        for (var poolIndex = 0; poolIndex < poolRows.Count; poolIndex++)
        {
            var row = poolRows[poolIndex];
            var bestCosine = double.NegativeInfinity;
            var creditQuery = 0;
            var bestCredit = double.NegativeInfinity;
            var centroidCredit = double.NegativeInfinity;
            var bestSeedCredit = double.NegativeInfinity;
            var bestSeedQuery = -1;
            for (var q = 0; q < queries.Count; q++)
            {
                var cosine = cosines[q][row];
                if (cosine > bestCosine)
                {
                    bestCosine = cosine;
                }

                // Credit is the raw cosine unless the channels were measured, in which case it is
                // how far above that channel's own mean this row sits. A channel with no spread
                // says nothing about any row, so it credits zero rather than dividing by nearly
                // nothing.
                var credit = Credit(scales, q, cosine);

                if (credit > bestCredit)
                {
                    bestCredit = credit;
                    creditQuery = q;
                }

                if (queries[q].IsCentroid)
                {
                    centroidCredit = credit;
                }
                else if (credit > bestSeedCredit)
                {
                    bestSeedCredit = credit;
                    bestSeedQuery = q;
                }
            }

            // How much better the best single seed explains this row than the library as a whole
            // does. Zero when there is no seed query (a single-seed request is centroid only) or no
            // centroid to measure against, both of which mean there is nothing to claim.
            var distinctiveness = bestSeedQuery >= 0 && !double.IsNegativeInfinity(centroidCredit)
                ? bestSeedCredit - centroidCredit
                : 0;

            // The maximum over the text queries, kept before attribution can replace it with a
            // credited query's cosine. AvoidNeutralize.Relative wants a resemblance to compare
            // against a resemblance, and in Standardized attribution bestCosine stops being one.
            var rawBestCosine = bestCosine;

            if (scales is not null && _tuning.QueryAttribution == QueryAttribution.Standardized)
            {
                // No longer a maximum, so this is systematically below what RawCosine would have
                // scored and the floor below rejects more rows. That is the trade, not a
                // regression - see QueryAttribution.Standardized.
                bestCosine = cosines[creditQuery][row];
            }

            var graphScore = graphByRow.GetValueOrDefault(row);
            var coReadScore = coReadByRow.GetValueOrDefault(row);
            var easeScore = easeByRow.GetValueOrDefault(row);
            // Floored at 0 in BestPerRow, so a row the artifact does not cover and a row it covers
            // and finds dissimilar are both worth nothing here rather than one being a penalty.
            var tasteScore = tasteByRow.Length > row && !float.IsNegativeInfinity(tasteByRow[row])
                ? tasteByRow[row]
                : 0;
            var tasteImputed = tasteMissing > 0 && !index.HasTasteAt(row);
            if (tasteImputed)
            {
                tasteScore = tasteMissing;
            }
            if (bestCosine < _tuning.CosineFloor && !crowdInjected.Contains(row))
            {
                // Counted, not just skipped: a row the crowd channels paid a MaxInjected slot for
                // and that dies here is the channel being capped by a gate nothing measured, which
                // is invisible without a number for it.
                if (graphScore > 0 || coReadScore > 0)
                {
                    floored++;
                }

                continue;
            }

            var genreSum = GenreScore(
                index.GenresAt(row), genreWeightById, _tuning.GenreChannelIsRawSum ? 0 : genreNorm);

            var authorMatch = false;
            foreach (var a in index.AuthorsAt(row))
            {
                if (authorIds.Contains(a))
                {
                    authorMatch = true;
                    break;
                }
            }

            if (!authorMatch && _tuning.CreditsIncludeArtists)
            {
                foreach (var a in index.ArtistsAt(row))
                {
                    if (authorIds.Contains(a))
                    {
                        authorMatch = true;
                        break;
                    }
                }
            }

            // Obscurity percentile: 0 = most popular, 1 = most obscure. popularity_global_current
            // is a rank whose "fame" is roughly log-distributed — most good candidates cluster at
            // rank < 2000, so a linear percentile barely separates them. Log-scaling the rank
            // spreads that popular cluster out so the dial can actually reorder it.
            var storedRank = index.PopularityAt(row);
            var rank = storedRank == VectorIndex.Unknown ? maxPopularity : Math.Max(1, storedRank);
            var scaledRank = Math.Clamp(Math.Log(rank) / logMaxPopularity, 0, 1);
            var percentile = obscurity == 0 ? 0.5 : scaledRank;

            var tagScore = TagMath.Score(
                index.TagsAt(row), tagProfile, Idf, null, _tuning.TagCandidateNormPower,
                CategoryWeight, tagTree);

            var semanticAvoid = _tuning.AvoidNeutralize == AvoidNeutralize.Relative
                ? RelativeAvoid(rawAvoid[poolIndex], rawBestCosine, avoidTuning)
                : neutralAvoid[poolIndex];
            // Same norm power as the positive tag channel, so the two sit on one scale.
            var tagAvoid = avoidTagProfile.IsEmpty
                ? 0
                : TagMath.Score(
                    index.TagsAt(row), avoidTagProfile, Idf, null, _tuning.TagCandidateNormPower,
                    CategoryWeight, tagTree);
            if (tagAvoid > 0)
            {
                tagAvoidRows++;
            }

            var avoidScore = BlendAvoid(semanticAvoid, tagAvoid, _tuning);

            var score = EmbeddingMath.HybridScore(
                bestCosine,
                genreSum,
                tagScore,
                authorMatch,
                index.RatingAt(row),
                obscurity,
                percentile,
                w,
                graphScore,
                coReadScore,
                Math.Max(0, distinctiveness),
                tasteScore,
                avoidScore,
                easeScore);
            if (demote is not null && demote.TryGetValue(index.IdAt(row), out var demotion))
            {
                score -= demotion;
            }

            if (commonLive)
            {
                score -= _tuning.CommonWeight
                    * Math.Pow(pageShare!.ShareOf(index.IdAt(row)), _tuning.CommonPower);
            }

            // Emitted for every POOLED candidate, not only the winners: fitting a ranker needs the
            // rows that lost as much as the ones that won, and after this point the pool is
            // collapsed and diversified.
            features?.Add(new EmbeddingMath.CandidateFeatures(
                index.IdAt(row), bestCosine, genreSum, tagScore, authorMatch ? 1 : 0,
                index.RatingAt(row) / 100.0, graphScore, coReadScore, tasteScore,
                Math.Max(0, distinctiveness), scaledRank, avoidScore, tagAvoid, easeScore,
                RouteOf(poolIndex, pooled.Count, injected.Count, coReadInjected.Count, tasteInjected.Count),
                storedRank == VectorIndex.Unknown ? 0 : storedRank, score));
            scored.Add(new Candidate(
                row, score, bestSeedQuery, distinctiveness, authorMatch,
                graphScore > 0, coReadScore > 0, tasteScore > 0 && !tasteImputed, avoidScore > 0));
        }

        var winners = SelectWinners(index, scored, limit, depth, diversity, seedIds, seedWeights, _tuning, useFeel);
        // Calibrated against the head winners (`limit`), not the scored pool or the deeper tail.
        // The pool is RRF-fused, so it holds the top slice of every query at once - by construction
        // the most seed-specific rows in the catalogue, and nothing like what comes back. Pinning
        // the cutoff to `limit` also keeps "Feels like X" labels stable when `depth` extends deeper.
        var calibrationCount = Math.Min(limit, winners.Count);
        var cutoff = AttributionCutoff(
            [.. winners.Take(calibrationCount).Select(c => c.Distinctiveness)], _tuning);
        var feelQueriesByRow = winners.ToDictionary(
            c => c.Row, c => FeelQueries(cosines, scales, queries, c.Row, c.BestSeedQuery, c.Distinctiveness, cutoff));
        var coReadSeedsByRow = coReadSeedByRow.Count > 0 && winners.Any(c => c.CoRead)
            ? await CoReadSeedsForAsync(index, winners.Where(c => c.CoRead).ToList(), seedIds, seedWeights, ct)
            : [];
        // No seed carries enough of the pick for its name to mean anything: the card keeps the
        // co-read reason and says "readers like you" instead.
        foreach (var (row, seeds) in coReadSeedsByRow)
        {
            if (seeds.Count == 0)
            {
                coReadSeedByRow.Remove(row);
            }
        }
        if (easeByRow.Count > 0)
        {
            winners = await AttributeEaseAsync(
                index, winners, easeByRow, coReadSeedByRow, coReadSeedsByRow, seedIds, seedWeights, ct);
        }

        var pool = await BuildCompactPoolAsync(
            conn, index, winners, queries, genreWeightById, tagProfile, vocab, Idf, CategoryWeight, tagTree,
            cutoff, coReadSeedByRow, feelQueriesByRow, coReadSeedsByRow, stampFranchises, ct);
        logger.LogInformation(
            "Semantic reco returned {Count} of {Considered} scored candidates from {Queries} seed " +
            "quer(y/ies) in {Elapsed:F0}ms ({Injected} co-recommended and {CoReadInjected} co-read " +
            "candidates joined the pool, {Floored} crowd-backed rows dropped by the cosine floor, " +
            "{Penalized} rows penalized by the avoid channel, {TagAvoided} carrying a contrastive " +
            "avoided tag)",
            pool.Picks.Count, scored.Count, queries.Count, (DateTime.UtcNow - started).TotalMilliseconds,
            injected.Count, coReadInjected.Count, floored, scored.Count(c => c.Avoided), tagAvoidRows);
        return (pool, index);
    }

    /// <summary>Which stage put pool row <paramref name="poolIndex"/> in: see <c>CandidateFeatures.Route</c>.</summary>
    private static int RouteOf(int poolIndex, int pooled, int graph, int coRead, int taste) =>
        poolIndex < pooled ? 0
        : poolIndex < pooled + graph ? 1
        : poolIndex < pooled + graph + coRead ? 2
        : poolIndex < pooled + graph + coRead + taste ? 3
        : 4;

    /// <summary>
    /// Cosine ∈ [0,1] between the seed genre profile and a candidate's genres, deliberately the same
    /// shape as <see cref="TagMath.Score"/>.
    ///
    /// <para>
    /// It used to be a plain sum of the matched profile weights, and that made the channel's scale
    /// depend on how CONCENTRATED the seed set is rather than on how well a candidate matched.
    /// <see cref="BuildProfileAsync"/> gives each seed's genre <c>1/seedCount</c>, so a genre every
    /// seed carries scores 1.0 whether that is two seeds or four hundred: a narrow seed set handed a
    /// three-genre candidate ~3.0, against a semantic term that tops out at 3.0 × cosine. Genre then
    /// outranked feel on exactly the requests where feel is all there is — the "More like this" rail
    /// and a two-or-three-seed Discover.
    /// </para>
    ///
    /// <para>
    /// Measured on 500 single-seed and 400 three-seed requests graded against the held-out vote
    /// graph (<c>distribution/eval-reco-labels.cs</c>): simply lowering the coefficient to 0.15 took
    /// nDCG@40 from 0.115 to 0.132 at one seed and 0.071 to 0.099 at three, with median pick
    /// popularity flat, so it was not winning by returning famous titles. Normalizing gets the same
    /// correction without a magic number per caller, which is what let
    /// <c>SimilarSeriesService</c>'s single-seed weight override be deleted.
    /// </para>
    /// </summary>
    /// <param name="profileNorm">
    /// The profile's magnitude, or 0 to return the raw sum instead — which is what
    /// <see cref="RecommenderTuning.GenreChannelIsRawSum"/> asks for and nothing in the app does.
    /// </param>
    private static double GenreScore(
        ReadOnlySpan<int> candidateGenres, Dictionary<int, double> profile, double profileNorm)
    {
        if (candidateGenres.Length == 0)
        {
            return 0;
        }

        var dot = 0.0;
        foreach (var g in candidateGenres)
        {
            dot += profile.GetValueOrDefault(g);
        }

        if (dot <= 0)
        {
            return 0;
        }

        // The candidate side is a binary vector, so its norm is just the square root of how many
        // genres it carries. Dividing by it is what stops a title tagged with a dozen genres
        // collecting a match against every profile it is shown.
        return profileNorm <= 0 ? dot : dot / (profileNorm * Math.Sqrt(candidateGenres.Length));
    }

    /// <summary>
    /// The query set: the weighted centroid, plus up to <see cref="RecommenderTuning.MaxSeedQueries"/> individual
    /// seeds. The centroid alone is what dilutes a mixed library; the individual seeds alone would
    /// ignore everything past the cap, which for a 400-title library is nearly all of it. Both, so
    /// a candidate can get in either by matching the library's overall shape or by being a strong
    /// match for one title in it.
    /// <para>
    /// One seed is the exception: the centroid of a single vector <em>is</em> that vector, so the
    /// per-seed query would be a byte-identical duplicate that doubles <see cref="Scan"/> for
    /// nothing. Dropping it changes no result — the tie already resolved to the centroid, whose
    /// <see cref="SeedQuery.SeedTitle"/> is null, and "feels like" the one series you are already
    /// looking at is not an explanation worth printing.
    /// </para>
    /// </summary>
    private static List<SeedQuery> BuildQueries(
        IReadOnlyDictionary<long, float[]> seedVectors,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, string> seedTitles,
        RecommenderTuning tuning)
    {
        var queries = new List<SeedQuery>(tuning.MaxSeedQueries + 1);

        var weighted = seedVectors
            .Select(kv => (kv.Value, Weight: seedWeights?.GetValueOrDefault(kv.Key, 1.0) ?? 1.0))
            .ToList();
        if (EmbeddingMath.WeightedMean(weighted) is { } centroid)
        {
            queries.Add(Pack(centroid, null, null, isCentroid: true));
            if (seedVectors.Count == 1)
            {
                return queries;
            }
        }

        foreach (var id in PickRepresentativeSeeds(seedVectors, seedWeights, tuning))
        {
            queries.Add(Pack(seedVectors[id], seedTitles.GetValueOrDefault(id), id));
        }

        return queries;

        static SeedQuery Pack(float[] vector, string? title, long? id, bool isCentroid = false) =>
            new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, title, isCentroid, id);
    }

    /// <summary>
    /// Which seeds get their own query once there are more of them than
    /// <see cref="RecommenderTuning.MaxSeedQueries"/>. Below that every seed is queried and the
    /// strategy cannot matter, which is why this only moves anything on a whole-library request.
    /// <para>
    /// Seeds are ordered by weight first in every strategy, so the tie-break behaviour
    /// <c>TasteVectorTuning.WeightQuantum</c>'s remarks describe still applies.
    /// </para>
    /// </summary>
    internal static List<long> PickRepresentativeSeeds(
        IReadOnlyDictionary<long, float[]> seedVectors,
        IReadOnlyDictionary<long, double>? seedWeights,
        RecommenderTuning tuning)
    {
        var ids = seedVectors.Keys
            .OrderByDescending(id => seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0)
            .ThenBy(id => id)
            .ToList();
        if (ids.Count <= tuning.MaxSeedQueries)
        {
            return ids;
        }

        double Weight(long id) => Math.Max(0.01, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);

        return tuning.SeedSelection switch
        {
            SeedSelection.Weight => ids.Take(tuning.MaxSeedQueries).ToList(),
            SeedSelection.Medoid => PickMedoids(seedVectors, ids, Weight, tuning.MaxSeedQueries),
            SeedSelection.WeightedFarthest => PickFarthest(seedVectors, ids, Weight, tuning.MaxSeedQueries),
            _ => PickFarthest(seedVectors, ids, _ => 1.0, tuning.MaxSeedQueries),
        };
    }

    /// <summary>
    /// Greedy farthest-point sampling from the highest-weighted seed: each next pick maximizes
    /// <c>(1 - similarity to everything picked) * weight</c>. With a constant weight that is plain
    /// farthest-point sampling, which is what shipped; with the real weights it is
    /// <see cref="SeedSelection.WeightedFarthest"/>, and the difference is whether taste steers the
    /// whole walk or only where it starts.
    /// <para>
    /// Picking the top N by weight instead would happily spend every query on volumes of one series,
    /// which is the dilution this exists to fix — but it also means the picks after the first are
    /// the seed set's corners, not its centres, hence <see cref="PickMedoids"/> as the alternative.
    /// </para>
    /// </summary>
    private static List<long> PickFarthest(
        IReadOnlyDictionary<long, float[]> seedVectors,
        List<long> ids,
        Func<long, double> weight,
        int take)
    {
        var picked = new List<long> { ids[0] };
        var remaining = ids.Skip(1).ToList();
        var maxSimilarity = remaining
            .Select(id => (double)EmbeddingMath.Cosine(seedVectors[id], seedVectors[picked[0]]))
            .ToList();

        while (picked.Count < take && remaining.Count > 0)
        {
            var best = 0;
            var bestScore = double.NegativeInfinity;
            for (var i = 0; i < remaining.Count; i++)
            {
                var score = (1.0 - maxSimilarity[i]) * weight(remaining[i]);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }

            var chosen = remaining[best];
            picked.Add(chosen);
            remaining.RemoveAt(best);
            maxSimilarity.RemoveAt(best);
            for (var i = 0; i < remaining.Count; i++)
            {
                maxSimilarity[i] = Math.Max(
                    maxSimilarity[i], EmbeddingMath.Cosine(seedVectors[remaining[i]], seedVectors[chosen]));
            }
        }

        return picked;
    }

    /// <summary>
    /// Weighted k-means over the seed vectors, then the seed nearest each cluster's mean. Where
    /// farthest-point sampling returns the seed set's hull, this returns one seed per region the
    /// library actually occupies, sized by how much of the library sits there — so a reader with
    /// forty romance titles and one outlier spends its queries on the romance rather than on the
    /// outlier.
    /// <para>
    /// Deterministic on purpose: the initial centres come from the farthest-point walk rather than
    /// from a random k-means++ draw, so two identical requests cannot return different pools and the
    /// 12-hour cache key stays honest. Vectors are unit length, so cosine and Euclidean order
    /// identically and the means only need renormalizing.
    /// </para>
    /// </summary>
    private static List<long> PickMedoids(
        IReadOnlyDictionary<long, float[]> seedVectors,
        List<long> ids,
        Func<long, double> weight,
        int take)
    {
        const int Iterations = 10;

        var centres = PickFarthest(seedVectors, ids, _ => 1.0, take)
            .Select(id => (float[])seedVectors[id].Clone())
            .ToList();
        var assignment = new int[ids.Count];

        for (var pass = 0; pass < Iterations; pass++)
        {
            var moved = false;
            for (var i = 0; i < ids.Count; i++)
            {
                var best = 0;
                var bestSimilarity = float.NegativeInfinity;
                for (var c = 0; c < centres.Count; c++)
                {
                    var similarity = EmbeddingMath.Cosine(seedVectors[ids[i]], centres[c]);
                    if (similarity > bestSimilarity)
                    {
                        bestSimilarity = similarity;
                        best = c;
                    }
                }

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
                var members = new List<(float[] Vector, double Weight)>();
                for (var i = 0; i < ids.Count; i++)
                {
                    if (assignment[i] == c)
                    {
                        members.Add((seedVectors[ids[i]], weight(ids[i])));
                    }
                }

                // An empty cluster keeps its previous centre rather than being dropped: losing it
                // would silently return fewer queries than asked for, and the caller sizes its scan
                // on the count it gets back.
                if (EmbeddingMath.WeightedMean(members) is { } mean)
                {
                    centres[c] = mean;
                }
            }
        }

        var picked = new List<long>(take);
        var used = new HashSet<long>();
        for (var c = 0; c < centres.Count; c++)
        {
            var best = -1L;
            var bestSimilarity = float.NegativeInfinity;
            for (var i = 0; i < ids.Count; i++)
            {
                if (assignment[i] != c || used.Contains(ids[i]))
                {
                    continue;
                }

                var similarity = EmbeddingMath.Cosine(seedVectors[ids[i]], centres[c]);
                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    best = ids[i];
                }
            }

            if (best >= 0)
            {
                picked.Add(best);
                used.Add(best);
            }
        }

        // Clusters that came out empty leave fewer picks than asked for; backfill by weight so the
        // request still issues the number of queries it is paying for.
        foreach (var id in ids)
        {
            if (picked.Count >= take)
            {
                break;
            }

            if (used.Add(id))
            {
                picked.Add(id);
            }
        }

        return picked;
    }

    /// <summary>
    /// The per-row score buffers one <see cref="Scan"/> fills, rented rather than allocated.
    ///
    /// <para>
    /// One channel is a float per catalogue row — half a megabyte at 126k rows — and a whole-library
    /// request builds up to <see cref="RecommenderTuning.MaxSeedQueries"/> + 1 of them in each of the
    /// two spaces. Allocated, that is ~50 MB of Large Object Heap per call, and the LOH is not
    /// compacted by default, so every recommendation served left the process a little bigger.
    /// </para>
    ///
    /// <para>
    /// A rented array is at least <see cref="Rows"/> long and usually longer, holding whatever the
    /// previous renter left past that point. Every consumer must therefore bound its loops on
    /// <see cref="Rows"/> and never on <c>Length</c>.
    /// </para>
    /// </summary>
    private sealed class ScanBuffers(float[][] text, float[][] taste, float[][] avoid, int rows)
        : IDisposable
    {
        private bool _returned;

        public float[][] Text { get; } = text;

        public float[][] Taste { get; } = taste;

        /// <summary>
        /// The avoided titles' channels, in the TEXT space alongside <see cref="Text"/>. Held
        /// separately rather than appended to it because <c>FuseByRank</c>, the attribution walk and
        /// <c>MeasureQueries</c> all read that array whole, and none of them may see a query whose
        /// job is to subtract.
        /// </summary>
        public float[][] Avoid { get; } = avoid;

        public int Rows { get; } = rows;

        public static ScanBuffers Rent(int queries, int tasteQueries, int avoidQueries, int rows)
        {
            var text = new float[queries][];
            for (var q = 0; q < queries; q++)
            {
                text[q] = ScanPools.Floats.Rent(rows);
            }

            var taste = new float[tasteQueries][];
            for (var q = 0; q < tasteQueries; q++)
            {
                taste[q] = ScanPools.Floats.Rent(rows);
            }

            var avoid = new float[avoidQueries][];
            for (var q = 0; q < avoidQueries; q++)
            {
                avoid[q] = ScanPools.Floats.Rent(rows);
            }

            return new ScanBuffers(text, taste, avoid, rows);
        }

        /// <summary>
        /// Hands every buffer back. Guarded because returning one array twice hands the same
        /// instance to two renters, which is a silent data race rather than an exception.
        /// </summary>
        public void Dispose()
        {
            if (_returned)
            {
                return;
            }

            _returned = true;
            foreach (var channel in Text)
            {
                ScanPools.Floats.Return(channel);
            }

            foreach (var channel in Taste)
            {
                ScanPools.Floats.Return(channel);
            }

            foreach (var channel in Avoid)
            {
                ScanPools.Floats.Return(channel);
            }
        }
    }

    /// <summary>
    /// The side tastes a whole-shelf page tops up, and how a row is assigned to one. Both clustered
    /// forms read the behavioural vectors, so they run only when the taste channel is on for this
    /// call (<paramref name="taste"/>, which carries <c>recommendations.tastevectors</c>); otherwise
    /// the plain type x (Action, Romance, neither) lanes.
    /// </summary>
    internal static (IReadOnlyList<ShelfLanes.Side> Sides, Func<int, ShelfLanes.Key?> KeyOfRow) LaneSides(
        VectorIndex index, IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights,
        RecommenderTuning tuning, bool taste)
    {
        var clusters = taste && index.Taste is not null;
        if (tuning.LanesHybrid && clusters)
        {
            return ShelfLanes.HybridSides(
                index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides, tuning.LanesClusterMerge);
        }

        if (tuning.LanesCluster && clusters)
        {
            return ShelfLanes.ClusterSides(
                index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides, tuning.LanesClusterMerge);
        }

        return (
            ShelfLanes.Sides(index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides),
            row => ShelfLanes.KeyOf(index, row));
    }

    /// <summary>
    /// The installed page-share table for the space this request runs in: the feel engine's table
    /// when the request runs on feel vectors and it is installed, the text engine's otherwise. Each
    /// table is built from its own engine's pages, so one engine's table leaves the other's hubs
    /// undamped. A feel request with only the text table installed still gets that one.
    /// </summary>
    private async Task<PageFrequency?> PageShareTableAsync(bool useFeel, CancellationToken ct)
    {
        if (useFeel && feelPageShare is not null && await feelPageShare.Cache.GetAsync(ct) is { } feelTable)
        {
            return feelTable;
        }

        return pageShareCache is null ? null : await pageShareCache.GetAsync(ct);
    }

    private static Dictionary<long, float[]> ReadFeelVectors(VectorIndex index, IReadOnlyCollection<long> ids)
    {
        var result = new Dictionary<long, float[]>(ids.Count);
        foreach (var id in ids)
        {
            if (index.TryGetRow(id, out var row) && index.FeelVectorAt(row) is { } vec)
            {
                result[id] = vec;
            }
        }

        return result;
    }

    /// <summary>
    /// One pass over every row, answering both spaces. The filter predicate is the expensive part
    /// and it is identical for both, so scanning twice would pay for it twice; the behavioural
    /// vectors are also a fraction of the text vectors&apos; width, which is what makes the second
    /// space close to free.
    /// </summary>
    private static ScanBuffers Scan(
        VectorIndex index, FilterPlan plan, List<SeedQuery> queries, List<SeedQuery> tasteQueries,
        List<SeedQuery> avoidQueries, HashSet<long> exclude, bool useFeel, FeelBridge? bridge, CancellationToken ct)
    {
        var buffers = ScanBuffers.Rent(
            queries.Count, tasteQueries.Count, avoidQueries.Count, index.Count);
        var cosines = buffers.Text;
        var taste = buffers.Taste;
        var avoid = buffers.Avoid;
        var feel = useFeel ? index.Feel : null;

        try
        {
            Parallel.For(
                0,
                index.Count,
                new ParallelOptions { CancellationToken = ct },
                row =>
                {
                    var keep = index.Matches(row, plan) && !exclude.Contains(index.IdAt(row));
                    if (feel is not null)
                    {
                        // A row with no feel vector is scored on its text vector against each
                        // query's text twin, mapped onto the feel scale (FeelBridge). The bridge is
                        // null only when every row has a feel vector.
                        var hasFeel = keep && feel.Has(row);
                        var feelVec = hasFeel ? feel.VectorAt(row) : default;
                        var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
                        Span<sbyte> rowVector = stackalloc sbyte[index.Dimensions];
                        var rowScale = 0f;
                        if (keep && bridge is not null && (!hasFeel || bridge.TextForEveryRow))
                        {
                            index.UnpackRow(row, rowVector);
                            rowScale = index.ScaleAt(row);
                        }

                        for (var q = 0; q < queries.Count; q++)
                        {
                            cosines[q][row] = !keep ? float.NegativeInfinity
                                : hasFeel ? EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, feelVec, feelScale)
                                : bridge?.Text[q] is { } twin
                                    ? bridge.Maps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                    : 0f;
                        }

                        for (var q = 0; q < avoidQueries.Count; q++)
                        {
                            avoid[q][row] = !keep ? float.NegativeInfinity
                                : hasFeel && bridge?.AvoidTextOnly[q] != true
                                    ? EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, feelVec, feelScale)
                                : bridge?.AvoidText[q] is { } twin
                                    ? bridge.AvoidMaps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                    : 0f;
                        }
                    }
                    else
                    {
                        // Expanded once for the whole query loop. Stored rows are 4-bit levels packed
                        // two to a byte, so asking the index for a cosine per query would expand the
                        // same row once per query: measured at 48 seed queries, that doubled the time a
                        // request takes.
                        Span<sbyte> rowVector = stackalloc sbyte[index.Dimensions];
                        var rowScale = index.ScaleAt(row);
                        if (keep && (queries.Count > 0 || avoidQueries.Count > 0))
                        {
                            index.UnpackRow(row, rowVector);
                        }

                        for (var q = 0; q < queries.Count; q++)
                        {
                            cosines[q][row] = keep
                                ? EmbeddingMath.QuantizedDot(
                                    queries[q].Packed, queries[q].Scale, rowVector, rowScale)
                                : float.NegativeInfinity;
                        }

                        // Right after the text queries so the expanded rowVector is still the one in
                        // hand; this is the same space, only pulling the other way.
                        for (var q = 0; q < avoidQueries.Count; q++)
                        {
                            avoid[q][row] = keep
                                ? EmbeddingMath.QuantizedDot(
                                    avoidQueries[q].Packed, avoidQueries[q].Scale, rowVector, rowScale)
                                : float.NegativeInfinity;
                        }
                    }

                    for (var q = 0; q < tasteQueries.Count; q++)
                    {
                        // NEGATIVE infinity for a filtered row, but plain 0 for a row the artifact has
                        // no vector for. The first can never be shown; the second simply has no
                        // behavioural evidence and must still be rankable on everything else.
                        taste[q][row] = keep
                            ? index.TasteCosineAt(row, tasteQueries[q].Packed, tasteQueries[q].Scale)
                            : float.NegativeInfinity;
                    }
                });
        }
        catch
        {
            // A cancelled or faulted scan still owns rented arrays; hand them back rather than
            // leaving the pool to refill them from the heap on the next request.
            buffers.Dispose();
            throw;
        }

        return buffers;
    }

    /// <summary>
    /// Keeps at most <see cref="RecommenderTuning.MaxPerFranchise"/> members of any one same-work
    /// component, and optionally drops every member of a component a seed belongs to.
    ///
    /// <para>
    /// Runs on the SORTED list, so the member kept is the best-scoring one rather than whichever the
    /// scan reached first. It runs before the pool is trimmed to <c>limit * 3</c> for MMR, so a
    /// collapsed franchise gives its slots back to other candidates instead of leaving the page
    /// short - which is the whole difference between suppressing a duplicate and losing a result.
    /// </para>
    ///
    /// <para>
    /// MMR cannot do this job. It diversifies on the embedding cosine, and two volumes of one series
    /// are not reliably near each other in that space: they are separate entries with separate
    /// descriptions, and one of them is often a summary of a story the other has not told yet.
    /// </para>
    /// </summary>
    private static List<Candidate> CollapseFranchises(
        List<Candidate> scored, VectorIndex index, IReadOnlyCollection<long> seedIds,
        RecommenderTuning tuning)
    {
        if (tuning.MaxPerFranchise <= 0 && !tuning.ExcludeSeedFranchise)
        {
            return scored;
        }

        var seedFranchises = new HashSet<int>();
        if (tuning.ExcludeSeedFranchise)
        {
            foreach (var id in seedIds)
            {
                if (index.TryGetRow(id, out var row) && index.FranchiseAt(row) != VectorIndex.Unknown)
                {
                    seedFranchises.Add(index.FranchiseAt(row));
                }
            }
        }

        var seen = new Dictionary<int, int>();
        var kept = new List<Candidate>(scored.Count);
        foreach (var candidate in scored)
        {
            var franchise = index.FranchiseAt(candidate.Row);
            // Unknown is "in no franchise", which is most of the catalogue. It is not a component,
            // and treating it as one would collapse every unrelated series into a single slot.
            if (franchise == VectorIndex.Unknown)
            {
                kept.Add(candidate);
                continue;
            }

            if (seedFranchises.Contains(franchise))
            {
                continue;
            }

            var count = seen.GetValueOrDefault(franchise);
            if (tuning.MaxPerFranchise > 0 && count >= tuning.MaxPerFranchise)
            {
                continue;
            }

            seen[franchise] = count + 1;
            kept.Add(candidate);
        }

        return kept;
    }

    /// <summary>Mean of the <paramref name="count"/> highest values among the pool's rows, 0 for an empty pool.</summary>
    private static double MeanOfBest(float[] byRow, List<int> poolRows, int count)
    {
        var values = new List<float>(poolRows.Count);
        foreach (var row in poolRows)
        {
            if (row < byRow.Length && !float.IsNegativeInfinity(byRow[row]))
            {
                values.Add(byRow[row]);
            }
        }

        if (values.Count == 0)
        {
            return 0;
        }

        values.Sort();
        var take = Math.Min(count, values.Count);
        double sum = 0;
        for (var i = values.Count - take; i < values.Count; i++)
        {
            sum += values[i];
        }

        return sum / take;
    }

    /// <summary>Best score per row across a set of channels, with no evidence reading as 0. No channels gives an empty array, which every reader treats as 0.</summary>
    private static float[] BestPerRow(float[][] channels, int rows)
    {
        if (channels.Length == 0)
        {
            return [];
        }

        var best = new float[rows];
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

            // A filtered row keeps its sentinel so the injector can recognise it; anything else
            // floors at 0, because a negative behavioural cosine is evidence of dissimilarity and
            // must not be able to subtract from a candidate&apos;s score.
            best[row] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Math.Max(0, top);
        }

        return best;
    }

    /// <summary>
    /// Behavioural query vectors: the weighted centroid of whatever seeds the artifact covers, plus
    /// the heaviest individual seeds up to <see cref="TasteVectorTuning.MaxSeedQueries"/>.
    ///
    /// <para>
    /// No farthest-point walk here. That strategy exists in the text space to spend a small query
    /// budget on the seed set&apos;s hull, and it was measured to be worth no more than any other
    /// selection; this space is narrower and cheaper per query, so the budget buys more by simply
    /// being larger.
    /// </para>
    /// </summary>
    private static (List<SeedQuery> Queries, double[]? ClusterShares) BuildTasteQueries(
        VectorIndex index, IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights, TasteVectorTuning tuning)
    {
        if (index.Taste is null)
        {
            return ([], null);
        }

        var vectors = new List<(long Id, float[] Vec, double Weight)>();
        var seen = new HashSet<long>();
        foreach (var id in seedIds)
        {
            if (seen.Add(id) && index.TryGetRow(id, out var row) && index.TasteVectorAt(row) is { } vector)
            {
                vectors.Add((id, vector, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0));
            }
        }

        if (vectors.Count == 0)
        {
            return ([], null);
        }

        if (tuning.ClusterCount >= 2 && vectors.Count >= Math.Max(2, tuning.MinClusterSeeds * 2))
        {
            var clusters = TasteClusters.Build(
                vectors, tuning.ClusterCount, tuning.MinClusterSeeds, tuning.MinClusterShare, tuning.ClusterMergeCosine);
            if (clusters.Count >= 2)
            {
                var byId = tuning.ClusterUserSolve
                    ? vectors.ToDictionary(v => v.Id, v => (v.Vec, v.Weight))
                    : null;
                var clusterQueries = new List<SeedQuery>(clusters.Count);
                foreach (var c in clusters)
                {
                    var vec = c.Centroid;
                    if (byId is not null)
                    {
                        var members = c.SeedIds.Select(id => byId[id]).ToList();
                        if (TasteFoldIn.Solve(index, members, tuning.UserSolveLambda, tuning.UserSolveAlpha) is { } solved)
                        {
                            var norm = 0.0;
                            for (var d = 0; d < solved.Length; d++)
                            {
                                norm += (double)solved[d] * solved[d];
                            }

                            if (norm > 0)
                            {
                                var inv = (float)(1.0 / Math.Sqrt(norm));
                                for (var d = 0; d < solved.Length; d++)
                                {
                                    solved[d] *= inv;
                                }

                                vec = solved;
                            }
                        }
                    }

                    clusterQueries.Add(Pack(vec));
                }

                var shares = clusters.Select(c => c.Share).ToArray();
                return (clusterQueries, shares);
            }
        }

        var weighted = vectors.Select(v => (v.Vec, v.Weight)).ToList();
        var queries = new List<SeedQuery>(tuning.MaxSeedQueries + 1);
        var centre = tuning.UserSolve
            ? TasteFoldIn.Solve(index, weighted, tuning.UserSolveLambda, tuning.UserSolveAlpha)
            : EmbeddingMath.WeightedMean(weighted);
        if (centre is { } centroid)
        {
            queries.Add(Pack(centroid));
            if (vectors.Count == 1)
            {
                return (queries, null);
            }
        }

        foreach (var (_, vec, _) in vectors.OrderByDescending(v => v.Weight).Take(tuning.MaxSeedQueries))
        {
            queries.Add(Pack(vec));
        }

        return (queries, null);

        static SeedQuery Pack(float[] vector) =>
            new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, null, false);
    }

    /// <summary>
    /// The avoid channel's query vectors, and the strength each one subtracts with.
    ///
    /// <para>
    /// No centroid here, unlike the seed queries. The seed centroid exists because a library has an
    /// overall shape worth matching; a set of disliked titles does not - the reader rejected each of
    /// them, not their average, and the mean of "harem comedy" and "grimdark seinen" resembles
    /// neither. So each avoided title stands alone and the per-row score is a maximum over them,
    /// which is what makes one dislike dent its near-clones and ten on a theme dent the theme.
    /// </para>
    ///
    /// <para>
    /// Over <see cref="RecommenderTuning.MaxAvoidQueries"/> the set is walked by the same
    /// farthest-point selection <see cref="PickRepresentativeSeeds"/> uses, weighted by strength, so
    /// a long low-rated tail is represented by a spread rather than by whichever 32 the reader
    /// disliked hardest.
    /// </para>
    /// </summary>
    internal static (List<SeedQuery> Queries, double[] Strengths) BuildAvoidQueries(
        EmbeddingStore store, IReadOnlyDictionary<long, double>? avoidWeights, RecommenderTuning tuning)
    {
        var (queries, strengths, _) = BuildAvoidQueries(store, null, avoidWeights, tuning, useFeel: false);
        return (queries, strengths);
    }

    /// <summary>
    /// The avoid queries in the request's space. In the feel space an avoided title with no feel
    /// vector still gets a query, from its text vector, flagged in <c>TextOnly</c> so the scan maps
    /// its cosines onto the feel scale (<see cref="VectorIndex.TextToFeelPairMap"/>) instead of
    /// dotting a text vector with feel rows. Leaving it out would let a dislike of a new series
    /// never reach the penalty.
    /// </summary>
    internal static (List<SeedQuery> Queries, double[] Strengths, bool[] TextOnly) BuildAvoidQueries(
        EmbeddingStore store, VectorIndex? index, IReadOnlyDictionary<long, double>? avoidWeights,
        RecommenderTuning tuning, bool useFeel)
    {
        if (avoidWeights is not { Count: > 0 } || tuning.MaxAvoidQueries <= 0)
        {
            return ([], [], []);
        }

        var ids = avoidWeights.Keys.ToList();
        var feelSpace = useFeel && index?.Feel is not null;
        var feelVectors = feelSpace ? ReadFeelVectors(index!, ids) : null;
        var textVectors = !feelSpace || feelVectors!.Count < ids.Count ? store.GetVectors(ids) : null;
        var allInFeel = feelVectors is not null
            && (textVectors is null || textVectors.Keys.All(feelVectors.ContainsKey));
        // Selection runs in one space: the feel space when it holds every avoided title (the
        // measured behaviour), the text space when some lack a feel vector, since that is the one
        // space holding them all.
        var selectFrom = allInFeel ? feelVectors! : textVectors!;
        if (selectFrom.Count == 0)
        {
            return ([], [], []);
        }

        var chosen = PickRepresentativeSeeds(
            selectFrom, avoidWeights, tuning with { MaxSeedQueries = tuning.MaxAvoidQueries });

        var queries = new List<SeedQuery>(chosen.Count);
        var strengths = new double[chosen.Count];
        var textOnly = new bool[chosen.Count];
        for (var i = 0; i < chosen.Count; i++)
        {
            var id = chosen[i];
            float[] vector;
            if (feelVectors is not null && feelVectors.TryGetValue(id, out var feelVector))
            {
                vector = feelVector;
            }
            else
            {
                vector = textVectors![id];
                textOnly[i] = feelSpace;
            }

            var packed = EmbeddingMath.QuantizeQuery(vector, out var scale);
            queries.Add(new SeedQuery(packed, scale, null, false, id));
            strengths[i] = Math.Clamp(avoidWeights.GetValueOrDefault(id, 1.0), 0, 1);
        }

        return (queries, strengths, textOnly);
    }

    /// <summary>
    /// Whether seeds with a feel vector carry at least <paramref name="minShare"/> of the weight of
    /// the seeds that have any vector at all. A seed with neither is in no semantic query in either
    /// space, so it counts on neither side.
    /// </summary>
    internal static bool FeelCoversSeeds(
        IEnumerable<long> feelIds, IEnumerable<long> textIds, IReadOnlyDictionary<long, double>? seedWeights,
        double minShare)
    {
        var feel = feelIds as ICollection<long> ?? feelIds.ToList();
        if (feel.Count == 0)
        {
            return false;
        }

        double Weight(long id) => Math.Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
        var covered = new HashSet<long>(feel);
        var coveredWeight = covered.Sum(Weight);
        var total = coveredWeight + textIds.Where(id => !covered.Contains(id)).Distinct().Sum(Weight);
        return total > 0 && coveredWeight >= minShare * total;
    }

    /// <summary>
    /// What a feel-space scan needs to score a row or an avoided title the feel layer does not
    /// hold: text twins of the queries, and per query a <see cref="SpaceMap"/> onto the feel scale.
    /// Null when the layer covers every row and every avoided title, which is the published file
    /// today, so that scan stays exactly the one that was measured.
    /// </summary>
    internal sealed class FeelBridge
    {
        /// <summary>Per seed query, its text twin, or null when no seed it is built from has a text vector.</summary>
        public required SeedQuery?[] Text { get; init; }

        public required SpaceMap[] Maps { get; init; }

        /// <summary>Per avoid query: its text twin, or the query itself for a text-only one.</summary>
        public required SeedQuery?[] AvoidText { get; init; }

        public required SpaceMap[] AvoidMaps { get; init; }

        public required bool[] AvoidTextOnly { get; init; }

        /// <summary>A text-only avoid query is dotted with every row's text vector.</summary>
        public bool TextForEveryRow { get; init; }
    }

    private static FeelBridge? BuildFeelBridge(
        VectorIndex index, List<SeedQuery> queries, IReadOnlyCollection<long> feelSeedIds,
        IReadOnlyDictionary<long, float[]> textSeedVectors, IReadOnlyDictionary<long, double>? seedWeights,
        List<SeedQuery> avoidQueries, bool[] avoidTextOnly, EmbeddingStore store)
    {
        var rowsMissing = !index.FeelCoversEveryRow;
        var anyTextOnly = avoidTextOnly.Any(t => t);
        if (!rowsMissing && !anyTextOnly)
        {
            return null;
        }

        var text = new SeedQuery?[queries.Count];
        var maps = new SpaceMap[queries.Count];
        var avoidText = new SeedQuery?[avoidQueries.Count];
        var avoidMaps = new SpaceMap[avoidQueries.Count];
        if (rowsMissing)
        {
            // The centroid's twin averages the text vectors of the seeds the feel centroid was built
            // from, with the same weights, so both stand for the same set of seeds.
            for (var q = 0; q < queries.Count; q++)
            {
                float[]? vector = null;
                if (queries[q].IsCentroid)
                {
                    vector = EmbeddingMath.WeightedMean(
                        [.. feelSeedIds.Where(textSeedVectors.ContainsKey)
                            .Select(id => (textSeedVectors[id], seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0))]);
                }
                else if (queries[q].SeedId is { } id && textSeedVectors.TryGetValue(id, out var seedText))
                {
                    vector = seedText;
                }

                text[q] = vector is null ? null : Pack(vector);
            }

            var avoidIds = avoidQueries
                .Select((query, i) => (query, i))
                .Where(x => !avoidTextOnly[x.i] && x.query.SeedId is not null)
                .Select(x => x.query.SeedId!.Value)
                .ToList();
            var avoidTextVectors = avoidIds.Count > 0 ? store.GetVectors(avoidIds) : [];
            for (var q = 0; q < avoidQueries.Count; q++)
            {
                if (!avoidTextOnly[q] && avoidQueries[q].SeedId is { } id && avoidTextVectors.TryGetValue(id, out var vec))
                {
                    avoidText[q] = Pack(vec);
                }
            }

            MeasureMaps(index, queries, text, maps);
            MeasureMaps(index, avoidQueries, avoidText, avoidMaps);
        }

        for (var q = 0; q < avoidQueries.Count; q++)
        {
            if (avoidTextOnly[q])
            {
                avoidText[q] = avoidQueries[q];
                avoidMaps[q] = index.TextToFeelPairMap;
            }
        }

        return new FeelBridge
        {
            Text = text,
            Maps = maps,
            AvoidText = avoidText,
            AvoidMaps = avoidMaps,
            AvoidTextOnly = avoidTextOnly,
            TextForEveryRow = anyTextOnly,
        };

        static SeedQuery Pack(float[] vector) =>
            new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, null, false);
    }

    /// <summary>
    /// Fits each query's text twin onto its feel query over a fixed sample of rows that carry both
    /// vectors. Per query rather than one global map, because a centroid of many seeds spreads its
    /// cosines differently from a single title.
    /// </summary>
    private static void MeasureMaps(VectorIndex index, List<SeedQuery> feelQueries, SeedQuery?[] twins, SpaceMap[] maps)
    {
        var builders = new SpaceMap.Builder?[feelQueries.Count];
        for (var q = 0; q < feelQueries.Count; q++)
        {
            builders[q] = twins[q] is null ? null : new SpaceMap.Builder();
        }

        if (builders.All(b => b is null))
        {
            Array.Fill(maps, SpaceMap.Identity);
            return;
        }

        var feel = index.Feel!;
        Span<sbyte> rowVector = stackalloc sbyte[index.Dimensions];
        foreach (var row in index.FeelSampleRows(SpaceMap.SampleSize))
        {
            index.UnpackRow(row, rowVector);
            var rowScale = index.ScaleAt(row);
            var feelVec = feel.VectorAt(row);
            var feelScale = feel.ScaleAt(row);
            for (var q = 0; q < feelQueries.Count; q++)
            {
                if (builders[q] is not { } builder)
                {
                    continue;
                }

                builder.Add(
                    EmbeddingMath.QuantizedDot(twins[q]!.Packed, twins[q]!.Scale, rowVector, rowScale),
                    EmbeddingMath.QuantizedDot(feelQueries[q].Packed, feelQueries[q].Scale, feelVec, feelScale));
            }
        }

        for (var q = 0; q < feelQueries.Count; q++)
        {
            maps[q] = builders[q]?.Build() ?? SpaceMap.Identity;
        }
    }

    /// <summary>
    /// The two halves of the avoid channel collapsed into the one score
    /// <see cref="EmbeddingMath.HybridScore"/> subtracts. See <see cref="AvoidBlend"/> for why there
    /// are two of them.
    ///
    /// <para>
    /// The tag half is clamped into [0, 1] here rather than at the call site, because
    /// <see cref="RecommenderTuning.TagCandidateNormPower"/> ships below 1 and
    /// <see cref="TagMath.Score"/> is therefore no longer bounded by 1. Without the clamp a product
    /// could exceed the semantic penalty it is supposed to damp, and the gate's floor would mean a
    /// different thing at every norm power.
    /// </para>
    /// </summary>
    internal static double BlendAvoid(double semanticAvoid, double tagAvoid, RecommenderTuning tuning)
    {
        var tag = Math.Clamp(tagAvoid, 0, 1);
        return tuning.AvoidBlend switch
        {
            AvoidBlend.Semantic => semanticAvoid,
            AvoidBlend.Tag => tag,
            AvoidBlend.Gate => tag >= tuning.AvoidTagFloor ? semanticAvoid : 0,
            _ => semanticAvoid * tag,
        };
    }

    /// <summary>
    /// How much one row resembles the avoided set, in [0, 1] like every other channel: the best
    /// strength-weighted cosine, rescaled so <paramref name="floor"/> is zero and 1.0 stays 1.0.
    /// Below the floor a pick is not a near-clone of anything the reader rejected and pays nothing.
    /// </summary>
    internal static double AvoidScore(float[][] avoid, double[] strengths, int row, double floor)
    {
        if (avoid.Length == 0)
        {
            return 0;
        }

        var span = 1.0 - floor;
        if (span <= 0)
        {
            return 0;
        }

        var best = 0.0;
        for (var q = 0; q < avoid.Length; q++)
        {
            var cosine = avoid[q][row];
            if (float.IsNegativeInfinity(cosine) || cosine <= floor)
            {
                continue;
            }

            var scaled = strengths[q] * Math.Min(1.0, (cosine - floor) / span);
            if (scaled > best)
            {
                best = scaled;
            }
        }

        return best;
    }

    /// <summary>
    /// <see cref="AvoidNeutralize.Relative"/>: what is left of a row's resemblance to the avoided
    /// set once its resemblance to the reader's own seeds is taken off. Both sides are put on the
    /// same <see cref="RecommenderTuning.AvoidFloor"/> scale first, so the subtraction compares two
    /// numbers that mean the same thing.
    ///
    /// <para>
    /// A hub row is near both sets and cancels, which is the whole point: v1 and v2 taxed fame
    /// because a famous row is near everything, including whatever the reader kept.
    /// </para>
    /// </summary>
    internal static double RelativeAvoid(double raw, double bestCosine, RecommenderTuning tuning)
    {
        var span = 1.0 - tuning.AvoidFloor;
        if (span <= 0 || double.IsNegativeInfinity(bestCosine))
        {
            return raw;
        }

        var positive = Math.Clamp((bestCosine - tuning.AvoidFloor) / span, 0, 1);
        return Math.Max(0, raw - (tuning.AvoidRelativeMargin * positive));
    }

    /// <summary>
    /// <see cref="AvoidNeutralize.PopResidual"/>: each pool row's raw avoid score minus the mean of
    /// its own popularity bucket, so a row is penalized for resembling the avoided set more than
    /// other titles of the same fame do rather than for being famous.
    ///
    /// <para>
    /// A bucket holding fewer than <see cref="RecommenderTuning.AvoidPopMinBucket"/> rows falls back
    /// to the pool mean: a mean over three rows describes those rows, not the fame band.
    /// </para>
    /// </summary>
    internal static double[] PopResidualAvoid(
        IReadOnlyList<double> raw, IReadOnlyList<double> scaledRanks, RecommenderTuning tuning)
    {
        var buckets = Math.Max(1, tuning.AvoidPopBuckets);
        var sums = new double[buckets];
        var counts = new int[buckets];
        var bucketOf = new int[raw.Count];
        var poolSum = 0.0;
        for (var i = 0; i < raw.Count; i++)
        {
            var bucket = Math.Clamp((int)(scaledRanks[i] * buckets), 0, buckets - 1);
            bucketOf[i] = bucket;
            sums[bucket] += raw[i];
            counts[bucket]++;
            poolSum += raw[i];
        }

        var poolMean = raw.Count == 0 ? 0 : poolSum / raw.Count;
        var result = new double[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var bucket = bucketOf[i];
            var mean = counts[bucket] >= tuning.AvoidPopMinBucket
                ? sums[bucket] / counts[bucket]
                : poolMean;
            result[i] = Math.Max(0, raw[i] - mean);
        }

        return result;
    }

    /// <summary>
    /// <see cref="AvoidNeutralize.Standardized"/>: how many deviations above an avoided query's own
    /// mean this row sits, rescaled so <see cref="RecommenderTuning.AvoidZFloor"/> is zero and
    /// <c>floor + span</c> is a full penalty, maximum over the queries.
    ///
    /// <para>
    /// The same statistic <see cref="MeasureQueries"/> already computes for the text queries, read
    /// over <c>ScanBuffers.Avoid</c>. A query with no spread says nothing about any row and scores
    /// zero rather than dividing by nearly nothing.
    /// </para>
    /// </summary>
    internal static double StandardizedAvoid(
        float[][] avoid, double[] strengths, QueryScale[] scales, int row, RecommenderTuning tuning)
    {
        if (tuning.AvoidZSpan <= 0)
        {
            return 0;
        }

        var best = 0.0;
        for (var q = 0; q < avoid.Length; q++)
        {
            var cosine = avoid[q][row];
            if (float.IsNegativeInfinity(cosine) || scales[q].Deviation <= 0)
            {
                continue;
            }

            var z = (cosine - scales[q].Mean) / scales[q].Deviation;
            var scaled = strengths[q]
                * Math.Clamp((z - tuning.AvoidZFloor) / tuning.AvoidZSpan, 0, 1);
            if (scaled > best)
            {
                best = scaled;
            }
        }

        return best;
    }

    /// <summary>
    /// Rows the behavioural channel vouches for that no text query pooled. Same contract as
    /// <see cref="InjectGraphCandidates"/>: it reuses <c>Scan</c>&apos;s negative-infinity sentinel
    /// rather than re-testing the filters, so there is no second copy of
    /// <c>RecommendationFilters</c>&apos;s logic and no way to smuggle a row past one.
    /// </summary>
    internal static List<int> InjectTasteCandidates(
        float[][] cosines, List<int> pooled, IEnumerable<int> alreadyInjected, float[] tasteByRow,
        TasteVectorTuning tuning)
    {
        var injected = new List<int>();
        if (tuning.Weight <= 0 || tuning.MaxInjected <= 0 || cosines.Length == 0)
        {
            return injected;
        }

        var taken = new HashSet<int>(pooled);
        taken.UnionWith(alreadyInjected);

        var best = 0f;
        for (var row = 0; row < tasteByRow.Length; row++)
        {
            if (!float.IsNegativeInfinity(tasteByRow[row]) && tasteByRow[row] > best)
            {
                best = tasteByRow[row];
            }
        }

        if (best <= 0)
        {
            return injected;
        }

        var floor = best * tuning.MinInjectedScore;
        var candidates = new List<(int Row, float Score)>();
        for (var row = 0; row < tasteByRow.Length; row++)
        {
            var score = tasteByRow[row];
            if (float.IsNegativeInfinity(score) || score < floor || taken.Contains(row))
            {
                continue;
            }

            // The same sentinel test InjectGraphCandidates uses: channel 0 holding -inf means the
            // row failed the filter plan, the exclusion set or the required tags.
            if (float.IsNegativeInfinity(cosines[0][row]))
            {
                continue;
            }

            candidates.Add((row, score));
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        foreach (var (row, _) in candidates.Take(tuning.MaxInjected))
        {
            injected.Add(row);
        }

        return injected;
    }

    /// <summary>
    /// The distinctiveness a candidate has to exceed before it may name a seed.
    ///
    /// <para>
    /// Under <see cref="AttributionScale.Absolute"/> this is just the configured margin, which is
    /// what shipped and which does not survive a change of library size: the gap's mean climbs with
    /// the seed count while its spread stays put, so a fixed bar walks through the distribution
    /// rather than holding a position in it.
    /// </para>
    ///
    /// <para>
    /// Under <see cref="AttributionScale.PoolRelative"/> the margin is read as standard deviations
    /// of the returned candidates' distinctiveness spread, so it asks "is this candidate distinctive
    /// <em>compared with the others we are about to show</em>" - a question whose answer does not
    /// move when the library grows. The cutoff never drops below zero, so a row the centroid
    /// explains better than any single seed stays unnamed however flat the pool is; and a pool with
    /// no spread at all names nobody rather than everybody, since "nothing here stands out" is the
    /// honest reading of that.
    /// </para>
    /// </summary>
    internal static double AttributionCutoff(
        IReadOnlyList<double> distinctiveness, RecommenderTuning tuning)
    {
        if (tuning.AttributionScale == AttributionScale.Absolute)
        {
            return tuning.AttributionMargin;
        }

        if (distinctiveness.Count == 0)
        {
            return double.PositiveInfinity;
        }

        var mean = distinctiveness.Average();
        var variance = distinctiveness.Sum(d => (d - mean) * (d - mean)) / distinctiveness.Count;
        var deviation = Math.Sqrt(Math.Max(0, variance));
        return deviation <= 0
            ? double.PositiveInfinity
            : Math.Max(0, mean + (tuning.AttributionMargin * deviation));
    }

    /// <summary>
    /// How much one query's cosine says about a row: the raw cosine, or under measured attribution
    /// how far above that query's own mean it sits. A query with no spread credits nothing.
    /// </summary>
    private static double Credit(QueryScale[]? scales, int q, double cosine) =>
        scales is null
            ? cosine
            : scales[q].Deviation <= 0
                ? 0
                : (cosine - scales[q].Mean) / scales[q].Deviation;

    /// <summary>
    /// The seed queries that may name a row after "Feels like", best first: the one scoring chose,
    /// then every other titled seed that also clears <paramref name="cutoff"/> against the centroid.
    /// Empty when the chosen one does not, since nothing below the best can clear a bar it missed.
    /// </summary>
    internal static List<int> FeelQueries(
        float[][] cosines, QueryScale[]? scales, IReadOnlyList<SeedQuery> queries, int row,
        int bestSeedQuery, double distinctiveness, double cutoff)
    {
        if (bestSeedQuery < 0 || distinctiveness <= cutoff || queries[bestSeedQuery].SeedTitle is null)
        {
            return [];
        }

        var centroid = double.NegativeInfinity;
        for (var q = 0; q < queries.Count; q++)
        {
            if (queries[q].IsCentroid)
            {
                centroid = Credit(scales, q, cosines[q][row]);
            }
        }

        var others = new List<(int Query, double Distinctiveness)>();
        for (var q = 0; q < queries.Count; q++)
        {
            if (q == bestSeedQuery || queries[q].IsCentroid || queries[q].SeedTitle is null)
            {
                continue;
            }

            var gap = Credit(scales, q, cosines[q][row]) - centroid;
            if (gap > cutoff)
            {
                others.Add((q, gap));
            }
        }

        return [bestSeedQuery, .. others.OrderByDescending(o => o.Distinctiveness).Select(o => o.Query)];
    }

    /// <summary>
    /// One query channel's cosine distribution over the rows that survived the filter plan.
    /// <see cref="Deviation"/> is 0 when the channel has no spread at all, which only happens on a
    /// degenerate index but must not become a division.
    /// </summary>
    internal readonly record struct QueryScale(double Mean, double Deviation);

    /// <summary>
    /// Mean and standard deviation per query channel, over survivors only. Rejected rows are
    /// <see cref="float.NegativeInfinity"/> in <em>every</em> channel (see <see cref="Scan"/>), so
    /// each channel measures the same row set and the resulting z-scores are comparable across
    /// queries, which is the whole point of computing them.
    ///
    /// <para>
    /// Single pass with double accumulators: the values are cosines in [-1, 1] and the counts are in
    /// the hundreds of thousands, so the mean and the second moment stay far enough apart for
    /// <c>E[x^2] - E[x]^2</c> to hold its precision. Cost is one linear read per channel against a
    /// scan that already did a full dot product per row per channel.
    /// </para>
    /// </summary>
    internal static QueryScale[] MeasureQueries(float[][] cosines, int rowCount)
    {
        var scales = new QueryScale[cosines.Length];
        for (var q = 0; q < cosines.Length; q++)
        {
            var channel = cosines[q];
            var count = 0L;
            var sum = 0.0;
            var sumSquares = 0.0;
            for (var row = 0; row < rowCount; row++)
            {
                var value = channel[row];
                if (float.IsNegativeInfinity(value))
                {
                    continue;
                }

                count++;
                sum += value;
                sumSquares += (double)value * value;
            }

            if (count == 0)
            {
                scales[q] = new QueryScale(0, 0);
                continue;
            }

            var mean = sum / count;
            var variance = Math.Max(0, (sumSquares / count) - (mean * mean));
            scales[q] = new QueryScale(mean, Math.Sqrt(variance));
        }

        return scales;
    }

    /// <summary>
    /// The union of each query's top <paramref name="poolPerQuery"/> rows, the pool's membership.
    /// Only membership comes out of this; the caller scores the survivors on cosines, for the reason
    /// in the class summary. Rows come out channel by channel, best first within each.
    /// <para>
    /// A bounded selection per channel rather than a sort of every survivor: a whole-library request
    /// has dozens of channels over the whole catalogue and reads at most a couple of thousand rows
    /// of each. Ties break on the lower row so the pool does not depend on sort stability.
    /// </para>
    /// </summary>
    internal static List<int> FuseByRank(float[][] cosines, int rowCount, int poolPerQuery)
    {
        var channel0 = cosines[0];
        var survivors = ScanPools.Ints.Rent(rowCount);
        try
        {
            var count = 0;
            for (var row = 0; row < rowCount; row++)
            {
                if (!float.IsNegativeInfinity(channel0[row]))
                {
                    survivors[count++] = row;
                }
            }

            var take = Math.Min(poolPerQuery, count);
            var tops = new int[cosines.Length][];
            Parallel.For(0, cosines.Length, c => tops[c] = TopRows(cosines[c], survivors, count, take));

            var seen = new HashSet<int>();
            var pooled = new List<int>();
            foreach (var top in tops)
            {
                foreach (var row in top)
                {
                    if (seen.Add(row))
                    {
                        pooled.Add(row);
                    }
                }
            }

            return pooled;
        }
        finally
        {
            ScanPools.Ints.Return(survivors);
        }
    }

    /// <summary>The <paramref name="take"/> best of the first <paramref name="count"/> survivors, best first.</summary>
    private static int[] TopRows(float[] channel, int[] survivors, int count, int take)
    {
        if (take <= 0)
        {
            return [];
        }

        // Min-heap on the ranking, so the root is the weakest row kept so far.
        var heap = new PriorityQueue<int, (float Cosine, int Row)>(take + 1, WeakestFirst.Instance);
        for (var i = 0; i < count; i++)
        {
            var row = survivors[i];
            var key = (channel[row], row);
            if (heap.Count < take)
            {
                heap.Enqueue(row, key);
            }
            else if (heap.TryPeek(out _, out var weakest) && WeakestFirst.Instance.Compare(key, weakest) > 0)
            {
                heap.DequeueEnqueue(row, key);
            }
        }

        var top = new int[heap.Count];
        for (var i = top.Length - 1; i >= 0; i--)
        {
            top[i] = heap.Dequeue();
        }

        return top;
    }

    private sealed class WeakestFirst : IComparer<(float Cosine, int Row)>
    {
        public static readonly WeakestFirst Instance = new();

        public int Compare((float Cosine, int Row) x, (float Cosine, int Row) y)
        {
            var byCosine = x.Cosine.CompareTo(y.Cosine);
            return byCosine != 0 ? byCosine : y.Row.CompareTo(x.Row);
        }
    }

    /// <summary>
    /// Keeps a load started only to warm its cache from surfacing as an unobserved exception when
    /// the call returns before awaiting it. A failure still reaches whoever awaits the load.
    /// </summary>
    private static void Observe(Task? load) =>
        load?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    /// <summary>
    /// Co-recommendation score per index row, from the graph artifact. Empty when there is no
    /// artifact installed, which is the normal state until one is published — the channel then
    /// contributes nothing and everything downstream behaves exactly as it did before it existed.
    /// </summary>
    private async Task<Dictionary<int, double>> BuildGraphScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CancellationToken ct)
    {
        var graph = await graphCache.GetAsync(ct);
        if (graph is null)
        {
            return [];
        }

        var byId = RecoGraphScorer.Score(graph, seedIds, seedWeights, graphTuning);
        var byRow = new Dictionary<int, double>(byId.Count);
        foreach (var (id, score) in byId)
        {
            // The graph covers series the vector index does not (novels, inactive rows, anything
            // never embedded). Those are not recommendable, so they are dropped here rather than
            // being carried to a lookup that would fail later.
            if (index.TryGetRow(id, out var row))
            {
                byRow[row] = score;
            }
        }

        return byRow;
    }

    /// <summary>
    /// The co-read equivalent of <see cref="BuildGraphScoresAsync"/>. Kept as its own method rather
    /// than a parameterized one: the two scorers take different tunings and mean different things,
    /// and the only shared part is the id-to-row projection below, which is three lines.
    /// </summary>
    /// <returns>
    /// The score per row, and per row the seed that contributed most to it, which hydration turns
    /// into "Readers who finished X also finished this".
    /// </returns>
    private async Task<(Dictionary<int, double> Scores, Dictionary<int, long> Seeds)> BuildCoReadScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CancellationToken ct)
    {
        var graph = await coReadCache.GetAsync(ct);
        if (graph is null)
        {
            return ([], []);
        }

        var seedById = new Dictionary<long, long>();
        var byId = CoReadScorer.Score(graph, seedIds, seedWeights, coReadTuning, seedById);
        var byRow = new Dictionary<int, double>(byId.Count);
        var seedByRow = new Dictionary<int, long>(byId.Count);
        foreach (var (id, score) in byId)
        {
            // The graph covers series the vector index does not (novels, inactive rows, anything
            // never embedded). Those are not recommendable, so they are dropped here rather than
            // being carried to a lookup that would fail later.
            if (index.TryGetRow(id, out var row))
            {
                byRow[row] = score;
                if (seedById.TryGetValue(id, out var seed))
                {
                    seedByRow[row] = seed;
                }
            }
        }

        return (byRow, seedByRow);
    }

    /// <summary>EASE scores keyed by index row; rows the index does not hold are dropped.</summary>
    private async Task<Dictionary<int, double>> BuildEaseScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CancellationToken ct)
    {
        var table = await easeCache!.GetAsync(ct);
        if (table is null)
        {
            return [];
        }

        var byRow = new Dictionary<int, double>();
        foreach (var (id, score) in EaseScorer.Score(table, seedIds, seedWeights, _easeTuning))
        {
            if (index.TryGetRow(id, out var row))
            {
                byRow[row] = score;
            }
        }

        return byRow;
    }

    /// <summary>
    /// Gives a pick the EASE table pushed up the co-read card reason, "Readers who finished X also
    /// finished this", naming the seed with the largest positive weighted contribution. That is literally
    /// what the table measures (it is fitted on finished lists), so no new wording is needed. Only
    /// picks with no co-read reason of their own, and only where some seed weighs them up: a row the
    /// table scores at or below zero keeps whatever reason it had. When no seed carries
    /// <see cref="RecommenderTuning.MinReasonShare"/> of the pick, the reason names no seed ("Readers
    /// like you also finished this"). Rewrites the reason fields only, never the order or the score.
    /// </summary>
    private async Task<List<Candidate>> AttributeEaseAsync(
        VectorIndex index,
        List<Candidate> winners,
        Dictionary<int, double> easeByRow,
        Dictionary<int, long> coReadSeedByRow,
        Dictionary<int, List<long>> coReadSeedsByRow,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CancellationToken ct)
    {
        var unexplained = winners
            .Where(c => !c.CoRead && easeByRow.GetValueOrDefault(c.Row) > 0)
            .ToDictionary(c => index.IdAt(c.Row), c => c.Row);
        if (unexplained.Count == 0 || await easeCache!.GetAsync(ct) is not { } table)
        {
            return winners;
        }

        var seedsById = EaseScorer.SeedsFor(
            table, seedIds, seedWeights, unexplained.Keys.ToHashSet(), _tuning.MinReasonShare);
        if (seedsById.Count == 0)
        {
            return winners;
        }

        var attributed = new HashSet<int>();
        foreach (var (id, seeds) in seedsById)
        {
            var row = unexplained[id];
            if (seeds.Count == 0)
            {
                // Pushed up by many seeds a little each: a co-read reason with no seed named.
                attributed.Add(row);
                continue;
            }

            coReadSeedByRow[row] = seeds[0];
            coReadSeedsByRow[row] = seeds;
            attributed.Add(row);
        }

        return [.. winners.Select(c => attributed.Contains(c.Row) ? c with { CoRead = true } : c)];
    }

    /// <summary>
    /// Rows the EASE table vouches for that nothing else pooled, best first and capped. Same
    /// contract as <see cref="InjectCoReadCandidates"/>.
    /// </summary>
    internal static List<int> InjectEaseCandidates(
        float[][] cosines,
        List<int> pooled,
        List<int> alreadyInjected,
        Dictionary<int, double> easeByRow,
        EaseTuning tuning)
    {
        if (easeByRow.Count == 0 || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var already = new HashSet<int>(pooled);
        already.UnionWith(alreadyInjected);
        var candidates = new List<(int Row, double Score)>();
        foreach (var (row, score) in easeByRow)
        {
            if (score >= tuning.MinInjectedScore && !already.Contains(row) && !float.IsNegativeInfinity(cosines[0][row]))
            {
                candidates.Add((row, score));
            }
        }

        candidates.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Row.CompareTo(b.Row));
        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    /// <summary>
    /// Every seed the co-read graph pairs with each co-read winner, strongest first, keyed by row.
    /// </summary>
    private async Task<Dictionary<int, List<long>>> CoReadSeedsForAsync(
        VectorIndex index,
        List<Candidate> winners,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        CancellationToken ct)
    {
        var graph = await coReadCache.GetAsync(ct);
        if (graph is null)
        {
            return [];
        }

        var rowById = winners.ToDictionary(w => index.IdAt(w.Row), w => w.Row);
        var byId = CoReadScorer.SeedsFor(
            graph, seedIds, seedWeights, coReadTuning, rowById.Keys.ToHashSet(), _tuning.MinReasonShare);
        return byId.ToDictionary(kv => rowById[kv.Key], kv => kv.Value);
    }

    /// <summary>
    /// Rows the co-read graph vouches for that nothing else pooled, best-scoring first and capped.
    /// Same contract as <see cref="InjectGraphCandidates"/>, and it excludes that method's output
    /// too: a row both channels vouch for is already in, and letting it consume a slot here would
    /// silently shrink this channel's real cap.
    /// </summary>
    internal static List<int> InjectCoReadCandidates(
        float[][] cosines,
        List<int> pooled,
        List<int> alreadyInjected,
        Dictionary<int, double> coReadByRow,
        CoReadTuning tuning)
    {
        if (coReadByRow.Count == 0 || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var already = new HashSet<int>(pooled);
        already.UnionWith(alreadyInjected);

        var candidates = new List<(int Row, double Score)>();
        foreach (var (row, score) in coReadByRow)
        {
            if (score >= tuning.MinInjectedScore
                && !already.Contains(row)
                && !float.IsNegativeInfinity(cosines[0][row]))
            {
                candidates.Add((row, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    /// <summary>
    /// Rows the graph vouches for that no channel's ranking pooled, best-scoring first and capped.
    /// This is what lets the channel <em>discover</em> rather than merely reorder: a candidate the
    /// embeddings rank 40,000th is never considered, however many readers pair it with the library.
    ///
    /// <para>
    /// Only well-corroborated candidates get in, per
    /// <see cref="RecoGraphTuning.MinInjectedScore"/>. Pool entry matters more than it looks:
    /// <see cref="FuseByRank"/> pools on cosine alone while
    /// <see cref="EmbeddingMath.HybridScore"/> ranks on the structured channels too, so a row that
    /// enters here can win on genre, tag and quality without ever having been near the cosine
    /// top-200. That is the point when several seeds agree, and a bug when it rests on one edge.
    /// </para>
    ///
    /// <para>
    /// Filter survival is already decided — <see cref="Scan"/> writes
    /// <see cref="float.NegativeInfinity"/> into every channel for a row that failed the filter
    /// plan, the exclusion set, or the required tags — so testing channel 0 for that sentinel is the
    /// same predicate <see cref="FuseByRank"/> uses, and no filter logic is duplicated here.
    /// </para>
    /// </summary>
    internal static List<int> InjectGraphCandidates(
        float[][] cosines, List<int> pooled, Dictionary<int, double> graphByRow, RecoGraphTuning tuning)
    {
        if (graphByRow.Count == 0 || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var already = new HashSet<int>(pooled);
        var candidates = new List<(int Row, double Score)>();
        foreach (var (row, score) in graphByRow)
        {
            if (score >= tuning.MinInjectedScore
                && !already.Contains(row)
                && !float.IsNegativeInfinity(cosines[0][row]))
            {
                candidates.Add((row, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    /// <summary>
    /// Orders the scored pool and diversifies the calibrated head (<paramref name="limit"/>).
    /// Relevance is min-max normalized over the <c>limit * 3</c> head window because MMR subtracts a
    /// cosine from it and the hybrid score has no natural range; negative candidate-to-candidate
    /// cosines are clamped away for the same reason. When <paramref name="depth"/> exceeds
    /// <paramref name="limit"/>, the remaining relevance-sorted tail follows the diversified head so
    /// raising depth neither explodes MMR's O(N^2) work nor disturbs the calibrated head.
    /// </summary>
    private static List<Candidate> SelectWinners(
        VectorIndex index, List<Candidate> scored, int limit, int depth, double diversity,
        IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights,
        RecommenderTuning tuning, bool useFeel)
    {
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        // Collapsed on the sorted list and BEFORE the pool is trimmed, so a suppressed franchise
        // gives its slots back to other candidates rather than leaving the page short.
        scored = CollapseFranchises(scored, index, seedIds, tuning);
        // Diversifying over the whole pool would let a wildly irrelevant outlier in on novelty
        // alone; three pages' worth is enough room to swap near-duplicates out of the first one.
        var pool = scored.Take(Math.Max(limit * 3, limit)).ToList();
        if (pool.Count == 0)
        {
            return [];
        }

        var span = pool[0].Score - pool[^1].Score;
        var relevance = pool.Select(c => span > 0 ? (c.Score - pool[^1].Score) / span : 1.0).ToList();

        // The fame cap re-orders the whole window, so its replacements come from past `limit`.
        // One seed is a claim about two works, not a shelf to measure against.
        var capped = tuning.FameCapRatio > 0 && seedIds.Count >= 2;
        var targetDepth = Math.Max(depth, limit);
        var feelActive = useFeel && index.Feel is not null;
        Func<int, int, double> similarity = feelActive
            ? (a, b) => Math.Clamp(index.FeelCosineBetween(pool[a].Row, pool[b].Row), 0, 1)
            : (a, b) => Math.Clamp(index.CosineBetween(pool[a].Row, pool[b].Row), 0, 1);
        var target = tuning.ShelfCalibration > 0 && seedIds.Count >= 2
            ? CalibrationTarget(index, seedIds, seedWeights, tuning.ShelfCalibrationJoint)
            : null;
        var picked = target is { } shelf
            ? ShelfCalibration.Order(
                relevance,
                pool.Select(c => ShelfCalibration.Facets(
                    index, c.Row, shelf.TypeCount, shelf.Mix.Length, tuning.ShelfCalibrationJoint)).ToList(),
                shelf.Mix,
                capped ? pool.Count : limit,
                tuning.ShelfCalibration,
                similarity,
                diversity)
            : EmbeddingMath.SelectDiverse(relevance, similarity, capped ? pool.Count : limit, diversity);
        var winners = picked.Select(i => pool[i]).ToList();
        if (!capped)
        {
            if (targetDepth <= winners.Count)
            {
                return winners;
            }

            var pickedIndices = picked.ToHashSet();
            for (var i = 0; i < pool.Count && winners.Count < targetDepth; i++)
            {
                if (!pickedIndices.Contains(i))
                {
                    winners.Add(pool[i]);
                }
            }

            for (var i = pool.Count; i < scored.Count && winners.Count < targetDepth; i++)
            {
                winners.Add(scored[i]);
            }

            return winners;
        }

        var limits = ShelfFame.Limits(
            seedIds.Distinct().Select(id => (
                index.TryGetRow(id, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown,
                seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0)),
            tuning.FameCapRatio,
            tuning.FameCapPseudoSeeds);
        // Defer the calibrated head over the `limit * 3` window alone so `depth > limit` never pulls
        // tail rows into the first `limit` slots (or shifts `AttributionCutoff`).
        var head = ShelfFame.Defer(winners, c => index.PopularityAt(c.Row), limits, limit);
        if (targetDepth <= head.Count)
        {
            return head;
        }

        var inHead = head.Select(c => c.Row).ToHashSet();
        var tailCandidates = new List<Candidate>(winners.Count - head.Count + Math.Max(0, scored.Count - pool.Count));
        foreach (var candidate in winners)
        {
            if (!inHead.Contains(candidate.Row))
            {
                tailCandidates.Add(candidate);
            }
        }

        if (scored.Count > pool.Count)
        {
            tailCandidates.AddRange(scored.Skip(pool.Count));
        }

        if (tailCandidates.Count == 0)
        {
            return head;
        }

        head.AddRange(ShelfFame.Defer(tailCandidates, c => index.PopularityAt(c.Row), limits, targetDepth - head.Count));
        return head;
    }

    /// <summary>
    /// The shelf's facet mix for <see cref="ShelfCalibration"/>: each seed the index holds, by its
    /// seed weight. Null when no seed is indexed, which leaves the page uncalibrated.
    /// </summary>
    private static (double[] Mix, int TypeCount)? CalibrationTarget(
        VectorIndex index, IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights,
        bool joint)
    {
        var typeCount = index.TypeCount;
        var genreCount = index.GenreVocabulary.Count == 0 ? 0 : index.GenreVocabulary.Values.Max() + 1;
        var dims = joint ? typeCount * (genreCount + 1) : typeCount + genreCount;
        var mix = new double[dims];
        var total = 0.0;
        foreach (var id in seedIds.Distinct())
        {
            var weight = seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0;
            if (weight <= 0 || !index.TryGetRow(id, out var row))
            {
                continue;
            }

            var facets = ShelfCalibration.Facets(index, row, typeCount, dims, joint);
            for (var d = 0; d < dims; d++)
            {
                mix[d] += weight * facets[d];
            }

            total += weight;
        }

        if (total <= 0)
        {
            return null;
        }

        for (var d = 0; d < dims; d++)
        {
            mix[d] /= total;
        }

        return (mix, typeCount);
    }

    private static async Task<RankedRecommendationPool> BuildCompactPoolAsync(
        SqliteConnection conn,
        VectorIndex index,
        List<Candidate> winners,
        List<SeedQuery> queries,
        Dictionary<int, double> genreWeightById,
        TagMath.Profile tagProfile,
        IReadOnlyDictionary<int, TagInfo> vocab,
        Func<int, double> idf,
        Func<int, double> categoryWeight,
        TagMath.TagTree tagTree,
        double cutoff,
        IReadOnlyDictionary<int, long> coReadSeedByRow,
        IReadOnlyDictionary<int, List<int>> feelQueriesByRow,
        IReadOnlyDictionary<int, List<long>> coReadSeedsByRow,
        bool stampFranchises,
        CancellationToken ct)
    {
        if (winners.Count == 0)
        {
            return RankedRecommendationPool.Empty;
        }

        var seedRows = await SeedRowsAsync(
            conn,
            winners.Where(w => w.CoRead).Select(w => coReadSeedByRow.GetValueOrDefault(w.Row))
                .Concat(winners.Where(w => w.CoRead)
                    .SelectMany(w => coReadSeedsByRow.GetValueOrDefault(w.Row) ?? []))
                .Concat(queries.Select(q => q.SeedId ?? 0)),
            ct);

        var seeds = new Dictionary<long, ReasonSeed>(seedRows.Count);
        foreach (var (id, row) in seedRows)
        {
            seeds[id] = new ReasonSeed(id.ToString(CultureInfo.InvariantCulture), row.Title, row.Thumb);
        }

        foreach (var q in queries)
        {
            if (q.SeedId is { } sid && q.SeedTitle is { Length: > 0 } title && !seeds.ContainsKey(sid))
            {
                seeds[sid] = new ReasonSeed(sid.ToString(CultureInfo.InvariantCulture), title, null);
            }
        }

        var genreNameCount = index.GenreVocabulary.Count == 0 ? 0 : index.GenreVocabulary.Values.Max() + 1;
        var genreNames = new string?[genreNameCount];
        foreach (var (name, id) in index.GenreVocabulary)
        {
            if (id >= 0 && id < genreNames.Length)
            {
                genreNames[id] = name;
            }
        }

        var picks = new List<RankedRecommendationPick>(winners.Count);
        var contributions = new List<(int Id, double Contribution)>();
        var genreMatches = new List<(string Name, double Weight)>();

        foreach (var winner in winners)
        {
            genreMatches.Clear();
            foreach (var g in index.GenresAt(winner.Row))
            {
                if (genreWeightById.TryGetValue(g, out var weight)
                    && g >= 0 && g < genreNames.Length
                    && genreNames[g] is { } name)
                {
                    genreMatches.Add((name, weight));
                }
            }

            IReadOnlyList<string> matchedGenres = genreMatches.Count == 0
                ? []
                : genreMatches
                    .OrderByDescending(g => g.Weight)
                    .Select(g => g.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(4)
                    .ToList();

            contributions.Clear();
            // Same weighting the ranking used, so the tags shown as matches are ordered by
            // what actually earned the score rather than by an unweighted echo of it.
            TagMath.Score(
                index.TagsAt(winner.Row), tagProfile, idf, contributions, 1.0, categoryWeight,
                tagTree);
            IReadOnlyList<string> candidateTags = contributions.Count == 0
                ? []
                : contributions
                    .OrderByDescending(m => m.Contribution)
                    .Select(m => vocab.TryGetValue(m.Id, out var info) && !info.IsSpoiler ? info.Name : null)
                    .OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var feelSeed = winner.BestSeedQuery < 0 || winner.Distinctiveness <= cutoff
                ? null
                : queries[winner.BestSeedQuery];
            IReadOnlyList<long>? feelSeedIds = null;
            if (feelSeed?.SeedTitle is not null && feelQueriesByRow.TryGetValue(winner.Row, out var fq) && fq.Count > 0)
            {
                var ids = new List<long>(fq.Count);
                foreach (var q in fq)
                {
                    if (queries[q].SeedId is { } sid && queries[q].SeedTitle is not null && seeds.ContainsKey(sid))
                    {
                        ids.Add(sid);
                    }
                }

                if (ids.Count > 0)
                {
                    feelSeedIds = ids;
                }
            }

            IReadOnlyList<long>? coReadSeedIds = null;
            if (winner.CoRead
                && coReadSeedByRow.TryGetValue(winner.Row, out var primarySeed)
                && seeds.ContainsKey(primarySeed))
            {
                var ids = new List<long> { primarySeed };
                if (coReadSeedsByRow.TryGetValue(winner.Row, out var others))
                {
                    foreach (var sid in others)
                    {
                        if (sid != primarySeed && seeds.ContainsKey(sid))
                        {
                            ids.Add(sid);
                        }
                    }
                }

                coReadSeedIds = ids;
            }

            int? franchiseId = stampFranchises && index.FranchiseAt(winner.Row) is var franchise
                && franchise != VectorIndex.Unknown
                    ? franchise
                    : null;

            picks.Add(new RankedRecommendationPick(
                index.IdAt(winner.Row),
                index.RatingAt(winner.Row),
                matchedGenres,
                candidateTags,
                winner.AuthorMatch,
                winner.CoRecommended,
                winner.CoRead,
                winner.TasteMatch,
                FranchiseId: franchiseId,
                FeelSeedIds: feelSeedIds,
                CoReadSeedIds: coReadSeedIds));
        }

        return new RankedRecommendationPool(picks, seeds);
    }

    private static async Task<Dictionary<long, (string Title, string? Thumb)>> SeedRowsAsync(
        SqliteConnection conn, IEnumerable<long> seedIds, CancellationToken ct)
    {
        var ids = seedIds.Where(id => id > 0).Distinct().ToList();
        var rows = new Dictionary<long, (string Title, string? Thumb)>(ids.Count);
        if (ids.Count == 0)
        {
            return rows;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT id, {MangaBakaLocalStore.DisplayTitleSql("dump.series")}, cover_x250_x1 " +
            $"FROM dump.series WHERE id IN ({string.Join(",", ids)})";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (GetString(reader, 1) is { Length: > 0 } title)
            {
                rows[reader.GetInt64(0)] = (title, GetString(reader, 2));
            }
        }

        return rows;
    }

    /// <summary>
    /// The genre and author profile, weighted by the same <paramref name="seedWeights"/> the centroid
    /// uses. Without them the structured half of the score was taste-blind: rating and reading
    /// history steered which query vectors got built and nothing else, while Genre and Tag together
    /// carry 2.5 of the score's ~7 points.
    ///
    /// <para>
    /// The share is taken over the seeds the dump actually returned, not over
    /// <paramref name="libraryIds"/>. A seed the dump has no row for contributes no genres, so
    /// counting it in the divisor shrank every genre in the profile by however many library series
    /// were missing from the catalogue.
    /// </para>
    ///
    /// <para>
    /// Authors stay unweighted, deliberately. The channel is a boolean — the candidate shares a
    /// creator or it doesn't — and there is no measurement behind turning it into a magnitude;
    /// lowering its coefficient for a single seed measured <em>worse</em>, not better.
    /// </para>
    /// </summary>
    private static async Task<(Dictionary<string, double> Genre, HashSet<string> Authors)>
        BuildProfileAsync(
            SqliteConnection conn,
            IReadOnlyCollection<long> libraryIds,
            IReadOnlyDictionary<long, double>? seedWeights,
            CancellationToken ct)
    {
        var genreWeight = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var authors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (libraryIds.Count == 0)
        {
            return (genreWeight, authors);
        }

        var perSeed = new List<(IReadOnlyList<string> Genres, double Weight)>(libraryIds.Count);
        var total = 0.0;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"SELECT id, genres, authors, artists FROM dump.series WHERE id IN ({string.Join(",", libraryIds)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var weight = Math.Max(0, seedWeights?.GetValueOrDefault(reader.GetInt64(0), 1.0) ?? 1.0);
                perSeed.Add((ParseStringArray(GetString(reader, 1)), weight));
                total += weight;

                // Both roles, and the same sentinel rule the index build applies. A name filtered on
                // one side and kept on the other can never match, which would shrink the channel
                // rather than clean it.
                foreach (var a in ParseStringArray(GetString(reader, 2)))
                {
                    if (CreditNames.IsPerson(a))
                    {
                        authors.Add(a);
                    }
                }

                foreach (var a in ParseStringArray(GetString(reader, 3)))
                {
                    if (CreditNames.IsPerson(a))
                    {
                        authors.Add(a);
                    }
                }
            }
        }

        if (total <= 0)
        {
            return (genreWeight, authors);
        }

        foreach (var (genres, weight) in perSeed)
        {
            var share = weight / total;
            foreach (var g in genres)
            {
                genreWeight[g] = genreWeight.GetValueOrDefault(g) + share;
            }
        }

        return (genreWeight, authors);
    }

    /// <summary>
    /// Dump ids that are the same work as a seed under a second entry. MangaBaka carries genuine
    /// duplicates - two <c>active</c> rows, same title, different id, <c>merged_with</c> null on
    /// both, so the dump's own dedupe does not cover them - and a duplicate of a seed is by
    /// construction the nearest thing in the catalogue to that seed. Left in, it takes a top slot
    /// and labels itself "feels like" the seed it is a copy of, which is how it was found.
    ///
    /// <para>
    /// Matched on <see cref="SeriesIdentity.NormalizeTitle"/>, exact only, for the same reason
    /// <c>SeriesIdentityService.AdoptOrphansAsync</c> refuses to fuzzy match: dropping one genuine
    /// recommendation is invisible, and the cost of a wrong match here is a title the user never
    /// gets shown. The SQL prefilter is a case-insensitive equality, so a duplicate whose title
    /// differs by punctuation alone is still missed - narrowing that needs a normalized column on
    /// the dump rather than a wider scan per request.
    /// </para>
    /// </summary>
    private static async Task<List<long>> GetDuplicateIdsAsync(
        SqliteConnection conn,
        IReadOnlyDictionary<long, string> seedTitles,
        HashSet<long> already,
        CancellationToken ct)
    {
        var duplicates = new List<long>();
        if (seedTitles.Count == 0)
        {
            return duplicates;
        }

        var wanted = seedTitles.Values
            .Select(SeriesIdentity.NormalizeTitle)
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return duplicates;
        }

        using var cmd = conn.CreateCommand();
        var names = new List<string>(seedTitles.Count);
        var i = 0;
        foreach (var title in seedTitles.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = $"$t{i++}";
            names.Add(name);
            cmd.Parameters.AddWithValue(name, title);
        }

        // state = 'active' matches mb_title_nocase's WHERE clause so the planner can use it; without
        // that the predicate is a full table scan (see the index's remarks for what that costs).
        cmd.CommandText =
            $"SELECT id, title FROM dump.{MangaBakaDumpService.BrowseSource(conn, "dump")} " +
            $"WHERE state = 'active' AND title COLLATE NOCASE IN ({string.Join(",", names)})";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            if (!already.Contains(id) &&
                GetString(reader, 1) is { Length: > 0 } title &&
                wanted.Contains(SeriesIdentity.NormalizeTitle(title)))
            {
                duplicates.Add(id);
            }
        }

        return duplicates;
    }

    private static async Task<Dictionary<long, string>> GetTitlesAsync(
        SqliteConnection conn, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var titles = new Dictionary<long, string>();
        if (ids.Count == 0)
        {
            return titles;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, title FROM dump.series WHERE id IN ({string.Join(",", ids)})";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (GetString(reader, 1) is { Length: > 0 } title)
            {
                titles[reader.GetInt64(0)] = title;
            }
        }

        return titles;
    }

    private static IReadOnlyList<string> ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
