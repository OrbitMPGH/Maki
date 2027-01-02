using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Maki.Core;
using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Ranking;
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
    PageShare.FeelPageShare? feelPageShare = null,
    RankerModel? ranker = null,
    RankerCache? rankerCache = null)
{
    private static readonly EmbeddingMath.Weights Weights = new();

    /// <summary>Set once the installed ranker first ranks a request, so the log says so once per process.</summary>
    private int _rankerAnnounced;

    private long _rankedRequests;
    private long _rankerFallbacks;

    /// <summary>
    /// Scoring passes the learned ranker ordered. The ranker steps aside without an error when a layer
    /// it needs is missing, so the evaluation harness reads this to prove it graded the ranker.
    /// </summary>
    public long RankedRequests => Interlocked.Read(ref _rankedRequests);

    /// <summary>
    /// Scoring passes that asked for the learned ranker and were ordered by the blend instead. A side
    /// taste of one title does this by design, since EASE needs <see cref="EaseTuning.MinSeeds"/>.
    /// </summary>
    public long RankerFallbacks => Interlocked.Read(ref _rankerFallbacks);

    /// <summary>
    /// Optional at the end of the constructor rather than required, so the eval harness and the
    /// tests can sweep it without every existing call site having to name the shipped default.
    /// </summary>
    private readonly RecommenderTuning _tuning = tuning is { ColdCandidates: true }
        ? tuning with { FameCapRatio = 0, CommonWeight = 0 }
        : tuning ?? RecommenderTuning.Default;

    /// <summary>Optional for the same reason <see cref="_tuning"/> is.</summary>
    private readonly TasteVectorTuning _tasteTuning = tasteTuning ?? TasteVectorTuning.Default;

    /// <summary>Optional for the same reason <see cref="_tuning"/> is.</summary>
    private readonly EaseTuning _easeTuning = easeTuning ?? EaseTuning.Default;


    private sealed record CachedStat((long Ticks, long Length) Stamp, long Value);

    private CachedStat? _maxPopularity; // cached global popularity rank ceiling, stamped by dump file
    private CachedStat? _activeCount; // cached count of active dump series, the N in idf = log(N/df)

    private sealed record CachedTagTables(
        long VocabVersion,
        long ActiveCount,
        double StoryBoost,
        double FormatBoost,
        double AncestorDecay,
        bool AncestorIncludesSelf,
        Dictionary<int, TagInfo> Vocab,
        TagMath.TagScoreLookup Lookup,
        TagMath.TagTree Tree);

    private CachedTagTables? _cachedTagTables;
    private readonly IdleStamp _tagTablesUsed = new();

    internal bool HasCachedTagTables => Volatile.Read(ref _cachedTagTables) is not null;

    /// <summary>Drops the cached tag lookup and hierarchy tree once idle for <paramref name="idleFor"/>.</summary>
    public bool ReleaseIdleTagTables(TimeSpan idleFor)
    {
        if (Volatile.Read(ref _cachedTagTables) is null
            || (idleFor > TimeSpan.Zero && _tagTablesUsed.Idle < idleFor))
        {
            return false;
        }

        return Interlocked.Exchange(ref _cachedTagTables, null) is not null;
    }

    private (Dictionary<int, TagInfo> Vocab, TagMath.TagScoreLookup Lookup, TagMath.TagTree Tree) GetOrBuildTagTables(
        SqliteConnection conn, long activeCount)
    {
        _tagTablesUsed.Touch();
        var vocabVersion = store.VocabVersion;
        if (Volatile.Read(ref _cachedTagTables) is { } cached
            && cached.VocabVersion == vocabVersion
            && cached.ActiveCount == activeCount
            && cached.StoryBoost == _tuning.TagStoryCategoryBoost
            && cached.FormatBoost == _tuning.TagFormatCategoryBoost
            && cached.AncestorDecay == _tuning.TagAncestorDecay
            && cached.AncestorIncludesSelf == _tuning.TagAncestorIncludesSelf)
        {
            return (cached.Vocab, cached.Lookup, cached.Tree);
        }

        vocabVersion = store.VocabVersion;
        var vocab = store.GetVocab();
        if (vocab.Count == 0)
        {
            vocab = ReadVocabFromConn(conn);
        }

        var lookup = TagMath.TagScoreLookup.Build(
            vocab, activeCount, _tuning.TagStoryCategoryBoost, _tuning.TagFormatCategoryBoost);
        var tree = TagMath.TagTree.Build(
            vocab, _tuning.TagAncestorDecay, _tuning.TagAncestorIncludesSelf, activeCount);
        if (vocab.Count > 0)
        {
            Volatile.Write(ref _cachedTagTables, new CachedTagTables(
                vocabVersion, activeCount, _tuning.TagStoryCategoryBoost, _tuning.TagFormatCategoryBoost,
                _tuning.TagAncestorDecay, _tuning.TagAncestorIncludesSelf, vocab, lookup, tree));
        }

        return (vocab, lookup, tree);
    }

    /// <summary>Test hook fired right after background setup attaches the dump database.</summary>
    internal Action? AfterSetupAttachForTest { get; set; }

    private (long Ticks, long Length) CurrentDumpStamp()
    {
        var info = new FileInfo(dumpOptions.DatabasePath);
        return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0L, 0L);
    }

    /// <summary>Forgets the dump-derived figures when the dump file has been replaced since they were read.</summary>
    private void DropStatsIfDumpChanged()
    {
        var stamp = CurrentDumpStamp();
        if (Volatile.Read(ref _maxPopularity) is { } maxPop && maxPop.Stamp != stamp)
        {
            Volatile.Write(ref _maxPopularity, null);
        }

        if (Volatile.Read(ref _activeCount) is { } active && active.Stamp != stamp)
        {
            Volatile.Write(ref _activeCount, null);
        }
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

    /// <summary>
    /// Starts loading the vector index, crowd graphs, EASE table, and page-share tables in the
    /// background so callers with preceding dump I/O (such as direct relation lookup) overlap it
    /// with cold artifact builds.
    /// </summary>
    public virtual void PrefetchCaches(
        bool coGraph = true, bool coRead = true, bool ease = true, bool common = false,
        bool? feel = null, int seedCount = 0, CancellationToken ct = default)
    {
        if (cache is null)
        {
            return;
        }

        store.EnsureSchema();
        DropStatsIfDumpChanged();

        Observe(cache.GetAsync(ct));
        StartSideLoads(coGraph, graphTuning.Weight, coRead, ease, seedCount, common, feel, ct);
    }

    /// <summary>
    /// Starts the graph, co-read, EASE and page-share loads a ranking will read, without awaiting
    /// them, so they overlap the vector index load.
    /// </summary>
    /// <returns>Whether the EASE channel runs for a request with <paramref name="seedCount"/> seeds.</returns>
    private bool StartSideLoads(
        bool coGraph, double graphCoefficient, bool coRead, bool ease, int seedCount,
        bool common, bool? feel, CancellationToken ct)
    {
        if (coGraph && graphCoefficient > 0)
        {
            Observe(graphCache.GetAsync(ct));
        }

        if (coRead && coReadTuning.Weight > 0)
        {
            Observe(coReadCache.GetAsync(ct));
        }

        var easeLive = ease && easeCache is not null && _easeTuning.Weight > 0
            && seedCount >= _easeTuning.MinSeeds;
        if (easeLive)
        {
            Observe(easeCache!.GetAsync(ct));
        }

        if (common && _tuning.CommonWeight > 0 && pageFrequency is null)
        {
            if ((feel ?? _tuning.UseFeelVectors) && feelPageShare is not null
                && File.Exists(feelPageShare.Cache.DatabasePath))
            {
                Observe(feelPageShare.Cache.GetAsync(ct));
            }
            else if (pageShareCache is not null)
            {
                Observe(pageShareCache.GetAsync(ct));
            }
        }

        return easeLive;
    }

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
    /// Whether each of <paramref name="ids"/> passes <paramref name="filters"/>, tags included. An id the
    /// index does not know is absent, and every id is while it is still building. Virtual for the same
    /// reason <see cref="GetSimilarAsync"/> is.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<long, bool>> MatchesAsync(
        IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default)
    {
        var index = ids.Count > 0 ? await cache.GetAsync(ct) : null;
        if (index is null || index.Count == 0)
        {
            return new Dictionary<long, bool>();
        }

        var plan = index.Plan(filters);
        var map = new Dictionary<long, bool>(ids.Count);
        foreach (var id in ids)
        {
            if (index.TryGetRow(id, out var row))
            {
                map[id] = !plan.Impossible && index.Matches(row, plan);
            }
        }

        return map;
    }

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
    private readonly record struct Candidate(
        int Row, double Score, int BestSeedQuery, double Distinctiveness, bool AuthorMatch,
        bool CoRecommended, bool CoRead, bool TasteMatch, bool Avoided = false);

    /// <summary>Global max popularity rank, used to turn a rank into a percentile. Cached per process.</summary>
    private async Task<long> GetMaxPopularityAsync(
        SqliteConnection conn, string browseTable, (long Ticks, long Length) dumpStamp, CancellationToken ct)
    {
        if (dumpStamp != default && Volatile.Read(ref _maxPopularity) is { } cached
            && cached.Stamp == dumpStamp && cached.Value > 0)
        {
            return cached.Value;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT MAX(popularity_global_current) FROM dump.{browseTable}";
        cmd.CommandTimeout = 600;
        var value = await cmd.ExecuteScalarAsync(ct) is long l && l > 0 ? l : 300000;
        if (dumpStamp != default && CurrentDumpStamp() == dumpStamp)
        {
            Volatile.Write(ref _maxPopularity, new CachedStat(dumpStamp, value));
        }

        return value;
    }

    /// <summary>Count of active dump series — the corpus size N for tag IDF. Cached per process.</summary>
    private async Task<long> GetActiveCountAsync(
        SqliteConnection conn, string browseTable, (long Ticks, long Length) dumpStamp, CancellationToken ct)
    {
        if (dumpStamp != default && Volatile.Read(ref _activeCount) is { } cached
            && cached.Stamp == dumpStamp && cached.Value > 0)
        {
            return cached.Value;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM dump.{browseTable} WHERE state = 'active'";
        cmd.CommandTimeout = 600;
        var value = await cmd.ExecuteScalarAsync(ct) is long l && l > 0 ? l : 300000;
        if (dumpStamp != default && CurrentDumpStamp() == dumpStamp)
        {
            Volatile.Write(ref _activeCount, new CachedStat(dumpStamp, value));
        }

        return value;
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
        CancellationToken ct = default,
        bool useRanker = false,
        bool rankerOnLanes = false)
    {
        var pool = await GetSimilarPoolAsync(
            seedIds, excludeIds, limit, depth: limit, filters, obscurity, seedWeights, avoidWeights,
            diversity, weights, coGraph, coRead, taste, ease, features, graphWeight, demote, common,
            lanes, stampFranchises: false, feel, ct, useRanker, rankerOnLanes);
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
    public virtual Task<RankedRecommendationPool> GetSimilarPoolAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFilters? filters = null, double obscurity = 0,
        IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
        EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
        bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
        bool stampFranchises = true, bool? feel = null,
        CancellationToken ct = default,
        bool useRanker = false,
        bool rankerOnLanes = false) =>
        GetSimilarPoolCoreAsync(
            seedIds, excludeIds, limit, depth, filters, obscurity, seedWeights, avoidWeights, diversity,
            weights, coGraph, coRead, taste, ease, features, graphWeight, demote, common, lanes,
            stampFranchises, feel, funnel: null, normAudit: null, useRanker, rankerOnLanes, ct);

    /// <summary>
    /// Diagnostic variant of <see cref="GetSimilarPoolAsync"/> that populates <paramref name="funnel"/>
    /// with per-stage candidate sets for offline loss-report analysis and optionally collects
    /// <paramref name="normAudit"/> for channel normalization diagnostics.
    /// </summary>
    public Task<RankedRecommendationPool> GetSimilarPoolWithTraceAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFunnelTrace? funnel, RecommendationFilters? filters = null, double obscurity = 0,
        IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
        EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
        bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
        bool stampFranchises = true, bool? feel = null, ChannelNormAudit? normAudit = null,
        CancellationToken ct = default,
        bool useRanker = false,
        bool rankerOnLanes = false) =>
        GetSimilarPoolCoreAsync(
            seedIds, excludeIds, limit, depth, filters, obscurity, seedWeights, avoidWeights, diversity,
            weights, coGraph, coRead, taste, ease, features, graphWeight, demote, common, lanes,
            stampFranchises, feel, funnel, normAudit, useRanker, rankerOnLanes, ct);

    private async Task<RankedRecommendationPool> GetSimilarPoolCoreAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFilters? filters, double obscurity,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, double>? avoidWeights, double diversity,
        EmbeddingMath.Weights? weights, bool coGraph, bool coRead,
        bool taste, bool ease, ICollection<EmbeddingMath.CandidateFeatures>? features, double? graphWeight,
        IReadOnlyDictionary<long, double>? demote, bool common, bool lanes,
        bool stampFranchises, bool? feel, RecommendationFunnelTrace? funnel, ChannelNormAudit? normAudit,
        bool useRanker,
        bool rankerOnLanes,
        CancellationToken ct)
    {
        var targetDepth = Math.Max(depth, limit);
        using var shared = new RankSharedContext();
        // One index and one SQLite connection/setup for the whole build and any side-taste lanes.
        var (whole, index, usedFeel) = await RankAsync(
            seedIds, excludeIds, limit, targetDepth, filters, obscurity, seedWeights, avoidWeights, diversity, weights,
            coGraph, coRead, taste, ease, features, graphWeight, demote, common, stampFranchises, feel, null, shared, funnel, normAudit, useRanker, ct);
        if (!lanes || _tuning.Lanes <= 0 || seedIds.Count < 2 || whole.Picks.Count <= _tuning.LanesFrom
            || index is null || index.Count == 0)
        {
            if (funnel is not null)
            {
                funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            }

            return whole;
        }

        var (sides, keyOfRow) = LaneSides(
            index, seedIds, seedWeights, _tuning, taste && _tasteTuning.Weight > 0, usedFeel);

        var size = Math.Min(_tuning.LanesPage, whole.Picks.Count);
        if (sides.Count == 0 || size <= _tuning.LanesFrom)
        {
            if (funnel is not null)
            {
                funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            }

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

        var started = Stopwatch.GetTimestamp();
        var page = whole.Picks.Take(size).ToList();
        var onPage = page.Select(p => p.SeriesId).ToHashSet();
        // The whole-shelf EASE weights were set for pages the blend orders from end to end. Under the
        // ranker the lanes keep the weight they were graded with.
        var laneWeights = shared.Ranked && weights is not null ? weights with { Ease = 0, EaseWithFactors = 0 } : weights;
        var laneExclude = excludeIds.Concat(seedIds).Distinct().ToList();
        var queues = new List<(List<RankedRecommendationPick> Picks, int Need)>();
        var mergedSeeds = new Dictionary<long, ReasonSeed>(whole.Seeds);
        foreach (var shortfall in ShelfLanes.Shortfalls(page, sides, KeyOf, _tuning.Lanes, _tuning.LanesHeldOnly))
        {
            var (lane, _, _) = await RankAsync(
                shortfall.Side.Ids, laneExclude, _tuning.LanesPage, _tuning.LanesPage, filters, obscurity, seedWeights, avoidWeights,
                diversity, laneWeights, coGraph, coRead, taste, ease, null, graphWeight, demote, common, stampFranchises, feel, index, shared, null, null, useRanker && rankerOnLanes, ct);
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
            if (funnel is not null)
            {
                funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            }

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
            merged.Count(p => p.LaneFloor > 0), queues.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        var assembled = ShelfLanes.Assemble(merged, whole.Picks, size, p => p.SeriesId, targetDepth);
        if (funnel is not null)
        {
            funnel.PostLaneTopIds.AddRange(assembled.Take(limit).Select(p => p.SeriesId));
        }

        return new RankedRecommendationPool(assembled, mergedSeeds);
    }

    private sealed class RankSharedContext : IDisposable
    {
        public SqliteConnection? Conn { get; set; }
        public string? BrowseTable { get; set; }
        public (long Ticks, long Length) DumpStamp { get; set; }
        public Dictionary<int, TagInfo>? Vocab { get; set; }
        public long ActiveCount { get; set; }
        public TagMath.TagScoreLookup? TagLookup { get; set; }
        public TagMath.TagTree? TagTree { get; set; }
        public Dictionary<long, SeedDumpRow>? SeedDumpRows { get; set; }
        public HashSet<long>? LoadedSeedDumpIds { get; set; }
        public Dictionary<long, byte[]>? SeedTagBlobs { get; set; }
        public HashSet<long>? LoadedSeedTagIds { get; set; }
        public Dictionary<long, float[]>? TextSeedVectors { get; set; }
        public HashSet<long>? LoadedTextSeedVectorIds { get; set; }
        public Dictionary<string, List<(long Id, string NormalizedTitle)>>? DuplicatesByTitle { get; set; }
        public HashSet<string>? LoadedDuplicateTitles { get; set; }
        public Dictionary<long, byte[]>? AvoidTagBlobs { get; set; }
        public (bool UseFeel, List<SeedQuery> Queries, double[] Strengths, bool[] TextOnly)? AvoidQueryCache { get; set; }

        /// <summary>Whether a ranker, installed or the harness's, ordered the whole-shelf build.</summary>
        public bool Ranked { get; set; }

        /// <summary>
        /// The installed ranker's page-share table once the whole-shelf build ran on the ranker, so
        /// the side-taste lanes, which keep the blend, still take the penalty fitted to its pages.
        /// </summary>
        public PageFrequency? RankerPageShare { get; set; }

        public void ResetDumpState()
        {
            Conn?.Dispose();
            Conn = null;
            BrowseTable = null;
            DumpStamp = default;
            Vocab = null;
            ActiveCount = 0;
            TagLookup = null;
            TagTree = null;
            SeedDumpRows = null;
            LoadedSeedDumpIds = null;
            SeedTagBlobs = null;
            LoadedSeedTagIds = null;
            DuplicatesByTitle = null;
            LoadedDuplicateTitles = null;
            AvoidTagBlobs = null;
            AvoidQueryCache = null;
        }

        public void Dispose()
        {
            Conn?.Dispose();
            Conn = null;
        }
    }

    private sealed record SeedDumpRow(
        IReadOnlyList<string> Genres, IReadOnlyList<string> Authors, IReadOnlyList<string> Artists, string? Title);

    private static readonly Dictionary<long, float[]> EmptyFloatVectors = [];

    /// <param name="pinned">The index to rank on, so a lanes build reads one; null fetches it.</param>
    /// <returns>The compact pool, the index it was ranked on (null when none was built), and whether feel space ran.</returns>
    private async Task<(RankedRecommendationPool Pool, VectorIndex? Index, bool UsedFeel)> RankAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
        int limit, int depth, RecommendationFilters? filters, double obscurity,
        IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, double>? avoidWeights, double diversity,
        EmbeddingMath.Weights? weights, bool coGraph, bool coRead,
        bool taste, bool ease, ICollection<EmbeddingMath.CandidateFeatures>? features, double? graphWeight,
        IReadOnlyDictionary<long, double>? demote, bool common, bool stampFranchises, bool? feel, VectorIndex? pinned,
        RankSharedContext shared, RecommendationFunnelTrace? funnel, ChannelNormAudit? normAudit,
        bool useRanker,
        CancellationToken ct)
    {
        filters ??= RecommendationFilters.None;
        var w = weights ?? Weights;
        obscurity = Math.Clamp(obscurity, -1, 1);
        diversity = Math.Clamp(diversity, 0, 1);
        if (pinned is null)
        {
            store.EnsureSchema(); // older DBs predate the tag tables the index build joins
            DropStatsIfDumpChanged();
        }

        var cold = _tuning.ColdCandidates;
        coGraph &= !cold;
        coRead &= !cold;

        // The graphs live in their own files, so after an idle unload they load alongside the
        // vector index instead of after it. The awaits further down join these same loads.
        var graphCoefficient = graphWeight ?? graphTuning.Weight;
        var easeLive = StartSideLoads(coGraph, graphCoefficient, coRead, ease, seedIds.Count, common, feel, ct);

        var indexTask = pinned is null ? cache.GetAsync(ct) : null;
        Task? setupTask = null;
        if (indexTask is not null && !indexTask.IsCompleted && shared.Conn is null
            && store.HasAnySource && File.Exists(dumpOptions.DatabasePath))
        {
            setupTask = Task.Run(() => PrepareSharedSetupAsync(shared, seedIds, ct), ct);
        }

        try
        {
        var index = pinned ?? await indexTask!;
        if (index is null || index.Count == 0)
        {
            logger.LogInformation("Semantic reco skipped — the vector index isn't built yet");
            return (RankedRecommendationPool.Empty, index, false);
        }

        var plan = index.Plan(filters);
        if (plan.Impossible)
        {
            return (RankedRecommendationPool.Empty, index, false);
        }

        Dictionary<long, float[]> textSeedVectors;
        Dictionary<long, float[]> seedVectors;
        var useFeel = false;
        var wantFeel = (feel ?? _tuning.UseFeelVectors) && index.Feel is not null;
        if (wantFeel && index.FeelCoversEveryRow)
        {
            var feelSeedVectors = ReadFeelVectors(index, seedIds);
            // Only skip the SQLite text-vector read when every requested seed has a feel vector
            // (so no unindexed text-only seed can dilute the weighted share) and FeelCoversSeeds
            // itself accepts the weighted set.
            var allSeedsHaveFeel = feelSeedVectors.Count > 0 && seedIds.All(feelSeedVectors.ContainsKey);
            if (allSeedsHaveFeel
                && FeelCoversSeeds(feelSeedVectors.Keys, feelSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare))
            {
                useFeel = true;
                seedVectors = feelSeedVectors;
                textSeedVectors = EmptyFloatVectors;
            }
            else
            {
                textSeedVectors = GetSeedVectorsCached(shared, seedIds);
                seedVectors = textSeedVectors;
                if (FeelCoversSeeds(feelSeedVectors.Keys, textSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare))
                {
                    useFeel = true;
                    seedVectors = feelSeedVectors;
                }
            }
        }
        else
        {
            textSeedVectors = GetSeedVectorsCached(shared, seedIds);
            seedVectors = textSeedVectors;
            if (wantFeel)
            {
                var feelSeedVectors = ReadFeelVectors(index, seedIds);
                if (FeelCoversSeeds(feelSeedVectors.Keys, textSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare))
                {
                    useFeel = true;
                    seedVectors = feelSeedVectors;
                }
            }
        }

        if (seedVectors.Count == 0)
        {
            logger.LogInformation("Semantic reco skipped — no vectors for the seeds yet");
            return (RankedRecommendationPool.Empty, index, false);
        }

        if (setupTask is not null)
        {
            try
            {
                await setupTask;
            }
            catch (SqliteException) when (!ct.IsCancellationRequested)
            {
                shared.ResetDumpState();
            }

            setupTask = null;
        }

        if (shared.Conn is not null && index.DumpStamp != default && shared.DumpStamp != index.DumpStamp)
        {
            shared.ResetDumpState();
        }

        if (shared.Conn is null)
        {
            OpenSharedConnection(shared);
        }

        var conn = shared.Conn!;
        var browseTable = shared.BrowseTable!;

        // The genre/author profile and seed titles come from VectorIndex (for indexed seeds) and
        // dump.{browseTable} (titles, plus genres/authors only for unindexed seeds).
        await EnsureSeedDumpRowsAsync(conn, browseTable, shared, seedIds, index, ct);
        var (genreWeightById, authorIds) = BuildProfileFromIndexAndCache(
            index, shared.SeedDumpRows!, seedIds, seedWeights, _tuning.CreditsIncludeArtists);

        // The profile's own magnitude, so the genre channel can be a cosine rather than a sum. See
        // GenreScore: this is the divisor that makes one seed and four hundred comparable.
        var genreNorm = Math.Sqrt(genreWeightById.Values.Sum(w => w * w));

        // Weighted tag channel: sparse IDF-weighted cosine between the seeds' tag profile and
        // each candidate's packed tags (see TagMath). Cached across requests by vocab version + dump.
        if (shared.TagLookup is null)
        {
            shared.ActiveCount = await GetActiveCountAsync(conn, browseTable, shared.DumpStamp, ct);
            (shared.Vocab, shared.TagLookup, shared.TagTree) = GetOrBuildTagTables(conn, shared.ActiveCount);
        }

        var vocab = shared.Vocab!;
        var tagLookup = shared.TagLookup!;
        var tagTree = shared.TagTree!;

        var seedTagBlobs = GetSeedTagBlobsCached(conn, shared, seedIds, index);
        var tagProfile = TagMath.BuildProfile(
            [.. seedTagBlobs.Select(kv => (kv.Value, seedWeights?.GetValueOrDefault(kv.Key, 1.0) ?? 1.0))],
            tagLookup.Idf,
            _tuning.TagProfileSharpening,
            tagLookup.Category,
            _tuning.TagConsensusPower,
            tagTree);
        var preparedTagProfile = tagLookup.Prepare(tagProfile);

        var seedTitles = GetTitlesFromCache(shared.SeedDumpRows!, seedVectors.Keys);
        var queries = BuildQueries(seedVectors, seedWeights, seedTitles, _tuning);
        if (queries.Count == 0)
        {
            return (RankedRecommendationPool.Empty, index, useFeel);
        }

        // Live only when an artifact is actually loaded and the tuning weight is positive, exactly
        // like the two crowd channels: a missing file or a zeroed TasteVectorTuning.Weight leaves
        // every result byte-identical to having the channel off (even when a surface preset carries
        // its own Taste weight).
        var tasteLive = taste && index.Taste is not null && _tasteTuning.Weight > 0;
        if (tasteLive && w.Taste <= 0)
        {
            w = w with { Taste = _tasteTuning.Weight };
        }
        else if (!tasteLive && w.Taste != 0)
        {
            w = w with { Taste = 0 };
        }

        var exclude = new HashSet<long>(seedIds.Concat(excludeIds));
        exclude.UnionWith(await GetDuplicateIdsCachedAsync(conn, browseTable, shared, seedTitles, exclude, ct));

        var useEligibleNorm = w.NormalizeEligible ?? _tuning.NormalizeEligibleChannels;
        Func<long, bool>? channelEligible = useEligibleNorm
            ? id => !exclude.Contains(id) && index.TryGetRow(id, out var r) && index.Matches(r, plan)
            : null;

        var graphRawMax = normAudit is not null ? new ChannelNormAudit.RawMax() : null;
        var coReadRawMax = normAudit is not null ? new ChannelNormAudit.RawMax() : null;
        var easeRawMax = normAudit is not null ? new ChannelNormAudit.RawMax() : null;

        using var graphScores = coGraph && graphCoefficient > 0
            ? await BuildGraphScoresAsync(index, seedIds, seedWeights, channelEligible, graphRawMax, ct)
            : GraphChannelScores.Empty;

        using var coReadScores = coRead && coReadTuning.Weight > 0
            ? await BuildCoReadScoresAsync(index, seedIds, seedWeights, channelEligible, coReadRawMax, ct)
            : GraphChannelScores.Empty;

        // Each weight is set only when its graph actually returned something. A channel whose
        // artifact is absent must not shift the score of every candidate by a constant zero term
        // it would otherwise be carrying.
        if (graphScores.HasScores)
        {
            w = w with { Graph = graphCoefficient };
        }

        if (coReadScores.HasScores)
        {
            w = w with { CoRead = coReadTuning.Weight };
        }

        // A row's raised weight and share were set together with its page-share penalty. With no table to
        // take that from, they would only bring in more famous titles.
        if (easeLive && !cold && w.CommonWithFactors > 0
            && (!common || _tuning.CommonWeight <= 0
                || (pageFrequency ?? await PageShareTableAsync(useFeel, ct)) is null))
        {
            w = w with { EaseWithFactors = 0, FactorShare = 0, CommonWithFactors = 0 };
        }

        using var easeScores = easeLive && !cold
            ? await BuildEaseScoresAsync(
                index, seedIds, seedWeights,
                // The shipped ranker's lanes were graded on the weights alone, like the page they join.
                shared.Ranked && !_tuning.RankerWithFactors ? _easeTuning with { FactorShare = 0 }
                    : w.FactorShare > 0 && _easeTuning.FactorShare > 0 ? _easeTuning with { FactorShare = w.FactorShare }
                    : _easeTuning,
                channelEligible, easeRawMax, ct)
            : EaseChannelScores.Empty;
        // What the channel could speak about in this request: titles with only a vector count when the factors took part.
        var easeTuning = easeScores.UsesFactors ? _easeTuning : _easeTuning with { FactorShare = 0 };
        w = w with
        {
            Ease = easeScores.HasScores
                ? _easeTuning.WeightFor(easeScores.UsesFactors ? w.EaseWithFactors : w.Ease, easeScores.Covered)
                : 0,
        };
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
            ? await GetMaxPopularityAsync(conn, browseTable, shared.DumpStamp, ct)
            : 1;
        var logMaxPopularity = Math.Log(Math.Max(2, maxPopularity));

        // Behavioural queries, built from whichever seeds the artifact actually covers. A seed can
        // have a text vector and no behavioural one (nobody on AniList listed it) or the reverse, so
        // the two sets are assembled independently rather than one being filtered by the other.
        var (tasteQueries, tasteClusterShares) = tasteLive && !cold
            ? BuildTasteQueries(index, seedIds, seedWeights, _tasteTuning)
            : (new List<SeedQuery>(), (double[]?)null);

        List<SeedQuery> avoidQueries;
        double[] avoidStrengths;
        bool[] avoidTextOnly;
        if (shared.AvoidQueryCache is { } cachedAvoid && cachedAvoid.UseFeel == useFeel)
        {
            (avoidQueries, avoidStrengths, avoidTextOnly) = (cachedAvoid.Queries, cachedAvoid.Strengths, cachedAvoid.TextOnly);
        }
        else
        {
            (avoidQueries, avoidStrengths, avoidTextOnly) = BuildAvoidQueries(store, index, avoidWeights, _tuning, useFeel);
            shared.AvoidQueryCache = (useFeel, avoidQueries, avoidStrengths, avoidTextOnly);
        }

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
            shared.AvoidTagBlobs ??= ReadTagBlobsWithIndex(conn, avoidWeights.Keys.ToList(), index);
            avoidTagProfile = TagMath.BuildContrastiveProfile(
                tagProfile,
                [.. shared.AvoidTagBlobs
                    .Select(kv => (kv.Value, Math.Clamp(avoidWeights.GetValueOrDefault(kv.Key, 1.0), 0, 1)))],
                tagLookup.Idf,
                _tuning.AvoidTagMinSupport,
                _tuning.AvoidTagMargin,
                tagLookup.Category,
                tagTree);
        }

        var preparedAvoidTagProfile = tagLookup.Prepare(avoidTagProfile);

        var started = Stopwatch.GetTimestamp();
        var feelLayer = useFeel ? index.Feel : null;
        var needQueryScales = _tuning.QueryAttribution != QueryAttribution.RawCosine;
        var needAvoidScales = avoidQueries.Count > 0 && _tuning.AvoidNeutralize == AvoidNeutralize.Standardized;
        var poolPerQuery = Math.Clamp(limit * 4, 200, 2000);
        using var scan = ScanAndPool(
            index, plan, queries, tasteQueries, tasteClusterShares, _tasteTuning.ClusterTemp,
            avoidQueries, exclude, feelLayer, bridge, poolPerQuery, needQueryScales, needAvoidScales, ct);
        var pooled = scan.Pooled;
        var scales = scan.Scales;
        var inPoolBits = scan.InPoolBits;
        var wideQueries = scan.WideQueries;
        // Injected separately and capped separately. Merging the two score maps first would let
        // the denser co-read graph spend the vote graph's budget, and the caps are the dial that
        // actually controls each channel's intensity (see RecoGraphTuning.MaxInjected).
        var injected = InjectGraphCandidates(index, scan.KeptBits, inPoolBits, graphScores, graphTuning);
        if (normAudit is not null)
        {
            AuditGraphNorm(
                normAudit.Graph, index, exclude, scan.KeptBits, inPoolBits, graphScores,
                graphTuning.MinInjectedScore, graphTuning.MaxInjected, injected, graphRawMax);
        }

        MarkBits(inPoolBits, injected);
        var coReadInjected = InjectCoReadCandidates(
            index, scan.KeptBits, inPoolBits, coReadScores, coReadTuning);
        if (normAudit is not null)
        {
            AuditGraphNorm(
                normAudit.CoRead, index, exclude, scan.KeptBits, inPoolBits, coReadScores,
                coReadTuning.MinInjectedScore, coReadTuning.MaxInjected, coReadInjected, coReadRawMax);
        }

        MarkBits(inPoolBits, coReadInjected);
        // The coverage win and the risk in one. The artifact reaches rows no text query would rank,
        // which is the whole point, but pool entry lets a row be ranked on genre, tag, author and
        // quality too - so it is gated on corroboration exactly like the two crowd channels.
        var tasteInjected = InjectTasteCandidates(
            scan.KeptBits, queries.Count > 0, inPoolBits, scan.TasteByRow, _tasteTuning);
        MarkBits(inPoolBits, tasteInjected);
        var easeInjected = InjectEaseCandidates(
            index, scan.KeptBits, inPoolBits, easeScores, _easeTuning);
        if (normAudit is not null)
        {
            AuditEaseNorm(
                normAudit.Ease, index, exclude, scan.KeptBits, inPoolBits, easeScores,
                _easeTuning.MinInjectedScore, _easeTuning.MaxInjected, easeInjected, easeRawMax);
        }

        // Which rows got here on crowd evidence rather than on cosine. Only used to decide whether
        // the cosine floor may drop them, and only when the tuning says so.
        var crowdInjected = _tuning.CrowdBypassesCosineFloor
            ? new HashSet<int>(injected.Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected))
            : [];

        var poolRows = pooled
            .Concat(injected).Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected).ToList();

        if (funnel is not null)
        {
            foreach (var row in poolRows)
            {
                funnel.RetrievedIds.Add(index.IdAt(row));
            }
        }

        // First pass over the pool, before anything is scored: the raw resemblance to the avoided
        // set per row, and whatever the neutralization needs from the pool as a whole. Relative is
        // the one mode finished in the loop below, because it needs the row's own best cosine to
        // the reader's queries and that is computed there.
        // The feel space spreads cosines wider than the text one, so its avoid floor is its own.
        var avoidTuning = useFeel ? _tuning with { AvoidFloor = _tuning.FeelAvoidFloor } : _tuning;
        var hasAvoid = avoidQueries.Count > 0 && poolRows.Count > 0;
        using var rawAvoid = hasAvoid ? PagedScoreBuffer.RentDense(poolRows.Count) : PagedScoreBuffer.Empty;
        using var stdAvoid = hasAvoid && scan.AvoidScales is not null ? PagedScoreBuffer.RentDense(poolRows.Count) : PagedScoreBuffer.Empty;
        double[]? popResidualAvoid = null;
        if (hasAvoid)
        {
            var avoidPass = new PoolAvoidPass(
                index, poolRows, avoidQueries, feelLayer, bridge, avoidStrengths, avoidTuning.AvoidFloor,
                scan.AvoidScales, _tuning, rawAvoid, stdAvoid);
            if (poolRows.Count >= PoolParallelThreshold)
            {
                var blockCount = (poolRows.Count + 63) >> 6;
                var parallelOpts = new ParallelOptions { CancellationToken = ct };
                Parallel.For(0, blockCount, parallelOpts, b =>
                {
                    var start = b << 6;
                    avoidPass.Run(start, Math.Min(start + 64, poolRows.Count));
                });
            }
            else
            {
                avoidPass.Run(0, poolRows.Count);
            }

            if (_tuning.AvoidNeutralize == AvoidNeutralize.PopResidual)
            {
                using var scaledRanks = PagedScoreBuffer.RentDense(poolRows.Count);
                for (var i = 0; i < poolRows.Count; i++)
                {
                    var stored = _tuning.ColdCandidates ? VectorIndex.Unknown : index.PopularityAt(poolRows[i]);
                    var popRank = stored == VectorIndex.Unknown ? maxPopularity : Math.Max(1, stored);
                    scaledRanks[i] = Math.Clamp(Math.Log(popRank) / logMaxPopularity, 0, 1);
                }

                popResidualAvoid = PopResidualAvoid(rawAvoid, scaledRanks, avoidTuning);
            }
        }

        var tasteMissing = tasteLive && tasteQueries.Count > 0 && _tasteTuning.MissingShare > 0
            ? (float)(_tasteTuning.MissingShare * MeanOfBest(scan.TasteByRow, poolRows, 40))
            : 0f;

        var easeTableForRanker = easeLive && easeCache is not null
            ? (easeScores.Table ?? await easeCache.GetAsync(ct))
            : null;
        // Decided before the bundle is read, so a file no request uses costs no memory.
        if (useRanker && !RankerBeatsBlend(easeScores.UsesFactors))
        {
            useRanker = false;
            rankerCache?.Unload();
        }

        // An explicit model (the evaluation harness) wins over the installed bundle. The bundle's
        // page-share table replaces the engine's, since the penalty was fitted to the ranker's pages.
        var bundle = useRanker && ranker is null && rankerCache is not null ? await rankerCache.GetAsync(ct) : null;
        var candidateRanker = ranker ?? bundle?.Model;
        var activeRanker = useRanker && candidateRanker is not null && useFeel && tasteLive && easeTableForRanker is not null
            && !(candidateRanker.RequiresMixedEase && easeTableForRanker.CompletionOnly)
            ? candidateRanker
            : null;
        if (bundle is not null && activeRanker is null)
        {
            logger.LogDebug(
                "Installed ranker not used for this request: feel {Feel}, taste {Taste}, EASE {Ease}, completion-only EASE {CompletionOnly}",
                useFeel, tasteLive, easeTableForRanker is not null, easeTableForRanker?.CompletionOnly);
        }
        else if (bundle is not null && Interlocked.Exchange(ref _rankerAnnounced, 1) == 0)
        {
            logger.LogInformation("Whole-shelf recommendations are ranked by the installed ranker ({Trees} trees)", bundle.Model.TreeCount);
        }
        if (activeRanker is not null)
        {
            shared.Ranked = true;
            Interlocked.Increment(ref _rankedRequests);
        }
        else if (useRanker && candidateRanker is not null)
        {
            Interlocked.Increment(ref _rankerFallbacks);
        }

        if (activeRanker is not null && bundle is not null)
        {
            shared.RankerPageShare = bundle.PageShare;
        }

        var pageShare = common && _tuning.CommonWeight > 0
            ? pageFrequency ?? shared.RankerPageShare ?? await PageShareTableAsync(useFeel, ct)
            : null;
        var scored = new List<Candidate>(poolRows.Count);
        var floored = 0;
        // Reported so a run can tell an empty contrastive profile from one that matched nothing.
        var tagAvoidRows = 0;
        var scoreRowDim = wideQueries?.Dim ?? 0;
        var rankerContext = activeRanker is not null
            ? RankerRequestContext.Build(index, seedIds, seedWeights, easeTableForRanker)
            : default;

        var scorer = new PoolRowScorer
        {
            Index = index,
            PoolRows = poolRows,
            Queries = queries,
            WideQueries = wideQueries,
            Scales = scales,
            StandardizedAttribution = scales is not null && _tuning.QueryAttribution == QueryAttribution.Standardized,
            FeelLayer = feelLayer,
            Bridge = bridge,
            GraphScores = graphScores,
            CoReadScores = coReadScores,
            EaseScores = easeScores,
            TasteByRow = scan.TasteByRow,
            TasteMissing = tasteMissing,
            CrowdInjected = crowdInjected,
            CosineFloor = _tuning.CosineFloor,
            GenreWeightById = genreWeightById,
            GenreProfileNorm = _tuning.GenreChannelIsRawSum ? 0 : genreNorm,
            AuthorIds = authorIds,
            CreditsIncludeArtists = _tuning.CreditsIncludeArtists,
            MaxPopularity = maxPopularity,
            LogMaxPopularity = logMaxPopularity,
            Obscurity = obscurity,
            TagProfile = preparedTagProfile,
            AvoidTagProfile = preparedAvoidTagProfile,
            TagLookup = tagLookup,
            TagTree = tagTree,
            TagCandidateNormPower = _tuning.TagCandidateNormPower,
            HasAvoid = hasAvoid,
            AvoidNeutralize = _tuning.AvoidNeutralize,
            RawAvoid = rawAvoid,
            StdAvoid = stdAvoid,
            PopResidualAvoid = popResidualAvoid,
            AvoidTuning = avoidTuning,
            Tuning = _tuning,
            Weights = w,
            Demote = demote,
            PageShare = pageShare,
            CommonWeight = easeScores.UsesFactors && w.CommonWithFactors > 0 ? w.CommonWithFactors : _tuning.CommonWeight,
            CommonPower = _tuning.CommonPower,
            Ranker = activeRanker,
            RankerContext = rankerContext,
            // The channel's own table, null when no seed produced EASE scores: the training export
            // marks has_ease from the same table, so a shelf the channel skipped reads as no EASE here too.
            EaseTable = easeScores.Table,
            EaseTuning = easeTuning,
        };

        if (poolRows.Count >= PoolParallelThreshold)
        {
            var chunkCount = (poolRows.Count + TextSummaryChunkMask) >> TextSummaryChunkShift;
            var candidateChunks = new Candidate[chunkCount][];
            var featureChunks = features is null ? null : new EmbeddingMath.CandidateFeatures[chunkCount][];
            for (var c = 0; c < chunkCount; c++)
            {
                var len = Math.Min(TextSummaryChunkSize, poolRows.Count - (c << TextSummaryChunkShift));
                candidateChunks[c] = new Candidate[len];
                if (featureChunks is not null)
                {
                    featureChunks[c] = new EmbeddingMath.CandidateFeatures[len];
                }
            }

            var blockCount = (poolRows.Count + 63) >> 6;
            var keptPoolBits = new ulong[blockCount];
            var parallelOpts = new ParallelOptions { CancellationToken = ct };
            var pooledCount = pooled.Count;
            var injectedCount = injected.Count;
            var coReadInjectedCount = coReadInjected.Count;
            var tasteInjectedCount = tasteInjected.Count;
            Parallel.For(0, blockCount, parallelOpts, b =>
            {
                var start = b << 6;
                var end = Math.Min(start + 64, poolRows.Count);
                Span<sbyte> vec = index.Dimensions <= 1024
                    ? stackalloc sbyte[index.Dimensions]
                    : new sbyte[index.Dimensions];
                Span<short> rowWide = scoreRowDim > 0
                    ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim])
                    : default;
                Span<float> rowCos = queries.Count <= 64
                    ? stackalloc float[queries.Count]
                    : new float[queries.Count];
                ulong keptWord = 0;
                var localFloored = 0;
                var localTagAvoid = 0;

                for (var poolIndex = start; poolIndex < end; poolIndex++)
                {
                    if (!scorer.TryScore(poolIndex, vec, rowWide, rowCos, out var result))
                    {
                        if (result.CrowdFloored)
                        {
                            localFloored++;
                        }

                        continue;
                    }

                    if (result.TagAvoid > 0)
                    {
                        localTagAvoid++;
                    }

                    var chunk = poolIndex >> TextSummaryChunkShift;
                    var offset = poolIndex & TextSummaryChunkMask;
                    candidateChunks[chunk][offset] = result.Candidate;
                    if (featureChunks is not null)
                    {
                        var cand = result.Candidate;
                        featureChunks[chunk][offset] = BuildCandidateFeatures(
                            index, cand, result,
                            RouteOf(poolIndex, pooledCount, injectedCount, coReadInjectedCount, tasteInjectedCount),
                            easeScores.Table, easeTuning, coReadScores.Graph, graphScores.Graph, _tuning.ColdCandidates);
                    }

                    keptWord |= 1UL << (poolIndex - start);
                }

                keptPoolBits[b] = keptWord;
                if (localFloored > 0)
                {
                    Interlocked.Add(ref floored, localFloored);
                }

                if (localTagAvoid > 0)
                {
                    Interlocked.Add(ref tagAvoidRows, localTagAvoid);
                }
            });

            for (var b = 0; b < blockCount; b++)
            {
                var word = keptPoolBits[b];
                var baseIdx = b << 6;
                while (word != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(word);
                    word &= word - 1;
                    var poolIndex = baseIdx + bit;
                    var chunk = poolIndex >> TextSummaryChunkShift;
                    var offset = poolIndex & TextSummaryChunkMask;
                    scored.Add(candidateChunks[chunk][offset]);
                    if (featureChunks is not null)
                    {
                        features!.Add(featureChunks[chunk][offset]);
                    }
                }
            }
        }
        else
        {
            var seqCosines = new float[queries.Count];
            Span<sbyte> seqRowVec = index.Dimensions <= 1024
                ? stackalloc sbyte[index.Dimensions]
                : new sbyte[index.Dimensions];
            Span<short> seqRowWide = scoreRowDim > 0
                ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim])
                : default;
            for (var poolIndex = 0; poolIndex < poolRows.Count; poolIndex++)
            {
                if (!scorer.TryScore(poolIndex, seqRowVec, seqRowWide, seqCosines, out var result))
                {
                    // Counted, not just skipped: a row the crowd channels paid a MaxInjected slot for
                    // and that dies here is the channel being capped by a gate nothing measured, which
                    // is invisible without a number for it.
                    if (result.CrowdFloored)
                    {
                        floored++;
                    }

                    continue;
                }

                if (result.TagAvoid > 0)
                {
                    tagAvoidRows++;
                }

                var candidate = result.Candidate;
                // Emitted for every POOLED candidate, not only the winners: fitting a ranker needs the
                // rows that lost as much as the ones that won, and after this point the pool is
                // collapsed and diversified.
                features?.Add(BuildCandidateFeatures(
                    index, candidate, result,
                    RouteOf(poolIndex, pooled.Count, injected.Count, coReadInjected.Count, tasteInjected.Count),
                    easeScores.Table, easeTuning, coReadScores.Graph, graphScores.Graph, _tuning.ColdCandidates));
                scored.Add(candidate);
            }
        }

        if (funnel is not null)
        {
            foreach (var cand in scored)
            {
                funnel.ScoredIds.Add(index.IdAt(cand.Row));
            }
        }

        var winners = SelectWinners(index, scored, limit, depth, diversity, seedIds, seedWeights, _tuning, useFeel, funnel);
        // Calibrated against the head winners (`limit`), not the scored pool or the deeper tail.
        // The pool is RRF-fused, so it holds the top slice of every query at once - by construction
        // the most seed-specific rows in the catalogue, and nothing like what comes back. Pinning
        // the cutoff to `limit` also keeps "Feels like X" labels stable when `depth` extends deeper.
        var calibrationCount = Math.Min(limit, winners.Count);
        var cutoff = AttributionCutoff(
            [.. winners.Take(calibrationCount).Select(c => c.Distinctiveness)], _tuning);
        var feelQueriesByRow = new Dictionary<int, List<int>>(winners.Count);
        var rowCosines = new float[queries.Count];
        Span<sbyte> scoreRowVec = index.Dimensions <= 1024
            ? stackalloc sbyte[index.Dimensions]
            : new sbyte[index.Dimensions];
        Span<short> scoreRowWide = scoreRowDim > 0
            ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim])
            : default;
        foreach (var winner in winners)
        {
            if (winner.BestSeedQuery < 0 || winner.Distinctiveness <= cutoff
                || queries[winner.BestSeedQuery].SeedTitle is null)
            {
                feelQueriesByRow[winner.Row] = [];
                continue;
            }

            ComputeRowTextCosines(index, winner.Row, queries, wideQueries, feelLayer, bridge, scoreRowVec, scoreRowWide, rowCosines);
            feelQueriesByRow[winner.Row] = FeelQueries(
                rowCosines, scales, queries, winner.BestSeedQuery, winner.Distinctiveness, cutoff);
        }
        var (coReadSeedByRow, coReadSeedsByRow) = coReadScores.HasScores && winners.Any(c => c.CoRead)
            ? CoReadSeedsFor(index, coReadScores.Graph!, winners.Where(c => c.CoRead).ToList(), seedIds, seedWeights)
            : (new Dictionary<int, long>(), new Dictionary<int, List<long>>());
        // No seed carries enough of the pick for its name to mean anything: the card keeps the
        // co-read reason and says "readers like you" instead.
        foreach (var (row, seeds) in coReadSeedsByRow)
        {
            if (seeds.Count == 0)
            {
                coReadSeedByRow.Remove(row);
            }
        }
        if (easeScores.HasScores && easeScores.Table is { CompletionOnly: true })
        {
            winners = AttributeEase(
                index, winners, easeScores, coReadSeedByRow, coReadSeedsByRow, seedIds, seedWeights);
        }

        var pool = await BuildCompactPoolAsync(
            conn, index, winners, queries, genreWeightById, preparedTagProfile, vocab, tagLookup, tagTree,
            cutoff, coReadSeedByRow, feelQueriesByRow, coReadSeedsByRow, stampFranchises, ct);
        logger.LogInformation(
            "Semantic reco returned {Count} of {Considered} scored candidates from {Queries} seed " +
            "quer(y/ies) in {Elapsed:F0}ms ({Injected} co-recommended and {CoReadInjected} co-read " +
            "candidates joined the pool, {Floored} crowd-backed rows dropped by the cosine floor, " +
            "{Penalized} rows penalized by the avoid channel, {TagAvoided} carrying a contrastive " +
            "avoided tag)",
            pool.Picks.Count, scored.Count, queries.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            injected.Count, coReadInjected.Count, floored, scored.Count(c => c.Avoided), tagAvoidRows);
        return (pool, index, useFeel);
        }
        finally
        {
            if (setupTask is not null)
            {
                try
                {
                    await setupTask;
                }
                catch
                {
                }
            }
        }
    }

    private void OpenSharedConnection(RankSharedContext shared)
    {
        var before = CurrentDumpStamp();
        SqliteConnection opened;
        if (File.Exists(store.DbPath))
        {
            SqliteKeeper.For(store.DbPath).Attach();
            opened = new SqliteConnection($"Data Source={store.DbPath};Mode=ReadOnly;Pooling=False");
        }
        else
        {
            opened = new SqliteConnection("Data Source=:memory:;Pooling=False");
        }

        try
        {
            opened.Open();
            using var attach = opened.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $dump AS dump";
            attach.Parameters.AddWithValue("$dump", dumpOptions.DatabasePath);
            attach.ExecuteNonQuery();
            var after = CurrentDumpStamp();
            shared.BrowseTable = MangaBakaDumpService.BrowseSource(opened, "dump");
            shared.DumpStamp = before == after ? before : default;
            shared.Conn = opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private async Task PrepareSharedSetupAsync(
        RankSharedContext shared, IReadOnlyCollection<long> seedIds, CancellationToken ct)
    {
        OpenSharedConnection(shared);
        AfterSetupAttachForTest?.Invoke();
        var conn = shared.Conn!;
        var browseTable = shared.BrowseTable!;
        await EnsureSeedDumpRowsAsync(conn, browseTable, shared, seedIds, index: null, ct);
        var seedTitles = GetTitlesFromCache(shared.SeedDumpRows!, seedIds);
        if (seedTitles.Count > 0)
        {
            _ = await GetDuplicateIdsCachedAsync(conn, browseTable, shared, seedTitles, EmptyLongSet, ct);
        }

        shared.ActiveCount = await GetActiveCountAsync(conn, browseTable, shared.DumpStamp, ct);
        (shared.Vocab, shared.TagLookup, shared.TagTree) = GetOrBuildTagTables(conn, shared.ActiveCount);
        _ = GetSeedTagBlobsCached(conn, shared, seedIds, index: null);
    }

    private static readonly HashSet<long> EmptyLongSet = [];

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
        GenreSlice candidateGenres, Dictionary<int, double> profile, double profileNorm)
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

    /// <summary>Chunk size for SOH-bounded scans: 8,192 floats = 32 KB per channel, strictly off the LOH.</summary>
    private const int ScanChunkShift = 13;
    private const int ScanChunkRows = 1 << ScanChunkShift;
    private const int ScanChunkMask = ScanChunkRows - 1;
    private const int PoolParallelThreshold = 512;
    private const int TextSummaryChunkShift = 10; // 1,024 x 40 B = 40 KB (< 85 KB LOH)
    private const int TextSummaryChunkSize = 1 << TextSummaryChunkShift;
    private const int TextSummaryChunkMask = TextSummaryChunkSize - 1;

    private readonly record struct PoolTextSummary(
        double BestCosine, double RawBestCosine, double Distinctiveness, int BestSeedQuery);

    private static PoolTextSummary SummarizePoolRow(
        VectorIndex index,
        int row,
        List<SeedQuery> queries,
        WidenedQueryMatrix? wideQueries,
        QueryScale[]? scales,
        bool standardizedAttribution,
        TasteLayer? feelLayer,
        FeelBridge? bridge,
        Span<sbyte> rowVec,
        Span<short> rowWide,
        Span<float> rowCosines)
    {
        ComputeRowTextCosines(index, row, queries, wideQueries, feelLayer, bridge, rowVec, rowWide, rowCosines);
        var bestCosine = double.NegativeInfinity;
        var creditQuery = 0;
        var bestCredit = double.NegativeInfinity;
        var centroidCredit = double.NegativeInfinity;
        var bestSeedCredit = double.NegativeInfinity;
        var bestSeedQuery = -1;
        for (var q = 0; q < queries.Count; q++)
        {
            var cosine = rowCosines[q];
            if (cosine > bestCosine)
            {
                bestCosine = cosine;
            }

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

        var distinctiveness = bestSeedQuery >= 0 && !double.IsNegativeInfinity(centroidCredit)
            ? bestSeedCredit - centroidCredit
            : 0;
        var rawBestCosine = bestCosine;
        if (standardizedAttribution)
        {
            bestCosine = rowCosines[creditQuery];
        }

        return new PoolTextSummary(bestCosine, rawBestCosine, distinctiveness, bestSeedQuery);
    }

    /// <summary>
    /// The avoid pass over a range of pool rows: each row's raw avoid score, and its standardized
    /// one when the scan measured avoid scales. The parallel and sequential paths both run it.
    /// </summary>
    private readonly struct PoolAvoidPass(
        VectorIndex index,
        List<int> poolRows,
        List<SeedQuery> avoidQueries,
        TasteLayer? feelLayer,
        FeelBridge? bridge,
        double[] avoidStrengths,
        double avoidFloor,
        QueryScale[]? avoidScales,
        RecommenderTuning tuning,
        PagedScoreBuffer rawAvoid,
        PagedScoreBuffer stdAvoid)
    {
        public void Run(int start, int end)
        {
            Span<sbyte> avoidRowVec = stackalloc sbyte[index.Dimensions];
            Span<float> rowAvoid = avoidQueries.Count <= 64
                ? stackalloc float[avoidQueries.Count]
                : new float[avoidQueries.Count];
            for (var i = start; i < end; i++)
            {
                ComputeRowAvoidCosines(index, poolRows[i], avoidQueries, feelLayer, bridge, avoidRowVec, rowAvoid);
                rawAvoid[i] = AvoidScore(rowAvoid, avoidStrengths, avoidFloor);
                if (avoidScales is not null)
                {
                    stdAvoid[i] = StandardizedAvoid(rowAvoid, avoidStrengths, avoidScales, tuning);
                }
            }
        }
    }

    private static EmbeddingMath.CandidateFeatures BuildCandidateFeatures(
        VectorIndex index,
        Candidate cand,
        PoolRowScore result,
        int route,
        EaseTable? easeTable,
        EaseTuning easeTuning,
        PairGraphIndex? coReadGraph,
        PairGraphIndex? voteGraph,
        bool cold)
    {
        byte avail = 0;
        if (index.HasFeelAt(cand.Row))
        {
            avail |= EmbeddingMath.AvailFeel;
        }

        if (!cold && index.HasTasteAt(cand.Row))
        {
            avail |= EmbeddingMath.AvailTaste;
        }

        if (easeTable is not null && easeTable.Covers(result.SeriesId, easeTuning))
        {
            avail |= EmbeddingMath.AvailEase;
        }

        if (coReadGraph is not null && coReadGraph.TryGetNode(result.SeriesId, out _))
        {
            avail |= EmbeddingMath.AvailCoRead;
        }

        if (voteGraph is not null && voteGraph.TryGetNode(result.SeriesId, out _))
        {
            avail |= EmbeddingMath.AvailGraph;
        }

        var year = index.YearAt(cand.Row);
        var chapters = index.ChaptersAt(cand.Row);
        return new EmbeddingMath.CandidateFeatures(
            result.SeriesId, result.BestCosine, result.GenreSum, result.TagScore, cand.AuthorMatch ? 1 : 0,
            (cold ? VectorIndex.Unknown : index.RatingAt(cand.Row)) / 100.0, result.GraphScore, result.CoReadScore, result.TasteScore,
            Math.Max(0, cand.Distinctiveness), result.ScaledRank, result.AvoidScore, result.TagAvoid, result.EaseScore,
            route,
            result.StoredRank == VectorIndex.Unknown ? 0 : result.StoredRank,
            cand.Score,
            avail,
            year == VectorIndex.Unknown ? 0 : year,
            chapters == VectorIndex.Unknown ? 0 : chapters,
            index.TypeAt(cand.Row),
            index.StatusAt(cand.Row),
            result.PageShareTerm,
            result.DemoteTerm);
    }

    /// <summary>What <see cref="PoolRowScorer.TryScore"/> worked out for one pool row.</summary>
    private readonly record struct PoolRowScore(
        Candidate Candidate,
        long SeriesId,
        double BestCosine,
        double GenreSum,
        double TagScore,
        double GraphScore,
        double CoReadScore,
        double EaseScore,
        float TasteScore,
        double ScaledRank,
        int StoredRank,
        double AvoidScore,
        double TagAvoid,
        bool CrowdFloored,
        double PageShareTerm = 0,
        double DemoteTerm = 0);

    /// <summary>
    /// Scores one pool row. The one copy of the per-row formula: the parallel production path and
    /// the sequential path the eval harness runs (to collect features) both call it, so they
    /// cannot drift apart. A struct, so the parallel loop allocates nothing per row.
    /// </summary>
    private readonly struct PoolRowScorer
    {
        public required VectorIndex Index { get; init; }
        public required List<int> PoolRows { get; init; }
        public required List<SeedQuery> Queries { get; init; }
        public required WidenedQueryMatrix? WideQueries { get; init; }
        public required QueryScale[]? Scales { get; init; }
        public required bool StandardizedAttribution { get; init; }
        public required TasteLayer? FeelLayer { get; init; }
        public required FeelBridge? Bridge { get; init; }
        public required GraphChannelScores GraphScores { get; init; }
        public required GraphChannelScores CoReadScores { get; init; }
        public required EaseChannelScores EaseScores { get; init; }
        public required PagedFloats TasteByRow { get; init; }
        public required float TasteMissing { get; init; }
        public required HashSet<int> CrowdInjected { get; init; }
        public required double CosineFloor { get; init; }
        public required Dictionary<int, double> GenreWeightById { get; init; }
        public required double GenreProfileNorm { get; init; }
        public required HashSet<int> AuthorIds { get; init; }
        public required bool CreditsIncludeArtists { get; init; }
        public required long MaxPopularity { get; init; }
        public required double LogMaxPopularity { get; init; }
        public required double Obscurity { get; init; }
        public required TagMath.PreparedProfile TagProfile { get; init; }
        public required TagMath.PreparedProfile AvoidTagProfile { get; init; }
        public required TagMath.TagScoreLookup TagLookup { get; init; }
        public required TagMath.TagTree TagTree { get; init; }
        public required double TagCandidateNormPower { get; init; }
        public required bool HasAvoid { get; init; }
        public required AvoidNeutralize AvoidNeutralize { get; init; }
        public required PagedScoreBuffer RawAvoid { get; init; }
        public required PagedScoreBuffer StdAvoid { get; init; }
        public required double[]? PopResidualAvoid { get; init; }
        public required RecommenderTuning AvoidTuning { get; init; }
        public required RecommenderTuning Tuning { get; init; }
        public required EmbeddingMath.Weights Weights { get; init; }
        public required IReadOnlyDictionary<long, double>? Demote { get; init; }
        public required PageFrequency? PageShare { get; init; }
        public required double CommonWeight { get; init; }
        public required double CommonPower { get; init; }
        public required RankerModel? Ranker { get; init; }
        public required RankerRequestContext RankerContext { get; init; }
        public required EaseTable? EaseTable { get; init; }
        public required EaseTuning EaseTuning { get; init; }

        /// <returns>
        /// False when the cosine floor drops the row; <see cref="PoolRowScore.CrowdFloored"/> then
        /// says whether a crowd channel had backed it.
        /// </returns>
        public bool TryScore(
            int poolIndex, Span<sbyte> rowVec, Span<short> rowWide, Span<float> rowCosines, out PoolRowScore result)
        {
            var index = Index;
            var row = PoolRows[poolIndex];
            var summary = SummarizePoolRow(
                index, row, Queries, WideQueries, Scales, StandardizedAttribution, FeelLayer, Bridge, rowVec, rowWide, rowCosines);
            var bestCosine = summary.BestCosine;
            var rawBestCosine = summary.RawBestCosine;
            var distinctiveness = summary.Distinctiveness;
            var bestSeedQuery = summary.BestSeedQuery;

            var seriesId = index.IdAt(row);
            var graphScore = GraphScores.ScoreOf(seriesId);
            var coReadScore = CoReadScores.ScoreOf(seriesId);
            var easeScore = EaseScores.ScoreOf(seriesId);
            // Floored at 0 in BestPerRow, so a row the artifact does not cover and a row it covers
            // and finds dissimilar are both worth nothing here rather than one being a penalty.
            var tasteScore = TasteByRow.Length > row && !float.IsNegativeInfinity(TasteByRow[row])
                ? TasteByRow[row]
                : 0;
            var tasteImputed = TasteMissing > 0 && !index.HasTasteAt(row);
            if (tasteImputed)
            {
                tasteScore = TasteMissing;
            }

            if (bestCosine < CosineFloor && !CrowdInjected.Contains(row))
            {
                result = new PoolRowScore(
                    default, seriesId, bestCosine, 0, 0, graphScore, coReadScore, easeScore, tasteScore, 0, 0, 0, 0,
                    CrowdFloored: graphScore > 0 || coReadScore > 0);
                return false;
            }

            var genreSum = GenreScore(index.GenresAt(row), GenreWeightById, GenreProfileNorm);

            var authorMatch = false;
            foreach (var a in index.AuthorsAt(row))
            {
                if (AuthorIds.Contains(a))
                {
                    authorMatch = true;
                    break;
                }
            }

            if (!authorMatch && CreditsIncludeArtists)
            {
                foreach (var a in index.ArtistsAt(row))
                {
                    if (AuthorIds.Contains(a))
                    {
                        authorMatch = true;
                        break;
                    }
                }
            }

            // Obscurity percentile: 0 = most popular, 1 = most obscure. popularity_global_current
            // is a rank whose "fame" is roughly log-distributed: most good candidates cluster at
            // rank < 2000, so a linear percentile barely separates them. Log-scaling the rank
            // spreads that popular cluster out so the dial can actually reorder it.
            var storedRank = Tuning.ColdCandidates ? VectorIndex.Unknown : index.PopularityAt(row);
            var rank = storedRank == VectorIndex.Unknown ? MaxPopularity : Math.Max(1, storedRank);
            var scaledRank = Math.Clamp(Math.Log(rank) / LogMaxPopularity, 0, 1);
            var percentile = Obscurity == 0 ? 0.5 : scaledRank;

            var tagScore = TagMath.Score(
                index.TagsAt(row), TagProfile, TagLookup, null, TagCandidateNormPower, TagTree);

            var semanticAvoid = !HasAvoid
                ? 0.0
                : AvoidNeutralize == AvoidNeutralize.Relative
                    ? RelativeAvoid(RawAvoid[poolIndex], rawBestCosine, AvoidTuning)
                    : PopResidualAvoid is not null
                        ? PopResidualAvoid[poolIndex]
                        : StdAvoid.Capacity > 0
                            ? StdAvoid[poolIndex]
                            : RawAvoid[poolIndex];
            // Same norm power as the positive tag channel, so the two sit on one scale.
            var tagAvoid = AvoidTagProfile.IsEmpty
                ? 0
                : TagMath.Score(
                    index.TagsAt(row), AvoidTagProfile, TagLookup, null, TagCandidateNormPower, TagTree);

            var avoidScore = BlendAvoid(semanticAvoid, tagAvoid, Tuning);

            double score;
            if (Ranker is not null)
            {
                Span<float> rankerFeatures = stackalloc float[RankerFeatureSchema.FeatureCount];
                var hasEase = EaseTable is not null && EaseTable.Covers(seriesId, EaseTuning);
                var candYear = index.YearAt(row);
                RankerContext.FillFeatures(
                    rankerFeatures,
                    bestCosine,
                    genreSum,
                    tagScore,
                    authorMatch,
                    graphScore,
                    coReadScore,
                    tasteScore,
                    easeScore,
                    Math.Max(0, distinctiveness),
                    !Tuning.ColdCandidates && index.HasTasteAt(row),
                    hasEase,
                    index.TypeAt(row),
                    candYear == VectorIndex.Unknown ? 0 : candYear);
                score = Ranker.Score(rankerFeatures)
                    + (Weights.Obscurity * Obscurity * (percentile - 0.5))
                    - (Weights.Avoid * avoidScore);
            }
            else
            {
                score = EmbeddingMath.HybridScore(
                    bestCosine,
                    genreSum,
                    tagScore,
                    authorMatch,
                    Tuning.ColdCandidates ? VectorIndex.Unknown : index.RatingAt(row),
                    Obscurity,
                    percentile,
                    Weights,
                    graphScore,
                    coReadScore,
                    Math.Max(0, distinctiveness),
                    tasteScore,
                    avoidScore,
                    easeScore);
            }
            var demoteTerm = 0.0;
            if (Demote is not null && Demote.TryGetValue(seriesId, out var demotion))
            {
                demoteTerm = demotion;
                score -= demotion;
            }

            var pageShareTerm = 0.0;
            if (PageShare is not null)
            {
                pageShareTerm = CommonWeight * Math.Pow(PageShare.ShareOf(seriesId), CommonPower);
                score -= pageShareTerm;
            }

            if (!double.IsFinite(score))
            {
                result = default;
                return false;
            }

            result = new PoolRowScore(
                new Candidate(
                    row, score, bestSeedQuery, distinctiveness, authorMatch,
                    graphScore > 0, coReadScore > 0, tasteScore > 0 && !tasteImputed, avoidScore > 0),
                seriesId, bestCosine, genreSum, tagScore, graphScore, coReadScore, easeScore, tasteScore,
                scaledRank, storedRank, avoidScore, tagAvoid, CrowdFloored: false,
                PageShareTerm: pageShareTerm, DemoteTerm: demoteTerm);
            return true;
        }
    }

    /// <summary>
    /// Catalogue-length float sequence backed by 32 KB small-object-heap pages rented from
    /// <see cref="SohPools.Floats"/>, avoiding per-request LOH allocations.
    /// </summary>
    internal sealed class PagedFloats : IDisposable
    {
        public static readonly PagedFloats Empty = new([], 0);

        private readonly float[][] _pages;
        private bool _returned;

        private PagedFloats(float[][] pages, int length)
        {
            _pages = pages;
            Length = length;
        }

        public int Length { get; }

        public float this[int row]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _pages[row >> ScanChunkShift][row & ScanChunkMask];
        }

        public float[] Page(int chunkIndex) => _pages[chunkIndex];

        public static PagedFloats Rent(int rows)
        {
            if (rows <= 0)
            {
                return Empty;
            }

            var pageCount = (rows + ScanChunkMask) >> ScanChunkShift;
            var pages = new float[pageCount][];
            var rented = 0;
            try
            {
                for (; rented < pageCount; rented++)
                {
                    pages[rented] = SohPools.Floats.Rent(ScanChunkRows);
                }

                return new PagedFloats(pages, rows);
            }
            catch
            {
                for (var i = 0; i < rented; i++)
                {
                    SohPools.Floats.Return(pages[i]);
                }

                throw;
            }
        }

        public void Dispose()
        {
            if (_returned || _pages.Length == 0)
            {
                return;
            }

            _returned = true;
            foreach (var page in _pages)
            {
                SohPools.Floats.Return(page);
            }
        }
    }

    /// <summary>
    /// Outputs of one chunked catalogue scan: top-K fused pool rows, optional per-query distribution
    /// statistics, the kept-row bitset for crowd injectors, and the collapsed behavioural scores in
    /// small-object-heap pages. Holds zero catalogue-sized LOH arrays.
    /// </summary>
    internal sealed class ScanResult(
        List<int> pooled,
        QueryScale[]? scales,
        QueryScale[]? avoidScales,
        ulong[] keptBits,
        ulong[] inPoolBits,
        PagedFloats tasteByRow,
        WidenedQueryMatrix? wideQueries = null) : IDisposable
    {
        public List<int> Pooled { get; } = pooled;
        public QueryScale[]? Scales { get; } = scales;
        public QueryScale[]? AvoidScales { get; } = avoidScales;
        public ulong[] KeptBits { get; } = keptBits;
        public ulong[] InPoolBits { get; } = inPoolBits;
        public PagedFloats TasteByRow { get; } = tasteByRow;
        internal WidenedQueryMatrix? WideQueries { get; } = wideQueries;

        public void Dispose()
        {
            TasteByRow.Dispose();
            WideQueries?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsKept(ulong[] keptBits, int row) =>
        (keptBits[row >> 6] & (1UL << (row & 63))) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMarkBit(ulong[] bits, int row)
    {
        var idx = row >> 6;
        var mask = 1UL << (row & 63);
        if ((bits[idx] & mask) != 0)
        {
            return false;
        }

        bits[idx] |= mask;
        return true;
    }

    private static void MarkBits(ulong[] bits, List<int> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            bits[row >> 6] |= 1UL << (row & 63);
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
        RecommenderTuning tuning, bool taste, bool useFeel = false)
    {
        var clusters = taste && index.Taste is not null;
        if (tuning.LanesHybrid && clusters)
        {
            return ShelfLanes.HybridSides(
                index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides, tuning.LanesClusterMerge, useFeel,
                tuning.ColdCandidates);
        }

        if (tuning.LanesCluster && clusters && !tuning.ColdCandidates)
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
    /// Single chunked pass over every row, answering both spaces without allocating catalogue-sized
    /// LOH channel arrays. Each 8,192-row chunk is scored in parallel into 32 KB SOH buffers, then
    /// folded in exact ascending row order into per-query top-K heaps and running mean/variance
    /// accumulators so pool membership and query scales stay bit-identical to full-array scans.
    /// Avoid queries are scanned here only when <see cref="AvoidNeutralize.Standardized"/> needs
    /// catalogue-wide avoid scales; all other avoid modes score only the final pool rows.
    /// </summary>
    internal static ScanResult ScanAndPool(
        VectorIndex index,
        FilterPlan plan,
        List<SeedQuery> queries,
        List<SeedQuery> tasteQueries,
        double[]? tasteClusterShares,
        double tasteClusterTemp,
        List<SeedQuery> avoidQueries,
        HashSet<long> exclude,
        TasteLayer? feel,
        FeelBridge? bridge,
        int poolPerQuery,
        bool needQueryScales,
        bool needAvoidScales,
        CancellationToken ct)
    {
        var rowCount = index.Count;
        var queryCount = queries.Count;
        var tasteCount = tasteQueries.Count;
        var avoidScanCount = needAvoidScales ? avoidQueries.Count : 0;

        var keptBits = new ulong[(rowCount + 63) >> 6];
        ulong[]? excludeBits = null;
        if (exclude.Count > 0 && rowCount > 0)
        {
            foreach (var exId in exclude)
            {
                if (index.TryGetRow(exId, out var exRow))
                {
                    excludeBits ??= new ulong[(rowCount + 63) >> 6];
                    excludeBits[exRow >> 6] |= 1UL << (exRow & 63);
                }
            }
        }
        var tastePages = PagedFloats.Empty;
        var chunkCosines = new float[queryCount][];
        var chunkAvoid = new float[avoidScanCount][];
        var rentedCosines = 0;
        var rentedAvoid = 0;

        var primaryDim = feel?.Dimensions ?? index.Dimensions;
        var tasteLayer = index.Taste;
        var tasteDim = tasteLayer?.Dimensions ?? 0;

        WidenedQueryMatrix? wideQueries = null;
        var queriesAllMatchDim = queryCount > 0 && primaryDim > 0;
        WidenedQueryMatrix? wideAvoid = null;
        var avoidAllMatchDim = avoidScanCount > 0 && primaryDim > 0 && (bridge is null || !bridge.TextForEveryRow);
        WidenedQueryMatrix? wideTaste = null;
        var tasteAllMatchDim = tasteCount > 0 && tasteLayer is not null && tasteDim > 0;

        try
        {
            tastePages = tasteCount > 0 ? PagedFloats.Rent(rowCount) : PagedFloats.Empty;
            var useMixture = tasteCount > 1 && tasteClusterShares is { Length: > 1 } && tasteClusterTemp > 0;
            var mixtureK = useMixture ? Math.Min(tasteCount, tasteClusterShares!.Length) : 0;
            var mixtureInvTemp = useMixture ? 1.0 / tasteClusterTemp : 0.0;
            var mixtureLogShares = useMixture ? TasteClusters.PrepareLogShares(tasteClusterShares!, mixtureK) : null;

            if (queriesAllMatchDim)
            {
                for (var q = 0; q < queryCount; q++)
                {
                    if (queries[q].Packed.Length != primaryDim)
                    {
                        queriesAllMatchDim = false;
                        break;
                    }
                }
            }

            if (queriesAllMatchDim)
            {
                wideQueries = WidenedQueryMatrix.RentAndWiden(queries, queryCount, primaryDim);
            }

            if (avoidAllMatchDim)
            {
                for (var q = 0; q < avoidScanCount; q++)
                {
                    if (avoidQueries[q].Packed.Length != primaryDim || bridge?.AvoidTextOnly[q] == true)
                    {
                        avoidAllMatchDim = false;
                        break;
                    }
                }
            }

            if (avoidAllMatchDim)
            {
                wideAvoid = WidenedQueryMatrix.RentAndWiden(avoidQueries, avoidScanCount, primaryDim);
            }

            if (tasteAllMatchDim)
            {
                var tasteActiveCount = useMixture ? mixtureK : tasteCount;
                for (var q = 0; q < tasteActiveCount; q++)
                {
                    if (tasteQueries[q].Packed.Length != tasteDim)
                    {
                        tasteAllMatchDim = false;
                        break;
                    }
                }

                if (tasteAllMatchDim)
                {
                    wideTaste = WidenedQueryMatrix.RentAndWiden(tasteQueries, tasteActiveCount, tasteDim);
                }
            }

            for (; rentedCosines < queryCount; rentedCosines++)
            {
                chunkCosines[rentedCosines] = SohPools.Floats.Rent(ScanChunkRows);
            }

            for (; rentedAvoid < avoidScanCount; rentedAvoid++)
            {
                chunkAvoid[rentedAvoid] = SohPools.Floats.Rent(ScanChunkRows);
            }

            var take = Math.Min(poolPerQuery, rowCount);
            var heaps = new TopRowHeap<float>[queryCount];
            for (var q = 0; q < queryCount; q++)
            {
                heaps[q] = new TopRowHeap<float>(take);
            }

            var counts = needQueryScales ? new long[queryCount] : null;
            var sums = needQueryScales ? new double[queryCount] : null;
            var sumSquares = needQueryScales ? new double[queryCount] : null;

            var avoidCounts = needAvoidScales ? new long[avoidScanCount] : null;
            var avoidSums = needAvoidScales ? new double[avoidScanCount] : null;
            var avoidSumSquares = needAvoidScales ? new double[avoidScanCount] : null;

            var parallelOpts = new ParallelOptions { CancellationToken = ct };
            var numChunks = (rowCount + ScanChunkMask) >> ScanChunkShift;
            for (var chunkIdx = 0; chunkIdx < numChunks; chunkIdx++)
            {
                var chunkStart = chunkIdx << ScanChunkShift;
                var chunkLen = Math.Min(ScanChunkRows, rowCount - chunkStart);
                var blockCount = (chunkLen + 63) >> 6;
                var wordBase = chunkStart >> 6;
                var tastePage = tasteCount > 0 ? tastePages.Page(chunkIdx) : null;

                Parallel.For(0, blockCount, parallelOpts, b =>
                {
                    var localStart = b << 6;
                    var blockLen = Math.Min(64, chunkLen - localStart);
                    Span<sbyte> rowVector = index.Dimensions <= 1024
                        ? stackalloc sbyte[index.Dimensions]
                        : new sbyte[index.Dimensions];
                    Span<short> primaryWide = (queriesAllMatchDim || avoidAllMatchDim)
                        ? (primaryDim <= 1024 ? stackalloc short[primaryDim] : new short[primaryDim])
                        : default;
                    Span<short> tasteWide = tasteAllMatchDim
                        ? (tasteDim <= 1024 ? stackalloc short[tasteDim] : new short[tasteDim])
                        : default;
                    Span<float> tasteScratch = useMixture && mixtureK <= 64
                        ? stackalloc float[mixtureK]
                        : useMixture
                            ? new float[mixtureK]
                            : default;
                    ulong word = 0;

                    for (var bit = 0; bit < blockLen; bit++)
                    {
                        var localRow = localStart + bit;
                        var row = chunkStart + localRow;
                        var keep = index.Matches(row, plan)
                            && (excludeBits is null || (excludeBits[row >> 6] & (1UL << (row & 63))) == 0);
                        if (!keep)
                        {
                            if (tastePage is not null)
                            {
                                tastePage[localRow] = float.NegativeInfinity;
                            }

                            continue;
                        }

                        word |= 1UL << bit;
                        if (feel is not null)
                        {
                            var hasFeel = feel.Has(row);
                            var feelVec = hasFeel ? feel.VectorAt(row) : default;
                            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
                            var rowScale = 0f;
                            if (bridge is not null && (!hasFeel || (avoidScanCount > 0 && bridge.TextForEveryRow)))
                            {
                                index.UnpackRow(row, rowVector);
                                rowScale = index.ScaleAt(row);
                            }

                            if (hasFeel && (queriesAllMatchDim || avoidAllMatchDim))
                            {
                                EmbeddingMath.WidenSbytesToShorts(feelVec, primaryWide);
                            }

                            if (hasFeel && queriesAllMatchDim)
                            {
                                ScoreRowWidenedToChunks(primaryWide, feelScale, wideQueries!, chunkCosines, localRow);
                            }
                            else
                            {
                                for (var q = 0; q < queryCount; q++)
                                {
                                    chunkCosines[q][localRow] = hasFeel
                                        ? EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, feelVec, feelScale)
                                        : bridge?.Text[q] is { } twin
                                            ? bridge.Maps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                            : 0f;
                                }
                            }

                            if (avoidScanCount > 0)
                            {
                                if (hasFeel && avoidAllMatchDim)
                                {
                                    ScoreRowWidenedToChunks(primaryWide, feelScale, wideAvoid!, chunkAvoid, localRow);
                                }
                                else
                                {
                                    for (var q = 0; q < avoidScanCount; q++)
                                    {
                                        chunkAvoid[q][localRow] = hasFeel && bridge?.AvoidTextOnly[q] != true
                                            ? EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, feelVec, feelScale)
                                            : bridge?.AvoidText[q] is { } twin
                                                ? bridge.AvoidMaps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                                : 0f;
                                    }
                                }
                            }
                        }
                        else
                        {
                            var rowScale = index.ScaleAt(row);
                            if (queryCount > 0 || avoidScanCount > 0)
                            {
                                index.UnpackRow(row, rowVector);
                                if (queriesAllMatchDim || avoidAllMatchDim)
                                {
                                    EmbeddingMath.WidenSbytesToShorts(rowVector, primaryWide);
                                }
                            }

                            if (queriesAllMatchDim)
                            {
                                ScoreRowWidenedToChunks(primaryWide, rowScale, wideQueries!, chunkCosines, localRow);
                            }
                            else
                            {
                                for (var q = 0; q < queryCount; q++)
                                {
                                    chunkCosines[q][localRow] = EmbeddingMath.QuantizedDot(
                                        queries[q].Packed, queries[q].Scale, rowVector, rowScale);
                                }
                            }

                            if (avoidScanCount > 0)
                            {
                                if (avoidAllMatchDim)
                                {
                                    ScoreRowWidenedToChunks(primaryWide, rowScale, wideAvoid!, chunkAvoid, localRow);
                                }
                                else
                                {
                                    for (var q = 0; q < avoidScanCount; q++)
                                    {
                                        chunkAvoid[q][localRow] = EmbeddingMath.QuantizedDot(
                                            avoidQueries[q].Packed, avoidQueries[q].Scale, rowVector, rowScale);
                                    }
                                }
                            }
                        }

                        if (tastePage is not null)
                        {
                            if (tasteLayer is null || !tasteLayer.Has(row))
                            {
                                tastePage[localRow] = 0f;
                            }
                            else
                            {
                                var tasteVec = tasteLayer.VectorAt(row);
                                var tasteScale = tasteLayer.ScaleAt(row);
                                if (tasteAllMatchDim)
                                {
                                    EmbeddingMath.WidenSbytesToShorts(tasteVec, tasteWide);
                                    if (useMixture)
                                    {
                                        ScoreRowWidenedToSpan(tasteWide, tasteScale, wideTaste!, tasteScratch);
                                        tastePage[localRow] = TasteClusters.CombineRow(
                                            tasteScratch, mixtureLogShares!, tasteClusterTemp, mixtureInvTemp);
                                    }
                                    else
                                    {
                                        var top = MaxDotWidened(tasteWide, tasteScale, wideTaste!);
                                        tastePage[localRow] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Math.Max(0f, top);
                                    }
                                }
                                else if (useMixture)
                                {
                                    for (var q = 0; q < mixtureK; q++)
                                    {
                                        tasteScratch[q] = EmbeddingMath.QuantizedDot(
                                            tasteQueries[q].Packed, tasteQueries[q].Scale, tasteVec, tasteScale);
                                    }

                                    tastePage[localRow] = TasteClusters.CombineRow(
                                        tasteScratch, mixtureLogShares!, tasteClusterTemp, mixtureInvTemp);
                                }
                                else
                                {
                                    var top = float.NegativeInfinity;
                                    for (var q = 0; q < tasteCount; q++)
                                    {
                                        var c = EmbeddingMath.QuantizedDot(
                                            tasteQueries[q].Packed, tasteQueries[q].Scale, tasteVec, tasteScale);
                                        if (c > top)
                                        {
                                            top = c;
                                        }
                                    }

                                    tastePage[localRow] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Math.Max(0f, top);
                                }
                            }
                        }
                    }

                    keptBits[wordBase + b] = word;
                });

                var sawNegInf0 = false;
                void FoldQuery(int q)
                {
                    var channel = chunkCosines[q];
                    var channel0 = chunkCosines[0];
                    var heap = heaps[q];
                    var count = needQueryScales ? counts![q] : 0L;
                    var sum = needQueryScales ? sums![q] : 0.0;
                    var sumSq = needQueryScales ? sumSquares![q] : 0.0;

                    for (var b = 0; b < blockCount; b++)
                    {
                        var word = keptBits[wordBase + b];
                        while (word != 0)
                        {
                            var bit = BitOperations.TrailingZeroCount(word);
                            word &= word - 1;
                            var localRow = (b << 6) + bit;
                            var val = channel[localRow];
                            if (float.IsFinite(channel0[localRow]))
                            {
                                if (float.IsFinite(val))
                                {
                                    heap.Offer(val, chunkStart + localRow);
                                }
                            }
                            else if (q == 0)
                            {
                                sawNegInf0 = true;
                            }

                            if (needQueryScales && float.IsFinite(val))
                            {
                                count++;
                                sum += val;
                                sumSq += (double)val * val;
                            }
                        }
                    }

                    if (needQueryScales)
                    {
                        counts![q] = count;
                        sums![q] = sum;
                        sumSquares![q] = sumSq;
                    }
                }

                if (queryCount == 1)
                {
                    FoldQuery(0);
                }
                else if (queryCount > 1)
                {
                    Parallel.For(0, queryCount, parallelOpts, FoldQuery);
                }

                if (avoidScanCount > 0)
                {
                    Parallel.For(0, avoidScanCount, parallelOpts, q =>
                    {
                        var channel = chunkAvoid[q];
                        var count = avoidCounts![q];
                        var sum = avoidSums![q];
                        var sumSq = avoidSumSquares![q];
                        for (var b = 0; b < blockCount; b++)
                        {
                            var word = keptBits[wordBase + b];
                            while (word != 0)
                            {
                                var bit = BitOperations.TrailingZeroCount(word);
                                word &= word - 1;
                                var val = channel[(b << 6) + bit];
                                if (float.IsFinite(val))
                                {
                                    count++;
                                    sum += val;
                                    sumSq += (double)val * val;
                                }
                            }
                        }

                        avoidCounts[q] = count;
                        avoidSums[q] = sum;
                        avoidSumSquares[q] = sumSq;
                    });
                }

                // Clear rows whose channel 0 produced a non-finite value (-Infinity or NaN) so
                // downstream injectors match the sentinel check and never score corrupted floats.
                if (sawNegInf0)
                {
                    var channel0 = chunkCosines[0];
                    for (var b = 0; b < blockCount; b++)
                    {
                        var word = keptBits[wordBase + b];
                        var filtered = word;
                        while (word != 0)
                        {
                            var bit = BitOperations.TrailingZeroCount(word);
                            word &= word - 1;
                            if (!float.IsFinite(channel0[(b << 6) + bit]))
                            {
                                filtered &= ~(1UL << bit);
                            }
                        }

                        keptBits[wordBase + b] = filtered;
                    }
                }
            }

            var inPoolBits = new ulong[(rowCount + 63) >> 6];
            var pooled = new List<int>();
            for (var q = 0; q < queryCount; q++)
            {
                foreach (var row in heaps[q].DrainRowsDescending())
                {
                    if (TryMarkBit(inPoolBits, row))
                    {
                        pooled.Add(row);
                    }
                }
            }

            var scales = needQueryScales ? FinalizeScales(counts!, sums!, sumSquares!) : null;
            var avoidScales = needAvoidScales ? FinalizeScales(avoidCounts!, avoidSums!, avoidSumSquares!) : null;
            var transferredWideQueries = wideQueries;
            wideQueries = null;
            return new ScanResult(pooled, scales, avoidScales, keptBits, inPoolBits, tastePages, transferredWideQueries);
        }
        catch
        {
            tastePages.Dispose();
            throw;
        }
        finally
        {
            wideQueries?.Dispose();
            wideAvoid?.Dispose();
            wideTaste?.Dispose();

            for (var i = 0; i < rentedCosines; i++)
            {
                SohPools.Floats.Return(chunkCosines[i]);
            }

            for (var i = 0; i < rentedAvoid; i++)
            {
                SohPools.Floats.Return(chunkAvoid[i]);
            }
        }
    }

    internal sealed class WidenedQueryMatrix : IDisposable
    {
        private const int MaxChunkShorts = 32768; // 64 KB, strictly under the 85 KB LOH threshold
        public short[][] Chunks { get; }
        public float[] Scales { get; }
        public int Count { get; }
        public int Dim { get; }
        public int QueriesPerChunk { get; }

        private WidenedQueryMatrix(short[][] chunks, float[] scales, int count, int dim, int queriesPerChunk)
        {
            Chunks = chunks;
            Scales = scales;
            Count = count;
            Dim = dim;
            QueriesPerChunk = queriesPerChunk;
        }

        public static WidenedQueryMatrix RentAndWiden(IReadOnlyList<SeedQuery> queries, int count, int dim)
        {
            var perChunk = Math.Max(1, MaxChunkShorts / dim);
            if (perChunk >= 4)
            {
                perChunk &= ~3;
            }

            var chunkCount = (count + perChunk - 1) / perChunk;
            var chunks = new short[chunkCount][];
            var scales = new float[count];
            var rented = 0;
            try
            {
                for (var c = 0; c < chunkCount; c++)
                {
                    var start = c * perChunk;
                    var len = Math.Min(perChunk, count - start);
                    var buf = SohPools.Shorts.Rent(len * dim);
                    chunks[rented++] = buf;
                    for (var i = 0; i < len; i++)
                    {
                        var q = queries[start + i];
                        EmbeddingMath.WidenSbytesToShorts(q.Packed, buf.AsSpan(i * dim, dim));
                        scales[start + i] = q.Scale;
                    }
                }
            }
            catch
            {
                for (var i = 0; i < rented; i++)
                {
                    SohPools.Shorts.Return(chunks[i]);
                }

                throw;
            }

            return new WidenedQueryMatrix(chunks, scales, count, dim, perChunk);
        }

        public void Dispose()
        {
            for (var i = 0; i < Chunks.Length; i++)
            {
                if (Chunks[i] is { } buf)
                {
                    SohPools.Shorts.Return(buf);
                    Chunks[i] = null!;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScoreRowWidenedToChunks(
        ReadOnlySpan<short> rowWide,
        float rowScale,
        WidenedQueryMatrix matrix,
        float[][] chunks,
        int localRow)
    {
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++)
        {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Math.Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4)
            {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide,
                    buf.AsSpan(baseOffset, dim),
                    buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim),
                    buf.AsSpan(baseOffset + (3 * dim), dim),
                    out var d0,
                    out var d1,
                    out var d2,
                    out var d3);
                chunks[q][localRow] = d0 * scales[q] * rowScale;
                chunks[q + 1][localRow] = d1 * scales[q + 1] * rowScale;
                chunks[q + 2][localRow] = d2 * scales[q + 2] * rowScale;
                chunks[q + 3][localRow] = d3 * scales[q + 3] * rowScale;
            }

            for (; i < chunkLen; i++)
            {
                var q = qStart + i;
                var dot = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim));
                chunks[q][localRow] = dot * scales[q] * rowScale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScoreRowWidenedToSpan(
        ReadOnlySpan<short> rowWide,
        float rowScale,
        WidenedQueryMatrix matrix,
        Span<float> dest)
    {
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++)
        {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Math.Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4)
            {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide,
                    buf.AsSpan(baseOffset, dim),
                    buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim),
                    buf.AsSpan(baseOffset + (3 * dim), dim),
                    out var d0,
                    out var d1,
                    out var d2,
                    out var d3);
                dest[q] = d0 * scales[q] * rowScale;
                dest[q + 1] = d1 * scales[q + 1] * rowScale;
                dest[q + 2] = d2 * scales[q + 2] * rowScale;
                dest[q + 3] = d3 * scales[q + 3] * rowScale;
            }

            for (; i < chunkLen; i++)
            {
                var q = qStart + i;
                var dot = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim));
                dest[q] = dot * scales[q] * rowScale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float MaxDotWidened(
        ReadOnlySpan<short> rowWide,
        float rowScale,
        WidenedQueryMatrix matrix)
    {
        var top = float.NegativeInfinity;
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++)
        {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Math.Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4)
            {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide,
                    buf.AsSpan(baseOffset, dim),
                    buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim),
                    buf.AsSpan(baseOffset + (3 * dim), dim),
                    out var d0,
                    out var d1,
                    out var d2,
                    out var d3);
                var c0 = d0 * scales[q] * rowScale;
                var c1 = d1 * scales[q + 1] * rowScale;
                var c2 = d2 * scales[q + 2] * rowScale;
                var c3 = d3 * scales[q + 3] * rowScale;
                if (c0 > top) top = c0;
                if (c1 > top) top = c1;
                if (c2 > top) top = c2;
                if (c3 > top) top = c3;
            }

            for (; i < chunkLen; i++)
            {
                var q = qStart + i;
                var val = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim)) * scales[q] * rowScale;
                if (val > top)
                {
                    top = val;
                }
            }
        }

        return top;
    }

    private static QueryScale[] FinalizeScales(long[] counts, double[] sums, double[] sumSquares)
    {
        var scales = new QueryScale[counts.Length];
        for (var q = 0; q < counts.Length; q++)
        {
            if (counts[q] == 0)
            {
                scales[q] = new QueryScale(0, 0);
                continue;
            }

            var mean = sums[q] / counts[q];
            var variance = Math.Max(0, (sumSquares[q] / counts[q]) - (mean * mean));
            scales[q] = new QueryScale(mean, Math.Sqrt(variance));
        }

        return scales;
    }

    private static void ComputeRowTextCosines(
        VectorIndex index, int row, List<SeedQuery> queries, WidenedQueryMatrix? wideQueries,
        TasteLayer? feel, FeelBridge? bridge,
        Span<sbyte> rowVector, Span<short> rowWide, Span<float> dest)
    {
        if (feel is not null)
        {
            var hasFeel = feel.Has(row);
            var feelVec = hasFeel ? feel.VectorAt(row) : default;
            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
            if (hasFeel && wideQueries is not null)
            {
                EmbeddingMath.WidenSbytesToShorts(feelVec, rowWide);
                ScoreRowWidenedToSpan(rowWide, feelScale, wideQueries, dest);
                return;
            }

            var rowScale = 0f;
            if (bridge is not null && !hasFeel)
            {
                index.UnpackRow(row, rowVector);
                rowScale = index.ScaleAt(row);
            }

            for (var q = 0; q < queries.Count; q++)
            {
                dest[q] = hasFeel
                    ? EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, feelVec, feelScale)
                    : bridge?.Text[q] is { } twin
                        ? bridge.Maps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                        : 0f;
            }
        }
        else
        {
            if (queries.Count > 0)
            {
                index.UnpackRow(row, rowVector);
            }

            var rowScale = index.ScaleAt(row);
            if (wideQueries is not null)
            {
                EmbeddingMath.WidenSbytesToShorts(rowVector, rowWide);
                ScoreRowWidenedToSpan(rowWide, rowScale, wideQueries, dest);
                return;
            }

            for (var q = 0; q < queries.Count; q++)
            {
                dest[q] = EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, rowVector, rowScale);
            }
        }
    }

    private static void ComputeRowAvoidCosines(
        VectorIndex index, int row, List<SeedQuery> avoidQueries, TasteLayer? feel, FeelBridge? bridge,
        Span<sbyte> rowVector, Span<float> dest)
    {
        if (feel is not null)
        {
            var hasFeel = feel.Has(row);
            var feelVec = hasFeel ? feel.VectorAt(row) : default;
            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
            var rowScale = 0f;
            if (bridge is not null && (!hasFeel || bridge.TextForEveryRow))
            {
                index.UnpackRow(row, rowVector);
                rowScale = index.ScaleAt(row);
            }

            for (var q = 0; q < avoidQueries.Count; q++)
            {
                dest[q] = hasFeel && bridge?.AvoidTextOnly[q] != true
                    ? EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, feelVec, feelScale)
                    : bridge?.AvoidText[q] is { } twin
                        ? bridge.AvoidMaps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                        : 0f;
            }
        }
        else
        {
            if (avoidQueries.Count > 0)
            {
                index.UnpackRow(row, rowVector);
            }

            var rowScale = index.ScaleAt(row);
            for (var q = 0; q < avoidQueries.Count; q++)
            {
                dest[q] = EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, rowVector, rowScale);
            }
        }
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
    private static double MeanOfBest(PagedFloats byRow, List<int> poolRows, int count)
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

        Span<float> rowCosines = avoid.Length <= 64 ? stackalloc float[avoid.Length] : new float[avoid.Length];
        for (var q = 0; q < avoid.Length; q++)
        {
            rowCosines[q] = avoid[q][row];
        }

        return AvoidScore(rowCosines, strengths, floor);
    }

    internal static double AvoidScore(ReadOnlySpan<float> rowAvoid, double[] strengths, double floor)
    {
        if (rowAvoid.Length == 0)
        {
            return 0;
        }

        var span = 1.0 - floor;
        if (span <= 0)
        {
            return 0;
        }

        var best = 0.0;
        for (var q = 0; q < rowAvoid.Length; q++)
        {
            var cosine = rowAvoid[q];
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
        if (avoid.Length == 0)
        {
            return 0;
        }

        Span<float> rowCosines = avoid.Length <= 64 ? stackalloc float[avoid.Length] : new float[avoid.Length];
        for (var q = 0; q < avoid.Length; q++)
        {
            rowCosines[q] = avoid[q][row];
        }

        return StandardizedAvoid(rowCosines, strengths, scales, tuning);
    }

    internal static double StandardizedAvoid(
        ReadOnlySpan<float> rowAvoid, double[] strengths, QueryScale[] scales, RecommenderTuning tuning)
    {
        if (tuning.AvoidZSpan <= 0)
        {
            return 0;
        }

        var best = 0.0;
        for (var q = 0; q < rowAvoid.Length; q++)
        {
            var cosine = rowAvoid[q];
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
            if (float.IsFinite(tasteByRow[row]) && tasteByRow[row] > best)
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
            if (!float.IsFinite(score) || score < floor || taken.Contains(row))
            {
                continue;
            }

            // The same sentinel test InjectGraphCandidates uses: channel 0 holding -inf means the
            // row failed the filter plan, the exclusion set or the required tags.
            if (!float.IsFinite(cosines[0][row]))
            {
                continue;
            }

            candidates.Add((row, score));
        }

        candidates.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Row.CompareTo(b.Row);
        });
        foreach (var (row, _) in candidates.Take(tuning.MaxInjected))
        {
            injected.Add(row);
        }

        return injected;
    }

    private static List<int> InjectTasteCandidates(
        ulong[] keptBits, bool hasTextChannel, ulong[] inPoolBits,
        PagedFloats tasteByRow, TasteVectorTuning tuning)
    {
        var injected = new List<int>();
        if (tuning.Weight <= 0 || tuning.MaxInjected <= 0 || !hasTextChannel || tasteByRow.Length == 0)
        {
            return injected;
        }

        var best = 0f;
        for (var row = 0; row < tasteByRow.Length; row++)
        {
            var score = tasteByRow[row];
            if (float.IsFinite(score) && score > best)
            {
                best = score;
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
            if (!float.IsFinite(score) || score < floor || IsKept(inPoolBits, row) || !IsKept(keptBits, row))
            {
                continue;
            }

            candidates.Add((row, score));
        }

        candidates.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Row.CompareTo(b.Row);
        });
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

        Span<float> rowCosines = queries.Count <= 64 ? stackalloc float[queries.Count] : new float[queries.Count];
        for (var q = 0; q < queries.Count; q++)
        {
            rowCosines[q] = cosines[q][row];
        }

        return FeelQueries(rowCosines, scales, queries, bestSeedQuery, distinctiveness, cutoff);
    }

    internal static List<int> FeelQueries(
        ReadOnlySpan<float> rowCosines, QueryScale[]? scales, IReadOnlyList<SeedQuery> queries,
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
                centroid = Credit(scales, q, rowCosines[q]);
            }
        }

        var others = new List<(int Query, double Distinctiveness)>();
        for (var q = 0; q < queries.Count; q++)
        {
            if (q == bestSeedQuery || queries[q].IsCentroid || queries[q].SeedTitle is null)
            {
                continue;
            }

            var gap = Credit(scales, q, rowCosines[q]) - centroid;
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
                if (!float.IsFinite(value))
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
        var tops = new int[cosines.Length][];
        Parallel.For(0, cosines.Length, c =>
        {
            var channel = cosines[c];
            var heap = new TopRowHeap<float>(Math.Min(poolPerQuery, rowCount));
            for (var row = 0; row < rowCount; row++)
            {
                if (float.IsFinite(channel0[row]) && float.IsFinite(channel[row]))
                {
                    heap.Offer(channel[row], row);
                }
            }

            tops[c] = heap.DrainRowsDescending();
        });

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

    /// <summary>
    /// Keeps a load started only to warm its cache from surfacing as an unobserved exception when
    /// the call returns before awaiting it. A failure still reaches whoever awaits the load.
    /// </summary>
    private static void Observe(Task? load) =>
        load?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private sealed class GraphChannelScores(PairGraphIndex? graph, PagedScoreBuffer scores, bool hasScores) : IDisposable
    {
        public static readonly GraphChannelScores Empty = new(null, PagedScoreBuffer.Empty, false);

        public PairGraphIndex? Graph { get; } = graph;
        public PagedScoreBuffer Scores { get; } = scores;
        public bool HasScores { get; } = hasScores;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double ScoreOf(long id) =>
            HasScores && Graph!.TryGetNode(id, out var node) ? Scores.Get(node) : 0;

        public void Dispose() => Scores.Dispose();
    }

    private sealed class EaseChannelScores(
        EaseTable? table, PagedScoreBuffer scores, bool hasScores, bool usesFactors = false, double covered = 0) : IDisposable
    {
        public static readonly EaseChannelScores Empty = new(null, PagedScoreBuffer.Empty, false);

        public EaseTable? Table { get; } = table;
        public PagedScoreBuffer Scores { get; } = scores;
        public bool HasScores { get; } = hasScores;

        /// <summary><see cref="EaseShelf.UsesFactors"/>.</summary>
        public bool UsesFactors { get; } = usesFactors;

        /// <summary><see cref="EaseShelf.Covered"/>.</summary>
        public double Covered { get; } = covered;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double ScoreOf(long id) =>
            HasScores && Table!.TryGetItem(id, out var item) ? Scores.Get(item) : 0;

        public void Dispose() => Scores.Dispose();
    }

    private static bool AnyIndexed(VectorIndex index, PagedScoreBuffer scores, Func<int, long> idOf)
    {
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            if (index.TryGetRow(idOf(scores.TouchedAt(i)), out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Co-recommendation evidence in SOH-paged node scores, avoiding LOH dictionary allocations.
    /// Empty when no artifact is installed or no scored candidate is in <paramref name="index"/>.
    /// </summary>
    private async Task<GraphChannelScores> BuildGraphScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        Func<long, bool>? isEligible,
        ChannelNormAudit.RawMax? rawMax,
        CancellationToken ct)
    {
        var graph = await graphCache.GetAsync(ct);
        if (graph is null)
        {
            return GraphChannelScores.Empty;
        }

        var scores = RecoGraphScorer.ScorePaged(graph, seedIds, seedWeights, graphTuning, isEligible, rawMax);
        if (scores.TouchedCount == 0 || !AnyIndexed(index, scores, graph.IdAt))
        {
            scores.Dispose();
            return GraphChannelScores.Empty;
        }

        return new GraphChannelScores(graph, scores, true);
    }

    /// <summary>Co-read evidence in SOH-paged node scores; strongest seeds are computed only for winners.</summary>
    private async Task<GraphChannelScores> BuildCoReadScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        Func<long, bool>? isEligible,
        ChannelNormAudit.RawMax? rawMax,
        CancellationToken ct)
    {
        var graph = await coReadCache.GetAsync(ct);
        if (graph is null)
        {
            return GraphChannelScores.Empty;
        }

        var scores = CoReadScorer.ScorePaged(graph, seedIds, seedWeights, coReadTuning, isEligible, rawMax);
        if (scores.TouchedCount == 0 || !AnyIndexed(index, scores, graph.IdAt))
        {
            scores.Dispose();
            return GraphChannelScores.Empty;
        }

        return new GraphChannelScores(graph, scores, true);
    }

    /// <summary>EASE evidence in SOH-paged item scores, avoiding LOH dictionary allocations.</summary>
    private async Task<EaseChannelScores> BuildEaseScoresAsync(
        VectorIndex index,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        EaseTuning easeTuning,
        Func<long, bool>? isEligible,
        ChannelNormAudit.RawMax? rawMax,
        CancellationToken ct)
    {
        var table = await easeCache!.GetAsync(ct);
        if (table is null)
        {
            return EaseChannelScores.Empty;
        }

        var shelf = new EaseShelf();
        var scores = EaseScorer.ScorePaged(table, seedIds, seedWeights, easeTuning, isEligible, rawMax, ct, shelf);
        if (scores.TouchedCount == 0 || !AnyIndexed(index, scores, table.ItemIdAt))
        {
            scores.Dispose();
            return EaseChannelScores.Empty;
        }

        return new EaseChannelScores(table, scores, true, shelf.UsesFactors, shelf.Covered);
    }

    /// <summary>
    /// Whether a request that asked for the ranker gets it. The shipped model was trained on a reader
    /// table without factors. Where they took part, the blend puts more of what readers start next on the
    /// page, and a refit on the new scores did not beat it (<c>distribution/history/v25-factor-model.md</c>).
    /// A ranker that does goes here.
    /// </summary>
    private bool RankerBeatsBlend(bool usesFactors) => !usesFactors || _tuning.RankerWithFactors;

    /// <summary>
    /// Gives a pick the EASE table pushed up the co-read card reason, "Readers who finished X also
    /// finished this", naming the seed with the largest positive weighted contribution. That is literally
    /// what the table measures (it is fitted on finished lists), so no new wording is needed. Only
    /// picks with no co-read reason of their own, and only where some seed weighs them up: a row the
    /// table scores at or below zero keeps whatever reason it had. When no seed carries
    /// <see cref="RecommenderTuning.MinReasonShare"/> of the pick, the reason names no seed ("Readers
    /// like you also finished this"). Rewrites the reason fields only, never the order or the score.
    /// </summary>
    private List<Candidate> AttributeEase(
        VectorIndex index,
        List<Candidate> winners,
        EaseChannelScores easeScores,
        Dictionary<int, long> coReadSeedByRow,
        Dictionary<int, List<long>> coReadSeedsByRow,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights)
    {
        var unexplained = winners
            .Where(c => !c.CoRead && easeScores.ScoreOf(index.IdAt(c.Row)) > 0)
            .ToDictionary(c => index.IdAt(c.Row), c => c.Row);
        if (unexplained.Count == 0 || easeScores.Table is not { } table)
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
            if (score >= tuning.MinInjectedScore && !already.Contains(row) && float.IsFinite(cosines[0][row]))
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

    private static List<int> InjectEaseCandidates(
        VectorIndex index,
        ulong[] keptBits,
        ulong[] inPoolBits,
        EaseChannelScores easeScores,
        EaseTuning tuning)
    {
        if (!easeScores.HasScores || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var table = easeScores.Table!;
        var scores = easeScores.Scores;
        var heap = new TopRowHeap<double>(tuning.MaxInjected);
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var item = scores.TouchedAt(i);
            var score = scores.Get(item);
            if (score >= tuning.MinInjectedScore
                && index.TryGetRow(table.ItemIdAt(item), out var row)
                && !IsKept(inPoolBits, row)
                && IsKept(keptBits, row))
            {
                heap.Offer(score, row);
            }
        }

        return [.. heap.DrainRowsDescending()];
    }

    private (Dictionary<int, long> PrimaryByRow, Dictionary<int, List<long>> SeedsByRow) CoReadSeedsFor(
        VectorIndex index,
        PairGraphIndex graph,
        List<Candidate> winners,
        IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights)
    {
        var rowById = winners.ToDictionary(w => index.IdAt(w.Row), w => w.Row);
        var strongestById = new Dictionary<long, long>(rowById.Count);
        var byId = CoReadScorer.SeedsAndStrongestFor(
            graph, seedIds, seedWeights, coReadTuning, rowById.Keys.ToHashSet(), _tuning.MinReasonShare, strongestById);
        var primaryByRow = new Dictionary<int, long>(strongestById.Count);
        foreach (var (id, seed) in strongestById)
        {
            primaryByRow[rowById[id]] = seed;
        }

        return (primaryByRow, byId.ToDictionary(kv => rowById[kv.Key], kv => kv.Value));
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
                && float.IsFinite(cosines[0][row]))
            {
                candidates.Add((row, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Row.CompareTo(b.Row);
            });
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    private static List<int> InjectCoReadCandidates(
        VectorIndex index,
        ulong[] keptBits,
        ulong[] inPoolBits,
        GraphChannelScores coReadScores,
        CoReadTuning tuning)
    {
        if (!coReadScores.HasScores || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var graph = coReadScores.Graph!;
        var scores = coReadScores.Scores;
        var candidates = new List<(int Row, long Id, double Score)>();
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            var id = graph.IdAt(node);
            if (score >= tuning.MinInjectedScore
                && index.TryGetRow(id, out var row)
                && !IsKept(inPoolBits, row)
                && IsKept(keptBits, row))
            {
                candidates.Add((row, id, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    /// <summary>
    /// Rows the graph vouches for that no channel's ranking pooled, best-scoring first and capped.
    /// This is what lets the channel <em>discover</em> rather than merely reorder: a candidate the
    /// embeddings rank 40,000th is never considered, however many readers pair it with the library.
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
                && float.IsFinite(cosines[0][row]))
            {
                candidates.Add((row, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Row.CompareTo(b.Row);
            });
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    private static List<int> InjectGraphCandidates(
        VectorIndex index, ulong[] keptBits, ulong[] inPoolBits, GraphChannelScores graphScores, RecoGraphTuning tuning)
    {
        if (!graphScores.HasScores || tuning.MaxInjected <= 0)
        {
            return [];
        }

        var graph = graphScores.Graph!;
        var scores = graphScores.Scores;
        var candidates = new List<(int Row, long Id, double Score)>();
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            var id = graph.IdAt(node);
            if (score >= tuning.MinInjectedScore
                && index.TryGetRow(id, out var row)
                && !IsKept(inPoolBits, row)
                && IsKept(keptBits, row))
            {
                candidates.Add((row, id, score));
            }
        }

        if (candidates.Count > tuning.MaxInjected)
        {
            candidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            candidates.RemoveRange(tuning.MaxInjected, candidates.Count - tuning.MaxInjected);
        }

        return [.. candidates.Select(c => c.Row)];
    }

    private static void AuditGraphNorm(
        ChannelNormAudit.ChannelStats stats,
        VectorIndex index,
        IReadOnlySet<long> exclude,
        ulong[] keptBits,
        ulong[] preInjectInPoolBits,
        GraphChannelScores channelScores,
        double minInjectedScore,
        int maxInjected,
        List<int> baselineInjected,
        ChannelNormAudit.RawMax? rawMax)
    {
        if (!channelScores.HasScores)
        {
            RecordZeroEligibleRawMax(stats, index, exclude, rawMax);
            return;
        }

        var graph = channelScores.Graph!;
        var scores = channelScores.Scores;
        AuditChannelNormCore(
            stats, index, exclude, keptBits, preInjectInPoolBits, scores,
            graph.IdAt, minInjectedScore, maxInjected, baselineInjected, rawMax);
    }

    private static void AuditEaseNorm(
        ChannelNormAudit.ChannelStats stats,
        VectorIndex index,
        IReadOnlySet<long> exclude,
        ulong[] keptBits,
        ulong[] preInjectInPoolBits,
        EaseChannelScores channelScores,
        double minInjectedScore,
        int maxInjected,
        List<int> baselineInjected,
        ChannelNormAudit.RawMax? rawMax)
    {
        if (!channelScores.HasScores)
        {
            RecordZeroEligibleRawMax(stats, index, exclude, rawMax);
            return;
        }

        var table = channelScores.Table!;
        var scores = channelScores.Scores;
        AuditChannelNormCore(
            stats, index, exclude, keptBits, preInjectInPoolBits, scores,
            table.ItemIdAt, minInjectedScore, maxInjected, baselineInjected, rawMax);
    }

    private static void RecordZeroEligibleRawMax(
        ChannelNormAudit.ChannelStats stats,
        VectorIndex index,
        IReadOnlySet<long> exclude,
        ChannelNormAudit.RawMax? rawMax)
    {
        if (rawMax is not { GlobalMax: > 0 })
        {
            return;
        }

        stats.ActiveRequests++;
        stats.RawPositiveZeroEligibleRequests++;
        stats.RawMaxIneligibleRequests++;
        stats.RawIneligibleMaxRatios.Add(0.0);
        if (!index.TryGetRow(rawMax.GlobalMaxId, out _))
        {
            stats.RawMaxUnindexedRequests++;
        }
        else if (exclude.Contains(rawMax.GlobalMaxId))
        {
            stats.RawMaxExcludedRequests++;
        }
        else
        {
            stats.RawMaxFilteredRequests++;
        }
    }

    private static void AuditChannelNormCore(
        ChannelNormAudit.ChannelStats stats,
        VectorIndex index,
        IReadOnlySet<long> exclude,
        ulong[] keptBits,
        ulong[] preInjectInPoolBits,
        PagedScoreBuffer scores,
        Func<int, long> idOfNode,
        double minInjectedScore,
        int maxInjected,
        List<int> baselineInjected,
        ChannelNormAudit.RawMax? rawMax)
    {
        stats.ActiveRequests++;
        var eligibleMax = 0.0;
        var globalMax = 0.0;
        var globalMaxId = -1L;
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            if (!double.IsFinite(score) || score <= 0)
            {
                continue;
            }

            var id = idOfNode(node);
            if (score > globalMax)
            {
                globalMax = score;
                globalMaxId = id;
            }

            if (index.TryGetRow(id, out var row) && IsKept(keptBits, row) && score > eligibleMax)
            {
                eligibleMax = score;
            }
        }

        if (eligibleMax > 0)
        {
            stats.EligiblePositiveRequests++;
        }

        const double Tol = 1e-9;
        var maxIneligible = globalMax > 0 && eligibleMax < globalMax - Tol;
        if (maxIneligible)
        {
            stats.MaxIneligibleRequests++;
            stats.IneligibleMaxRatios.Add(eligibleMax / globalMax);
            if (!index.TryGetRow(globalMaxId, out _))
            {
                stats.MaxUnindexedRequests++;
            }
            else if (exclude.Contains(globalMaxId))
            {
                stats.MaxExcludedRequests++;
            }
            else
            {
                stats.MaxFilteredRequests++;
            }
        }

        // Pre-clamp raw maximum audit: independent of eligible-only clamping, so post-fix runs
        // still report how often the raw denominator was ineligible and by what raw scale factor.
        var rawGlobalMax = rawMax is { GlobalMax: > 0 } ? rawMax.GlobalMax : globalMax;
        var rawGlobalMaxId = rawMax is { GlobalMax: > 0 } ? rawMax.GlobalMaxId : globalMaxId;
        var rawEligibleMax = rawMax is { GlobalMax: > 0 }
            ? (rawMax.EligibleMax > 0 && rawMax.EligibleMax < rawGlobalMax - Tol
                ? rawMax.EligibleMax
                : eligibleMax * rawMax.Divisor)
            : eligibleMax;
        if (rawGlobalMax > 0 && rawEligibleMax < rawGlobalMax - Tol)
        {
            stats.RawMaxIneligibleRequests++;
            stats.RawIneligibleMaxRatios.Add(rawEligibleMax / rawGlobalMax);
            if (!index.TryGetRow(rawGlobalMaxId, out _))
            {
                stats.RawMaxUnindexedRequests++;
            }
            else if (exclude.Contains(rawGlobalMaxId))
            {
                stats.RawMaxExcludedRequests++;
            }
            else
            {
                stats.RawMaxFilteredRequests++;
            }
        }

        stats.BaselineInjectedTotal += baselineInjected.Count;
        if (maxInjected <= 0 || eligibleMax <= 0)
        {
            return;
        }

        // Compute what this channel would inject if normalized by eligibleMax instead of globalMax.
        var threshold = minInjectedScore * eligibleMax;
        var eligibleCandidates = new List<(int Row, long Id, double Score)>();
        for (var i = 0; i < scores.TouchedCount; i++)
        {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            if (!double.IsFinite(score) || score < threshold)
            {
                continue;
            }

            var id = idOfNode(node);
            if (index.TryGetRow(id, out var row)
                && !IsKept(preInjectInPoolBits, row)
                && IsKept(keptBits, row))
            {
                eligibleCandidates.Add((row, id, score));
            }
        }

        if (eligibleCandidates.Count > maxInjected)
        {
            eligibleCandidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            eligibleCandidates.RemoveRange(maxInjected, eligibleCandidates.Count - maxInjected);
        }

        stats.EligibleNormInjectedTotal += eligibleCandidates.Count;
        var baseSet = baselineInjected.ToHashSet();
        var renormSet = eligibleCandidates.Select(c => c.Row).ToHashSet();
        var added = renormSet.Count(r => !baseSet.Contains(r));
        var removed = baseSet.Count(r => !renormSet.Contains(r));
        stats.InjectedAddedTotal += added;
        stats.InjectedRemovedTotal += removed;
        if (added > 0 || removed > 0)
        {
            stats.InjectedChangedRequests++;
        }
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
        RecommenderTuning tuning, bool useFeel, RecommendationFunnelTrace? funnel = null)
    {
        scored.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : index.IdAt(a.Row).CompareTo(index.IdAt(b.Row));
        });
        // Collapsed on the sorted list and BEFORE the pool is trimmed, so a suppressed franchise
        // gives its slots back to other candidates rather than leaving the page short.
        scored = CollapseFranchises(scored, index, seedIds, tuning);
        if (funnel is not null)
        {
            foreach (var cand in scored)
            {
                funnel.PostCollapseIds.Add(index.IdAt(cand.Row));
            }
        }

        // Diversifying over the whole pool would let a wildly irrelevant outlier in on novelty
        // alone; three pages' worth is enough room to swap near-duplicates out of the first one.
        var pool = scored.Take(Math.Max(limit * 3, limit)).ToList();
        if (funnel is not null)
        {
            foreach (var cand in pool)
            {
                funnel.WindowIds.Add(index.IdAt(cand.Row));
            }
        }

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
        if (funnel is not null)
        {
            funnel.PreFameTopIds.AddRange(winners.Take(limit).Select(c => index.IdAt(c.Row)));
        }

        if (!capped)
        {
            if (funnel is not null)
            {
                funnel.PostFameTopIds.AddRange(winners.Take(limit).Select(c => index.IdAt(c.Row)));
            }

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
        if (funnel is not null)
        {
            funnel.PostFameTopIds.AddRange(head.Take(limit).Select(c => index.IdAt(c.Row)));
        }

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
        TagMath.PreparedProfile tagProfile,
        IReadOnlyDictionary<int, TagInfo> vocab,
        TagMath.TagScoreLookup tagLookup,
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
        var contributions = new List<(int Id, double Contribution)>(32);
        var orderedContribs = new List<(int Id, double Contribution, int Order)>(32);
        var genreMatches = new List<(string Name, double Weight)>(8);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

            IReadOnlyList<string> matchedGenres;
            if (genreMatches.Count == 0)
            {
                matchedGenres = [];
            }
            else
            {
                // Stable insertion sort descending by Weight (typically 1..5 genres per series).
                for (var i = 1; i < genreMatches.Count; i++)
                {
                    var key = genreMatches[i];
                    var j = i - 1;
                    while (j >= 0 && genreMatches[j].Weight < key.Weight)
                    {
                        genreMatches[j + 1] = genreMatches[j];
                        j--;
                    }

                    genreMatches[j + 1] = key;
                }

                seenNames.Clear();
                var topGenres = new List<string>(Math.Min(4, genreMatches.Count));
                for (var i = 0; i < genreMatches.Count && topGenres.Count < 4; i++)
                {
                    if (seenNames.Add(genreMatches[i].Name))
                    {
                        topGenres.Add(genreMatches[i].Name);
                    }
                }

                matchedGenres = topGenres;
            }

            contributions.Clear();
            // Same weighting the ranking used, so the tags shown as matches are ordered by
            // what actually earned the score rather than by an unweighted echo of it.
            TagMath.Score(
                index.TagsAt(winner.Row), tagProfile, tagLookup, contributions, 1.0, tagTree);
            IReadOnlyList<string> candidateTags;
            if (contributions.Count == 0)
            {
                candidateTags = [];
            }
            else
            {
                orderedContribs.Clear();
                for (var i = 0; i < contributions.Count; i++)
                {
                    orderedContribs.Add((contributions[i].Id, contributions[i].Contribution, i));
                }

                orderedContribs.Sort(static (a, b) =>
                {
                    var cmp = b.Contribution.CompareTo(a.Contribution);
                    return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                });

                seenNames.Clear();
                var tagNames = new List<string>(orderedContribs.Count);
                for (var i = 0; i < orderedContribs.Count; i++)
                {
                    if (vocab.TryGetValue(orderedContribs[i].Id, out var info)
                        && !info.IsSpoiler
                        && seenNames.Add(info.Name))
                    {
                        tagNames.Add(info.Name);
                    }
                }

                candidateTags = tagNames.Count == 0 ? [] : tagNames;
            }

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

    private Dictionary<long, float[]> GetSeedVectorsCached(
        RankSharedContext shared, IReadOnlyCollection<long> seedIds)
    {
        shared.TextSeedVectors ??= new Dictionary<long, float[]>(seedIds.Count);
        shared.LoadedTextSeedVectorIds ??= new HashSet<long>(seedIds.Count);

        List<long>? missing = null;
        foreach (var id in seedIds)
        {
            if (!shared.LoadedTextSeedVectorIds.Contains(id))
            {
                (missing ??= []).Add(id);
            }
        }

        if (missing is not null)
        {
            var fetched = store.GetVectors(missing);
            foreach (var id in missing)
            {
                shared.LoadedTextSeedVectorIds.Add(id);
            }

            foreach (var (id, vec) in fetched)
            {
                shared.TextSeedVectors[id] = vec;
            }
        }

        var result = new Dictionary<long, float[]>(seedIds.Count);
        foreach (var id in seedIds)
        {
            if (shared.TextSeedVectors.TryGetValue(id, out var vec))
            {
                result[id] = vec;
            }
        }

        return result;
    }

    private static Dictionary<int, TagInfo> ReadVocabFromConn(SqliteConnection conn)
    {
        var map = new Dictionary<int, TagInfo>();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, series_count, is_spoiler, category, name_path FROM main.tag_vocab";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                map[reader.GetInt32(0)] = new TagInfo(
                    reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3) != 0,
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    reader.IsDBNull(5) ? string.Empty : reader.GetString(5));
            }
        }
        catch (SqliteException)
        {
        }

        return map;
    }

    private static Dictionary<long, byte[]> ReadTagBlobsFromConn(
        SqliteConnection conn, IReadOnlyCollection<long> ids)
    {
        var map = new Dictionary<long, byte[]>(ids.Count);
        if (ids.Count == 0)
        {
            return map;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, tags FROM main.series_tags WHERE id IN ({string.Join(",", ids)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetValue(1) is byte[] blob)
            {
                map[reader.GetInt64(0)] = blob;
            }
        }

        return map;
    }

    private Dictionary<long, byte[]> ReadTagBlobsWithIndex(
        SqliteConnection conn, IReadOnlyCollection<long> ids, VectorIndex? index)
    {
        var map = new Dictionary<long, byte[]>(ids.Count);
        if (ids.Count == 0)
        {
            return map;
        }

        List<long>? missing = null;
        if (index is not null)
        {
            foreach (var id in ids)
            {
                if (index.TryGetRow(id, out var row))
                {
                    var span = index.TagsAt(row);
                    if (!span.IsEmpty)
                    {
                        map[id] = span.ToWideBlob();
                    }
                }
                else
                {
                    (missing ??= []).Add(id);
                }
            }
        }
        else
        {
            missing = ids is List<long> list ? list : [.. ids];
        }

        if (missing is { Count: > 0 })
        {
            var fetched = store.HasDurableBase || !File.Exists(store.DbPath)
                ? store.GetTagBlobs(missing)
                : ReadTagBlobsFromConn(conn, missing);
            foreach (var (id, blob) in fetched)
            {
                map[id] = blob;
            }
        }

        return map;
    }

    private Dictionary<long, byte[]> GetSeedTagBlobsCached(
        SqliteConnection conn, RankSharedContext shared, IReadOnlyCollection<long> seedIds, VectorIndex? index)
    {
        shared.SeedTagBlobs ??= new Dictionary<long, byte[]>(seedIds.Count);
        shared.LoadedSeedTagIds ??= new HashSet<long>(seedIds.Count);

        List<long>? missing = null;
        foreach (var id in seedIds)
        {
            if (shared.LoadedSeedTagIds.Contains(id))
            {
                continue;
            }

            if (index is not null && index.TryGetRow(id, out var row))
            {
                shared.LoadedSeedTagIds.Add(id);
                var span = index.TagsAt(row);
                if (!span.IsEmpty)
                {
                    shared.SeedTagBlobs[id] = span.ToWideBlob();
                }
            }
            else
            {
                (missing ??= []).Add(id);
            }
        }

        if (missing is not null)
        {
            var fetched = store.HasDurableBase || !File.Exists(store.DbPath)
                ? store.GetTagBlobs(missing)
                : ReadTagBlobsFromConn(conn, missing);
            foreach (var id in missing)
            {
                shared.LoadedSeedTagIds.Add(id);
            }

            foreach (var (id, blob) in fetched)
            {
                shared.SeedTagBlobs[id] = blob;
            }
        }

        var result = new Dictionary<long, byte[]>(seedIds.Count);
        foreach (var id in seedIds)
        {
            if (shared.SeedTagBlobs.TryGetValue(id, out var blob))
            {
                result[id] = blob;
            }
        }

        return result;
    }

    private static async Task EnsureSeedDumpRowsAsync(
        SqliteConnection conn,
        string browseTable,
        RankSharedContext shared,
        IReadOnlyCollection<long> seedIds,
        VectorIndex? index,
        CancellationToken ct)
    {
        shared.SeedDumpRows ??= new Dictionary<long, SeedDumpRow>(seedIds.Count);
        shared.LoadedSeedDumpIds ??= new HashSet<long>(seedIds.Count);

        List<long>? missingIndexed = null;
        List<long>? missingUnindexed = null;
        foreach (var id in seedIds)
        {
            if (!shared.LoadedSeedDumpIds.Add(id))
            {
                continue;
            }

            if (index is not null && index.TryGetRow(id, out _))
            {
                (missingIndexed ??= []).Add(id);
            }
            else
            {
                (missingUnindexed ??= []).Add(id);
            }
        }

        if (missingIndexed is { Count: > 0 })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT id, title FROM dump.{browseTable} WHERE id IN ({string.Join(",", missingIndexed)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                shared.SeedDumpRows[reader.GetInt64(0)] = new SeedDumpRow([], [], [], GetString(reader, 1));
            }
        }

        if (missingUnindexed is { Count: > 0 })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT id, genres, authors, artists, title FROM dump.{browseTable} WHERE id IN ({string.Join(",", missingUnindexed)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var genres = ParseStringArray(GetString(reader, 1));
                var authors = new List<string>();
                foreach (var a in ParseStringArray(GetString(reader, 2)))
                {
                    if (CreditNames.IsPerson(a))
                    {
                        authors.Add(a);
                    }
                }

                var artists = new List<string>();
                foreach (var a in ParseStringArray(GetString(reader, 3)))
                {
                    if (CreditNames.IsPerson(a))
                    {
                        artists.Add(a);
                    }
                }

                shared.SeedDumpRows[reader.GetInt64(0)] = new SeedDumpRow(genres, authors, artists, GetString(reader, 4));
            }
        }
    }

    private static (Dictionary<int, double> GenreWeightById, HashSet<int> AuthorIds) BuildProfileFromIndexAndCache(
        VectorIndex index,
        Dictionary<long, SeedDumpRow> seedRows,
        IReadOnlyCollection<long> libraryIds,
        IReadOnlyDictionary<long, double>? seedWeights,
        bool creditsIncludeArtists)
    {
        var genreWeightById = new Dictionary<int, double>();
        var authorIds = new HashSet<int>();
        if (libraryIds.Count == 0)
        {
            return (genreWeightById, authorIds);
        }

        var seen = new HashSet<long>(libraryIds.Count);
        var perSeedIndexed = new List<(int Row, double Weight)>();
        var perSeedFallback = new List<(IReadOnlyList<string> Genres, double Weight)>();
        var total = 0.0;

        foreach (var id in libraryIds)
        {
            if (!seen.Add(id))
            {
                continue;
            }

            if (index.TryGetRow(id, out var row))
            {
                var weight = Math.Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
                perSeedIndexed.Add((row, weight));
                total += weight;

                foreach (var authorId in index.AuthorsAt(row))
                {
                    authorIds.Add(authorId);
                }

                if (creditsIncludeArtists)
                {
                    foreach (var artistId in index.ArtistsAt(row))
                    {
                        authorIds.Add(artistId);
                    }
                }
            }
            else if (seedRows.TryGetValue(id, out var dumpRow))
            {
                var weight = Math.Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
                perSeedFallback.Add((dumpRow.Genres, weight));
                total += weight;

                foreach (var name in dumpRow.Authors)
                {
                    if (index.TryGetAuthorId(name, out var authorId))
                    {
                        authorIds.Add(authorId);
                    }
                }

                if (creditsIncludeArtists)
                {
                    foreach (var name in dumpRow.Artists)
                    {
                        if (index.TryGetAuthorId(name, out var artistId))
                        {
                            authorIds.Add(artistId);
                        }
                    }
                }
            }
        }

        if (total <= 0)
        {
            return (genreWeightById, authorIds);
        }

        foreach (var (row, weight) in perSeedIndexed)
        {
            var share = weight / total;
            foreach (var genreId in index.GenresAt(row))
            {
                genreWeightById[genreId] = genreWeightById.GetValueOrDefault(genreId) + share;
            }
        }

        foreach (var (genres, weight) in perSeedFallback)
        {
            var share = weight / total;
            foreach (var g in genres)
            {
                if (index.TryGetGenreId(g, out var genreId))
                {
                    genreWeightById[genreId] = genreWeightById.GetValueOrDefault(genreId) + share;
                }
            }
        }

        return (genreWeightById, authorIds);
    }

    private static Dictionary<long, string> GetTitlesFromCache(
        Dictionary<long, SeedDumpRow> seedRows, IEnumerable<long> ids)
    {
        var titles = new Dictionary<long, string>();
        foreach (var id in ids)
        {
            if (seedRows.TryGetValue(id, out var row) && row.Title is { Length: > 0 } title)
            {
                titles[id] = title;
            }
        }

        return titles;
    }

    private sealed class AsciiNoCaseComparer : IEqualityComparer<string>
    {
        public static readonly AsciiNoCaseComparer Instance = new();

        public bool Equals(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
            {
                if (FoldAscii(x[i]) != FoldAscii(y[i])) return false;
            }

            return true;
        }

        public int GetHashCode(string obj)
        {
            var hc = new HashCode();
            for (var i = 0; i < obj.Length; i++)
            {
                hc.Add(FoldAscii(obj[i]));
            }

            return hc.ToHashCode();
        }

        private static char FoldAscii(char c) => (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;
    }

    private static async Task<List<long>> GetDuplicateIdsCachedAsync(
        SqliteConnection conn,
        string browseTable,
        RankSharedContext shared,
        IReadOnlyDictionary<long, string> seedTitles,
        HashSet<long> already,
        CancellationToken ct)
    {
        var duplicates = new List<long>();
        if (seedTitles.Count == 0)
        {
            return duplicates;
        }

        // Cache by SQLite COLLATE NOCASE (ASCII case-insensitive) title so a whole-shelf lookup
        // for "Foo-Bar" and "Foo Bar" never cross-contaminates a side lane that only seeded one.
        shared.DuplicatesByTitle ??= new Dictionary<string, List<(long Id, string NormalizedTitle)>>(AsciiNoCaseComparer.Instance);
        shared.LoadedDuplicateTitles ??= new HashSet<string>(AsciiNoCaseComparer.Instance);

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var laneTitles = new HashSet<string>(AsciiNoCaseComparer.Instance);
        List<string>? missingTitles = null;
        foreach (var title in seedTitles.Values)
        {
            var norm = SeriesIdentity.NormalizeTitle(title);
            if (norm.Length > 0)
            {
                wanted.Add(norm);
                laneTitles.Add(title);
            }

            if (shared.LoadedDuplicateTitles.Add(title))
            {
                (missingTitles ??= []).Add(title);
            }
        }

        if (wanted.Count == 0)
        {
            return duplicates;
        }

        if (missingTitles is { Count: > 0 })
        {
            using var cmd = conn.CreateCommand();
            var names = new List<string>(missingTitles.Count);
            for (var i = 0; i < missingTitles.Count; i++)
            {
                var name = $"$t{i}";
                names.Add(name);
                cmd.Parameters.AddWithValue(name, missingTitles[i]);
            }

            // state = 'active' matches mb_title_nocase's WHERE clause so the planner can use it.
            cmd.CommandText =
                $"SELECT id, title FROM dump.{browseTable} " +
                $"WHERE state = 'active' AND title COLLATE NOCASE IN ({string.Join(",", names)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (GetString(reader, 1) is { Length: > 0 } title)
                {
                    var norm = SeriesIdentity.NormalizeTitle(title);
                    if (norm.Length == 0)
                    {
                        continue;
                    }

                    if (!shared.DuplicatesByTitle.TryGetValue(title, out var list))
                    {
                        shared.DuplicatesByTitle[title] = list = [];
                    }

                    list.Add((reader.GetInt64(0), norm));
                }
            }
        }

        foreach (var title in laneTitles)
        {
            if (shared.DuplicatesByTitle.TryGetValue(title, out var entries))
            {
                foreach (var (id, norm) in entries)
                {
                    if (!already.Contains(id) && wanted.Contains(norm))
                    {
                        duplicates.Add(id);
                    }
                }
            }
        }

        return duplicates;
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
