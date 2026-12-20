using System.Diagnostics;
using System.Numerics;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;

namespace Maki.Metadata.Embedding;

public class SemanticRecommender(
    EmbeddingOptions options, MangaBakaDumpOptions dumpOptions, EmbeddingStore store, VectorIndexCache cache,
    RecoGraphCache graphCache, RecoGraphTuning graphTuning, CoReadCache coReadCache, CoReadTuning coReadTuning,
    ILogger<SemanticRecommender> logger, RecommenderTuning? tuning = null, TasteVectorTuning? tasteTuning = null,
    EaseCache? easeCache = null, EaseTuning? easeTuning = null, PageFrequency? pageFrequency = null,
    PageShare.PageShareCache? pageShareCache = null, PageShare.FeelPageShare? feelPageShare = null) {
    static readonly EmbeddingMath.Weights Weights = new();
    readonly RecommenderTuning _tuning = tuning ?? RecommenderTuning.Default;
    readonly TasteVectorTuning _tasteTuning = tasteTuning ?? TasteVectorTuning.Default;
    readonly EaseTuning _easeTuning = easeTuning ?? EaseTuning.Default;
    record CachedStat((long Ticks, long Length) Stamp, long Value);
    CachedStat? _maxPopularity;
    CachedStat? _activeCount;
    record CachedTagTables(
        long VocabVersion, long ActiveCount, double StoryBoost, double FormatBoost, double AncestorDecay,
        bool AncestorIncludesSelf, Dictionary<int, TagInfo> Vocab, TagMath.TagScoreLookup Lookup, TagMath.TagTree Tree);
    CachedTagTables? _cachedTagTables;
    readonly IdleStamp _tagTablesUsed = new();
    internal bool HasCachedTagTables => Volatile.Read(ref _cachedTagTables) is not null;
    public bool ReleaseIdleTagTables(TimeSpan idleFor) {
        if (Volatile.Read(ref _cachedTagTables) is null || (idleFor > TimeSpan.Zero && _tagTablesUsed.Idle < idleFor)) return false;
        return Interlocked.Exchange(ref _cachedTagTables, null) is not null;
    }

    (Dictionary<int, TagInfo> Vocab, TagMath.TagScoreLookup Lookup, TagMath.TagTree Tree) GetOrBuildTagTables(SqliteConnection conn, long activeCount) {
        _tagTablesUsed.Touch();
        var vocabVersion = store.VocabVersion;
        if (Volatile.Read(ref _cachedTagTables) is { } cached && cached.VocabVersion == vocabVersion
            && cached.ActiveCount == activeCount
            && cached.StoryBoost == _tuning.TagStoryCategoryBoost
            && cached.FormatBoost == _tuning.TagFormatCategoryBoost
            && cached.AncestorDecay == _tuning.TagAncestorDecay
            && cached.AncestorIncludesSelf == _tuning.TagAncestorIncludesSelf)
            return (cached.Vocab, cached.Lookup, cached.Tree);
        vocabVersion = store.VocabVersion;
        var vocab = store.GetVocab();
        if (vocab.Count == 0) vocab = ReadVocabFromConn(conn);
        var lookup = TagMath.TagScoreLookup.Build(vocab, activeCount, _tuning.TagStoryCategoryBoost, _tuning.TagFormatCategoryBoost);
        var tree = TagMath.TagTree.Build(vocab, _tuning.TagAncestorDecay, _tuning.TagAncestorIncludesSelf, activeCount);
        if (vocab.Count > 0)
            Volatile.Write(ref _cachedTagTables, new CachedTagTables(
                vocabVersion, activeCount, _tuning.TagStoryCategoryBoost, _tuning.TagFormatCategoryBoost,
                _tuning.TagAncestorDecay, _tuning.TagAncestorIncludesSelf, vocab, lookup, tree));
        return (vocab, lookup, tree);
    }

    internal Action? AfterSetupAttachForTest { get; set; }
    (long Ticks, long Length) CurrentDumpStamp() {
        var info = new FileInfo(dumpOptions.DatabasePath);
        return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0L, 0L);
    }

    void DropStatsIfDumpChanged() {
        var stamp = CurrentDumpStamp();
        if (Volatile.Read(ref _maxPopularity) is { } maxPop && maxPop.Stamp != stamp) Volatile.Write(ref _maxPopularity, null);
        if (Volatile.Read(ref _activeCount) is { } active && active.Stamp != stamp) Volatile.Write(ref _activeCount, null);
    }

    public virtual bool IsReady() => options.Enabled && store.Count() >= 1000;
    public virtual void PrefetchCaches(
        bool coGraph = true, bool coRead = true, bool ease = true, bool common = false,
        bool? feel = null, int seedCount = 0, CancellationToken ct = default) {
        if (cache is null) return;
        store.EnsureSchema();
        DropStatsIfDumpChanged();
        Observe(cache.GetAsync(ct));
        StartSideLoads(coGraph, graphTuning.Weight, coRead, ease, seedCount, common, feel, ct);
    }

    bool StartSideLoads(
        bool coGraph, double graphCoefficient, bool coRead, bool ease, int seedCount,
        bool common, bool? feel, CancellationToken ct) {
        if (coGraph && graphCoefficient > 0) Observe(graphCache.GetAsync(ct));
        if (coRead && coReadTuning.Weight > 0) Observe(coReadCache.GetAsync(ct));
        var easeLive = ease && easeCache is not null && _easeTuning.Weight > 0 && seedCount >= _easeTuning.MinSeeds;
        if (easeLive) Observe(easeCache!.GetAsync(ct));
        if (common && _tuning.CommonWeight > 0 && pageFrequency is null)
            if ((feel ?? _tuning.UseFeelVectors) && feelPageShare is not null && File.Exists(feelPageShare.Cache.DatabasePath))
                Observe(feelPageShare.Cache.GetAsync(ct));
            else if (pageShareCache is not null) Observe(pageShareCache.GetAsync(ct));
        return easeLive;
    }

    public virtual bool SupportsCompactPool => cache is not null;
    public virtual string? IndexStamp => cache.Stamp;
    public virtual long IndexGeneration => cache?.Generation ?? 0;
    public virtual int VoteGraphGeneration => graphCache.Generation;
    public virtual async Task<IReadOnlyDictionary<long, int>> FranchisesAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) {
        if (ids.Count == 0) return new Dictionary<long, int>();
        var index = await cache.GetAsync(ct);
        if (index is null || index.Count == 0) return new Dictionary<long, int>();
        var map = new Dictionary<long, int>(ids.Count);
        foreach (var id in ids) {
            if (!index.TryGetRow(id, out var row)) continue;
            var franchise = index.FranchiseAt(row);
            if (franchise != VectorIndex.Unknown) map[id] = franchise;
        }
        return map;
    }

    public virtual async Task<IReadOnlyList<long>> FranchiseMembersAsync(long id, int max, CancellationToken ct = default) {
        if (max <= 0) return [];
        var index = await cache.GetAsync(ct);
        if (index is null || index.Count == 0 || !index.TryGetRow(id, out var row)) return [];
        var franchise = index.FranchiseAt(row);
        if (franchise == VectorIndex.Unknown) return [];
        List<long> members = [];
        for (var i = 0; i < index.Count && members.Count < max; i++)
            if (index.FranchiseAt(i) == franchise) members.Add(index.IdAt(i));
        return members;
    }

    internal record SeedQuery(sbyte[] Packed, float Scale, string? SeedTitle, bool IsCentroid, long? SeedId = null);
    readonly record struct Candidate(
        int Row, double Score, int BestSeedQuery, double Distinctiveness, bool AuthorMatch,
        bool CoRecommended, bool CoRead, bool TasteMatch, bool Avoided = false);
    Task<long> GetMaxPopularityAsync(SqliteConnection conn, string browseTable, (long Ticks, long Length) dumpStamp, CancellationToken ct) =>
        GetCachedStatAsync(conn, () => Volatile.Read(ref _maxPopularity), v => Volatile.Write(ref _maxPopularity, v),
            $"SELECT MAX(popularity_global_current) FROM dump.{browseTable}", dumpStamp, ct);

    Task<long> GetActiveCountAsync(SqliteConnection conn, string browseTable, (long Ticks, long Length) dumpStamp, CancellationToken ct) =>
        GetCachedStatAsync(conn, () => Volatile.Read(ref _activeCount), v => Volatile.Write(ref _activeCount, v),
            $"SELECT COUNT(*) FROM dump.{browseTable} WHERE state = 'active'", dumpStamp, ct);

    async Task<long> GetCachedStatAsync(
        SqliteConnection conn, Func<CachedStat?> get, Action<CachedStat> set, string sql, (long Ticks, long Length) dumpStamp, CancellationToken ct) {
        if (dumpStamp != default && get() is { } cached && cached.Stamp == dumpStamp && cached.Value > 0) return cached.Value;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;
        var value = await cmd.ExecuteScalarAsync(ct) is long l && l > 0 ? l : 300000;
        if (dumpStamp != default && CurrentDumpStamp() == dumpStamp) set(new CachedStat(dumpStamp, value));
        return value;
    }

    public virtual async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, RecommendationFilters? filters = null,
        double obscurity = 0, IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0, EmbeddingMath.Weights? weights = null,
        bool coGraph = true, bool coRead = true, bool taste = true, bool ease = true,
        ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false, bool? feel = null,
        CancellationToken ct = default) {
        var pool = await GetSimilarPoolAsync(
            seedIds, excludeIds, limit, depth: limit, filters, obscurity, seedWeights, avoidWeights, diversity, weights, coGraph,
            coRead, taste, ease, features, graphWeight, demote, common, lanes, stampFranchises: false, feel, ct);
        if (pool.Picks.Count == 0) return [];
        using var conn = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return await MangaBakaLocalStore.HydratePicksAsync(conn, pool.Picks, pool.Seeds, ct);
    }

    public virtual Task<RankedRecommendationPool> GetSimilarPoolAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, int depth,
        RecommendationFilters? filters = null, double obscurity = 0, IReadOnlyDictionary<long, double>? seedWeights = null,
        IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0, EmbeddingMath.Weights? weights = null,
        bool coGraph = true, bool coRead = true, bool taste = true, bool ease = true,
        ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false, bool stampFranchises = true,
        bool? feel = null, CancellationToken ct = default) =>
        GetSimilarPoolCoreAsync(
        seedIds, excludeIds, limit, depth, filters, obscurity, seedWeights, avoidWeights, diversity, weights, coGraph, coRead,
        taste, ease, features, graphWeight, demote, common, lanes, stampFranchises, feel, funnel: null, normAudit: null, ct);
    public Task<RankedRecommendationPool> GetSimilarPoolWithTraceAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, int depth,
        RecommendationFunnelTrace? funnel, RecommendationFilters? filters = null, double obscurity = 0,
        IReadOnlyDictionary<long, double>? seedWeights = null, IReadOnlyDictionary<long, double>? avoidWeights = null,
        double diversity = 0, EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true, bool taste = true,
        bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
        IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false, bool stampFranchises = true,
        bool? feel = null, ChannelNormAudit? normAudit = null, CancellationToken ct = default) =>
        GetSimilarPoolCoreAsync(
        seedIds, excludeIds, limit, depth, filters, obscurity, seedWeights, avoidWeights, diversity, weights, coGraph, coRead,
        taste, ease, features, graphWeight, demote, common, lanes, stampFranchises, feel, funnel, normAudit, ct);
    async Task<RankedRecommendationPool> GetSimilarPoolCoreAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, int depth,
        RecommendationFilters? filters, double obscurity, IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, double>? avoidWeights, double diversity, EmbeddingMath.Weights? weights, bool coGraph,
        bool coRead, bool taste, bool ease, ICollection<EmbeddingMath.CandidateFeatures>? features, double? graphWeight,
        IReadOnlyDictionary<long, double>? demote, bool common, bool lanes, bool stampFranchises, bool? feel,
        RecommendationFunnelTrace? funnel, ChannelNormAudit? normAudit, CancellationToken ct) {
        var targetDepth = Max(depth, limit);
        using var shared = new RankSharedContext();

        var (whole, index, usedFeel) = await RankAsync(
            seedIds, excludeIds, limit, targetDepth, filters, obscurity, seedWeights, avoidWeights, diversity, weights,
            coGraph, coRead, taste, ease, features, graphWeight, demote, common, stampFranchises, feel, null, shared, funnel, normAudit, ct);
        if (!lanes || _tuning.Lanes <= 0 || seedIds.Count < 2 || whole.Picks.Count <= _tuning.LanesFrom
            || index is null || index.Count == 0) {
            if (funnel is not null) funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            return whole;
        }
        var (sides, keyOfRow) = LaneSides(index, seedIds, seedWeights, _tuning, taste && _tasteTuning.Weight > 0, usedFeel);
        var size = Min(_tuning.LanesPage, whole.Picks.Count);
        if (sides.Count == 0 || size <= _tuning.LanesFrom) {
            if (funnel is not null) funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            return whole;
        }
        ShelfLanes.Key? KeyOf(RankedRecommendationPick pick) =>
            index.TryGetRow(pick.SeriesId, out var row) ? keyOfRow(row) : null;
        int RankOf(RankedRecommendationPick pick) =>
            index.TryGetRow(pick.SeriesId, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown;
        var started = Stopwatch.GetTimestamp();
        var page = whole.Picks.Take(size).ToList();
        var onPage = page.Select(p => p.SeriesId).ToHashSet();
        var laneExclude = excludeIds.Concat(seedIds).Distinct().ToList();
        var queues = new List<(List<RankedRecommendationPick> Picks, int Need)>();
        var mergedSeeds = new Dictionary<long, ReasonSeed>(whole.Seeds);
        foreach (var shortfall in ShelfLanes.Shortfalls(page, sides, KeyOf, _tuning.Lanes, _tuning.LanesHeldOnly)) {
            var (lane, _, _) = await RankAsync(
                shortfall.Side.Ids, laneExclude, _tuning.LanesPage, _tuning.LanesPage, filters, obscurity, seedWeights, avoidWeights,
                diversity, weights, coGraph, coRead, taste, ease, null, graphWeight, demote, common, stampFranchises, feel, index, shared, null, null, ct);
            foreach (var (id, seed) in lane.Seeds) mergedSeeds.TryAdd(id, seed);
            var candidates = lane.Picks.Where(p => KeyOf(p) == shortfall.Side.Key && !onPage.Contains(p.SeriesId)).ToList();
            if (candidates.Count > 0) queues.Add((candidates, Min(shortfall.Target - shortfall.Have, candidates.Count)));
        }
        if (queues.Count == 0) {
            if (funnel is not null) funnel.PostLaneTopIds.AddRange(whole.Picks.Take(limit).Select(p => p.SeriesId));
            return whole;
        }
        var limits = _tuning.LanesFame && _tuning.FameCapRatio > 0
            ? ShelfFame.Limits(
        seedIds.Distinct().Select(id => (index.TryGetRow(id, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0)),
        _tuning.FameCapRatio, _tuning.FameCapPseudoSeeds)
            : null;
        var merged = ShelfLanes.Merge(page, sides.Select(s => s.Key).ToHashSet(), queues, KeyOf, RankOf, _tuning.LanesFrom, limits)
            .Select(p => onPage.Contains(p.SeriesId) ? p : p with { LaneFloor = _tuning.LanesFrom })
            .ToList();
        logger.LogInformation(
            "Topped up {Inserted} picks from {Lanes} side taste(s) in {Elapsed:F0}ms",
            merged.Count(p => p.LaneFloor > 0), queues.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        var assembled = ShelfLanes.Assemble(merged, whole.Picks, size, p => p.SeriesId, targetDepth);
        if (funnel is not null) funnel.PostLaneTopIds.AddRange(assembled.Take(limit).Select(p => p.SeriesId));
        return new RankedRecommendationPool(assembled, mergedSeeds);
    }

    class RankSharedContext : IDisposable {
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
        public void ResetDumpState() {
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
        public void Dispose() {
            Conn?.Dispose();
            Conn = null;
        }
    }

    record SeedDumpRow(IReadOnlyList<string> Genres, IReadOnlyList<string> Authors, IReadOnlyList<string> Artists, string? Title);
    static readonly Dictionary<long, float[]> EmptyFloatVectors = [];
    async Task<(RankedRecommendationPool Pool, VectorIndex? Index, bool UsedFeel)> RankAsync(
        IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, int depth,
        RecommendationFilters? filters, double obscurity, IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, double>? avoidWeights, double diversity, EmbeddingMath.Weights? weights, bool coGraph,
        bool coRead, bool taste, bool ease, ICollection<EmbeddingMath.CandidateFeatures>? features, double? graphWeight,
        IReadOnlyDictionary<long, double>? demote, bool common, bool stampFranchises, bool? feel, VectorIndex? pinned,
        RankSharedContext shared, RecommendationFunnelTrace? funnel, ChannelNormAudit? normAudit, CancellationToken ct) {
        filters ??= RecommendationFilters.None;
        var w = weights ?? Weights;
        obscurity = Clamp(obscurity, -1, 1);
        diversity = Clamp(diversity, 0, 1);
        if (pinned is null) {
            store.EnsureSchema();
            DropStatsIfDumpChanged();
        }

        var graphCoefficient = graphWeight ?? graphTuning.Weight;
        var easeLive = StartSideLoads(coGraph, graphCoefficient, coRead, ease, seedIds.Count, common, feel, ct);
        var indexTask = pinned is null ? cache.GetAsync(ct) : null;
        Task? setupTask = null;
        if (indexTask is not null && !indexTask.IsCompleted && shared.Conn is null && File.Exists(store.DbPath) && File.Exists(dumpOptions.DatabasePath))
            setupTask = Task.Run(() => PrepareSharedSetupAsync(shared, seedIds, ct), ct);
        try {
        var index = pinned ?? await indexTask!;
        if (index is null || index.Count == 0) {
            logger.LogInformation("Semantic reco skipped — the vector index isn't built yet");
            return (RankedRecommendationPool.Empty, index, false);
        }
        var plan = index.Plan(filters);
        if (plan.Impossible) return (RankedRecommendationPool.Empty, index, false);
        Dictionary<long, float[]> textSeedVectors;
        Dictionary<long, float[]> seedVectors;
        var useFeel = false;
        var wantFeel = (feel ?? _tuning.UseFeelVectors) && index.Feel is not null;
        if (wantFeel && index.FeelCoversEveryRow) {
            var feelSeedVectors = ReadFeelVectors(index, seedIds);

            var allSeedsHaveFeel = feelSeedVectors.Count > 0 && seedIds.All(feelSeedVectors.ContainsKey);
            if (allSeedsHaveFeel
                && FeelCoversSeeds(feelSeedVectors.Keys, feelSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare)) {
                useFeel = true;
                seedVectors = feelSeedVectors;
                textSeedVectors = EmptyFloatVectors;
            } else {
                textSeedVectors = GetSeedVectorsCached(shared, seedIds);
                seedVectors = textSeedVectors;
                if (FeelCoversSeeds(feelSeedVectors.Keys, textSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare)) {
                    useFeel = true;
                    seedVectors = feelSeedVectors;
                }
            }
        } else {
            textSeedVectors = GetSeedVectorsCached(shared, seedIds);
            seedVectors = textSeedVectors;
            if (wantFeel) {
                var feelSeedVectors = ReadFeelVectors(index, seedIds);
                if (FeelCoversSeeds(feelSeedVectors.Keys, textSeedVectors.Keys, seedWeights, _tuning.FeelMinSeedShare)) {
                    useFeel = true;
                    seedVectors = feelSeedVectors;
                }
            }
        }
        if (seedVectors.Count == 0) {
            logger.LogInformation("Semantic reco skipped — no vectors for the seeds yet");
            return (RankedRecommendationPool.Empty, index, false);
        }
        using var graphScores = coGraph && graphCoefficient > 0
            ? await BuildChannelScoresAsync(graphCache.GetAsync(ct), g => RecoGraphScorer.ScorePaged(g, seedIds, seedWeights, graphTuning), g => g.IdAt, index)
            : GraphChannelScores.Empty;
        using var coReadScores = coRead && coReadTuning.Weight > 0
            ? await BuildChannelScoresAsync(coReadCache.GetAsync(ct), g => CoReadScorer.ScorePaged(g, seedIds, seedWeights, coReadTuning), g => g.IdAt, index)
            : GraphChannelScores.Empty;

        if (graphScores.HasScores) w = w with { Graph = graphCoefficient };
        if (coReadScores.HasScores) w = w with { CoRead = coReadTuning.Weight };
        using var easeScores = easeLive
            ? await BuildEaseChannelScoresAsync(easeCache!.GetAsync(ct), t => EaseScorer.ScorePaged(t, seedIds, seedWeights, _easeTuning), index)
            : EaseChannelScores.Empty;
        if (easeScores.HasScores) w = w with { Ease = _easeTuning.Weight };
        if (setupTask is not null) {
            try { await setupTask; } catch (SqliteException) when (!ct.IsCancellationRequested) { shared.ResetDumpState(); }
            setupTask = null;
        }
        if (shared.Conn is not null && index.DumpStamp != default && shared.DumpStamp != index.DumpStamp) shared.ResetDumpState();
        if (shared.Conn is null) OpenSharedConnection(shared);
        var conn = shared.Conn!;
        var browseTable = shared.BrowseTable!;

        await EnsureSeedDumpRowsAsync(conn, browseTable, shared, seedIds, index, ct);
        var (genreWeightById, authorIds) = BuildProfileFromIndexAndCache(index, shared.SeedDumpRows!, seedIds, seedWeights, _tuning.CreditsIncludeArtists);

        var genreNorm = Sqrt(genreWeightById.Values.Sum(w => w * w));

        if (shared.TagLookup is null) {
            shared.ActiveCount = await GetActiveCountAsync(conn, browseTable, shared.DumpStamp, ct);
            (shared.Vocab, shared.TagLookup, shared.TagTree) = GetOrBuildTagTables(conn, shared.ActiveCount);
        }
        var vocab = shared.Vocab!;
        var tagLookup = shared.TagLookup!;
        var tagTree = shared.TagTree!;
        var seedTagBlobs = GetSeedTagBlobsCached(conn, shared, seedIds, index);
        var tagProfile = TagMath.BuildProfile(
            [.. seedTagBlobs.Select(kv => (kv.Value, seedWeights?.GetValueOrDefault(kv.Key, 1.0) ?? 1.0))], tagLookup.Idf,
            _tuning.TagProfileSharpening, tagLookup.Category, _tuning.TagConsensusPower, tagTree);
        var preparedTagProfile = tagLookup.Prepare(tagProfile);
        var seedTitles = GetTitlesFromCache(shared.SeedDumpRows!, seedVectors.Keys);
        var queries = BuildQueries(seedVectors, seedWeights, seedTitles, _tuning);
        if (queries.Count == 0) return (RankedRecommendationPool.Empty, index, useFeel);

        var tasteLive = taste && index.Taste is not null && _tasteTuning.Weight > 0;
        if (tasteLive) w = w with { Taste = _tasteTuning.Weight };
        var exclude = new HashSet<long>(seedIds.Concat(excludeIds));
        exclude.UnionWith(await GetDuplicateIdsCachedAsync(conn, browseTable, shared, seedTitles, exclude, ct));

        var maxPopularity = obscurity != 0 || features is not null || _tuning.AvoidNeutralize == AvoidNeutralize.PopResidual
            ? await GetMaxPopularityAsync(conn, browseTable, shared.DumpStamp, ct)
            : 1;
        var logMaxPopularity = Log(Max(2, maxPopularity));

        var (tasteQueries, tasteClusterShares) = tasteLive
            ? BuildTasteQueries(index, seedIds, seedWeights, _tasteTuning)
            : (new List<SeedQuery>(), (double[]?)null);
        List<SeedQuery> avoidQueries;
        double[] avoidStrengths;
        bool[] avoidTextOnly;
        if (shared.AvoidQueryCache is { } cachedAvoid && cachedAvoid.UseFeel == useFeel)
            (avoidQueries, avoidStrengths, avoidTextOnly) = (cachedAvoid.Queries, cachedAvoid.Strengths, cachedAvoid.TextOnly);
        else {
            (avoidQueries, avoidStrengths, avoidTextOnly) = BuildAvoidQueries(store, index, avoidWeights, _tuning, useFeel);
            shared.AvoidQueryCache = (useFeel, avoidQueries, avoidStrengths, avoidTextOnly);
        }
        var bridge = useFeel
            ? BuildFeelBridge(index, queries, seedVectors.Keys, textSeedVectors, seedWeights, avoidQueries, avoidTextOnly, store)
            : null;
        if (avoidWeights is { Count: > 0 } && avoidQueries.Count < avoidWeights.Count)
            logger.LogDebug(
                "Avoid channel dropped {Count} of {Total} avoided titles with no vector or past the query cap",
                avoidWeights.Count - avoidQueries.Count, avoidWeights.Count);

        var avoidTagProfile = TagMath.Profile.Empty;
        if (avoidWeights is { Count: > 0 }) {
            shared.AvoidTagBlobs ??= ReadTagBlobsWithIndex(conn, avoidWeights.Keys.ToList(), index);
            avoidTagProfile = TagMath.BuildContrastiveProfile(
        tagProfile,
        [.. shared.AvoidTagBlobs.Select(kv => (kv.Value, Clamp(avoidWeights.GetValueOrDefault(kv.Key, 1.0), 0, 1)))],
        tagLookup.Idf, _tuning.AvoidTagMinSupport, _tuning.AvoidTagMargin, tagLookup.Category, tagTree);
        }
        var preparedAvoidTagProfile = tagLookup.Prepare(avoidTagProfile);
        var started = Stopwatch.GetTimestamp();
        var feelLayer = useFeel ? index.Feel : null;
        var needQueryScales = _tuning.QueryAttribution != QueryAttribution.RawCosine;
        var needAvoidScales = avoidQueries.Count > 0 && _tuning.AvoidNeutralize == AvoidNeutralize.Standardized;
        var poolPerQuery = Clamp(limit * 4, 200, 2000);
        using var scan = ScanAndPool(
            index, plan, queries, tasteQueries, tasteClusterShares, _tasteTuning.ClusterTemp,
            avoidQueries, exclude, feelLayer, bridge, poolPerQuery, needQueryScales, needAvoidScales, ct);
        var pooled = scan.Pooled;
        var scales = scan.Scales;
        var inPoolBits = scan.InPoolBits;
        var wideQueries = scan.WideQueries;

        var injected = InjectGraphCandidates(index, scan.KeptBits, inPoolBits, graphScores, graphTuning);
        if (normAudit is not null)
            AuditGraphNorm(
                normAudit.Graph, index, exclude, scan.KeptBits, inPoolBits, graphScores,
                graphTuning.MinInjectedScore, graphTuning.MaxInjected, injected);
        MarkBits(inPoolBits, injected);
        var coReadInjected = InjectCoReadCandidates(index, scan.KeptBits, inPoolBits, coReadScores, coReadTuning);
        if (normAudit is not null)
            AuditGraphNorm(
                normAudit.CoRead, index, exclude, scan.KeptBits, inPoolBits, coReadScores,
                coReadTuning.MinInjectedScore, coReadTuning.MaxInjected, coReadInjected);
        MarkBits(inPoolBits, coReadInjected);

        var tasteInjected = InjectTasteCandidates(scan.KeptBits, queries.Count > 0, inPoolBits, scan.TasteByRow, _tasteTuning);
        MarkBits(inPoolBits, tasteInjected);
        var easeInjected = InjectEaseCandidates(index, scan.KeptBits, inPoolBits, easeScores, _easeTuning);
        if (normAudit is not null)
            AuditEaseNorm(
                normAudit.Ease, index, exclude, scan.KeptBits, inPoolBits, easeScores,
                _easeTuning.MinInjectedScore, _easeTuning.MaxInjected, easeInjected);

        var crowdInjected = _tuning.CrowdBypassesCosineFloor
            ? new HashSet<int>(injected.Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected))
            : [];
        var poolRows = pooled.Concat(injected).Concat(coReadInjected).Concat(tasteInjected).Concat(easeInjected).ToList();
        if (funnel is not null) foreach (var row in poolRows) funnel.RetrievedIds.Add(index.IdAt(row));

        var avoidTuning = useFeel ? _tuning with { AvoidFloor = _tuning.FeelAvoidFloor } : _tuning;
        var hasAvoid = avoidQueries.Count > 0 && poolRows.Count > 0;
        using var rawAvoid = hasAvoid ? PagedScoreBuffer.RentDense(poolRows.Count) : PagedScoreBuffer.Empty;
        using var stdAvoid = hasAvoid && scan.AvoidScales is not null ? PagedScoreBuffer.RentDense(poolRows.Count) : PagedScoreBuffer.Empty;
        double[]? popResidualAvoid = null;
        if (hasAvoid) {
            var avoidPass = new PoolAvoidPass(
                index, poolRows, avoidQueries, feelLayer, bridge, avoidStrengths, avoidTuning.AvoidFloor,
                scan.AvoidScales, _tuning, rawAvoid, stdAvoid);
            if (poolRows.Count >= PoolParallelThreshold) {
                var blockCount = (poolRows.Count + 63) >> 6;
                var parallelOpts = new ParallelOptions { CancellationToken = ct };
                Parallel.For(0, blockCount, parallelOpts, b => {
                    var start = b << 6;
                    avoidPass.Run(start, Min(start + 64, poolRows.Count));
                });
            } else avoidPass.Run(0, poolRows.Count);
            if (_tuning.AvoidNeutralize == AvoidNeutralize.PopResidual) {
                using var scaledRanks = PagedScoreBuffer.RentDense(poolRows.Count);
                for (var i = 0; i < poolRows.Count; i++) {
                    var stored = index.PopularityAt(poolRows[i]);
                    var popRank = stored == VectorIndex.Unknown ? maxPopularity : Max(1, stored);
                    scaledRanks[i] = Clamp(Log(popRank) / logMaxPopularity, 0, 1);
                }
                popResidualAvoid = PopResidualAvoid(rawAvoid, scaledRanks, avoidTuning);
            }
        }
        var tasteMissing = tasteLive && tasteQueries.Count > 0 && _tasteTuning.MissingShare > 0
            ? (float)(_tasteTuning.MissingShare * MeanOfBest(scan.TasteByRow, poolRows, 40))
            : 0f;
        var pageShare = common && _tuning.CommonWeight > 0 ? pageFrequency ?? await PageShareTableAsync(useFeel, ct) : null;
        var scored = new List<Candidate>(poolRows.Count);
        var floored = 0;

        var tagAvoidRows = 0;
        var scoreRowDim = wideQueries?.Dim ?? 0;
        var scorer = new PoolRowScorer {
            Index = index, PoolRows = poolRows, Queries = queries, WideQueries = wideQueries, Scales = scales,
            StandardizedAttribution = scales is not null && _tuning.QueryAttribution == QueryAttribution.Standardized,
            FeelLayer = feelLayer, Bridge = bridge, GraphScores = graphScores, CoReadScores = coReadScores,
            EaseScores = easeScores, TasteByRow = scan.TasteByRow, TasteMissing = tasteMissing, CrowdInjected = crowdInjected,
            CosineFloor = _tuning.CosineFloor, GenreWeightById = genreWeightById,
            GenreProfileNorm = _tuning.GenreChannelIsRawSum ? 0 : genreNorm, AuthorIds = authorIds,
            CreditsIncludeArtists = _tuning.CreditsIncludeArtists, MaxPopularity = maxPopularity,
            LogMaxPopularity = logMaxPopularity, Obscurity = obscurity, TagProfile = preparedTagProfile,
            AvoidTagProfile = preparedAvoidTagProfile, TagLookup = tagLookup, TagTree = tagTree,
            TagCandidateNormPower = _tuning.TagCandidateNormPower, HasAvoid = hasAvoid, AvoidNeutralize = _tuning.AvoidNeutralize,
            RawAvoid = rawAvoid, StdAvoid = stdAvoid, PopResidualAvoid = popResidualAvoid, AvoidTuning = avoidTuning,
            Tuning = _tuning, Weights = w, Demote = demote, PageShare = pageShare, CommonWeight = _tuning.CommonWeight,
            CommonPower = _tuning.CommonPower};
        EmbeddingMath.CandidateFeatures ToFeatures(PoolRowScore r, int poolIndex) => new(
            r.SeriesId, r.BestCosine, r.GenreSum, r.TagScore, r.Candidate.AuthorMatch ? 1 : 0,
            index.RatingAt(r.Candidate.Row) / 100.0, r.GraphScore, r.CoReadScore, r.TasteScore,
            Max(0, r.Candidate.Distinctiveness), r.ScaledRank, r.AvoidScore, r.TagAvoid, r.EaseScore,
            RouteOf(poolIndex, pooled.Count, injected.Count, coReadInjected.Count, tasteInjected.Count),
            r.StoredRank == VectorIndex.Unknown ? 0 : r.StoredRank, r.Candidate.Score);

        if (poolRows.Count >= PoolParallelThreshold) {
            var chunkCount = (poolRows.Count + TextSummaryChunkMask) >> TextSummaryChunkShift;
            var candidateChunks = new Candidate[chunkCount][];
            var featureChunks = features is null ? null : new EmbeddingMath.CandidateFeatures[chunkCount][];
            for (var c = 0; c < chunkCount; c++) {
                var len = Min(TextSummaryChunkSize, poolRows.Count - (c << TextSummaryChunkShift));
                candidateChunks[c] = new Candidate[len];
                if (featureChunks is not null) featureChunks[c] = new EmbeddingMath.CandidateFeatures[len];
            }
            var blockCount = (poolRows.Count + 63) >> 6;
            var keptPoolBits = new ulong[blockCount];
            Parallel.For(0, blockCount, new ParallelOptions { CancellationToken = ct }, b => {
                var start = b << 6;
                var end = Min(start + 64, poolRows.Count);
                Span<sbyte> vec = index.Dimensions <= 1024 ? stackalloc sbyte[index.Dimensions] : new sbyte[index.Dimensions];
                Span<short> rowWide = scoreRowDim > 0 ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim]) : default;
                Span<float> rowCos = queries.Count <= 64 ? stackalloc float[queries.Count] : new float[queries.Count];
                ulong keptWord = 0;
                int localFloored = 0, localTagAvoid = 0;
                for (var poolIndex = start; poolIndex < end; poolIndex++) {
                    if (!scorer.TryScore(poolIndex, vec, rowWide, rowCos, out var result)) {
                        if (result.CrowdFloored) localFloored++;
                        continue;
                    }
                    if (result.TagAvoid > 0) localTagAvoid++;
                    var chunk = poolIndex >> TextSummaryChunkShift;
                    var offset = poolIndex & TextSummaryChunkMask;
                    candidateChunks[chunk][offset] = result.Candidate;
                    if (featureChunks is not null) featureChunks[chunk][offset] = ToFeatures(result, poolIndex);
                    keptWord |= 1UL << (poolIndex - start);
                }
                keptPoolBits[b] = keptWord;
                if (localFloored > 0) Interlocked.Add(ref floored, localFloored);
                if (localTagAvoid > 0) Interlocked.Add(ref tagAvoidRows, localTagAvoid);
            });
            for (var b = 0; b < blockCount; b++) {
                var word = keptPoolBits[b];
                var baseIdx = b << 6;
                while (word != 0) {
                    var bit = BitOperations.TrailingZeroCount(word);
                    word &= word - 1;
                    var poolIndex = baseIdx + bit;
                    var chunk = poolIndex >> TextSummaryChunkShift;
                    var offset = poolIndex & TextSummaryChunkMask;
                    scored.Add(candidateChunks[chunk][offset]);
                    if (featureChunks is not null) features!.Add(featureChunks[chunk][offset]);
                }
            }
        } else {
            var seqCosines = new float[queries.Count];
            Span<sbyte> seqRowVec = index.Dimensions <= 1024 ? stackalloc sbyte[index.Dimensions] : new sbyte[index.Dimensions];
            Span<short> seqRowWide = scoreRowDim > 0 ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim]) : default;
            for (var poolIndex = 0; poolIndex < poolRows.Count; poolIndex++) {
                if (!scorer.TryScore(poolIndex, seqRowVec, seqRowWide, seqCosines, out var result)) {
                    if (result.CrowdFloored) floored++;
                    continue;
                }
                if (result.TagAvoid > 0) tagAvoidRows++;
                features?.Add(ToFeatures(result, poolIndex));
                scored.Add(result.Candidate);
            }
        }
        if (funnel is not null) foreach (var cand in scored) funnel.ScoredIds.Add(index.IdAt(cand.Row));
        var winners = SelectWinners(index, scored, limit, depth, diversity, seedIds, seedWeights, _tuning, useFeel, funnel);

        var calibrationCount = Min(limit, winners.Count);
        var cutoff = AttributionCutoff([.. winners.Take(calibrationCount).Select(c => c.Distinctiveness)], _tuning);
        var feelQueriesByRow = new Dictionary<int, List<int>>(winners.Count);
        var rowCosines = new float[queries.Count];
        Span<sbyte> scoreRowVec = index.Dimensions <= 1024 ? stackalloc sbyte[index.Dimensions] : new sbyte[index.Dimensions];
        Span<short> scoreRowWide = scoreRowDim > 0 ? (scoreRowDim <= 1024 ? stackalloc short[scoreRowDim] : new short[scoreRowDim]) : default;
        foreach (var winner in winners) {
            if (winner.BestSeedQuery < 0 || winner.Distinctiveness <= cutoff || queries[winner.BestSeedQuery].SeedTitle is null) {
                feelQueriesByRow[winner.Row] = [];
                continue;
            }
            ComputeRowTextCosines(index, winner.Row, queries, wideQueries, feelLayer, bridge, scoreRowVec, scoreRowWide, rowCosines);
            feelQueriesByRow[winner.Row] = FeelQueries(rowCosines, scales, queries, winner.BestSeedQuery, winner.Distinctiveness, cutoff);
        }
        var (coReadSeedByRow, coReadSeedsByRow) = coReadScores.HasScores && winners.Any(c => c.CoRead)
            ? CoReadSeedsFor(index, coReadScores.Graph!, winners.Where(c => c.CoRead).ToList(), seedIds, seedWeights)
            : (new Dictionary<int, long>(), new Dictionary<int, List<long>>());

        foreach (var (row, seeds) in coReadSeedsByRow)
            if (seeds.Count == 0) coReadSeedByRow.Remove(row);
        if (easeScores.HasScores)
            winners = AttributeEase(index, winners, easeScores, coReadSeedByRow, coReadSeedsByRow, seedIds, seedWeights);
        var pool = await BuildCompactPoolAsync(
            conn, index, winners, queries, genreWeightById, preparedTagProfile, vocab, tagLookup, tagTree,
            cutoff, coReadSeedByRow, feelQueriesByRow, coReadSeedsByRow, stampFranchises, ct);
        logger.LogInformation(
            "Semantic reco returned {Count} of {Considered} scored candidates from {Queries} seed " + "quer(y/ies) in {Elapsed:F0}ms ({Injected} co-recommended and {CoReadInjected} co-read " + "candidates joined the pool, {Floored} crowd-backed rows dropped by the cosine floor, " + "{Penalized} rows penalized by the avoid channel, {TagAvoided} carrying a contrastive " + "avoided tag)",
            pool.Picks.Count, scored.Count, queries.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds, injected.Count,
            coReadInjected.Count, floored, scored.Count(c => c.Avoided), tagAvoidRows);
        return (pool, index, useFeel);
        } finally { if (setupTask is not null) try { await setupTask; } catch { } }
    }

    void OpenSharedConnection(RankSharedContext shared) {
        var before = CurrentDumpStamp();
        SqliteKeeper.For(store.DbPath).Attach();
        var opened = new SqliteConnection($"Data Source={store.DbPath};Mode=ReadOnly;Pooling=False");
        try {
            opened.Open();
            using var attach = opened.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $dump AS dump";
            attach.Parameters.AddWithValue("$dump", dumpOptions.DatabasePath);
            attach.ExecuteNonQuery();
            var after = CurrentDumpStamp();
            shared.BrowseTable = MangaBakaDumpService.BrowseSource(opened, "dump");
            shared.DumpStamp = before == after ? before : default;
            shared.Conn = opened;
        } catch {
            opened.Dispose();
            throw;
        }
    }

    async Task PrepareSharedSetupAsync(RankSharedContext shared, IReadOnlyCollection<long> seedIds, CancellationToken ct) {
        OpenSharedConnection(shared);
        AfterSetupAttachForTest?.Invoke();
        var conn = shared.Conn!;
        var browseTable = shared.BrowseTable!;
        await EnsureSeedDumpRowsAsync(conn, browseTable, shared, seedIds, index: null, ct);
        var seedTitles = GetTitlesFromCache(shared.SeedDumpRows!, seedIds);
        if (seedTitles.Count > 0) _ = await GetDuplicateIdsCachedAsync(conn, browseTable, shared, seedTitles, EmptyLongSet, ct);
        shared.ActiveCount = await GetActiveCountAsync(conn, browseTable, shared.DumpStamp, ct);
        (shared.Vocab, shared.TagLookup, shared.TagTree) = GetOrBuildTagTables(conn, shared.ActiveCount);
        _ = GetSeedTagBlobsCached(conn, shared, seedIds, index: null);
    }

    static readonly HashSet<long> EmptyLongSet = [];
    static int RouteOf(int poolIndex, int pooled, int graph, int coRead, int taste) =>
        poolIndex < pooled ? 0
        : poolIndex < pooled + graph ? 1
        : poolIndex < pooled + graph + coRead ? 2 : poolIndex < pooled + graph + coRead + taste ? 3 : 4;
    static double GenreScore(ReadOnlySpan<int> candidateGenres, Dictionary<int, double> profile, double profileNorm) {
        if (candidateGenres.Length == 0) return 0;
        var dot = 0.0;
        foreach (var g in candidateGenres) dot += profile.GetValueOrDefault(g);
        if (dot <= 0) return 0;

        return profileNorm <= 0 ? dot : dot / (profileNorm * Sqrt(candidateGenres.Length));
    }

    static List<SeedQuery> BuildQueries(
        IReadOnlyDictionary<long, float[]> seedVectors, IReadOnlyDictionary<long, double>? seedWeights,
        IReadOnlyDictionary<long, string> seedTitles, RecommenderTuning tuning) {
        var queries = new List<SeedQuery>(tuning.MaxSeedQueries + 1);
        var weighted = seedVectors.Select(kv => (kv.Value, Weight: seedWeights?.GetValueOrDefault(kv.Key, 1.0) ?? 1.0)).ToList();
        if (EmbeddingMath.WeightedMean(weighted) is { } centroid) {
            queries.Add(Pack(centroid, null, null, isCentroid: true));
            if (seedVectors.Count == 1) return queries;
        }
        foreach (var id in PickRepresentativeSeeds(seedVectors, seedWeights, tuning))
            queries.Add(Pack(seedVectors[id], seedTitles.GetValueOrDefault(id), id));
        return queries;
        static SeedQuery Pack(float[] vector, string? title, long? id, bool isCentroid = false) =>
            new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, title, isCentroid, id);
    }

    internal static List<long> PickRepresentativeSeeds(IReadOnlyDictionary<long, float[]> seedVectors, IReadOnlyDictionary<long, double>? seedWeights, RecommenderTuning tuning) {
        var ids = seedVectors.Keys.OrderByDescending(id => seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0).ThenBy(id => id)
            .ToList();
        if (ids.Count <= tuning.MaxSeedQueries) return ids;
        double Weight(long id) => Max(0.01, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
        return tuning.SeedSelection switch {
            SeedSelection.Weight => ids.Take(tuning.MaxSeedQueries).ToList(),
            SeedSelection.Medoid => PickMedoids(seedVectors, ids, Weight, tuning.MaxSeedQueries),
            SeedSelection.WeightedFarthest => PickFarthest(seedVectors, ids, Weight, tuning.MaxSeedQueries),
            _ => PickFarthest(seedVectors, ids, _ => 1.0, tuning.MaxSeedQueries),
        };
    }

    static List<long> PickFarthest(IReadOnlyDictionary<long, float[]> seedVectors, List<long> ids, Func<long, double> weight, int take) {
        var picked = new List<long> { ids[0] };
        var remaining = ids.Skip(1).ToList();
        var maxSimilarity = remaining.Select(id => (double)EmbeddingMath.Cosine(seedVectors[id], seedVectors[picked[0]])).ToList();
        while (picked.Count < take && remaining.Count > 0) {
            var best = 0;
            var bestScore = double.NegativeInfinity;
            for (var i = 0; i < remaining.Count; i++) {
                var score = (1.0 - maxSimilarity[i]) * weight(remaining[i]);
                if (score > bestScore) {
                    bestScore = score;
                    best = i;
                }
            }
            var chosen = remaining[best];
            picked.Add(chosen);
            remaining.RemoveAt(best);
            maxSimilarity.RemoveAt(best);
            for (var i = 0; i < remaining.Count; i++)
                maxSimilarity[i] = Max(maxSimilarity[i], EmbeddingMath.Cosine(seedVectors[remaining[i]], seedVectors[chosen]));
        }
        return picked;
    }

    static List<long> PickMedoids(IReadOnlyDictionary<long, float[]> seedVectors, List<long> ids, Func<long, double> weight, int take) {
        const int Iterations = 10;
        var centres = PickFarthest(seedVectors, ids, _ => 1.0, take).Select(id => (float[])seedVectors[id].Clone()).ToList();
        var assignment = new int[ids.Count];
        for (var pass = 0; pass < Iterations; pass++) {
            var moved = false;
            for (var i = 0; i < ids.Count; i++) {
                var best = 0;
                var bestSimilarity = float.NegativeInfinity;
                for (var c = 0; c < centres.Count; c++) {
                    var similarity = EmbeddingMath.Cosine(seedVectors[ids[i]], centres[c]);
                    if (similarity > bestSimilarity) {
                        bestSimilarity = similarity;
                        best = c;
                    }
                }
                if (assignment[i] != best) {
                    assignment[i] = best;
                    moved = true;
                }
            }
            if (pass > 0 && !moved) break;
            for (var c = 0; c < centres.Count; c++) {
                var members = new List<(float[] Vector, double Weight)>();
                for (var i = 0; i < ids.Count; i++)
                    if (assignment[i] == c) members.Add((seedVectors[ids[i]], weight(ids[i])));

                if (EmbeddingMath.WeightedMean(members) is { } mean) centres[c] = mean;
            }
        }
        var picked = new List<long>(take);
        HashSet<long> used = [];
        for (var c = 0; c < centres.Count; c++) {
            var best = -1L;
            var bestSimilarity = float.NegativeInfinity;
            for (var i = 0; i < ids.Count; i++) {
                if (assignment[i] != c || used.Contains(ids[i])) continue;
                var similarity = EmbeddingMath.Cosine(seedVectors[ids[i]], centres[c]);
                if (similarity > bestSimilarity) {
                    bestSimilarity = similarity;
                    best = ids[i];
                }
            }
            if (best >= 0) {
                picked.Add(best);
                used.Add(best);
            }
        }

        foreach (var id in ids) {
            if (picked.Count >= take) break;
            if (used.Add(id)) picked.Add(id);
        }
        return picked;
    }

    const int ScanChunkShift = 13;
    const int ScanChunkRows = 1 << ScanChunkShift;
    const int ScanChunkMask = ScanChunkRows - 1;
    const int PoolParallelThreshold = 512;
    const int TextSummaryChunkShift = 10;
    const int TextSummaryChunkSize = 1 << TextSummaryChunkShift;
    const int TextSummaryChunkMask = TextSummaryChunkSize - 1;
    readonly record struct PoolTextSummary(double BestCosine, double RawBestCosine, double Distinctiveness, int BestSeedQuery);
    static PoolTextSummary SummarizePoolRow(
        VectorIndex index, int row, List<SeedQuery> queries, WidenedQueryMatrix? wideQueries, QueryScale[]? scales,
        bool standardizedAttribution, TasteLayer? feelLayer, FeelBridge? bridge, Span<sbyte> rowVec, Span<short> rowWide,
        Span<float> rowCosines) {
        ComputeRowTextCosines(index, row, queries, wideQueries, feelLayer, bridge, rowVec, rowWide, rowCosines);
        var bestCosine = double.NegativeInfinity;
        var creditQuery = 0;
        var bestCredit = double.NegativeInfinity;
        var centroidCredit = double.NegativeInfinity;
        var bestSeedCredit = double.NegativeInfinity;
        var bestSeedQuery = -1;
        for (var q = 0; q < queries.Count; q++) {
            var cosine = rowCosines[q];
            if (cosine > bestCosine) bestCosine = cosine;
            var credit = Credit(scales, q, cosine);
            if (credit > bestCredit) {
                bestCredit = credit;
                creditQuery = q;
            }
            if (queries[q].IsCentroid) centroidCredit = credit;
            else if (credit > bestSeedCredit) {
                bestSeedCredit = credit;
                bestSeedQuery = q;
            }
        }
        var distinctiveness = bestSeedQuery >= 0 && !double.IsNegativeInfinity(centroidCredit) ? bestSeedCredit - centroidCredit : 0;
        var rawBestCosine = bestCosine;
        if (standardizedAttribution) bestCosine = rowCosines[creditQuery];
        return new PoolTextSummary(bestCosine, rawBestCosine, distinctiveness, bestSeedQuery);
    }

    readonly struct PoolAvoidPass(
        VectorIndex index, List<int> poolRows, List<SeedQuery> avoidQueries, TasteLayer? feelLayer, FeelBridge? bridge,
        double[] avoidStrengths, double avoidFloor, QueryScale[]? avoidScales, RecommenderTuning tuning,
        PagedScoreBuffer rawAvoid, PagedScoreBuffer stdAvoid) {
        public void Run(int start, int end) {
            Span<sbyte> avoidRowVec = stackalloc sbyte[index.Dimensions];
            Span<float> rowAvoid = avoidQueries.Count <= 64 ? stackalloc float[avoidQueries.Count] : new float[avoidQueries.Count];
            for (var i = start; i < end; i++) {
                ComputeRowAvoidCosines(index, poolRows[i], avoidQueries, feelLayer, bridge, avoidRowVec, rowAvoid);
                rawAvoid[i] = AvoidScore(rowAvoid, avoidStrengths, avoidFloor);
                if (avoidScales is not null) stdAvoid[i] = StandardizedAvoid(rowAvoid, avoidStrengths, avoidScales, tuning);
            }
        }
    }

    readonly record struct PoolRowScore(
        Candidate Candidate, long SeriesId, double BestCosine, double GenreSum, double TagScore, double GraphScore,
        double CoReadScore, double EaseScore, float TasteScore, double ScaledRank, int StoredRank, double AvoidScore,
        double TagAvoid, bool CrowdFloored);
    readonly struct PoolRowScorer {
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
        public bool TryScore(int poolIndex, Span<sbyte> rowVec, Span<short> rowWide, Span<float> rowCosines, out PoolRowScore result) {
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

            var tasteScore = TasteByRow.Length > row && !float.IsNegativeInfinity(TasteByRow[row]) ? TasteByRow[row] : 0;
            var tasteImputed = TasteMissing > 0 && !index.HasTasteAt(row);
            if (tasteImputed) tasteScore = TasteMissing;
            if (bestCosine < CosineFloor && !CrowdInjected.Contains(row)) {
                result = new PoolRowScore(
                    default, seriesId, bestCosine, 0, 0, graphScore, coReadScore, easeScore, tasteScore, 0, 0, 0, 0,
                    CrowdFloored: graphScore > 0 || coReadScore > 0);
                return false;
            }
            var genreSum = GenreScore(index.GenresAt(row), GenreWeightById, GenreProfileNorm);
            var authorMatch = false;
            foreach (var a in index.AuthorsAt(row))
                if (AuthorIds.Contains(a)) {
                    authorMatch = true;
                    break;
                }
            if (!authorMatch && CreditsIncludeArtists)
                foreach (var a in index.ArtistsAt(row))
                    if (AuthorIds.Contains(a)) {
                        authorMatch = true;
                        break;
                    }

            var storedRank = index.PopularityAt(row);
            var rank = storedRank == VectorIndex.Unknown ? MaxPopularity : Max(1, storedRank);
            var scaledRank = Clamp(Log(rank) / LogMaxPopularity, 0, 1);
            var percentile = Obscurity == 0 ? 0.5 : scaledRank;
            var tagScore = TagMath.Score(index.TagsAt(row), TagProfile, TagLookup, null, TagCandidateNormPower, TagTree);
            var semanticAvoid = !HasAvoid
                ? 0.0
                : AvoidNeutralize == AvoidNeutralize.Relative
                    ? RelativeAvoid(RawAvoid[poolIndex], rawBestCosine, AvoidTuning)
                    : PopResidualAvoid is not null
                        ? PopResidualAvoid[poolIndex]
                        : StdAvoid.Capacity > 0 ? StdAvoid[poolIndex] : RawAvoid[poolIndex];

            var tagAvoid = AvoidTagProfile.IsEmpty
                ? 0
                : TagMath.Score(index.TagsAt(row), AvoidTagProfile, TagLookup, null, TagCandidateNormPower, TagTree);
            var avoidScore = BlendAvoid(semanticAvoid, tagAvoid, Tuning);
            var score = EmbeddingMath.HybridScore(
                bestCosine, genreSum, tagScore, authorMatch, index.RatingAt(row), Obscurity, percentile, Weights, graphScore,
                coReadScore, Max(0, distinctiveness), tasteScore, avoidScore, easeScore);
            if (Demote is not null && Demote.TryGetValue(seriesId, out var demotion)) score -= demotion;
            if (PageShare is not null) score -= CommonWeight * Pow(PageShare.ShareOf(seriesId), CommonPower);
            if (!double.IsFinite(score)) {
                result = default;
                return false;
            }
            result = new PoolRowScore(
                new Candidate(row, score, bestSeedQuery, distinctiveness, authorMatch, graphScore > 0, coReadScore > 0, tasteScore > 0 && !tasteImputed, avoidScore > 0),
                seriesId, bestCosine, genreSum, tagScore, graphScore, coReadScore, easeScore, tasteScore, scaledRank, storedRank,
                avoidScore, tagAvoid, CrowdFloored: false);
            return true;
        }
    }

    internal class PagedFloats : IDisposable {
        public static readonly PagedFloats Empty = new([], 0);
        readonly float[][] _pages;
        bool _returned;
        PagedFloats(float[][] pages, int length) {
            _pages = pages;
            Length = length;
        }
        public int Length { get; }
        public float this[int row] {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _pages[row >> ScanChunkShift][row & ScanChunkMask];
        }
        public float[] Page(int chunkIndex) => _pages[chunkIndex];
        public static PagedFloats Rent(int rows) {
            if (rows <= 0) return Empty;
            var pageCount = (rows + ScanChunkMask) >> ScanChunkShift;
            var pages = new float[pageCount][];
            var rented = 0;
            try {
                for (; rented < pageCount; rented++) pages[rented] = SohPools.Floats.Rent(ScanChunkRows);
                return new PagedFloats(pages, rows);
            } catch {
                for (var i = 0; i < rented; i++) SohPools.Floats.Return(pages[i]);
                throw;
            }
        }
        public void Dispose() {
            if (_returned || _pages.Length == 0) return;
            _returned = true;
            foreach (var page in _pages) SohPools.Floats.Return(page);
        }
    }

    internal class ScanResult(
        List<int> pooled, QueryScale[]? scales, QueryScale[]? avoidScales, ulong[] keptBits, ulong[] inPoolBits,
        PagedFloats tasteByRow, WidenedQueryMatrix? wideQueries = null) : IDisposable {
        public List<int> Pooled { get; } = pooled;
        public QueryScale[]? Scales { get; } = scales;
        public QueryScale[]? AvoidScales { get; } = avoidScales;
        public ulong[] KeptBits { get; } = keptBits;
        public ulong[] InPoolBits { get; } = inPoolBits;
        public PagedFloats TasteByRow { get; } = tasteByRow;
        internal WidenedQueryMatrix? WideQueries { get; } = wideQueries;
        public void Dispose() {
            TasteByRow.Dispose();
            WideQueries?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsKept(ulong[] keptBits, int row) => (keptBits[row >> 6] & (1UL << (row & 63))) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool TryMarkBit(ulong[] bits, int row) {
        var idx = row >> 6;
        var mask = 1UL << (row & 63);
        if ((bits[idx] & mask) != 0) return false;
        bits[idx] |= mask;
        return true;
    }

    static void MarkBits(ulong[] bits, List<int> rows) {
        for (var i = 0; i < rows.Count; i++) {
            var row = rows[i];
            bits[row >> 6] |= 1UL << (row & 63);
        }
    }

    internal static (IReadOnlyList<ShelfLanes.Side> Sides, Func<int, ShelfLanes.Key?> KeyOfRow) LaneSides(
        VectorIndex index, IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights,
        RecommenderTuning tuning, bool taste, bool useFeel = false) {
        var clusters = taste && index.Taste is not null;
        if (tuning.LanesHybrid && clusters)
            return ShelfLanes.HybridSides(index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides, tuning.LanesClusterMerge, useFeel);
        if (tuning.LanesCluster && clusters)
            return ShelfLanes.ClusterSides(index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides, tuning.LanesClusterMerge);
        return (
            ShelfLanes.Sides(index, seedIds, seedWeights, tuning.LanesMinShare, tuning.LanesMaxSides),
            row => ShelfLanes.KeyOf(index, row));
    }

    async Task<PageFrequency?> PageShareTableAsync(bool useFeel, CancellationToken ct) {
        if (useFeel && feelPageShare is not null && await feelPageShare.Cache.GetAsync(ct) is { } feelTable) return feelTable;
        return pageShareCache is null ? null : await pageShareCache.GetAsync(ct);
    }

    static Dictionary<long, float[]> ReadFeelVectors(VectorIndex index, IReadOnlyCollection<long> ids) {
        var result = new Dictionary<long, float[]>(ids.Count);
        foreach (var id in ids)
            if (index.TryGetRow(id, out var row) && index.FeelVectorAt(row) is { } vec) result[id] = vec;
        return result;
    }

    internal static ScanResult ScanAndPool(
        VectorIndex index, FilterPlan plan, List<SeedQuery> queries, List<SeedQuery> tasteQueries, double[]? tasteClusterShares,
        double tasteClusterTemp, List<SeedQuery> avoidQueries, HashSet<long> exclude, TasteLayer? feel, FeelBridge? bridge,
        int poolPerQuery, bool needQueryScales, bool needAvoidScales, CancellationToken ct) {
        var rowCount = index.Count;
        var queryCount = queries.Count;
        var tasteCount = tasteQueries.Count;
        var avoidScanCount = needAvoidScales ? avoidQueries.Count : 0;
        var keptBits = new ulong[(rowCount + 63) >> 6];
        ulong[]? excludeBits = null;
        if (exclude.Count > 0 && rowCount > 0)
            foreach (var exId in exclude)
                if (index.TryGetRow(exId, out var exRow)) {
                    excludeBits ??= new ulong[(rowCount + 63) >> 6];
                    excludeBits[exRow >> 6] |= 1UL << (exRow & 63);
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
        try {
            tastePages = tasteCount > 0 ? PagedFloats.Rent(rowCount) : PagedFloats.Empty;
            var useMixture = tasteCount > 1 && tasteClusterShares is { Length: > 1 } && tasteClusterTemp > 0;
            var mixtureK = useMixture ? Min(tasteCount, tasteClusterShares!.Length) : 0;
            var mixtureInvTemp = useMixture ? 1.0 / tasteClusterTemp : 0.0;
            var mixtureLogShares = useMixture ? TasteClusters.PrepareLogShares(tasteClusterShares!, mixtureK) : null;
            if (queriesAllMatchDim)
                for (var q = 0; q < queryCount; q++)
                    if (queries[q].Packed.Length != primaryDim) {
                        queriesAllMatchDim = false;
                        break;
                    }
            if (queriesAllMatchDim) wideQueries = WidenedQueryMatrix.RentAndWiden(queries, queryCount, primaryDim);
            if (avoidAllMatchDim)
                for (var q = 0; q < avoidScanCount; q++)
                    if (avoidQueries[q].Packed.Length != primaryDim || bridge?.AvoidTextOnly[q] == true) {
                        avoidAllMatchDim = false;
                        break;
                    }
            if (avoidAllMatchDim) wideAvoid = WidenedQueryMatrix.RentAndWiden(avoidQueries, avoidScanCount, primaryDim);
            if (tasteAllMatchDim) {
                var tasteActiveCount = useMixture ? mixtureK : tasteCount;
                for (var q = 0; q < tasteActiveCount; q++)
                    if (tasteQueries[q].Packed.Length != tasteDim) {
                        tasteAllMatchDim = false;
                        break;
                    }
                if (tasteAllMatchDim) wideTaste = WidenedQueryMatrix.RentAndWiden(tasteQueries, tasteActiveCount, tasteDim);
            }
            for (; rentedCosines < queryCount; rentedCosines++) chunkCosines[rentedCosines] = SohPools.Floats.Rent(ScanChunkRows);
            for (; rentedAvoid < avoidScanCount; rentedAvoid++) chunkAvoid[rentedAvoid] = SohPools.Floats.Rent(ScanChunkRows);
            var take = Min(poolPerQuery, rowCount);
            var heaps = new TopRowHeap<float>[queryCount];
            for (var q = 0; q < queryCount; q++) heaps[q] = new TopRowHeap<float>(take);
            var counts = needQueryScales ? new long[queryCount] : null;
            var sums = needQueryScales ? new double[queryCount] : null;
            var sumSquares = needQueryScales ? new double[queryCount] : null;
            var avoidCounts = needAvoidScales ? new long[avoidScanCount] : null;
            var avoidSums = needAvoidScales ? new double[avoidScanCount] : null;
            var avoidSumSquares = needAvoidScales ? new double[avoidScanCount] : null;
            var parallelOpts = new ParallelOptions { CancellationToken = ct };
            var numChunks = (rowCount + ScanChunkMask) >> ScanChunkShift;
            for (var chunkIdx = 0; chunkIdx < numChunks; chunkIdx++) {
                var chunkStart = chunkIdx << ScanChunkShift;
                var chunkLen = Min(ScanChunkRows, rowCount - chunkStart);
                var blockCount = (chunkLen + 63) >> 6;
                var wordBase = chunkStart >> 6;
                var tastePage = tasteCount > 0 ? tastePages.Page(chunkIdx) : null;
                Parallel.For(0, blockCount, parallelOpts, b => {
                    var localStart = b << 6;
                    var blockLen = Min(64, chunkLen - localStart);
                    Span<sbyte> rowVector = index.Dimensions <= 1024 ? stackalloc sbyte[index.Dimensions] : new sbyte[index.Dimensions];
                    Span<short> primaryWide = (queriesAllMatchDim || avoidAllMatchDim)
                        ? (primaryDim <= 1024 ? stackalloc short[primaryDim] : new short[primaryDim])
                        : default;
                    Span<short> tasteWide = tasteAllMatchDim ? (tasteDim <= 1024 ? stackalloc short[tasteDim] : new short[tasteDim]) : default;
                    Span<float> tasteScratch = useMixture && mixtureK <= 64 ? stackalloc float[mixtureK] : useMixture ? new float[mixtureK] : default;
                    ulong word = 0;
                    for (var bit = 0; bit < blockLen; bit++) {
                        var localRow = localStart + bit;
                        var row = chunkStart + localRow;
                        var keep = index.Matches(row, plan) && (excludeBits is null || (excludeBits[row >> 6] & (1UL << (row & 63))) == 0);
                        if (!keep) {
                            if (tastePage is not null) tastePage[localRow] = float.NegativeInfinity;
                            continue;
                        }
                        word |= 1UL << bit;
                        if (feel is not null) {
                            var hasFeel = feel.Has(row);
                            var feelVec = hasFeel ? feel.VectorAt(row) : default;
                            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
                            var rowScale = 0f;
                            if (bridge is not null && (!hasFeel || (avoidScanCount > 0 && bridge.TextForEveryRow))) {
                                index.UnpackRow(row, rowVector);
                                rowScale = index.ScaleAt(row);
                            }
                            if (hasFeel && (queriesAllMatchDim || avoidAllMatchDim))
                                EmbeddingMath.WidenSbytesToShorts(feelVec, primaryWide);
                            if (hasFeel && queriesAllMatchDim)
                                ScoreRowWidenedToChunks(primaryWide, feelScale, wideQueries!, chunkCosines, localRow);
                            else
                                for (var q = 0; q < queryCount; q++)
                                    chunkCosines[q][localRow] = hasFeel
                                        ? EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, feelVec, feelScale)
                                        : bridge?.Text[q] is { } twin
                                            ? bridge.Maps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                            : 0f;
                            if (avoidScanCount > 0)
                                if (hasFeel && avoidAllMatchDim)
                                    ScoreRowWidenedToChunks(primaryWide, feelScale, wideAvoid!, chunkAvoid, localRow);
                                else
                                    for (var q = 0; q < avoidScanCount; q++)
                                        chunkAvoid[q][localRow] = hasFeel && bridge?.AvoidTextOnly[q] != true
                                            ? EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, feelVec, feelScale)
                                            : bridge?.AvoidText[q] is { } twin
                                                ? bridge.AvoidMaps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                                                : 0f;
                        } else {
                            var rowScale = index.ScaleAt(row);
                            if (queryCount > 0 || avoidScanCount > 0) {
                                index.UnpackRow(row, rowVector);
                                if (queriesAllMatchDim || avoidAllMatchDim)
                                    EmbeddingMath.WidenSbytesToShorts(rowVector, primaryWide);
                            }
                            if (queriesAllMatchDim)
                                ScoreRowWidenedToChunks(primaryWide, rowScale, wideQueries!, chunkCosines, localRow);
                            else
                                for (var q = 0; q < queryCount; q++)
                                    chunkCosines[q][localRow] = EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, rowVector, rowScale);
                            if (avoidScanCount > 0)
                                if (avoidAllMatchDim)
                                    ScoreRowWidenedToChunks(primaryWide, rowScale, wideAvoid!, chunkAvoid, localRow);
                                else
                                    for (var q = 0; q < avoidScanCount; q++)
                                        chunkAvoid[q][localRow] = EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, rowVector, rowScale);
                        }
                        if (tastePage is not null)
                            if (tasteLayer is null || !tasteLayer.Has(row)) tastePage[localRow] = 0f;
                            else {
                                var tasteVec = tasteLayer.VectorAt(row);
                                var tasteScale = tasteLayer.ScaleAt(row);
                                if (tasteAllMatchDim) {
                                    EmbeddingMath.WidenSbytesToShorts(tasteVec, tasteWide);
                                    if (useMixture) {
                                        ScoreRowWidenedToSpan(tasteWide, tasteScale, wideTaste!, tasteScratch);
                                        tastePage[localRow] = TasteClusters.CombineRow(tasteScratch, mixtureLogShares!, tasteClusterTemp, mixtureInvTemp);
                                    } else {
                                        var top = MaxDotWidened(tasteWide, tasteScale, wideTaste!);
                                        tastePage[localRow] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Max(0f, top);
                                    }
                                } else if (useMixture) {
                                    for (var q = 0; q < mixtureK; q++)
                                        tasteScratch[q] = EmbeddingMath.QuantizedDot(tasteQueries[q].Packed, tasteQueries[q].Scale, tasteVec, tasteScale);
                                    tastePage[localRow] = TasteClusters.CombineRow(tasteScratch, mixtureLogShares!, tasteClusterTemp, mixtureInvTemp);
                                } else {
                                    var top = float.NegativeInfinity;
                                    for (var q = 0; q < tasteCount; q++) {
                                        var c = EmbeddingMath.QuantizedDot(tasteQueries[q].Packed, tasteQueries[q].Scale, tasteVec, tasteScale);
                                        if (c > top) top = c;
                                    }
                                    tastePage[localRow] = float.IsNegativeInfinity(top) ? float.NegativeInfinity : Max(0f, top);
                                }
                            }
                    }
                    keptBits[wordBase + b] = word;
                });
                var sawNegInf0 = false;
                void FoldQuery(int q) {
                    var channel = chunkCosines[q];
                    var channel0 = chunkCosines[0];
                    var heap = heaps[q];
                    var count = needQueryScales ? counts![q] : 0L;
                    var sum = needQueryScales ? sums![q] : 0.0;
                    var sumSq = needQueryScales ? sumSquares![q] : 0.0;
                    for (var b = 0; b < blockCount; b++) {
                        var word = keptBits[wordBase + b];
                        while (word != 0) {
                            var bit = BitOperations.TrailingZeroCount(word);
                            word &= word - 1;
                            var localRow = (b << 6) + bit;
                            var val = channel[localRow];
                            if (float.IsFinite(channel0[localRow])) {
                                if (float.IsFinite(val)) heap.Offer(val, chunkStart + localRow);
                            } else if (q == 0) sawNegInf0 = true;
                            if (needQueryScales && float.IsFinite(val)) {
                                count++;
                                sum += val;
                                sumSq += (double)val * val;
                            }
                        }
                    }
                    if (needQueryScales) {
                        counts![q] = count;
                        sums![q] = sum;
                        sumSquares![q] = sumSq;
                    }
                }
                if (queryCount == 1) FoldQuery(0);
                else if (queryCount > 1) Parallel.For(0, queryCount, parallelOpts, FoldQuery);
                if (avoidScanCount > 0)
                    Parallel.For(0, avoidScanCount, parallelOpts, q => {
                        var channel = chunkAvoid[q];
                        var count = avoidCounts![q];
                        var sum = avoidSums![q];
                        var sumSq = avoidSumSquares![q];
                        for (var b = 0; b < blockCount; b++) {
                            var word = keptBits[wordBase + b];
                            while (word != 0) {
                                var bit = BitOperations.TrailingZeroCount(word);
                                word &= word - 1;
                                var val = channel[(b << 6) + bit];
                                if (float.IsFinite(val)) {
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

                if (sawNegInf0) {
                    var channel0 = chunkCosines[0];
                    for (var b = 0; b < blockCount; b++) {
                        var word = keptBits[wordBase + b];
                        var filtered = word;
                        while (word != 0) {
                            var bit = BitOperations.TrailingZeroCount(word);
                            word &= word - 1;
                            if (!float.IsFinite(channel0[(b << 6) + bit])) filtered &= ~(1UL << bit);
                        }
                        keptBits[wordBase + b] = filtered;
                    }
                }
            }
            var inPoolBits = new ulong[(rowCount + 63) >> 6];
            List<int> pooled = [];
            for (var q = 0; q < queryCount; q++)
                foreach (var row in heaps[q].DrainRowsDescending())
                    if (TryMarkBit(inPoolBits, row)) pooled.Add(row);
            var scales = needQueryScales ? FinalizeScales(counts!, sums!, sumSquares!) : null;
            var avoidScales = needAvoidScales ? FinalizeScales(avoidCounts!, avoidSums!, avoidSumSquares!) : null;
            var transferredWideQueries = wideQueries;
            wideQueries = null;
            return new ScanResult(pooled, scales, avoidScales, keptBits, inPoolBits, tastePages, transferredWideQueries);
        } catch {
            tastePages.Dispose();
            throw;
        } finally {
            wideQueries?.Dispose();
            wideAvoid?.Dispose();
            wideTaste?.Dispose();
            for (var i = 0; i < rentedCosines; i++) SohPools.Floats.Return(chunkCosines[i]);
            for (var i = 0; i < rentedAvoid; i++) SohPools.Floats.Return(chunkAvoid[i]);
        }
    }

    internal class WidenedQueryMatrix : IDisposable {
        const int MaxChunkShorts = 32768;
        public short[][] Chunks { get; }
        public float[] Scales { get; }
        public int Count { get; }
        public int Dim { get; }
        public int QueriesPerChunk { get; }
        WidenedQueryMatrix(short[][] chunks, float[] scales, int count, int dim, int queriesPerChunk) {
            Chunks = chunks;
            Scales = scales;
            Count = count;
            Dim = dim;
            QueriesPerChunk = queriesPerChunk;
        }
        public static WidenedQueryMatrix RentAndWiden(IReadOnlyList<SeedQuery> queries, int count, int dim) {
            var perChunk = Max(1, MaxChunkShorts / dim);
            if (perChunk >= 4) perChunk &= ~3;
            var chunkCount = (count + perChunk - 1) / perChunk;
            var chunks = new short[chunkCount][];
            var scales = new float[count];
            var rented = 0;
            try {
                for (var c = 0; c < chunkCount; c++) {
                    var start = c * perChunk;
                    var len = Min(perChunk, count - start);
                    var buf = SohPools.Shorts.Rent(len * dim);
                    chunks[rented++] = buf;
                    for (var i = 0; i < len; i++) {
                        var q = queries[start + i];
                        EmbeddingMath.WidenSbytesToShorts(q.Packed, buf.AsSpan(i * dim, dim));
                        scales[start + i] = q.Scale;
                    }
                }
            } catch {
                for (var i = 0; i < rented; i++) SohPools.Shorts.Return(chunks[i]);
                throw;
            }
            return new WidenedQueryMatrix(chunks, scales, count, dim, perChunk);
        }
        public void Dispose() {
            for (var i = 0; i < Chunks.Length; i++)
                if (Chunks[i] is { } buf) {
                    SohPools.Shorts.Return(buf);
                    Chunks[i] = null!;
                }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void ScoreRowWidenedToChunks(ReadOnlySpan<short> rowWide, float rowScale, WidenedQueryMatrix matrix, float[][] chunks, int localRow) {
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++) {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4) {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide, buf.AsSpan(baseOffset, dim), buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim), buf.AsSpan(baseOffset + (3 * dim), dim), out var d0, out var d1,
                    out var d2, out var d3);
                chunks[q][localRow] = d0 * scales[q] * rowScale;
                chunks[q + 1][localRow] = d1 * scales[q + 1] * rowScale;
                chunks[q + 2][localRow] = d2 * scales[q + 2] * rowScale;
                chunks[q + 3][localRow] = d3 * scales[q + 3] * rowScale;
            }
            for (; i < chunkLen; i++) {
                var q = qStart + i;
                var dot = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim));
                chunks[q][localRow] = dot * scales[q] * rowScale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void ScoreRowWidenedToSpan(ReadOnlySpan<short> rowWide, float rowScale, WidenedQueryMatrix matrix, Span<float> dest) {
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++) {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4) {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide, buf.AsSpan(baseOffset, dim), buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim), buf.AsSpan(baseOffset + (3 * dim), dim), out var d0, out var d1,
                    out var d2, out var d3);
                dest[q] = d0 * scales[q] * rowScale;
                dest[q + 1] = d1 * scales[q + 1] * rowScale;
                dest[q + 2] = d2 * scales[q + 2] * rowScale;
                dest[q + 3] = d3 * scales[q + 3] * rowScale;
            }
            for (; i < chunkLen; i++) {
                var q = qStart + i;
                var dot = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim));
                dest[q] = dot * scales[q] * rowScale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float MaxDotWidened(ReadOnlySpan<short> rowWide, float rowScale, WidenedQueryMatrix matrix) {
        var top = float.NegativeInfinity;
        var dim = matrix.Dim;
        var scales = matrix.Scales;
        var perChunk = matrix.QueriesPerChunk;
        var total = matrix.Count;
        for (var c = 0; c < matrix.Chunks.Length; c++) {
            var buf = matrix.Chunks[c];
            var qStart = c * perChunk;
            var chunkLen = Min(perChunk, total - qStart);
            var i = 0;
            for (; i <= chunkLen - 4; i += 4) {
                var baseOffset = i * dim;
                var q = qStart + i;
                EmbeddingMath.IntegerDotShort4(
                    rowWide, buf.AsSpan(baseOffset, dim), buf.AsSpan(baseOffset + dim, dim),
                    buf.AsSpan(baseOffset + (2 * dim), dim), buf.AsSpan(baseOffset + (3 * dim), dim), out var d0, out var d1,
                    out var d2, out var d3);
                var c0 = d0 * scales[q] * rowScale;
                var c1 = d1 * scales[q + 1] * rowScale;
                var c2 = d2 * scales[q + 2] * rowScale;
                var c3 = d3 * scales[q + 3] * rowScale;
                if (c0 > top) top = c0;
                if (c1 > top) top = c1;
                if (c2 > top) top = c2;
                if (c3 > top) top = c3;
            }
            for (; i < chunkLen; i++) {
                var q = qStart + i;
                var val = EmbeddingMath.IntegerDotShort(rowWide, buf.AsSpan(i * dim, dim)) * scales[q] * rowScale;
                if (val > top) top = val;
            }
        }
        return top;
    }

    static QueryScale[] FinalizeScales(long[] counts, double[] sums, double[] sumSquares) {
        var scales = new QueryScale[counts.Length];
        for (var q = 0; q < counts.Length; q++) {
            if (counts[q] == 0) {
                scales[q] = new QueryScale(0, 0);
                continue;
            }
            var mean = sums[q] / counts[q];
            var variance = Max(0, (sumSquares[q] / counts[q]) - (mean * mean));
            scales[q] = new QueryScale(mean, Sqrt(variance));
        }
        return scales;
    }

    static void ComputeRowTextCosines(
        VectorIndex index, int row, List<SeedQuery> queries, WidenedQueryMatrix? wideQueries, TasteLayer? feel,
        FeelBridge? bridge, Span<sbyte> rowVector, Span<short> rowWide, Span<float> dest) {
        if (feel is not null) {
            var hasFeel = feel.Has(row);
            var feelVec = hasFeel ? feel.VectorAt(row) : default;
            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
            if (hasFeel && wideQueries is not null) {
                EmbeddingMath.WidenSbytesToShorts(feelVec, rowWide);
                ScoreRowWidenedToSpan(rowWide, feelScale, wideQueries, dest);
                return;
            }
            var rowScale = 0f;
            if (bridge is not null && !hasFeel) {
                index.UnpackRow(row, rowVector);
                rowScale = index.ScaleAt(row);
            }
            for (var q = 0; q < queries.Count; q++)
                dest[q] = hasFeel
                    ? EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, feelVec, feelScale)
                    : bridge?.Text[q] is { } twin
                        ? bridge.Maps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                        : 0f;
        } else {
            if (queries.Count > 0) index.UnpackRow(row, rowVector);
            var rowScale = index.ScaleAt(row);
            if (wideQueries is not null) {
                EmbeddingMath.WidenSbytesToShorts(rowVector, rowWide);
                ScoreRowWidenedToSpan(rowWide, rowScale, wideQueries, dest);
                return;
            }
            for (var q = 0; q < queries.Count; q++)
                dest[q] = EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, rowVector, rowScale);
        }
    }

    static void ComputeRowAvoidCosines(
        VectorIndex index, int row, List<SeedQuery> avoidQueries, TasteLayer? feel, FeelBridge? bridge,
        Span<sbyte> rowVector, Span<float> dest) {
        if (feel is not null) {
            var hasFeel = feel.Has(row);
            var feelVec = hasFeel ? feel.VectorAt(row) : default;
            var feelScale = hasFeel ? feel.ScaleAt(row) : 0f;
            var rowScale = 0f;
            if (bridge is not null && (!hasFeel || bridge.TextForEveryRow)) {
                index.UnpackRow(row, rowVector);
                rowScale = index.ScaleAt(row);
            }
            for (var q = 0; q < avoidQueries.Count; q++)
                dest[q] = hasFeel && bridge?.AvoidTextOnly[q] != true
                    ? EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, feelVec, feelScale)
                    : bridge?.AvoidText[q] is { } twin
                        ? bridge.AvoidMaps[q].Apply(EmbeddingMath.QuantizedDot(twin.Packed, twin.Scale, rowVector, rowScale))
                        : 0f;
        } else {
            if (avoidQueries.Count > 0) index.UnpackRow(row, rowVector);
            var rowScale = index.ScaleAt(row);
            for (var q = 0; q < avoidQueries.Count; q++)
                dest[q] = EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, rowVector, rowScale);
        }
    }

    static List<Candidate> CollapseFranchises(List<Candidate> scored, VectorIndex index, IReadOnlyCollection<long> seedIds, RecommenderTuning tuning) {
        if (tuning.MaxPerFranchise <= 0 && !tuning.ExcludeSeedFranchise) return scored;
        HashSet<int> seedFranchises = [];
        if (tuning.ExcludeSeedFranchise)
            foreach (var id in seedIds)
                if (index.TryGetRow(id, out var row) && index.FranchiseAt(row) != VectorIndex.Unknown)
                    seedFranchises.Add(index.FranchiseAt(row));
        Dictionary<int, int> seen = [];
        var kept = new List<Candidate>(scored.Count);
        foreach (var candidate in scored) {
            var franchise = index.FranchiseAt(candidate.Row);

            if (franchise == VectorIndex.Unknown) {
                kept.Add(candidate);
                continue;
            }
            if (seedFranchises.Contains(franchise)) continue;
            var count = seen.GetValueOrDefault(franchise);
            if (tuning.MaxPerFranchise > 0 && count >= tuning.MaxPerFranchise) continue;
            seen[franchise] = count + 1;
            kept.Add(candidate);
        }
        return kept;
    }

    static double MeanOfBest(PagedFloats byRow, List<int> poolRows, int count) {
        var values = new List<float>(poolRows.Count);
        foreach (var row in poolRows)
            if (row < byRow.Length && !float.IsNegativeInfinity(byRow[row])) values.Add(byRow[row]);
        if (values.Count == 0) return 0;
        values.Sort();
        var take = Min(count, values.Count);
        double sum = 0;
        for (var i = values.Count - take; i < values.Count; i++) sum += values[i];
        return sum / take;
    }

    static (List<SeedQuery> Queries, double[]? ClusterShares) BuildTasteQueries(
        VectorIndex index, IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights, TasteVectorTuning tuning) {
        if (index.Taste is null) return ([], null);
        var vectors = new List<(long Id, float[] Vec, double Weight)>();
        HashSet<long> seen = [];
        foreach (var id in seedIds)
            if (seen.Add(id) && index.TryGetRow(id, out var row) && index.TasteVectorAt(row) is { } vector)
                vectors.Add((id, vector, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0));
        if (vectors.Count == 0) return ([], null);
        if (tuning.ClusterCount >= 2 && vectors.Count >= Max(2, tuning.MinClusterSeeds * 2)) {
            var clusters = TasteClusters.Build(vectors, tuning.ClusterCount, tuning.MinClusterSeeds, tuning.MinClusterShare, tuning.ClusterMergeCosine);
            if (clusters.Count >= 2) {
                var byId = tuning.ClusterUserSolve ? vectors.ToDictionary(v => v.Id, v => (v.Vec, v.Weight)) : null;
                var clusterQueries = new List<SeedQuery>(clusters.Count);
                foreach (var c in clusters) {
                    var vec = c.Centroid;
                    if (byId is not null) {
                        var members = c.SeedIds.Select(id => byId[id]).ToList();
                        if (TasteFoldIn.Solve(index, members, tuning.UserSolveLambda, tuning.UserSolveAlpha) is { } solved) {
                            var norm = 0.0;
                            for (var d = 0; d < solved.Length; d++) norm += (double)solved[d] * solved[d];
                            if (norm > 0) {
                                var inv = (float)(1.0 / Sqrt(norm));
                                for (var d = 0; d < solved.Length; d++) solved[d] *= inv;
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
        if (centre is { } centroid) {
            queries.Add(Pack(centroid));
            if (vectors.Count == 1) return (queries, null);
        }
        foreach (var (_, vec, _) in vectors.OrderByDescending(v => v.Weight).Take(tuning.MaxSeedQueries))
            queries.Add(Pack(vec));
        return (queries, null);
        static SeedQuery Pack(float[] vector) => new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, null, false);
    }

    internal static (List<SeedQuery> Queries, double[] Strengths) BuildAvoidQueries(EmbeddingStore store, IReadOnlyDictionary<long, double>? avoidWeights, RecommenderTuning tuning) {
        var (queries, strengths, _) = BuildAvoidQueries(store, null, avoidWeights, tuning, useFeel: false);
        return (queries, strengths);
    }

    internal static (List<SeedQuery> Queries, double[] Strengths, bool[] TextOnly) BuildAvoidQueries(
        EmbeddingStore store, VectorIndex? index, IReadOnlyDictionary<long, double>? avoidWeights,
        RecommenderTuning tuning, bool useFeel) {
        if (avoidWeights is not { Count: > 0 } || tuning.MaxAvoidQueries <= 0) return ([], [], []);
        var ids = avoidWeights.Keys.ToList();
        var feelSpace = useFeel && index?.Feel is not null;
        var feelVectors = feelSpace ? ReadFeelVectors(index!, ids) : null;
        var textVectors = !feelSpace || feelVectors!.Count < ids.Count ? store.GetVectors(ids) : null;
        var allInFeel = feelVectors is not null && (textVectors is null || textVectors.Keys.All(feelVectors.ContainsKey));

        var selectFrom = allInFeel ? feelVectors! : textVectors!;
        if (selectFrom.Count == 0) return ([], [], []);
        var chosen = PickRepresentativeSeeds(selectFrom, avoidWeights, tuning with { MaxSeedQueries = tuning.MaxAvoidQueries });
        var queries = new List<SeedQuery>(chosen.Count);
        var strengths = new double[chosen.Count];
        var textOnly = new bool[chosen.Count];
        for (var i = 0; i < chosen.Count; i++) {
            var id = chosen[i];
            float[] vector;
            if (feelVectors is not null && feelVectors.TryGetValue(id, out var feelVector)) vector = feelVector;
            else {
                vector = textVectors![id];
                textOnly[i] = feelSpace;
            }
            var packed = EmbeddingMath.QuantizeQuery(vector, out var scale);
            queries.Add(new SeedQuery(packed, scale, null, false, id));
            strengths[i] = Clamp(avoidWeights.GetValueOrDefault(id, 1.0), 0, 1);
        }
        return (queries, strengths, textOnly);
    }

    internal static bool FeelCoversSeeds(IEnumerable<long> feelIds, IEnumerable<long> textIds, IReadOnlyDictionary<long, double>? seedWeights, double minShare) {
        var feel = feelIds as ICollection<long> ?? feelIds.ToList();
        if (feel.Count == 0) return false;
        double Weight(long id) => Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
        var covered = new HashSet<long>(feel);
        var coveredWeight = covered.Sum(Weight);
        var total = coveredWeight + textIds.Where(id => !covered.Contains(id)).Distinct().Sum(Weight);
        return total > 0 && coveredWeight >= minShare * total;
    }

    internal class FeelBridge {
        public required SeedQuery?[] Text { get; init; }
        public required SpaceMap[] Maps { get; init; }
        public required SeedQuery?[] AvoidText { get; init; }
        public required SpaceMap[] AvoidMaps { get; init; }
        public required bool[] AvoidTextOnly { get; init; }
        public bool TextForEveryRow { get; init; }
    }

    static FeelBridge? BuildFeelBridge(
        VectorIndex index, List<SeedQuery> queries, IReadOnlyCollection<long> feelSeedIds,
        IReadOnlyDictionary<long, float[]> textSeedVectors, IReadOnlyDictionary<long, double>? seedWeights,
        List<SeedQuery> avoidQueries, bool[] avoidTextOnly, EmbeddingStore store) {
        var rowsMissing = !index.FeelCoversEveryRow;
        var anyTextOnly = avoidTextOnly.Any(t => t);
        if (!rowsMissing && !anyTextOnly) return null;
        var text = new SeedQuery?[queries.Count];
        var maps = new SpaceMap[queries.Count];
        var avoidText = new SeedQuery?[avoidQueries.Count];
        var avoidMaps = new SpaceMap[avoidQueries.Count];
        if (rowsMissing) {

            for (var q = 0; q < queries.Count; q++) {
                float[]? vector = null;
                if (queries[q].IsCentroid)
                    vector = EmbeddingMath.WeightedMean(
                        [.. feelSeedIds.Where(textSeedVectors.ContainsKey).Select(id => (textSeedVectors[id], seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0))]);
                else if (queries[q].SeedId is { } id && textSeedVectors.TryGetValue(id, out var seedText)) vector = seedText;
                text[q] = vector is null ? null : Pack(vector);
            }
            var avoidIds = avoidQueries.Select((query, i) => (query, i)).Where(x => !avoidTextOnly[x.i] && x.query.SeedId is not null)
                .Select(x => x.query.SeedId!.Value)
                .ToList();
            var avoidTextVectors = avoidIds.Count > 0 ? store.GetVectors(avoidIds) : [];
            for (var q = 0; q < avoidQueries.Count; q++)
                if (!avoidTextOnly[q] && avoidQueries[q].SeedId is { } id && avoidTextVectors.TryGetValue(id, out var vec))
                    avoidText[q] = Pack(vec);
            MeasureMaps(index, queries, text, maps);
            MeasureMaps(index, avoidQueries, avoidText, avoidMaps);
        }
        for (var q = 0; q < avoidQueries.Count; q++)
            if (avoidTextOnly[q]) {
                avoidText[q] = avoidQueries[q];
                avoidMaps[q] = index.TextToFeelPairMap;
            }
        return new FeelBridge {
            Text = text, Maps = maps, AvoidText = avoidText, AvoidMaps = avoidMaps, AvoidTextOnly = avoidTextOnly,
            TextForEveryRow = anyTextOnly};
        static SeedQuery Pack(float[] vector) => new(EmbeddingMath.QuantizeQuery(vector, out var scale), scale, null, false);
    }

    static void MeasureMaps(VectorIndex index, List<SeedQuery> feelQueries, SeedQuery?[] twins, SpaceMap[] maps) {
        var builders = new SpaceMap.Builder?[feelQueries.Count];
        for (var q = 0; q < feelQueries.Count; q++) builders[q] = twins[q] is null ? null : new SpaceMap.Builder();
        if (builders.All(b => b is null)) {
            Array.Fill(maps, SpaceMap.Identity);
            return;
        }
        var feel = index.Feel!;
        Span<sbyte> rowVector = stackalloc sbyte[index.Dimensions];
        foreach (var row in index.FeelSampleRows(SpaceMap.SampleSize)) {
            index.UnpackRow(row, rowVector);
            var rowScale = index.ScaleAt(row);
            var feelVec = feel.VectorAt(row);
            var feelScale = feel.ScaleAt(row);
            for (var q = 0; q < feelQueries.Count; q++) {
                if (builders[q] is not { } builder) continue;
                builder.Add(
                    EmbeddingMath.QuantizedDot(twins[q]!.Packed, twins[q]!.Scale, rowVector, rowScale),
                    EmbeddingMath.QuantizedDot(feelQueries[q].Packed, feelQueries[q].Scale, feelVec, feelScale));
            }
        }
        for (var q = 0; q < feelQueries.Count; q++) maps[q] = builders[q]?.Build() ?? SpaceMap.Identity;
    }

    internal static double BlendAvoid(double semanticAvoid, double tagAvoid, RecommenderTuning tuning) {
        var tag = Clamp(tagAvoid, 0, 1);
        return tuning.AvoidBlend switch {
            AvoidBlend.Semantic => semanticAvoid,
            AvoidBlend.Tag => tag,
            AvoidBlend.Gate => tag >= tuning.AvoidTagFloor ? semanticAvoid : 0,
            _ => semanticAvoid * tag,
        };
    }

    internal static double AvoidScore(float[][] avoid, double[] strengths, int row, double floor) {
        if (avoid.Length == 0) return 0;
        Span<float> rowCosines = avoid.Length <= 64 ? stackalloc float[avoid.Length] : new float[avoid.Length];
        for (var q = 0; q < avoid.Length; q++) rowCosines[q] = avoid[q][row];
        return AvoidScore(rowCosines, strengths, floor);
    }

    internal static double AvoidScore(ReadOnlySpan<float> rowAvoid, double[] strengths, double floor) {
        if (rowAvoid.Length == 0) return 0;
        var span = 1.0 - floor;
        if (span <= 0) return 0;
        var best = 0.0;
        for (var q = 0; q < rowAvoid.Length; q++) {
            var cosine = rowAvoid[q];
            if (float.IsNegativeInfinity(cosine) || cosine <= floor) continue;
            var scaled = strengths[q] * Min(1.0, (cosine - floor) / span);
            if (scaled > best) best = scaled;
        }
        return best;
    }

    internal static double RelativeAvoid(double raw, double bestCosine, RecommenderTuning tuning) {
        var span = 1.0 - tuning.AvoidFloor;
        if (span <= 0 || double.IsNegativeInfinity(bestCosine)) return raw;
        var positive = Clamp((bestCosine - tuning.AvoidFloor) / span, 0, 1);
        return Max(0, raw - (tuning.AvoidRelativeMargin * positive));
    }

    internal static double[] PopResidualAvoid(IReadOnlyList<double> raw, IReadOnlyList<double> scaledRanks, RecommenderTuning tuning) {
        var buckets = Max(1, tuning.AvoidPopBuckets);
        var sums = new double[buckets];
        var counts = new int[buckets];
        var bucketOf = new int[raw.Count];
        var poolSum = 0.0;
        for (var i = 0; i < raw.Count; i++) {
            var bucket = Clamp((int)(scaledRanks[i] * buckets), 0, buckets - 1);
            bucketOf[i] = bucket;
            sums[bucket] += raw[i];
            counts[bucket]++;
            poolSum += raw[i];
        }
        var poolMean = raw.Count == 0 ? 0 : poolSum / raw.Count;
        var result = new double[raw.Count];
        for (var i = 0; i < raw.Count; i++) {
            var bucket = bucketOf[i];
            var mean = counts[bucket] >= tuning.AvoidPopMinBucket ? sums[bucket] / counts[bucket] : poolMean;
            result[i] = Max(0, raw[i] - mean);
        }
        return result;
    }

    internal static double StandardizedAvoid(float[][] avoid, double[] strengths, QueryScale[] scales, int row, RecommenderTuning tuning) {
        if (avoid.Length == 0) return 0;
        Span<float> rowCosines = avoid.Length <= 64 ? stackalloc float[avoid.Length] : new float[avoid.Length];
        for (var q = 0; q < avoid.Length; q++) rowCosines[q] = avoid[q][row];
        return StandardizedAvoid(rowCosines, strengths, scales, tuning);
    }

    internal static double StandardizedAvoid(ReadOnlySpan<float> rowAvoid, double[] strengths, QueryScale[] scales, RecommenderTuning tuning) {
        if (tuning.AvoidZSpan <= 0) return 0;
        var best = 0.0;
        for (var q = 0; q < rowAvoid.Length; q++) {
            var cosine = rowAvoid[q];
            if (float.IsNegativeInfinity(cosine) || scales[q].Deviation <= 0) continue;
            var z = (cosine - scales[q].Mean) / scales[q].Deviation;
            var scaled = strengths[q] * Clamp((z - tuning.AvoidZFloor) / tuning.AvoidZSpan, 0, 1);
            if (scaled > best) best = scaled;
        }
        return best;
    }

    static List<int> InjectTasteCore(int length, Func<int, float> scoreOf, Func<int, bool> eligible, TasteVectorTuning tuning) {
        if (tuning.Weight <= 0 || tuning.MaxInjected <= 0 || length == 0) return [];
        var best = 0f;
        for (var row = 0; row < length; row++) {
            var s = scoreOf(row);
            if (float.IsFinite(s) && s > best) best = s;
        }
        if (best <= 0) return [];
        var floor = best * tuning.MinInjectedScore;
        List<(int Row, float Score)> candidates = [];
        for (var row = 0; row < length; row++) {
            var s = scoreOf(row);
            if (float.IsFinite(s) && s >= floor && eligible(row)) candidates.Add((row, s));
        }
        candidates.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Row.CompareTo(b.Row));
        return [.. candidates.Take(tuning.MaxInjected).Select(c => c.Row)];
    }

    internal static List<int> InjectTasteCandidates(float[][] cosines, List<int> pooled, IEnumerable<int> alreadyInjected, float[] tasteByRow, TasteVectorTuning tuning) {
        if (cosines.Length == 0) return [];
        var taken = new HashSet<int>(pooled);
        taken.UnionWith(alreadyInjected);
        return InjectTasteCore(tasteByRow.Length, r => tasteByRow[r], r => !taken.Contains(r) && float.IsFinite(cosines[0][r]), tuning);
    }

    static List<int> InjectTasteCandidates(ulong[] keptBits, bool hasTextChannel, ulong[] inPoolBits, PagedFloats tasteByRow, TasteVectorTuning tuning) =>
        !hasTextChannel ? [] : InjectTasteCore(tasteByRow.Length, r => tasteByRow[r], r => !IsKept(inPoolBits, r) && IsKept(keptBits, r), tuning);

    internal static double AttributionCutoff(IReadOnlyList<double> distinctiveness, RecommenderTuning tuning) {
        if (tuning.AttributionScale == AttributionScale.Absolute) return tuning.AttributionMargin;
        if (distinctiveness.Count == 0) return double.PositiveInfinity;
        var mean = distinctiveness.Average();
        var variance = distinctiveness.Sum(d => (d - mean) * (d - mean)) / distinctiveness.Count;
        var deviation = Sqrt(Max(0, variance));
        return deviation <= 0 ? double.PositiveInfinity : Max(0, mean + (tuning.AttributionMargin * deviation));
    }

    static double Credit(QueryScale[]? scales, int q, double cosine) =>
        scales is null ? cosine : scales[q].Deviation <= 0 ? 0 : (cosine - scales[q].Mean) / scales[q].Deviation;
    internal static List<int> FeelQueries(
        float[][] cosines, QueryScale[]? scales, IReadOnlyList<SeedQuery> queries, int row,
        int bestSeedQuery, double distinctiveness, double cutoff) {
        if (bestSeedQuery < 0 || distinctiveness <= cutoff || queries[bestSeedQuery].SeedTitle is null) return [];
        Span<float> rowCosines = queries.Count <= 64 ? stackalloc float[queries.Count] : new float[queries.Count];
        for (var q = 0; q < queries.Count; q++) rowCosines[q] = cosines[q][row];
        return FeelQueries(rowCosines, scales, queries, bestSeedQuery, distinctiveness, cutoff);
    }

    internal static List<int> FeelQueries(
        ReadOnlySpan<float> rowCosines, QueryScale[]? scales, IReadOnlyList<SeedQuery> queries,
        int bestSeedQuery, double distinctiveness, double cutoff) {
        if (bestSeedQuery < 0 || distinctiveness <= cutoff || queries[bestSeedQuery].SeedTitle is null) return [];
        var centroid = double.NegativeInfinity;
        for (var q = 0; q < queries.Count; q++)
            if (queries[q].IsCentroid) centroid = Credit(scales, q, rowCosines[q]);
        var others = new List<(int Query, double Distinctiveness)>();
        for (var q = 0; q < queries.Count; q++) {
            if (q == bestSeedQuery || queries[q].IsCentroid || queries[q].SeedTitle is null) continue;
            var gap = Credit(scales, q, rowCosines[q]) - centroid;
            if (gap > cutoff) others.Add((q, gap));
        }
        return [bestSeedQuery, .. others.OrderByDescending(o => o.Distinctiveness).Select(o => o.Query)];
    }

    internal readonly record struct QueryScale(double Mean, double Deviation);
    internal static QueryScale[] MeasureQueries(float[][] cosines, int rowCount) {
        var scales = new QueryScale[cosines.Length];
        for (var q = 0; q < cosines.Length; q++) {
            var channel = cosines[q];
            var count = 0L;
            var sum = 0.0;
            var sumSquares = 0.0;
            for (var row = 0; row < rowCount; row++) {
                var value = channel[row];
                if (!float.IsFinite(value)) continue;
                count++;
                sum += value;
                sumSquares += (double)value * value;
            }
            if (count == 0) {
                scales[q] = new QueryScale(0, 0);
                continue;
            }
            var mean = sum / count;
            var variance = Max(0, (sumSquares / count) - (mean * mean));
            scales[q] = new QueryScale(mean, Sqrt(variance));
        }
        return scales;
    }

    internal static List<int> FuseByRank(float[][] cosines, int rowCount, int poolPerQuery) {
        var channel0 = cosines[0];
        var tops = new int[cosines.Length][];
        Parallel.For(0, cosines.Length, c => {
            var channel = cosines[c];
            var heap = new TopRowHeap<float>(Min(poolPerQuery, rowCount));
            for (var row = 0; row < rowCount; row++)
                if (float.IsFinite(channel0[row]) && float.IsFinite(channel[row])) heap.Offer(channel[row], row);
            tops[c] = heap.DrainRowsDescending();
        });
        HashSet<int> seen = [];
        List<int> pooled = [];
        foreach (var top in tops)
            foreach (var row in top)
                if (seen.Add(row)) pooled.Add(row);
        return pooled;
    }

    static void Observe(Task? load) =>
        load?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    class GraphChannelScores(PairGraphIndex? graph, PagedScoreBuffer scores, bool hasScores) : IDisposable {
        public static readonly GraphChannelScores Empty = new(null, PagedScoreBuffer.Empty, false);
        public PairGraphIndex? Graph { get; } = graph;
        public PagedScoreBuffer Scores { get; } = scores;
        public bool HasScores { get; } = hasScores;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double ScoreOf(long id) => HasScores && Graph!.TryGetNode(id, out var node) ? Scores.Get(node) : 0;
        public void Dispose() => Scores.Dispose();
    }

    class EaseChannelScores(EaseTable? table, PagedScoreBuffer scores, bool hasScores) : IDisposable {
        public static readonly EaseChannelScores Empty = new(null, PagedScoreBuffer.Empty, false);
        public EaseTable? Table { get; } = table;
        public PagedScoreBuffer Scores { get; } = scores;
        public bool HasScores { get; } = hasScores;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double ScoreOf(long id) => HasScores && Table!.TryGetItem(id, out var item) ? Scores.Get(item) : 0;
        public void Dispose() => Scores.Dispose();
    }

    static bool AnyIndexed(VectorIndex index, PagedScoreBuffer scores, Func<int, long> idOf) {
        for (var i = 0; i < scores.TouchedCount; i++)
            if (index.TryGetRow(idOf(scores.TouchedAt(i)), out _)) return true;
        return false;
    }

    static async Task<GraphChannelScores> BuildChannelScoresAsync(
        Task<PairGraphIndex?> load, Func<PairGraphIndex, PagedScoreBuffer> score, Func<PairGraphIndex, Func<int, long>> idOf, VectorIndex index) {
        var graph = await load;
        if (graph is null) return GraphChannelScores.Empty;
        var scores = score(graph);
        if (scores.TouchedCount == 0 || !AnyIndexed(index, scores, idOf(graph))) { scores.Dispose(); return GraphChannelScores.Empty; }
        return new GraphChannelScores(graph, scores, true);
    }

    static async Task<EaseChannelScores> BuildEaseChannelScoresAsync(
        Task<EaseTable?> load, Func<EaseTable, PagedScoreBuffer> score, VectorIndex index) {
        var table = await load;
        if (table is null) return EaseChannelScores.Empty;
        var scores = score(table);
        if (scores.TouchedCount == 0 || !AnyIndexed(index, scores, table.ItemIdAt)) { scores.Dispose(); return EaseChannelScores.Empty; }
        return new EaseChannelScores(table, scores, true);
    }

    List<Candidate> AttributeEase(
        VectorIndex index, List<Candidate> winners, EaseChannelScores easeScores, Dictionary<int, long> coReadSeedByRow,
        Dictionary<int, List<long>> coReadSeedsByRow, IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights) {
        var unexplained = winners.Where(c => !c.CoRead && easeScores.ScoreOf(index.IdAt(c.Row)) > 0)
            .ToDictionary(c => index.IdAt(c.Row), c => c.Row);
        if (unexplained.Count == 0 || easeScores.Table is not { } table) return winners;
        var seedsById = EaseScorer.SeedsFor(table, seedIds, seedWeights, unexplained.Keys.ToHashSet(), _tuning.MinReasonShare);
        if (seedsById.Count == 0) return winners;
        HashSet<int> attributed = [];
        foreach (var (id, seeds) in seedsById) {
            var row = unexplained[id];
            if (seeds.Count == 0) {

                attributed.Add(row);
                continue;
            }
            coReadSeedByRow[row] = seeds[0];
            coReadSeedsByRow[row] = seeds;
            attributed.Add(row);
        }
        return [.. winners.Select(c => attributed.Contains(c.Row) ? c with { CoRead = true } : c)];
    }

    static List<int> InjectDictCandidates(
        float[][] cosines, List<int> pooled, IEnumerable<int>? alreadyInjected,
        Dictionary<int, double> scoresByRow, double minScore, int maxInjected, bool alwaysSort = false) {
        if (scoresByRow.Count == 0 || maxInjected <= 0) return [];
        var already = new HashSet<int>(pooled);
        if (alreadyInjected is not null) already.UnionWith(alreadyInjected);
        List<(int Row, double Score)> candidates = [];
        foreach (var (row, score) in scoresByRow)
            if (score >= minScore && !already.Contains(row) && float.IsFinite(cosines[0][row])) candidates.Add((row, score));
        if (alwaysSort || candidates.Count > maxInjected) {
            candidates.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Row.CompareTo(b.Row));
            if (candidates.Count > maxInjected) candidates.RemoveRange(maxInjected, candidates.Count - maxInjected);
        }
        return [.. candidates.Select(c => c.Row)];
    }

    static List<int> InjectGraphChannel(
        VectorIndex index, ulong[] keptBits, ulong[] inPoolBits, GraphChannelScores channel, double minScore, int maxInjected) {
        if (!channel.HasScores || maxInjected <= 0) return [];
        var (graph, scores) = (channel.Graph!, channel.Scores);
        List<(int Row, long Id, double Score)> candidates = [];
        for (var i = 0; i < scores.TouchedCount; i++) {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            var id = graph.IdAt(node);
            if (score >= minScore && index.TryGetRow(id, out var row) && !IsKept(inPoolBits, row) && IsKept(keptBits, row))
                candidates.Add((row, id, score));
        }
        if (candidates.Count > maxInjected) {
            candidates.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Id.CompareTo(b.Id));
            candidates.RemoveRange(maxInjected, candidates.Count - maxInjected);
        }
        return [.. candidates.Select(c => c.Row)];
    }

    internal static List<int> InjectEaseCandidates(float[][] cosines, List<int> pooled, List<int> alreadyInjected, Dictionary<int, double> easeByRow, EaseTuning tuning) =>
        InjectDictCandidates(cosines, pooled, alreadyInjected, easeByRow, tuning.MinInjectedScore, tuning.MaxInjected, alwaysSort: true);

    static List<int> InjectEaseCandidates(VectorIndex index, ulong[] keptBits, ulong[] inPoolBits, EaseChannelScores easeScores, EaseTuning tuning) {
        if (!easeScores.HasScores || tuning.MaxInjected <= 0) return [];
        var (table, scores) = (easeScores.Table!, easeScores.Scores);
        var heap = new TopRowHeap<double>(tuning.MaxInjected);
        for (var i = 0; i < scores.TouchedCount; i++) {
            var item = scores.TouchedAt(i);
            var score = scores.Get(item);
            if (score >= tuning.MinInjectedScore && index.TryGetRow(table.ItemIdAt(item), out var row)
                && !IsKept(inPoolBits, row) && IsKept(keptBits, row))
                heap.Offer(score, row);
        }
        return [.. heap.DrainRowsDescending()];
    }

    (Dictionary<int, long> PrimaryByRow, Dictionary<int, List<long>> SeedsByRow) CoReadSeedsFor(
        VectorIndex index, PairGraphIndex graph, List<Candidate> winners, IReadOnlyCollection<long> seedIds,
        IReadOnlyDictionary<long, double>? seedWeights) {
        var rowById = winners.ToDictionary(w => index.IdAt(w.Row), w => w.Row);
        var strongestById = new Dictionary<long, long>(rowById.Count);
        var byId = CoReadScorer.SeedsAndStrongestFor(graph, seedIds, seedWeights, coReadTuning, rowById.Keys.ToHashSet(), _tuning.MinReasonShare, strongestById);
        return (strongestById.ToDictionary(kv => rowById[kv.Key], kv => kv.Value), byId.ToDictionary(kv => rowById[kv.Key], kv => kv.Value));
    }

    internal static List<int> InjectCoReadCandidates(float[][] cosines, List<int> pooled, List<int> alreadyInjected, Dictionary<int, double> coReadByRow, CoReadTuning tuning) =>
        InjectDictCandidates(cosines, pooled, alreadyInjected, coReadByRow, tuning.MinInjectedScore, tuning.MaxInjected);

    static List<int> InjectCoReadCandidates(VectorIndex index, ulong[] keptBits, ulong[] inPoolBits, GraphChannelScores coReadScores, CoReadTuning tuning) =>
        InjectGraphChannel(index, keptBits, inPoolBits, coReadScores, tuning.MinInjectedScore, tuning.MaxInjected);

    internal static List<int> InjectGraphCandidates(float[][] cosines, List<int> pooled, Dictionary<int, double> graphByRow, RecoGraphTuning tuning) =>
        InjectDictCandidates(cosines, pooled, null, graphByRow, tuning.MinInjectedScore, tuning.MaxInjected);

    static List<int> InjectGraphCandidates(VectorIndex index, ulong[] keptBits, ulong[] inPoolBits, GraphChannelScores graphScores, RecoGraphTuning tuning) =>
        InjectGraphChannel(index, keptBits, inPoolBits, graphScores, tuning.MinInjectedScore, tuning.MaxInjected);

    static void AuditGraphNorm(
        ChannelNormAudit.ChannelStats stats, VectorIndex index, IReadOnlySet<long> exclude, ulong[] keptBits,
        ulong[] preInjectInPoolBits, GraphChannelScores channelScores, double minInjectedScore, int maxInjected, List<int> baselineInjected) {
        if (channelScores.HasScores)
            AuditChannelNormCore(stats, index, exclude, keptBits, preInjectInPoolBits, channelScores.Scores, channelScores.Graph!.IdAt, minInjectedScore, maxInjected, baselineInjected);
    }

    static void AuditEaseNorm(
        ChannelNormAudit.ChannelStats stats, VectorIndex index, IReadOnlySet<long> exclude, ulong[] keptBits,
        ulong[] preInjectInPoolBits, EaseChannelScores channelScores, double minInjectedScore, int maxInjected, List<int> baselineInjected) {
        if (channelScores.HasScores)
            AuditChannelNormCore(stats, index, exclude, keptBits, preInjectInPoolBits, channelScores.Scores, channelScores.Table!.ItemIdAt, minInjectedScore, maxInjected, baselineInjected);
    }

    static void AuditChannelNormCore(
        ChannelNormAudit.ChannelStats stats, VectorIndex index, IReadOnlySet<long> exclude, ulong[] keptBits,
        ulong[] preInjectInPoolBits, PagedScoreBuffer scores, Func<int, long> idOfNode, double minInjectedScore, int maxInjected,
        List<int> baselineInjected) {
        stats.ActiveRequests++;
        var eligibleMax = 0.0;
        var globalMax = 0.0;
        var globalMaxId = -1L;
        for (var i = 0; i < scores.TouchedCount; i++) {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            if (!double.IsFinite(score) || score <= 0) continue;
            var id = idOfNode(node);
            if (score > globalMax) {
                globalMax = score;
                globalMaxId = id;
            }
            if (index.TryGetRow(id, out var row) && IsKept(keptBits, row) && score > eligibleMax) eligibleMax = score;
        }
        if (eligibleMax > 0) stats.EligiblePositiveRequests++;
        const double Tol = 1e-9;
        var maxIneligible = globalMax > 0 && eligibleMax < globalMax - Tol;
        if (maxIneligible) {
            stats.MaxIneligibleRequests++;
            stats.IneligibleMaxRatios.Add(eligibleMax / globalMax);
            if (!index.TryGetRow(globalMaxId, out _)) stats.MaxUnindexedRequests++;
            else if (exclude.Contains(globalMaxId)) stats.MaxExcludedRequests++;
            else stats.MaxFilteredRequests++;
        }
        stats.BaselineInjectedTotal += baselineInjected.Count;
        if (maxInjected <= 0 || eligibleMax <= 0) return;

        var threshold = minInjectedScore * eligibleMax;
        var eligibleCandidates = new List<(int Row, long Id, double Score)>();
        for (var i = 0; i < scores.TouchedCount; i++) {
            var node = scores.TouchedAt(i);
            var score = scores.Get(node);
            if (!double.IsFinite(score) || score < threshold) continue;
            var id = idOfNode(node);
            if (index.TryGetRow(id, out var row) && !IsKept(preInjectInPoolBits, row) && IsKept(keptBits, row))
                eligibleCandidates.Add((row, id, score));
        }
        if (eligibleCandidates.Count > maxInjected) {
            eligibleCandidates.Sort((a, b) => {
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
        if (added > 0 || removed > 0) stats.InjectedChangedRequests++;
    }

    static List<Candidate> SelectWinners(
        VectorIndex index, List<Candidate> scored, int limit, int depth, double diversity,
        IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights,
        RecommenderTuning tuning, bool useFeel, RecommendationFunnelTrace? funnel = null) {
        scored.Sort((a, b) => {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : index.IdAt(a.Row).CompareTo(index.IdAt(b.Row));
        });

        scored = CollapseFranchises(scored, index, seedIds, tuning);
        if (funnel is not null) foreach (var cand in scored) funnel.PostCollapseIds.Add(index.IdAt(cand.Row));

        var pool = scored.Take(Max(limit * 3, limit)).ToList();
        if (funnel is not null) foreach (var cand in pool) funnel.WindowIds.Add(index.IdAt(cand.Row));
        if (pool.Count == 0) return [];
        var span = pool[0].Score - pool[^1].Score;
        var relevance = pool.Select(c => span > 0 ? (c.Score - pool[^1].Score) / span : 1.0).ToList();

        var capped = tuning.FameCapRatio > 0 && seedIds.Count >= 2;
        var targetDepth = Max(depth, limit);
        var feelActive = useFeel && index.Feel is not null;
        Func<int, int, double> similarity = feelActive
            ? (a, b) => Clamp(index.FeelCosineBetween(pool[a].Row, pool[b].Row), 0, 1)
            : (a, b) => Clamp(index.CosineBetween(pool[a].Row, pool[b].Row), 0, 1);
        var target = tuning.ShelfCalibration > 0 && seedIds.Count >= 2
            ? CalibrationTarget(index, seedIds, seedWeights, tuning.ShelfCalibrationJoint)
            : null;
        var picked = target is { } shelf
            ? ShelfCalibration.Order(
            relevance,
            pool.Select(c => ShelfCalibration.Facets(index, c.Row, shelf.TypeCount, shelf.Mix.Length, tuning.ShelfCalibrationJoint)).ToList(),
            shelf.Mix, capped ? pool.Count : limit, tuning.ShelfCalibration, similarity, diversity)
            : EmbeddingMath.SelectDiverse(relevance, similarity, capped ? pool.Count : limit, diversity);
        var winners = picked.Select(i => pool[i]).ToList();
        if (funnel is not null) funnel.PreFameTopIds.AddRange(winners.Take(limit).Select(c => index.IdAt(c.Row)));
        if (!capped) {
            if (funnel is not null) funnel.PostFameTopIds.AddRange(winners.Take(limit).Select(c => index.IdAt(c.Row)));
            if (targetDepth <= winners.Count) return winners;
            var pickedIndices = picked.ToHashSet();
            for (var i = 0; i < pool.Count && winners.Count < targetDepth; i++)
                if (!pickedIndices.Contains(i)) winners.Add(pool[i]);
            for (var i = pool.Count; i < scored.Count && winners.Count < targetDepth; i++) winners.Add(scored[i]);
            return winners;
        }
        var limits = ShelfFame.Limits(
        seedIds.Distinct().Select(id => (index.TryGetRow(id, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0)),
        tuning.FameCapRatio, tuning.FameCapPseudoSeeds);

        var head = ShelfFame.Defer(winners, c => index.PopularityAt(c.Row), limits, limit);
        if (funnel is not null) funnel.PostFameTopIds.AddRange(head.Take(limit).Select(c => index.IdAt(c.Row)));
        if (targetDepth <= head.Count) return head;
        var inHead = head.Select(c => c.Row).ToHashSet();
        var tailCandidates = new List<Candidate>(winners.Count - head.Count + Max(0, scored.Count - pool.Count));
        foreach (var candidate in winners)
            if (!inHead.Contains(candidate.Row)) tailCandidates.Add(candidate);
        if (scored.Count > pool.Count) tailCandidates.AddRange(scored.Skip(pool.Count));
        if (tailCandidates.Count == 0) return head;
        head.AddRange(ShelfFame.Defer(tailCandidates, c => index.PopularityAt(c.Row), limits, targetDepth - head.Count));
        return head;
    }

    static (double[] Mix, int TypeCount)? CalibrationTarget(VectorIndex index, IReadOnlyCollection<long> seedIds, IReadOnlyDictionary<long, double>? seedWeights, bool joint) {
        var typeCount = index.TypeCount;
        var genreCount = index.GenreVocabulary.Count == 0 ? 0 : index.GenreVocabulary.Values.Max() + 1;
        var dims = joint ? typeCount * (genreCount + 1) : typeCount + genreCount;
        var mix = new double[dims];
        var total = 0.0;
        foreach (var id in seedIds.Distinct()) {
            var weight = seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0;
            if (weight <= 0 || !index.TryGetRow(id, out var row)) continue;
            var facets = ShelfCalibration.Facets(index, row, typeCount, dims, joint);
            for (var d = 0; d < dims; d++) mix[d] += weight * facets[d];
            total += weight;
        }
        if (total <= 0) return null;
        for (var d = 0; d < dims; d++) mix[d] /= total;
        return (mix, typeCount);
    }

    static async Task<RankedRecommendationPool> BuildCompactPoolAsync(
        SqliteConnection conn, VectorIndex index, List<Candidate> winners, List<SeedQuery> queries,
        Dictionary<int, double> genreWeightById, TagMath.PreparedProfile tagProfile, IReadOnlyDictionary<int, TagInfo> vocab,
        TagMath.TagScoreLookup tagLookup, TagMath.TagTree tagTree, double cutoff, IReadOnlyDictionary<int, long> coReadSeedByRow,
        IReadOnlyDictionary<int, List<int>> feelQueriesByRow, IReadOnlyDictionary<int, List<long>> coReadSeedsByRow,
        bool stampFranchises, CancellationToken ct) {
        if (winners.Count == 0) return RankedRecommendationPool.Empty;
        var seedRows = await SeedRowsAsync(
        conn,
        winners.Where(w => w.CoRead).Select(w => coReadSeedByRow.GetValueOrDefault(w.Row)).Concat(winners.Where(w => w.CoRead).SelectMany(w => coReadSeedsByRow.GetValueOrDefault(w.Row) ?? [])).Concat(queries.Select(q => q.SeedId ?? 0)),
        ct);
        var seeds = new Dictionary<long, ReasonSeed>(seedRows.Count);
        foreach (var (id, row) in seedRows)
            seeds[id] = new ReasonSeed(id.ToString(Inv), row.Title, row.Thumb);
        foreach (var q in queries)
            if (q.SeedId is { } sid && q.SeedTitle is { Length: > 0 } title && !seeds.ContainsKey(sid))
                seeds[sid] = new ReasonSeed(sid.ToString(Inv), title, null);
        var genreNameCount = index.GenreVocabulary.Count == 0 ? 0 : index.GenreVocabulary.Values.Max() + 1;
        var genreNames = new string?[genreNameCount];
        foreach (var (name, id) in index.GenreVocabulary)
            if (id >= 0 && id < genreNames.Length) genreNames[id] = name;
        var picks = new List<RankedRecommendationPick>(winners.Count);
        var contributions = new List<(int Id, double Contribution)>(32);
        var orderedContribs = new List<(int Id, double Contribution, int Order)>(32);
        var genreMatches = new List<(string Name, double Weight)>(8);
        var seenNames = new HashSet<string>(OrdIgnoreCase);
        foreach (var winner in winners) {
            genreMatches.Clear();
            foreach (var g in index.GenresAt(winner.Row))
                if (genreWeightById.TryGetValue(g, out var weight) && g >= 0 && g < genreNames.Length
                    && genreNames[g] is { } name)
                    genreMatches.Add((name, weight));
            IReadOnlyList<string> matchedGenres;
            if (genreMatches.Count == 0) matchedGenres = [];
            else {

                for (var i = 1; i < genreMatches.Count; i++) {
                    var key = genreMatches[i];
                    var j = i - 1;
                    while (j >= 0 && genreMatches[j].Weight < key.Weight) {
                        genreMatches[j + 1] = genreMatches[j];
                        j--;
                    }
                    genreMatches[j + 1] = key;
                }
                seenNames.Clear();
                var topGenres = new List<string>(Min(4, genreMatches.Count));
                for (var i = 0; i < genreMatches.Count && topGenres.Count < 4; i++)
                    if (seenNames.Add(genreMatches[i].Name)) topGenres.Add(genreMatches[i].Name);
                matchedGenres = topGenres;
            }
            contributions.Clear();

            TagMath.Score(index.TagsAt(winner.Row), tagProfile, tagLookup, contributions, 1.0, tagTree);
            IReadOnlyList<string> candidateTags;
            if (contributions.Count == 0) candidateTags = [];
            else {
                orderedContribs.Clear();
                for (var i = 0; i < contributions.Count; i++)
                    orderedContribs.Add((contributions[i].Id, contributions[i].Contribution, i));
                orderedContribs.Sort(static (a, b) => {
                    var cmp = b.Contribution.CompareTo(a.Contribution);
                    return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                });
                seenNames.Clear();
                var tagNames = new List<string>(orderedContribs.Count);
                for (var i = 0; i < orderedContribs.Count; i++)
                    if (vocab.TryGetValue(orderedContribs[i].Id, out var info) && !info.IsSpoiler && seenNames.Add(info.Name))
                        tagNames.Add(info.Name);
                candidateTags = tagNames.Count == 0 ? [] : tagNames;
            }
            var feelSeed = winner.BestSeedQuery < 0 || winner.Distinctiveness <= cutoff ? null : queries[winner.BestSeedQuery];
            IReadOnlyList<long>? feelSeedIds = null;
            if (feelSeed?.SeedTitle is not null && feelQueriesByRow.TryGetValue(winner.Row, out var fq) && fq.Count > 0) {
                var ids = new List<long>(fq.Count);
                foreach (var q in fq)
                    if (queries[q].SeedId is { } sid && queries[q].SeedTitle is not null && seeds.ContainsKey(sid)) ids.Add(sid);
                if (ids.Count > 0) feelSeedIds = ids;
            }
            IReadOnlyList<long>? coReadSeedIds = null;
            if (winner.CoRead && coReadSeedByRow.TryGetValue(winner.Row, out var primarySeed) && seeds.ContainsKey(primarySeed)) {
                var ids = new List<long> { primarySeed };
                if (coReadSeedsByRow.TryGetValue(winner.Row, out var others))
                    foreach (var sid in others)
                        if (sid != primarySeed && seeds.ContainsKey(sid)) ids.Add(sid);
                coReadSeedIds = ids;
            }
            int? franchiseId = stampFranchises && index.FranchiseAt(winner.Row) is var franchise && franchise != VectorIndex.Unknown
                    ? franchise
                    : null;
            picks.Add(
        new RankedRecommendationPick(
                index.IdAt(winner.Row), index.RatingAt(winner.Row), matchedGenres, candidateTags, winner.AuthorMatch,
                winner.CoRecommended, winner.CoRead, winner.TasteMatch, FranchiseId: franchiseId, FeelSeedIds: feelSeedIds,
                CoReadSeedIds: coReadSeedIds));
        }
        return new RankedRecommendationPool(picks, seeds);
    }

    static async Task<Dictionary<long, (string Title, string? Thumb)>> SeedRowsAsync(SqliteConnection conn, IEnumerable<long> seedIds, CancellationToken ct) {
        var ids = seedIds.Where(id => id > 0).Distinct().ToList();
        var rows = new Dictionary<long, (string Title, string? Thumb)>(ids.Count);
        if (ids.Count == 0) return rows;
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT id, {MangaBakaLocalStore.DisplayTitleSql("dump.series")}, cover_x250_x1 " +
            $"FROM dump.series WHERE id IN ({string.Join(",", ids)})";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (GetString(reader, 1) is { Length: > 0 } title) rows[reader.GetInt64(0)] = (title, GetString(reader, 2));
        return rows;
    }

    Dictionary<long, float[]> GetSeedVectorsCached(RankSharedContext shared, IReadOnlyCollection<long> seedIds) {
        shared.TextSeedVectors ??= new Dictionary<long, float[]>(seedIds.Count);
        shared.LoadedTextSeedVectorIds ??= new HashSet<long>(seedIds.Count);
        List<long>? missing = null;
        foreach (var id in seedIds)
            if (!shared.LoadedTextSeedVectorIds.Contains(id)) (missing ??= []).Add(id);
        if (missing is not null) {
            var fetched = store.GetVectors(missing);
            foreach (var id in missing) shared.LoadedTextSeedVectorIds.Add(id);
            foreach (var (id, vec) in fetched) shared.TextSeedVectors[id] = vec;
        }
        var result = new Dictionary<long, float[]>(seedIds.Count);
        foreach (var id in seedIds)
            if (shared.TextSeedVectors.TryGetValue(id, out var vec)) result[id] = vec;
        return result;
    }

    static Dictionary<int, TagInfo> ReadVocabFromConn(SqliteConnection conn) {
        Dictionary<int, TagInfo> map = [];
        try {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, series_count, is_spoiler, category, name_path FROM main.tag_vocab";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                map[reader.GetInt32(0)] = new TagInfo(
                    reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3) != 0,
                    reader.IsDBNull(4) ? "" : reader.GetString(4),
                    reader.IsDBNull(5) ? "" : reader.GetString(5));
        } catch (SqliteException) { }
        return map;
    }

    static Dictionary<long, byte[]> ReadTagBlobsFromConn(SqliteConnection conn, IReadOnlyCollection<long> ids) {
        var map = new Dictionary<long, byte[]>(ids.Count);
        if (ids.Count == 0) return map;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, tags FROM main.series_tags WHERE id IN ({string.Join(",", ids)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (reader.GetValue(1) is byte[] blob) map[reader.GetInt64(0)] = blob;
        return map;
    }

    static Dictionary<long, byte[]> ReadTagBlobsWithIndex(SqliteConnection conn, IReadOnlyCollection<long> ids, VectorIndex? index) {
        var map = new Dictionary<long, byte[]>(ids.Count);
        if (ids.Count == 0) return map;
        List<long>? missing = null;
        if (index is not null)
            foreach (var id in ids)
                if (index.TryGetRow(id, out var row)) {
                    var span = index.TagsAt(row);
                    if (!span.IsEmpty) map[id] = span.ToArray();
                } else (missing ??= []).Add(id);
        else missing = ids is List<long> list ? list : [.. ids];
        if (missing is { Count: > 0 }) foreach (var (id, blob) in ReadTagBlobsFromConn(conn, missing)) map[id] = blob;
        return map;
    }

    static Dictionary<long, byte[]> GetSeedTagBlobsCached(SqliteConnection conn, RankSharedContext shared, IReadOnlyCollection<long> seedIds, VectorIndex? index) {
        shared.SeedTagBlobs ??= new Dictionary<long, byte[]>(seedIds.Count);
        shared.LoadedSeedTagIds ??= new HashSet<long>(seedIds.Count);
        List<long>? missing = null;
        foreach (var id in seedIds) {
            if (shared.LoadedSeedTagIds.Contains(id)) continue;
            if (index is not null && index.TryGetRow(id, out var row)) {
                shared.LoadedSeedTagIds.Add(id);
                var span = index.TagsAt(row);
                if (!span.IsEmpty) shared.SeedTagBlobs[id] = span.ToArray();
            } else (missing ??= []).Add(id);
        }
        if (missing is not null) {
            var fetched = ReadTagBlobsFromConn(conn, missing);
            foreach (var id in missing) shared.LoadedSeedTagIds.Add(id);
            foreach (var (id, blob) in fetched) shared.SeedTagBlobs[id] = blob;
        }
        var result = new Dictionary<long, byte[]>(seedIds.Count);
        foreach (var id in seedIds)
            if (shared.SeedTagBlobs.TryGetValue(id, out var blob)) result[id] = blob;
        return result;
    }

    static async Task EnsureSeedDumpRowsAsync(
        SqliteConnection conn, string browseTable, RankSharedContext shared, IReadOnlyCollection<long> seedIds,
        VectorIndex? index, CancellationToken ct) {
        shared.SeedDumpRows ??= new Dictionary<long, SeedDumpRow>(seedIds.Count);
        shared.LoadedSeedDumpIds ??= new HashSet<long>(seedIds.Count);
        List<long>? missingIndexed = null;
        List<long>? missingUnindexed = null;
        foreach (var id in seedIds) {
            if (!shared.LoadedSeedDumpIds.Add(id)) continue;
            if (index is not null && index.TryGetRow(id, out _)) (missingIndexed ??= []).Add(id);
            else (missingUnindexed ??= []).Add(id);
        }
        if (missingIndexed is { Count: > 0 }) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT id, title FROM dump.{browseTable} WHERE id IN ({string.Join(",", missingIndexed)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                shared.SeedDumpRows[reader.GetInt64(0)] = new SeedDumpRow([], [], [], GetString(reader, 1));
        }
        if (missingUnindexed is { Count: > 0 }) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT id, genres, authors, artists, title FROM dump.{browseTable} WHERE id IN ({string.Join(",", missingUnindexed)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) {
                var genres = ParseStringArray(GetString(reader, 1));
                List<string> authors = [];
                foreach (var a in ParseStringArray(GetString(reader, 2)))
                    if (CreditNames.IsPerson(a)) authors.Add(a);
                List<string> artists = [];
                foreach (var a in ParseStringArray(GetString(reader, 3)))
                    if (CreditNames.IsPerson(a)) artists.Add(a);
                shared.SeedDumpRows[reader.GetInt64(0)] = new SeedDumpRow(genres, authors, artists, GetString(reader, 4));
            }
        }
    }

    static (Dictionary<int, double> GenreWeightById, HashSet<int> AuthorIds) BuildProfileFromIndexAndCache(
        VectorIndex index, Dictionary<long, SeedDumpRow> seedRows, IReadOnlyCollection<long> libraryIds,
        IReadOnlyDictionary<long, double>? seedWeights, bool creditsIncludeArtists) {
        Dictionary<int, double> genreWeightById = [];
        HashSet<int> authorIds = [];
        if (libraryIds.Count == 0) return (genreWeightById, authorIds);
        var seen = new HashSet<long>(libraryIds.Count);
        var perSeedIndexed = new List<(int Row, double Weight)>();
        var perSeedFallback = new List<(IReadOnlyList<string> Genres, double Weight)>();
        var total = 0.0;
        foreach (var id in libraryIds) {
            if (!seen.Add(id)) continue;
            if (index.TryGetRow(id, out var row)) {
                var weight = Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
                perSeedIndexed.Add((row, weight));
                total += weight;
                foreach (var authorId in index.AuthorsAt(row)) authorIds.Add(authorId);
                if (creditsIncludeArtists) foreach (var artistId in index.ArtistsAt(row)) authorIds.Add(artistId);
            } else if (seedRows.TryGetValue(id, out var dumpRow)) {
                var weight = Max(0, seedWeights?.GetValueOrDefault(id, 1.0) ?? 1.0);
                perSeedFallback.Add((dumpRow.Genres, weight));
                total += weight;
                foreach (var name in dumpRow.Authors)
                    if (index.TryGetAuthorId(name, out var authorId)) authorIds.Add(authorId);
                if (creditsIncludeArtists)
                    foreach (var name in dumpRow.Artists)
                        if (index.TryGetAuthorId(name, out var artistId)) authorIds.Add(artistId);
            }
        }
        if (total <= 0) return (genreWeightById, authorIds);
        foreach (var (row, weight) in perSeedIndexed) {
            var share = weight / total;
            foreach (var genreId in index.GenresAt(row))
                genreWeightById[genreId] = genreWeightById.GetValueOrDefault(genreId) + share;
        }
        foreach (var (genres, weight) in perSeedFallback) {
            var share = weight / total;
            foreach (var g in genres)
                if (index.TryGetGenreId(g, out var genreId))
                    genreWeightById[genreId] = genreWeightById.GetValueOrDefault(genreId) + share;
        }
        return (genreWeightById, authorIds);
    }

    static Dictionary<long, string> GetTitlesFromCache(Dictionary<long, SeedDumpRow> seedRows, IEnumerable<long> ids) {
        Dictionary<long, string> titles = [];
        foreach (var id in ids)
            if (seedRows.TryGetValue(id, out var row) && row.Title is { Length: > 0 } title) titles[id] = title;
        return titles;
    }

    class AsciiNoCaseComparer : IEqualityComparer<string> {
        public static readonly AsciiNoCaseComparer Instance = new();
        public bool Equals(string? x, string? y) {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
                if (FoldAscii(x[i]) != FoldAscii(y[i])) return false;
            return true;
        }
        public int GetHashCode(string obj) {
            var hc = new HashCode();
            for (var i = 0; i < obj.Length; i++) hc.Add(FoldAscii(obj[i]));
            return hc.ToHashCode();
        }
        static char FoldAscii(char c) => (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;
    }

    static async Task<List<long>> GetDuplicateIdsCachedAsync(
        SqliteConnection conn, string browseTable, RankSharedContext shared, IReadOnlyDictionary<long, string> seedTitles,
        HashSet<long> already, CancellationToken ct) {
        List<long> duplicates = [];
        if (seedTitles.Count == 0) return duplicates;

        shared.DuplicatesByTitle ??= new Dictionary<string, List<(long Id, string NormalizedTitle)>>(AsciiNoCaseComparer.Instance);
        shared.LoadedDuplicateTitles ??= new HashSet<string>(AsciiNoCaseComparer.Instance);
        var wanted = new HashSet<string>(Ord);
        var laneTitles = new HashSet<string>(AsciiNoCaseComparer.Instance);
        List<string>? missingTitles = null;
        foreach (var title in seedTitles.Values) {
            var norm = SeriesIdentity.NormalizeTitle(title);
            if (norm.Length > 0) {
                wanted.Add(norm);
                laneTitles.Add(title);
            }
            if (shared.LoadedDuplicateTitles.Add(title)) (missingTitles ??= []).Add(title);
        }
        if (wanted.Count == 0) return duplicates;
        if (missingTitles is { Count: > 0 }) {
            using var cmd = conn.CreateCommand();
            var names = new List<string>(missingTitles.Count);
            for (var i = 0; i < missingTitles.Count; i++) {
                var name = $"$t{i}";
                names.Add(name);
                cmd.Parameters.AddWithValue(name, missingTitles[i]);
            }

            cmd.CommandText =
                $"SELECT id, title FROM dump.{browseTable} " +
                $"WHERE state = 'active' AND title COLLATE NOCASE IN ({string.Join(",", names)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (GetString(reader, 1) is { Length: > 0 } title) {
                    var norm = SeriesIdentity.NormalizeTitle(title);
                    if (norm.Length == 0) continue;
                    if (!shared.DuplicatesByTitle.TryGetValue(title, out var list)) shared.DuplicatesByTitle[title] = list = [];
                    list.Add((reader.GetInt64(0), norm));
                }
        }
        foreach (var title in laneTitles)
            if (shared.DuplicatesByTitle.TryGetValue(title, out var entries))
                foreach (var (id, norm) in entries)
                    if (!already.Contains(id) && wanted.Contains(norm)) duplicates.Add(id);
        return duplicates;
    }

    static IReadOnlyList<string> ParseStringArray(string? json) {
        if (Blank(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; } catch (JsonException) { return []; }
    }

    static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
