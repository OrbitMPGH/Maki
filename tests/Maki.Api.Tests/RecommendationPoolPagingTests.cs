using Maki.Metadata.CoRead;
using Maki.Metadata.RecoGraph;
namespace Maki.Api.Tests;
public class RecommendationPoolPagingTests : IDisposable {
    private readonly TestDb _db = new();
    public RecommendationPoolPagingTests() => _db.SeedUser();
    public void Dispose() => _db.Dispose();
    private sealed class CompactRecommender(int totalPicks) : SemanticRecommender(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), new MangaBakaDumpOptions("", ""), new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)), null!, null!, RecoGraphTuning.Default, null!, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance) {
        public int Builds { get; private set; }
        public int LastLimit { get; private set; }
        public int LastDepth { get; private set; }
        public override bool IsReady() => true;
        public override bool SupportsCompactPool => true;
        public override Task<IReadOnlyDictionary<long, int>> FranchisesAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());
        public Func<int, int?>? FranchiseForIndex { get; set; }
        public override Task<RankedRecommendationPool> GetSimilarPoolAsync(IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, int depth, RecommendationFilters? filters = null, double obscurity = 0, IReadOnlyDictionary<long, double>? seedWeights = null, IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool stampFranchises = true, bool? feel = null,
            CancellationToken ct = default) {
            Builds++;
            LastLimit = limit;
            LastDepth = depth;
            var take = Math.Min(totalPicks, depth);
            var picks = Enumerable.Range(1, take).Select(i => new RankedRecommendationPick(SeriesId: 1000 + i, FallbackRating: 80, MatchedGenres: ["Action"], CandidateTags: ["Time Loop"], AuthorMatch: false, CoRecommended: false, CoRead: false, TasteMatch: false, FeelSeedIds: [1L], FranchiseId: FranchiseForIndex?.Invoke(i))).ToList();
            var seeds = new Dictionary<long, ReasonSeed> { [1L] = new("1", "Seed One", "1.jpg"), };
            return FromResult(new RankedRecommendationPool(picks, seeds));
        }
    }
    private sealed class HydratingStore : MangaBakaLocalStore {
        public HydratingStore() : base(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance) {
        }
        public string CurrentDumpStamp { get; set; } = "dump-v1";
        public Action? OnHydrate { get; set; }
        public List<int> HydratedBatchSizes { get; } = [];
        public List<int> EditionCheckBatchSizes { get; } = [];
        public HashSet<long> SimulatedOwnedEditions { get; } = [];
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => FromResult(true);
        public override string DumpStamp() => CurrentDumpStamp;
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(ids.Select(id => new MangaBakaRecommendation(id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Seed", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null)).ToList());
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>([]);
        public override Task<IReadOnlySet<long>> GetOwnedEditionIdsAsync(IReadOnlyCollection<long> owned, IReadOnlyCollection<long> candidates, CancellationToken ct = default) { EditionCheckBatchSizes.Add(candidates.Count); IReadOnlySet<long> matches = candidates.Where(SimulatedOwnedEditions.Contains).ToHashSet(); return FromResult(matches); }
        public override Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(IReadOnlyList<RankedRecommendationPick> picks, IReadOnlyDictionary<long, ReasonSeed> seeds, CancellationToken ct = default) {
            HydratedBatchSizes.Add(picks.Count);
            OnHydrate?.Invoke();
            IReadOnlyList<MangaBakaRecommendation> result = picks
                .Select(p => { var feelId = p.BalancedFeelSeedId ?? p.PrimaryFeelSeedId; var seed = feelId is { } id && seeds.TryGetValue(id, out var found) ? found : null; return new MangaBakaRecommendation(p.SeriesId.ToString(), $"Series {p.SeriesId}", null, 2024, null, SeriesStatus.Ongoing, p.FallbackRating, 40, p.MatchedGenres, p.CandidateTags.Take(4).ToList(), p.AuthorMatch, null, null,
                        BecauseOfTitle: seed?.Title,
                        BecauseOfId: seed?.Id,
                        BecauseOfThumbUrl: seed?.ThumbUrl,
                        FeelSeeds: seed is null ? null : [seed]);
                }).ToList();
            return FromResult(result);
        }
    }
    private (RecommendationService Service, CompactRecommender Recommender, HydratingStore Store) Create(int totalPicks = 1000) {
        var recommender = new CompactRecommender(totalPicks);
        var store = new HydratingStore();
        var settings = new FakeAppSettings();
        var service = new RecommendationService(_db.ScopeFactory(), store, recommender, new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings), settings, NullLogger<RecommendationService>.Instance);
        return (service, recommender, store);
    }
    [Fact] public async Task Pages_up_to_1000_hydrate_lazily_40_at_a_time() {
        var (service, recommender, store) = Create(1000);
        var user = new TestCurrentUser(1);
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var page24 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 24, PoolVersion: page0.PoolVersion), user);
        Equal(1, recommender.Builds);
        Equal(200, recommender.LastLimit);
        Equal(RecommendationService.PoolSize, recommender.LastDepth);
        Equal(1000, page0.TotalSimilar);
        True(page0.HasMore);
        Equal(40, page0.Similar.Count);
        Equal("1001", page0.Similar[0].ProviderId);
        False(page24.RestartRequired);
        False(page24.HasMore);
        Equal(40, page24.Similar.Count);
        Equal("1961", page24.Similar[0].ProviderId);
        Equal("2000", page24.Similar[^1].ProviderId);
        Equal([40, 40], store.HydratedBatchSizes);
    }
    [Fact] public async Task Hiding_a_title_mid_scroll_keeps_PoolVersion_and_does_not_skip_or_duplicate() {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        Equal(40, page0.NextCursor);
        var hiddenId = long.Parse(page0.Similar[5].ProviderId);
        using (var db = _db.NewContext()) {
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = 1, ProviderId = hiddenId, Suppression = RecommendationSuppression.Hidden, UpdatedAtUtc = DateTime.UtcNow, });
            await db.SaveChangesAsync();
        }
        var page1 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor), user);
        Equal(1, recommender.Builds);
        False(page1.RestartRequired);
        Equal(page0.PoolVersion, page1.PoolVersion);
        Equal(1, page1.Page);
        Equal(119, page1.TotalSimilar);
        Equal("1041", page1.Similar[0].ProviderId);
        Equal(80, page1.NextCursor);
        DoesNotContain(page1.Similar, p => p.ProviderId == hiddenId.ToString());
        Empty(page0.Similar.Select(p => p.ProviderId).Intersect(page1.Similar.Select(p => p.ProviderId)));
    }
    [Fact] public async Task Expiring_dismissal_mid_scroll_does_not_duplicate_boundary_card() {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);
        using (var db = _db.NewContext()) {
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = 1, ProviderId = 1006, Suppression = RecommendationSuppression.Dismissed, DismissedUntilUtc = DateTime.UtcNow.AddMinutes(5), UpdatedAtUtc = DateTime.UtcNow, });
            await db.SaveChangesAsync();
        }
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        Equal("1041", page0.Similar[^1].ProviderId);
        Equal(41, page0.NextCursor);
        using (var db = _db.NewContext()) { var row = db.RecommendationFeedback.Single(x => x.ProviderId == 1006); row.DismissedUntilUtc = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync(); }
        var page1 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor), user);
        Equal(1, recommender.Builds);
        False(page1.RestartRequired);
        Equal("1042", page1.Similar[0].ProviderId);
        Empty(page0.Similar.Select(p => p.ProviderId).Intersect(page1.Similar.Select(p => p.ProviderId)));
    }
    [Fact] public async Task Process_restart_changes_PoolVersion_and_restarts_stale_pager() {
        var (firstService, _, _) = Create(120);
        var (restartedService, _, _) = Create(120);
        var user = new TestCurrentUser(1);
        var page0 = await firstService.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var next = await restartedService.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor), user);
        NotEqual(page0.PoolVersion, next.PoolVersion);
        True(next.RestartRequired);
        Equal(0, next.Page);
        Equal("1001", next.Similar[0].ProviderId);
    }
    [Fact] public async Task Mid_hydration_dump_swap_rebuilds_and_restarts_cleanly() {
        var (service, recommender, store) = Create(120);
        var user = new TestCurrentUser(1);
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var swapped = false;
        store.OnHydrate = () => {
            if (swapped) { return; }
            swapped = true;
            store.CurrentDumpStamp = "dump-v2";
        };
        var next = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor), user);
        Equal(2, recommender.Builds);
        True(next.RestartRequired);
        Equal(0, next.Page);
        NotEqual(page0.PoolVersion, next.PoolVersion);
        Equal("1001", next.Similar[0].ProviderId);
    }
    [Fact] public void DumpStamp_changes_when_real_dump_file_is_rewritten() {
        var dir = Combine(GetTempPath(), "maki-dumpstamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var path = Combine(dir, "mangabaka.db");
            var store = new MangaBakaLocalStore(new MangaBakaDumpOptions(path, dir), NullLogger<MangaBakaLocalStore>.Instance);
            Equal(string.Empty, store.DumpStamp());
            File.WriteAllText(path, "v1");
            var first = store.DumpStamp();
            NotEmpty(first);
            File.WriteAllText(path, "v2-longer-content");
            NotEqual(first, store.DumpStamp());
        } finally { Directory.Delete(dir, recursive: true); }
    }
    [Fact] public async Task Refresh_on_same_key_changes_PoolVersion_and_restarts_stale_pager() {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);
        var first = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var refreshed = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0, Refresh: true), user);
        var stalePage = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 2, PoolVersion: first.PoolVersion), user);
        Equal(2, recommender.Builds);
        NotEqual(first.PoolVersion, refreshed.PoolVersion);
        True(stalePage.RestartRequired);
        Equal(0, stalePage.Page);
        Equal(refreshed.PoolVersion, stalePage.PoolVersion);
    }
    [Fact] public async Task Dump_swap_invalidates_pool_and_restarts_paging() {
        var (service, recommender, store) = Create(120);
        var user = new TestCurrentUser(1);
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        store.CurrentDumpStamp = "dump-v2";
        var next = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion), user);
        Equal(2, recommender.Builds);
        True(next.RestartRequired);
        Equal(0, next.Page);
        NotEqual(page0.PoolVersion, next.PoolVersion);
    }
    [Fact] public async Task Owned_editions_are_removed_before_Spread_preserving_franchise_order_and_exact_TotalSimilar() {
        var (service, recommender, store) = Create(120);
        recommender.FranchiseForIndex = i => i is 1 or 2 ? 42 : null;
        store.SimulatedOwnedEditions.Add(1001);
        store.SimulatedOwnedEditions.Add(1090);
        var user = new TestCurrentUser(1);
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        Equal(1, recommender.Builds);
        Equal(118, page0.TotalSimilar);
        Equal("1002", page0.Similar[0].ProviderId);
        DoesNotContain(page0.Similar, p => p.ProviderId is "1001" or "1090");
        Single(store.EditionCheckBatchSizes);
        var page1 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor), user);
        Single(store.EditionCheckBatchSizes);
        Equal(118, page1.TotalSimilar);
    }
}
