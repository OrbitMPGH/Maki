namespace Maki.Api.Services;

public record RecommendationsResult(
    IReadOnlyList<MangaBakaRecommendation> Related, IReadOnlyList<MangaBakaRecommendation> Similar, DateTime GeneratedAt,
    int Page = 0, bool HasMore = false, string? PoolVersion = null, bool RestartRequired = false, int TotalSimilar = 0,
    int? NextCursor = null);

internal sealed record RankedCandidates(
    IReadOnlyList<RankedRecommendationPick> Picks, IReadOnlyList<MangaBakaRecommendation> Related,
    IReadOnlyDictionary<long, ReasonSeed> Seeds, IReadOnlyList<MangaBakaRecommendation>? Hydrated);

public record RecommendationRequest(
    IReadOnlyList<long>? SeedIds = null, RecommendationFilters? Filters = null, double Obscurity = 0, bool Refresh = false,
    int Page = 0, double Diversity = 0, string? PoolVersion = null, int? Cursor = null);

public class RecommendationService(
    IServiceScopeFactory scopeFactory, MangaBakaLocalStore store, SemanticRecommender semantic, SeedWeightService seedWeights,
    IAppSettings settings, ILogger<RecommendationService> logger, KnownTitleTuning? knownTitles = null,
    PageShareCache? pageShareCache = null, EaseCache? easeCache = null,
    FeelVectorOptions? feelOptions = null, FeelPageShare? feelPageShare = null) {
    readonly KnownTitleTuning _known = knownTitles ?? KnownTitleTuning.Default;
    const int PageSize = 40;
    const int CalibrationLimit = 200;
    internal const int MaxSeeds = 100;
    internal const int MaxPage = 1000;
    internal static RecommendationRequest Normalize(RecommendationRequest request) => request with {
        SeedIds = request.SeedIds?.Distinct().Take(MaxSeeds).ToList(),
        Obscurity = Clamp(double.IsFinite(request.Obscurity) ? request.Obscurity : 0, -1, 1),
        Diversity = Clamp(double.IsFinite(request.Diversity) ? request.Diversity : 0, 0, 1),
        Page = Clamp(request.Page, 0, MaxPage),
        Cursor = request.Cursor is int cursor ? Clamp(cursor, 0, PoolSize) : null};
    internal const int PoolSize = 1000;
    const int FallbackPoolSize = 200;
    const int CacheSlots = 16;
    const int RailCacheSlots = 24;
    static readonly TimeSpan CacheFor = Hours(12);
    const int FranchiseSpacing = 8;
    readonly object _poolsGate = new();
    readonly SemaphoreSlim _scanGate = new(1, 1);
    readonly Dictionary<string, PoolBuild> _building = [];
    readonly string _instanceId = Guid.NewGuid().ToString("N")[..8];
    long _nextBuildId;
    internal int PendingBuilds {
        get {
            lock (_poolsGate) return _building.Count;
        }
    }

    class PoolBuild {
        public Task<CachedRecommendationPool> Task { get; set; } = null!;
        public int Waiters { get; set; }
        public bool Scanning { get; set; }
        public CancellationTokenSource Abandoned { get; } = new();
    }
    readonly RecommendationPoolCache _pools = new(CacheSlots, RailCacheSlots, CacheFor);
    public int ReleaseIdlePools(TimeSpan railIdleFor, TimeSpan interactiveIdleFor) {
        lock (_poolsGate) return _pools.ReleaseIdle(railIdleFor, interactiveIdleFor);
    }

    public Task<RecommendationsResult> GetAsync(
        RecommendationRequest request, ICurrentUser scope, CancellationToken ct = default,
        PoolOrigin origin = PoolOrigin.Interactive) =>
        GetAsync(request, scope, ct, origin, skipRelated: false, poolSizeOverride: null);
    async Task<IReadOnlyList<long>> WithinCeilingAsync(IReadOnlyList<long> chosen, IReadOnlyCollection<long> owned, string? maxContentRating, CancellationToken ct) {
        var allowed = ContentRating.Allowed(maxContentRating);
        var shelf = owned.ToHashSet();
        var unowned = chosen.Where(id => !shelf.Contains(id)).ToList();
        if (unowned.Count == 0 || allowed.Count == ContentRating.All.Length) return chosen;
        var visible = (await store.GetByIdsAsync(unowned, allowed, ct))
            .Select(r => long.TryParse(r.ProviderId, out var id) ? id : 0)
            .ToHashSet();
        return chosen.Where(id => shelf.Contains(id) || visible.Contains(id)).ToList();
    }

    record PoolInputs(
        RecommendationRequest Request, string BaseKey, IReadOnlyList<long> Seeds, IReadOnlyList<long> LibraryIds,
        RecommendationFilters Filters, IReadOnlyDictionary<long, double> SeedWeight, IReadOnlyDictionary<long, double> Avoided,
        bool CoGraph, bool CoRead, bool TasteVectors, bool Ease, bool PageShare, bool Lanes, bool FeelVectors,
        IReadOnlyDictionary<long, double> Demote, IReadOnlySet<long> KnownExcluded, int PoolSize, HashSet<long> Suppressed);
    async Task<PoolInputs?> PrepareAsync(
        RecommendationRequest request, ICurrentUser scope, CancellationToken ct,
        PoolOrigin origin, bool skipRelated, int? poolSizeOverride) {
        request = Normalize(request);
        if (!await store.IsAvailableAsync(ct)) throw new LocalCatalogueUnavailableException("error.recommendation.needsLocalDb");

        SeedSnapshot snapshot;
        HashSet<long> suppressed;
        using (var dbScope = scopeFactory.CreateScope()) {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
            suppressed = await RecommendationFeedbackService.SuppressedAsync(db, scope.UserId, ct);

            suppressed.UnionWith(await RecommendationFeedbackService.LikedAsync(db, scope.UserId, ct));
        }
        var seeded = snapshot.Effective;
        var libraryIds = seeded.LibraryIds;
        var seedWeight = seeded.Weights;

        var filters = request.Filters ?? RecommendationFilters.None;
        filters = filters with {
            ContentRatings = filters.ContentRatings is { Count: > 0 } requested ? ContentRating.Clamp(requested, scope.MaxContentRating) : ContentRating.Allowed(scope.MaxContentRating)};

        var hidden = snapshot.Observed.LibraryIds.ToHashSet();
        hidden.ExceptWith(snapshot.Observed.EligibleIds);
        IReadOnlyList<long> seeds = request.SeedIds is { Count: > 0 } chosen
            ? await WithinCeilingAsync(
                chosen.Where(id => !hidden.Contains(id)).Distinct().OrderBy(id => id).ToList(),
                snapshot.Observed.LibraryIds, scope.MaxContentRating, ct)
            : seeded.EligibleIds;
        if (seeds.Count == 0) return null;

        var weightKey = string.Join(",", seeds.Where(seedWeight.ContainsKey).Select(id => $"{id}:{seedWeight[id]:F1}"));

        var coGraph = await CoGraphEnabledAsync(ct);
        var coRead = await CoReadEnabledAsync(ct);

        var tasteVectors = await TasteEnabledAsync(ct);
        var ease = await EaseEnabledAsync(ct);
        var pageShare = await PageShareEnabledAsync(ct);
        var feelVectors = await FeelEnabledAsync(ct);

        var pageShareKey = pageShare ? $"1.{pageShareCache?.Generation ?? 0}.{feelPageShare?.Cache.Generation ?? 0}" : "0";

        var feelKey = feelVectors ? $"1.{FeelArtifactStamp()}" : "0";

        var indexGeneration = semantic.IndexGeneration;

        var avoidKey = string.Join(",", snapshot.Avoided.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value:F1}"));

        var (knownExcluded, demote) = await KnownAsync(snapshot, ct);
        var demoteKey = demote.Count == 0
            ? ""
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", demote.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value:F2}")))))[..16];
        var knownKey = knownExcluded.Count == 0
            ? ""
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", knownExcluded.Order()))))[..16];

        var lanes = request.SeedIds is not { Count: > 0 } && origin is PoolOrigin.Interactive or PoolOrigin.Weekly;
        var effectivePoolSize = poolSizeOverride is int overrideSize ? Clamp(overrideSize, PageSize, PoolSize) : PoolSize;
        var baseKey = $"{string.Join(",", seeds)}|lib:{string.Join(",", libraryIds)}|{FilterKey(filters)}" +
                      $"|o:{request.Obscurity:F2}|d:{request.Diversity:F2}|w:{weightKey}" +
                      $"|g:{(coGraph ? 1 : 0)}|c:{(coRead ? 1 : 0)}|t:{(tasteVectors ? 1 : 0)}" +
                      $"|e:{(ease ? $"1.{easeCache?.Generation ?? 0}" : "0")}|p:{pageShareKey}|a:{avoidKey}|k:{demoteKey}|x:{knownKey}" +
                      $"|l:{(lanes ? 1 : 0)}|f:{feelKey}|ix:{indexGeneration}" +
                      (skipRelated || effectivePoolSize != PoolSize ? $"|sr:{(skipRelated ? 1 : 0)}|sz:{effectivePoolSize}" : "");
        return new PoolInputs(
            request, baseKey, seeds, libraryIds, filters, seedWeight, snapshot.Avoided, coGraph, coRead,
            tasteVectors, ease, pageShare, lanes, feelVectors, demote, knownExcluded, effectivePoolSize, suppressed);
    }

    Task<CachedRecommendationPool> PoolAsync(PoolInputs inputs, PoolOrigin origin, bool refresh, bool skipRelated, CancellationToken ct) {
        var dumpStamp = store.DumpStamp();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{inputs.BaseKey}|dump:{dumpStamp}")));
        return GetOrBuildPoolAsync(
            key, origin, refresh, inputs.Seeds, inputs.LibraryIds, inputs.Filters, inputs.Request, inputs.SeedWeight,
            inputs.Avoided, inputs.CoGraph, inputs.CoRead, inputs.TasteVectors, inputs.Ease, inputs.PageShare, inputs.Lanes,
            inputs.FeelVectors, inputs.Demote, inputs.KnownExcluded, dumpStamp, skipRelated, inputs.PoolSize, ct);
    }

    internal async Task<RankedCandidates?> RankAsync(
        RecommendationRequest request, ICurrentUser scope, CancellationToken ct,
        PoolOrigin origin, bool skipRelated, int? poolSizeOverride) {
        var inputs = await PrepareAsync(request, scope, ct, origin, skipRelated, poolSizeOverride);
        if (inputs is null) return null;
        var pool = await PoolAsync(inputs, origin, refresh: false, skipRelated, ct);
        if (!string.Equals(store.DumpStamp(), pool.DumpStamp, Ordinal))
            pool = await PoolAsync(inputs, origin, refresh: false, skipRelated, ct);
        var suppressed = inputs.Suppressed;
        var related = pool.Related.Where(p => !suppressed.Contains(CatalogueId(p))).ToList();
        if (pool.CompactSimilar is { } compact)
            return new RankedCandidates(
                compact.Where(p => !suppressed.Contains(p.SeriesId)).ToList(), related,
                pool.Seeds ?? new Dictionary<long, ReasonSeed>(), Hydrated: null);
        var hydrated = pool.HydratedSimilar!.Where(p => !suppressed.Contains(CatalogueId(p))).ToList();
        var asRanks = hydrated.Select(
        p => new RankedRecommendationPick(
            CatalogueId(p), p.Rating ?? 0, p.MatchedGenres, p.MatchedTags, p.AuthorMatch, p.CoRecommended, p.CoRead, p.TasteMatch,
            p.FranchiseId, FeelSeedIds: ParseId(p.BecauseOfId) is long feel ? [feel] : null,
            CoReadSeedIds: ParseId(p.CoReadWithId) is long co ? [co] : null)).ToList();
        return new RankedCandidates(asRanks, related, new Dictionary<long, ReasonSeed>(), hydrated);
    }

    internal async Task<IReadOnlyList<MangaBakaRecommendation>> HydrateAsync(RankedCandidates ranked, IReadOnlyList<RankedRecommendationPick> chosen, CancellationToken ct) {
        if (chosen.Count == 0) return [];
        if (ranked.Hydrated is { } hydrated) {
            var byId = hydrated.GroupBy(CatalogueId).ToDictionary(g => g.Key, g => g.First());
            return chosen.Select(c => byId.GetValueOrDefault(c.SeriesId)).OfType<MangaBakaRecommendation>().ToList();
        }
        return await store.HydratePicksAsync(chosen, ranked.Seeds, ct);
    }

    static long? ParseId(string? id) => long.TryParse(id, out var parsed) && parsed > 0 ? parsed : null;
    internal async Task<RecommendationsResult> GetAsync(
        RecommendationRequest request, ICurrentUser scope, CancellationToken ct,
        PoolOrigin origin, bool skipRelated, int? poolSizeOverride) {
        var inputs = await PrepareAsync(request, scope, ct, origin, skipRelated, poolSizeOverride);
        if (inputs is null) return new RecommendationsResult([], [], UtcNow);
        request = inputs.Request;
        var baseKey = inputs.BaseKey;
        var suppressed = inputs.Suppressed;
        var forceRestart = false;
        for (var attempt = 0; attempt < 2; attempt++) {
            var dumpStamp = store.DumpStamp();
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{baseKey}|dump:{dumpStamp}")));
            var pool = await GetOrBuildPoolAsync(
                key, origin, request.Refresh && attempt == 0, inputs.Seeds, inputs.LibraryIds, inputs.Filters, request,
                inputs.SeedWeight, inputs.Avoided, inputs.CoGraph, inputs.CoRead, inputs.TasteVectors, inputs.Ease,
                inputs.PageShare, inputs.Lanes, inputs.FeelVectors, inputs.Demote, inputs.KnownExcluded, dumpStamp,
                skipRelated, inputs.PoolSize, ct);

            var version = $"{key[..16]}:{_instanceId}:{pool.BuildId}";
            var restart = forceRestart || (request.PoolVersion is { Length: > 0 } paging && paging != version);
            var page = restart ? 0 : Max(0, request.Page);
            var cursor = restart ? null : request.Cursor;
            var relatedVisible = pool.Related.Where(p => !suppressed.Contains(CatalogueId(p))).ToList();
            if (pool.CompactSimilar is { } compact) {
                if (page == 0 && cursor is null && Volatile.Read(ref pool.Page0) is { } page0
                    && !SuppressedHitsPrefix(compact, page0.NextCursor, suppressed)) {
                    if (attempt == 0 && !string.Equals(store.DumpStamp(), pool.DumpStamp, Ordinal)) {
                        forceRestart = true;
                        continue;
                    }
                    var page0Total = suppressed.Count == 0 ? page0.TotalCount : CountVisible(compact, suppressed);
                    return new RecommendationsResult(
                        relatedVisible, page0.Items, pool.GeneratedAt, Page: 0, HasMore: page0Total > page0.Items.Count,
                        PoolVersion: version, RestartRequired: restart, TotalSimilar: page0Total, NextCursor: page0.NextCursor);
                }
                var (visiblePrefix, skipCount, takeCount, nextCursor, hasMore, totalVisible) =
                    SliceStablePool(compact, static p => p.SeriesId, suppressed, page, cursor);
                var slice = RecommendationReasons.BalanceSlice(visiblePrefix, skipCount, takeCount);
                var hydrated = await store.HydratePicksAsync(slice, pool.Seeds!, ct);
                if (attempt == 0 && !string.Equals(store.DumpStamp(), pool.DumpStamp, Ordinal)) {
                    forceRestart = true;
                    continue;
                }
                if (page == 0 && cursor is null && !SuppressedHitsPrefix(compact, nextCursor, suppressed))
                    Volatile.Write(ref pool.Page0, new CachedHydratedPage0(hydrated, nextCursor, hasMore, compact.Count));
                return new RecommendationsResult(
                    relatedVisible, hydrated, pool.GeneratedAt, Page: page, HasMore: hasMore, PoolVersion: version,
                    RestartRequired: restart, TotalSimilar: totalVisible, NextCursor: nextCursor);
            }
            var prehydrated = pool.HydratedSimilar!;
            var (hydratedPrefix, hSkip, hTake, hNextCursor, hHasMore, hTotal) =
                SliceStablePool(prehydrated, CatalogueId, suppressed, page, cursor);
            var balanced = RecommendationReasons.Balance(hydratedPrefix);
            return new RecommendationsResult(
                relatedVisible, balanced.Skip(hSkip).Take(hTake).ToList(), pool.GeneratedAt, Page: page, HasMore: hHasMore,
                PoolVersion: version, RestartRequired: restart, TotalSimilar: hTotal, NextCursor: hNextCursor);
        }
        throw new InvalidOperationException("Unreachable recommendation pool retry state.");
    }

    static (List<T> VisiblePrefix, int Skip, int Take, int NextCursor, bool HasMore, int TotalVisible)
        SliceStablePool<T>(IReadOnlyList<T> pool, Func<T, long> idOf, HashSet<long> suppressed, int page, int? cursor) {
        var startIndex = cursor is int c ? Clamp(c, 0, pool.Count) : (page == 0 ? 0 : -1);
        List<T> visiblePrefix = [];
        var skip = 0;
        var take = 0;
        var nextCursor = pool.Count;
        var hasMore = false;
        var totalVisible = 0;
        var legacySkip = page * PageSize;
        for (var i = 0; i < pool.Count; i++) {
            var item = pool[i];
            if (suppressed.Contains(idOf(item))) continue;
            totalVisible++;
            if (startIndex >= 0)
                if (i < startIndex) {
                    visiblePrefix.Add(item);
                    skip++;
                } else if (take < PageSize) {
                    visiblePrefix.Add(item);
                    take++;
                    nextCursor = i + 1;
                } else hasMore = true;
            else if (skip < legacySkip) {
                    visiblePrefix.Add(item);
                    skip++;
                } else if (take < PageSize) {
                    visiblePrefix.Add(item);
                    take++;
                    nextCursor = i + 1;
                } else hasMore = true;
        }
        return (visiblePrefix, skip, take, nextCursor, hasMore, totalVisible);
    }

    static bool SuppressedHitsPrefix(IReadOnlyList<RankedRecommendationPick> compact, int prefixEnd, HashSet<long> suppressed) {
        if (suppressed.Count == 0) return false;
        var end = Min(prefixEnd, compact.Count);
        for (var i = 0; i < end; i++)
            if (suppressed.Contains(compact[i].SeriesId)) return true;
        return false;
    }

    static int CountVisible(IReadOnlyList<RankedRecommendationPick> compact, HashSet<long> suppressed) {
        var count = 0;
        for (var i = 0; i < compact.Count; i++)
            if (!suppressed.Contains(compact[i].SeriesId)) count++;
        return count;
    }

    async Task<CachedRecommendationPool> GetOrBuildPoolAsync(
        string key, PoolOrigin origin, bool refresh, IReadOnlyList<long> seeds, IReadOnlyList<long> libraryIds,
        RecommendationFilters filters, RecommendationRequest request, IReadOnlyDictionary<long, double> seedWeight,
        IReadOnlyDictionary<long, double> avoided, bool coGraph, bool coRead, bool tasteVectors, bool ease, bool pageShare,
        bool lanes, bool feelVectors, IReadOnlyDictionary<long, double> demote, IReadOnlySet<long> knownExcluded,
        string dumpStamp, bool skipRelated, int poolSize, CancellationToken ct) {

        CachedRecommendationPool? pool = null;
        PoolBuild? build = null;
        lock (_poolsGate)
            if (!refresh && _pools.TryGet(key, origin, out var hit)) pool = hit;
            else {
                if (!_building.TryGetValue(key, out build)) {
                    var created = new PoolBuild();
                    created.Task = Task.Run(
        () => BuildPoolAsync(
                        key, created, origin, seeds, libraryIds, filters, request, seedWeight, avoided, coGraph, coRead,
                        tasteVectors, ease, pageShare, lanes, feelVectors, demote, knownExcluded, dumpStamp, skipRelated, poolSize));
                    _building[key] = created;
                    build = created;
                }
                build.Waiters++;
            }
        if (pool is not null) return pool;
        try { return await build!.Task.WaitAsync(ct); } finally {
            lock (_poolsGate)
                if (--build!.Waiters == 0 && !build.Scanning && !build.Task.IsCompleted) {
                    build.Abandoned.Cancel();
                    if (_building.TryGetValue(key, out var current) && ReferenceEquals(current, build)) _building.Remove(key);
                }
        }
    }

    async Task<CachedRecommendationPool> BuildPoolAsync(
        string key, PoolBuild self, PoolOrigin origin, IReadOnlyList<long> seeds, IReadOnlyList<long> libraryIds,
        RecommendationFilters filters, RecommendationRequest request, IReadOnlyDictionary<long, double> seedWeight,
        IReadOnlyDictionary<long, double> avoided, bool coGraph, bool coRead, bool tasteVectors, bool ease, bool pageShare,
        bool lanes, bool feelVectors, IReadOnlyDictionary<long, double> demote, IReadOnlySet<long> known, string dumpStamp,
        bool skipRelated, int poolSize) {
        try {
            var started = UtcNow;
            var buildId = Interlocked.Increment(ref _nextBuildId);
            var exclude = new HashSet<long>(libraryIds.Concat(seeds));
            var owned = libraryIds.Concat(seeds).Concat(known).ToHashSet();
            IReadOnlyList<MangaBakaRecommendation> related = [];
            RankedRecommendationPool? compact = null;
            IReadOnlyList<MangaBakaRecommendation>? similar = null;
            var mode = "genre";
            var entered = false;
            await _scanGate.WaitAsync(self.Abandoned.Token);
            entered = true;
            try {
                lock (_poolsGate) {
                    self.Abandoned.Token.ThrowIfCancellationRequested();
                    self.Scanning = true;
                }
                var semanticReady = semantic.IsReady();
                if (semanticReady) {

                    semantic.PrefetchCaches(
                        coGraph: coGraph, coRead: coRead, ease: ease, common: pageShare,
                        feel: feelVectors ? null : false, seedCount: seeds.Count);
                }
                if (!skipRelated) {
                    related = await store.GetRelatedAsync(seeds, exclude, filters.ContentRatings, CancellationToken.None);
                    foreach (var r in related) exclude.Add(long.Parse(r.ProviderId));
                }

                exclude.UnionWith(known);

                if (semanticReady && semantic.SupportsCompactPool)
                    compact = await semantic.GetSimilarPoolAsync(
                        seeds, exclude, CalibrationLimit, poolSize, filters, request.Obscurity,
                        seedWeight.Count > 0 ? seedWeight : null, avoided.Count > 0 ? avoided : null, request.Diversity,
                        coGraph: coGraph, coRead: coRead, taste: tasteVectors, ease: ease,
                        demote: demote.Count > 0 ? demote : null, common: pageShare, lanes: lanes, stampFranchises: true,
                        feel: feelVectors ? null : false, ct: CancellationToken.None);
                if (compact is null || compact.Picks.Count == 0) {
                    similar = semanticReady && !semantic.SupportsCompactPool
                        ? await semantic.GetSimilarAsync(
                        seeds, exclude, CalibrationLimit, filters, request.Obscurity, seedWeight.Count > 0 ? seedWeight : null,
                        avoided.Count > 0 ? avoided : null, request.Diversity, coGraph: coGraph, coRead: coRead,
                        taste: tasteVectors, ease: ease, demote: demote.Count > 0 ? demote : null, common: pageShare,
                        lanes: lanes, feel: feelVectors ? null : false, ct: CancellationToken.None)
                        : [];
                    mode = similar.Count > 0 ? "semantic" : "genre";
                    if (similar.Count == 0) {

                        similar = await store.GetSimilarAsync(seeds, exclude, FallbackPoolSize, filters, CancellationToken.None);
                    }
                }
            } finally { if (entered) _scanGate.Release(); }

            if (compact is { Picks.Count: > 0 }) {
                var editionsTask = store.GetOwnedEditionIdsAsync(owned, compact.Picks.Select(p => p.SeriesId).ToList(), CancellationToken.None);
                var relatedFranchisesTask = related.Count > 0
                    ? semantic.FranchisesAsync(related.Select(CatalogueId).Where(id => id > 0).ToList(), CancellationToken.None)
                    : null;
                var compactEditions = await editionsTask;
                var picks = compactEditions.Count > 0
                    ? compact.Picks.Where(p => !compactEditions.Contains(p.SeriesId)).ToList()
                    : compact.Picks;
                if (relatedFranchisesTask is not null) related = WithFranchises(related, await relatedFranchisesTask);
                logger.LogInformation(
                    "Computed recommendations for {SeedCount} seed(s) in {Elapsed:F1}s: {Related} related, {Similar} similar (semantic)",
                    seeds.Count, (UtcNow - started).TotalSeconds, related.Count, picks.Count);
                var spreadPicks = Spread(picks);
                var compactPool = new CachedRecommendationPool(related, spreadPicks, compact.Seeds, HydratedSimilar: null, UtcNow, buildId, dumpStamp);
                lock (_poolsGate) _pools.Store(key, compactPool, origin);
                return compactPool;
            }
            similar ??= [];
            var hydratedEditions = await store.GetOwnedEditionIdsAsync(owned, similar.Select(CatalogueId).Where(id => id > 0).ToList(), CancellationToken.None);
            if (hydratedEditions.Count > 0) similar = similar.Where(p => !hydratedEditions.Contains(CatalogueId(p))).ToList();
            logger.LogInformation(
                "Computed recommendations for {SeedCount} seed(s) in {Elapsed:F1}s: {Related} related, {Similar} similar ({Mode})",
                seeds.Count, (UtcNow - started).TotalSeconds, related.Count, similar.Count, mode);

            var franchises = await semantic.FranchisesAsync(related.Concat(similar).Select(CatalogueId).Where(id => id > 0).ToList(), CancellationToken.None);
            related = WithFranchises(related, franchises);
            similar = Spread(WithFranchises(similar, franchises));
            var pool = new CachedRecommendationPool(related, CompactSimilar: null, Seeds: null, similar, UtcNow, buildId, dumpStamp);
            lock (_poolsGate) _pools.Store(key, pool, origin);
            return pool;
        } finally {
            lock (_poolsGate)
                if (_building.TryGetValue(key, out var current) && ReferenceEquals(current, self)) _building.Remove(key);
        }
    }

    async Task<(IReadOnlySet<long> Excluded, IReadOnlyDictionary<long, double> Demote)> KnownAsync(SeedSnapshot snapshot, CancellationToken ct) {
        HashSet<long> excluded = [];
        Dictionary<long, double> demote = [];
        var watched = snapshot.WatchedAnime;
        if (!_known.Active || watched.Count == 0) return (excluded, demote);
        if (_known.WatchedAnime == KnownTitleMode.Exclude) excluded.UnionWith(watched);
        else if (_known.WatchedAnime == KnownTitleMode.Demote && _known.WatchedDemotion > 0)
            foreach (var id in watched) demote[id] = _known.WatchedDemotion;
        if (_known.UnwatchedWeight > 0) {
            var aired = await store.GetAiredAnimeRanksAsync(_known.UnwatchedMaxRank, ct);
            var watchedFamous = aired.Keys.Count(watched.Contains);
            foreach (var (id, rank) in aired) {
                if (watched.Contains(id)) continue;
                var strength = _known.UnwatchedStrength(rank, watchedFamous, aired.Count);
                if (strength > 0) demote[id] = _known.UnwatchedWeight * strength;
            }
        }
        return (excluded, demote);
    }

    static long CatalogueId(MangaBakaRecommendation pick) => long.TryParse(pick.ProviderId, out var id) ? id : 0;
    static IReadOnlyList<MangaBakaRecommendation> WithFranchises(IReadOnlyList<MangaBakaRecommendation> picks, IReadOnlyDictionary<long, int> franchises) =>
        franchises.Count == 0
            ? picks
            : picks
                .Select(p => franchises.TryGetValue(CatalogueId(p), out var franchise) ? p with { FranchiseId = franchise } : p)
                .ToList();
    internal static IReadOnlyList<MangaBakaRecommendation> Spread(IReadOnlyList<MangaBakaRecommendation> ranked) =>
        Spread(ranked, static p => p.FranchiseId, static p => p.LaneFloor);
    internal static IReadOnlyList<RankedRecommendationPick> Spread(IReadOnlyList<RankedRecommendationPick> ranked) =>
        Spread(ranked, static p => p.FranchiseId, static p => p.LaneFloor);
    static IReadOnlyList<T> Spread<T>(IReadOnlyList<T> ranked, Func<T, int?> franchiseOf, Func<T, int> laneFloorOf) {
        if (ranked.Count < 2) return ranked;
        var remaining = new LinkedList<T>(ranked);
        Dictionary<int, int> placedAt = [];
        var ordered = new List<T>(ranked.Count);
        while (remaining.First is { } head) {
            LinkedListNode<T>? chosen = null;
            LinkedListNode<T>? fallback = null;
            for (LinkedListNode<T>? node = head; node is not null; node = node.Next) {
                if (laneFloorOf(node.Value) > ordered.Count) continue;
                fallback ??= node;
                if (franchiseOf(node.Value) is not int franchise || !placedAt.TryGetValue(franchise, out var last)
                    || ordered.Count - last >= FranchiseSpacing) {
                    chosen = node;
                    break;
                }
            }
            chosen ??= fallback ?? head;
            if (franchiseOf(chosen.Value) is int placed) placedAt[placed] = ordered.Count;
            ordered.Add(chosen.Value);
            remaining.Remove(chosen);
        }
        return ordered;
    }

    async Task<bool> CoGraphEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsCoGraph, ct);
        return !EqI(value, "false");
    }

    async Task<bool> CoReadEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsCoRead, ct);
        return !EqI(value, "false");
    }

    async Task<bool> TasteEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsTasteVectors, ct);
        return !EqI(value, "false");
    }

    async Task<bool> EaseEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsEase, ct);
        return !EqI(value, "false");
    }

    async Task<bool> PageShareEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsPageShare, ct);
        return !EqI(value, "false");
    }

    async Task<bool> FeelEnabledAsync(CancellationToken ct) {
        var value = await settings.GetAsync(RecommendationsFeelVectors, ct);
        return !EqI(value, "false");
    }

    string FeelArtifactStamp() {
        var path = feelOptions?.DatabasePath;
        if (Blank(path)) return "none";
        var file = new FileInfo(path);
        return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}.{file.Length}" : "none";
    }

    static string FilterKey(RecommendationFilters f) =>
        $"{f.YearMin}-{f.YearMax}-{f.MinRating}-{KeyPart.List(f.Types)}-{KeyPart.List(f.Statuses)}" +
        $"-{KeyPart.List(f.Genres)}-{f.MinChapters}-{f.MaxChapters}-{KeyPart.List(f.Tags)}" +
        $"-{KeyPart.List(f.ContentRatings)}-{CatalogueRules.Key(f.Rules)}-{CatalogueRules.TermsKey(f.Hidden)}" +
        $"-{CatalogueCredits.Key(f.Credits)}";
}
