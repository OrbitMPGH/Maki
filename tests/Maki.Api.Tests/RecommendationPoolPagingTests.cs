using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Paginated compact-pool behaviour on <see cref="RecommendationService"/>: deep pools up to
/// <see cref="RecommendationService.PoolSize"/>, lazy per-page hydration, build/dump versioning,
/// and mid-scroll feedback suppression without restarting the pager.
/// </summary>
public class RecommendationPoolPagingTests : IDisposable
{
    private readonly TestDb _db = new();

    public RecommendationPoolPagingTests() => _db.SeedUser();

    public void Dispose() => _db.Dispose();

    private sealed class CompactRecommender(int totalPicks) : SemanticRecommender(
        new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base),
        new MangaBakaDumpOptions("", ""),
        new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)),
        null!,
        null!,
        RecoGraphTuning.Default,
        null!,
        CoReadTuning.Default,
        NullLogger<SemanticRecommender>.Instance)
    {
        public int Builds { get; private set; }
        public int LastLimit { get; private set; }
        public int LastDepth { get; private set; }
        public EmbeddingMath.Weights? LastChannelWeights { get; private set; }
        public bool LastUseRanker { get; private set; }

        public override bool IsReady() => true;

        public override bool SupportsCompactPool => true;

        public override Task<IReadOnlyDictionary<long, int>> FranchisesAsync(
            IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());

        public Func<int, int?>? FranchiseForIndex { get; set; }

        /// <summary>What the index knows of the filters: an id it does not hold is absent.</summary>
        public Dictionary<long, bool> Matches { get; } = [];

        public override Task<IReadOnlyDictionary<long, bool>> MatchesAsync(
            IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<long, bool>>(
                ids.Where(Matches.ContainsKey).ToDictionary(id => id, id => Matches[id]));

        public override Task<RankedRecommendationPool> GetSimilarPoolAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            int limit, int depth, RecommendationFilters? filters = null, double obscurity = 0,
            IReadOnlyDictionary<long, double>? seedWeights = null,
            IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool stampFranchises = true, bool? feel = null,
            CancellationToken ct = default,
            bool useRanker = false, bool rankerOnLanes = false)
        {
            Builds++;
            LastLimit = limit;
            LastDepth = depth;
            LastChannelWeights = weights;
            LastUseRanker = useRanker;
            var take = Math.Min(totalPicks, depth);
            var picks = Enumerable.Range(1, take)
                .Select(i => new RankedRecommendationPick(
                    SeriesId: 1000 + i,
                    FallbackRating: 80,
                    MatchedGenres: ["Action"],
                    CandidateTags: ["Time Loop"],
                    AuthorMatch: false,
                    CoRecommended: false,
                    CoRead: false,
                    TasteMatch: false,
                    FeelSeedIds: [1L],
                    FranchiseId: FranchiseForIndex?.Invoke(i)))
                .ToList();
            var seeds = new Dictionary<long, ReasonSeed>
            {
                [1L] = new("1", "Seed One", "1.jpg"),
            };
            return Task.FromResult(new RankedRecommendationPool(picks, seeds));
        }
    }

    private sealed class HydratingStore : MangaBakaLocalStore
    {
        public HydratingStore()
            : base(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance)
        {
        }

        public string CurrentDumpStamp { get; set; } = "dump-v1";
        public Action? OnHydrate { get; set; }
        public List<int> HydratedBatchSizes { get; } = [];
        public List<int> EditionCheckBatchSizes { get; } = [];
        public HashSet<long> SimulatedOwnedEditions { get; } = [];

        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public override string DumpStamp() => CurrentDumpStamp;

        /// <summary>Every chosen seed is within the ceiling here; paging is what is under test.</summary>
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(
            IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(ids
                .Select(id => new MangaBakaRecommendation(
                    id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Seed", null, null, null,
                    SeriesStatus.Completed, 80, null, [], [], false, null, null))
                .ToList());

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(Related
                .Select(id => new MangaBakaRecommendation(
                    id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Sequel", null, null, null,
                    SeriesStatus.Completed, 80, null, [], [], false, "Sequel", null))
                .ToList());

        public List<long> Related { get; } = [];
        public HashSet<long> PassingInDump { get; } = [];

        public override Task<IReadOnlySet<long>> FilterIdsAsync(
            IReadOnlyCollection<long> ids, RecommendationFilters filters, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<long>>(ids.Where(PassingInDump.Contains).ToHashSet());

        public override Task<IReadOnlySet<long>> GetOwnedEditionIdsAsync(
            IReadOnlyCollection<long> owned, IReadOnlyCollection<long> candidates, CancellationToken ct = default)
        {
            EditionCheckBatchSizes.Add(candidates.Count);
            IReadOnlySet<long> matches = candidates.Where(SimulatedOwnedEditions.Contains).ToHashSet();
            return Task.FromResult(matches);
        }

        public override Task<IReadOnlyList<MangaBakaRecommendation>> HydratePicksAsync(
            IReadOnlyList<RankedRecommendationPick> picks,
            IReadOnlyDictionary<long, ReasonSeed> seeds,
            CancellationToken ct = default)
        {
            HydratedBatchSizes.Add(picks.Count);
            OnHydrate?.Invoke();
            IReadOnlyList<MangaBakaRecommendation> result = picks
                .Select(p =>
                {
                    var feelId = p.BalancedFeelSeedId ?? p.PrimaryFeelSeedId;
                    var seed = feelId is { } id && seeds.TryGetValue(id, out var found) ? found : null;
                    return new MangaBakaRecommendation(
                        p.SeriesId.ToString(),
                        $"Series {p.SeriesId}",
                        null,
                        2024,
                        null,
                        SeriesStatus.Ongoing,
                        p.FallbackRating,
                        40,
                        p.MatchedGenres,
                        p.CandidateTags.Take(4).ToList(),
                        p.AuthorMatch,
                        null,
                        null,
                        BecauseOfTitle: seed?.Title,
                        BecauseOfId: seed?.Id,
                        BecauseOfThumbUrl: seed?.ThumbUrl,
                        FeelSeeds: seed is null ? null : [seed]);
                })
                .ToList();
            return Task.FromResult(result);
        }
    }

    private (RecommendationService Service, CompactRecommender Recommender, HydratingStore Store) Create(
        int totalPicks = 1000, Maki.Metadata.Ranking.RankerCache? rankerCache = null, FakeAppSettings? settings = null)
    {
        var recommender = new CompactRecommender(totalPicks);
        var store = new HydratingStore();
        settings ??= new FakeAppSettings();
        var service = new RecommendationService(
            _db.ScopeFactory(),
            store,
            recommender,
            new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings),
            settings,
            NullLogger<RecommendationService>.Instance,
            rankerCache: rankerCache);
        return (service, recommender, store);
    }

    private void SeedFinishedSeries(int mangaBakaId = 1)
    {
        var seriesId = _db.SeedSeries("Seed One", configure: s => s.MangaBakaId = mangaBakaId);
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "1.cbz", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = 1, SeriesId = seriesId, ChapterId = chapter.Id, PageCount = 20, Completed = true,
            ReadSeconds = 600, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Pages_up_to_1000_hydrate_lazily_40_at_a_time()
    {
        var (service, recommender, store) = Create(1000);
        var user = new TestCurrentUser(1);

        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var page24 = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 24, PoolVersion: page0.PoolVersion), user);

        Assert.Equal(1, recommender.Builds);
        Assert.Equal(200, recommender.LastLimit);
        Assert.Equal(RecommendationService.PoolSize, recommender.LastDepth);
        Assert.Equal(1000, page0.TotalSimilar);
        Assert.True(page0.HasMore);
        Assert.Equal(40, page0.Similar.Count);
        Assert.Equal("1001", page0.Similar[0].ProviderId);

        Assert.False(page24.RestartRequired);
        Assert.False(page24.HasMore);
        Assert.Equal(40, page24.Similar.Count);
        Assert.Equal("1961", page24.Similar[0].ProviderId);
        Assert.Equal("2000", page24.Similar[^1].ProviderId);
        Assert.Equal([40, 40], store.HydratedBatchSizes);
    }

    [Fact]
    public async Task Filters_apply_to_related_titles_too()
    {
        var (service, recommender, store) = Create(10);
        store.Related.AddRange([501, 502, 503, 504]);
        recommender.Matches[501] = true;
        recommender.Matches[502] = false;
        store.PassingInDump.Add(503);
        var user = new TestCurrentUser(1);

        var all = await service.GetAsync(new RecommendationRequest(SeedIds: [1]), user);
        var some = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Filters: new RecommendationFilters(Types: ["manhwa"])), user);

        Assert.Equal(["501", "502", "503", "504"], all.Related.Select(r => r.ProviderId).Order());
        Assert.Equal(["501", "503"], some.Related.Select(r => r.ProviderId).Order());
    }

    [Fact]
    public async Task Hiding_a_title_mid_scroll_keeps_PoolVersion_and_does_not_skip_or_duplicate()
    {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);

        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        Assert.Equal(40, page0.NextCursor);
        var hiddenId = long.Parse(page0.Similar[5].ProviderId);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1,
                ProviderId = hiddenId,
                Suppression = RecommendationSuppression.Hidden,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var page1 = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor),
            user);

        Assert.Equal(1, recommender.Builds);
        Assert.False(page1.RestartRequired);
        Assert.Equal(page0.PoolVersion, page1.PoolVersion);
        Assert.Equal(1, page1.Page);
        Assert.Equal(119, page1.TotalSimilar);
        // Rank 41 ("1041") must not be skipped after hiding rank 6 on page 0.
        Assert.Equal("1041", page1.Similar[0].ProviderId);
        Assert.Equal(80, page1.NextCursor);
        Assert.DoesNotContain(page1.Similar, p => p.ProviderId == hiddenId.ToString());
        Assert.Empty(page0.Similar.Select(p => p.ProviderId).Intersect(page1.Similar.Select(p => p.ProviderId)));
    }

    [Fact]
    public async Task Expiring_dismissal_mid_scroll_does_not_duplicate_boundary_card()
    {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);

        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1,
                ProviderId = 1006,
                Suppression = RecommendationSuppression.Dismissed,
                DismissedUntilUtc = DateTime.UtcNow.AddMinutes(5),
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // Page 0 skips dismissed rank 6 and returns 40 visible items ending at rank 41 ("1041").
        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        Assert.Equal("1041", page0.Similar[^1].ProviderId);
        Assert.Equal(41, page0.NextCursor);

        // Dismissal expires before page 1 is requested.
        using (var db = _db.NewContext())
        {
            var row = db.RecommendationFeedback.Single(x => x.ProviderId == 1006);
            row.DismissedUntilUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var page1 = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor),
            user);

        Assert.Equal(1, recommender.Builds);
        Assert.False(page1.RestartRequired);
        Assert.Equal("1042", page1.Similar[0].ProviderId);
        Assert.Empty(page0.Similar.Select(p => p.ProviderId).Intersect(page1.Similar.Select(p => p.ProviderId)));
    }

    [Fact]
    public async Task Process_restart_changes_PoolVersion_and_restarts_stale_pager()
    {
        var (firstService, _, _) = Create(120);
        var (restartedService, _, _) = Create(120);
        var user = new TestCurrentUser(1);

        var page0 = await firstService.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var next = await restartedService.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor),
            user);

        Assert.NotEqual(page0.PoolVersion, next.PoolVersion);
        Assert.True(next.RestartRequired);
        Assert.Equal(0, next.Page);
        Assert.Equal("1001", next.Similar[0].ProviderId);
    }

    [Fact]
    public async Task Mid_hydration_dump_swap_rebuilds_and_restarts_cleanly()
    {
        var (service, recommender, store) = Create(120);
        var user = new TestCurrentUser(1);

        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var swapped = false;
        store.OnHydrate = () =>
        {
            if (swapped)
            {
                return;
            }

            swapped = true;
            store.CurrentDumpStamp = "dump-v2";
        };

        var next = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor),
            user);

        Assert.Equal(2, recommender.Builds);
        Assert.True(next.RestartRequired);
        Assert.Equal(0, next.Page);
        Assert.NotEqual(page0.PoolVersion, next.PoolVersion);
        Assert.Equal("1001", next.Similar[0].ProviderId);
    }

    [Fact]
    public void DumpStamp_changes_when_real_dump_file_is_rewritten()
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-dumpstamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "mangabaka.db");
            var store = new MangaBakaLocalStore(
                new MangaBakaDumpOptions(path, dir), NullLogger<MangaBakaLocalStore>.Instance);

            Assert.Equal(string.Empty, store.DumpStamp());
            File.WriteAllText(path, "v1");
            var first = store.DumpStamp();
            Assert.NotEmpty(first);

            File.WriteAllText(path, "v2-longer-content");
            var second = store.DumpStamp();
            Assert.NotEqual(first, second);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Refresh_on_same_key_changes_PoolVersion_and_restarts_stale_pager()
    {
        var (service, recommender, _) = Create(120);
        var user = new TestCurrentUser(1);

        var first = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        var refreshed = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0, Refresh: true), user);
        var stalePage = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 2, PoolVersion: first.PoolVersion), user);

        Assert.Equal(2, recommender.Builds);
        Assert.NotEqual(first.PoolVersion, refreshed.PoolVersion);
        Assert.True(stalePage.RestartRequired);
        Assert.Equal(0, stalePage.Page);
        Assert.Equal(refreshed.PoolVersion, stalePage.PoolVersion);
    }

    [Fact]
    public async Task Dump_swap_invalidates_pool_and_restarts_paging()
    {
        var (service, recommender, store) = Create(120);
        var user = new TestCurrentUser(1);

        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);
        store.CurrentDumpStamp = "dump-v2";

        var next = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion), user);

        Assert.Equal(2, recommender.Builds);
        Assert.True(next.RestartRequired);
        Assert.Equal(0, next.Page);
        Assert.NotEqual(page0.PoolVersion, next.PoolVersion);
    }

    [Fact]
    public async Task Owned_editions_are_removed_before_Spread_preserving_franchise_order_and_exact_TotalSimilar()
    {
        var (service, recommender, store) = Create(120);
        // Picks 1001 (owned edition) and 1002 (visible sibling) share franchise 42.
        // Removing 1001 before Spread must keep 1002 at slot 0 instead of deferring it by 8 slots.
        // Pick 1090 is another owned edition deep in the tail, so TotalSimilar must exclude both.
        recommender.FranchiseForIndex = i => i is 1 or 2 ? 42 : null;
        store.SimulatedOwnedEditions.Add(1001);
        store.SimulatedOwnedEditions.Add(1090);
        var user = new TestCurrentUser(1);

        var page0 = await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user);

        Assert.Equal(1, recommender.Builds);
        Assert.Equal(118, page0.TotalSimilar);
        Assert.Equal("1002", page0.Similar[0].ProviderId);
        Assert.DoesNotContain(page0.Similar, p => p.ProviderId is "1001" or "1090");
        // Edition check runs once at pool build time, never repeated on later pages or cache hits.
        Assert.Single(store.EditionCheckBatchSizes);

        var page1 = await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 1, PoolVersion: page0.PoolVersion, Cursor: page0.NextCursor),
            user);
        Assert.Single(store.EditionCheckBatchSizes);
        Assert.Equal(118, page1.TotalSimilar);
    }

    [Fact]
    public async Task Compact_pool_build_passes_the_weights_of_the_shelf_or_of_where_the_seeds_come_from()
    {
        var (service, recommender, _) = Create(60);
        var seriesId = _db.SeedSeries("Seed One", configure: s => s.MangaBakaId = 1);
        using (var db = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = "1.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = chapter.Id, PageCount = 20, Completed = true,
                ReadSeconds = 600, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        await service.GetAsync(new RecommendationRequest(Page: 0), new TestCurrentUser(1));
        Assert.Equal(EmbeddingMath.Weights.PersonalShelf, recommender.LastChannelWeights);
        Assert.Equal(true, recommender.LastChannelWeights!.NormalizeEligible);

        await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), new TestCurrentUser(1));
        Assert.Equal(EmbeddingMath.Weights.ChosenSeeds, recommender.LastChannelWeights);

        // The same seeds in one of the app's own rows are another pool. Without seeds the row means nothing.
        await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0, Row: SeedSource.SideInterest), new TestCurrentUser(1));
        Assert.Equal(EmbeddingMath.Weights.PersonalShelfRow, recommender.LastChannelWeights);
        await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0, Row: SeedSource.Recent), new TestCurrentUser(1));
        Assert.Equal(EmbeddingMath.Weights.RecentRow, recommender.LastChannelWeights);
        Assert.Equal(4, recommender.Builds);
        await service.GetAsync(new RecommendationRequest(Page: 0, Row: SeedSource.Recent), new TestCurrentUser(1));
        Assert.Equal(4, recommender.Builds);
    }

    [Fact]
    public async Task Only_whole_shelf_requests_ask_for_the_ranker_and_its_switch_turns_it_off()
    {
        var cache = new Maki.Metadata.Ranking.RankerCache(
            new Maki.Metadata.Ranking.RankerOptions(Path.Combine(Path.GetTempPath(), $"maki-no-ranker-{Guid.NewGuid():N}.db")),
            NullLogger<Maki.Metadata.Ranking.RankerCache>.Instance);
        var settings = new FakeAppSettings();
        var (service, recommender, _) = Create(60, cache, settings);
        SeedFinishedSeries();

        await service.GetAsync(new RecommendationRequest(Page: 0), new TestCurrentUser(1));
        Assert.True(recommender.LastUseRanker);

        await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), new TestCurrentUser(1));
        Assert.False(recommender.LastUseRanker);

        await service.GetAsync(
            new RecommendationRequest(SeedIds: [1], Page: 0, Row: SeedSource.SideInterest), new TestCurrentUser(1), default,
            PoolOrigin.Interactive, skipRelated: false, poolSizeOverride: null);
        Assert.Equal(EmbeddingMath.Weights.PersonalShelfRow, recommender.LastChannelWeights);
        Assert.False(recommender.LastUseRanker);

        await settings.SetAsync(SettingKeys.RecommendationsRanker, "false");
        var builds = recommender.Builds;
        await service.GetAsync(new RecommendationRequest(Page: 0), new TestCurrentUser(1));
        Assert.Equal(builds + 1, recommender.Builds);
        Assert.False(recommender.LastUseRanker);
    }

    [Fact]
    public async Task A_rail_without_seeds_never_shares_a_pool_with_one_that_names_the_whole_shelf()
    {
        var (service, recommender, _) = Create(60);
        SeedFinishedSeries();
        var user = new TestCurrentUser(1);

        await service.GetAsync(new RecommendationRequest(Page: 0), user, default, PoolOrigin.Rail, false, null);
        Assert.Equal(EmbeddingMath.Weights.PersonalShelf, recommender.LastChannelWeights);

        await service.GetAsync(new RecommendationRequest(SeedIds: [1], Page: 0), user, default, PoolOrigin.Rail, false, null);
        Assert.Equal(2, recommender.Builds);
        Assert.Equal(EmbeddingMath.Weights.ChosenSeeds, recommender.LastChannelWeights);
    }

    [Fact]
    public async Task Side_interests_rank_with_the_whole_shelf_weights_and_no_ranker()
    {
        var dir = Directory.CreateTempSubdirectory("maki-side-weights-").FullName;
        using var dump = new Maki.Metadata.Tests.DumpDbBuilder();
        try
        {
            var options = new EmbeddingOptions(
                dir, Path.Combine(dir, "embeddings.db"), dir, EmbeddingModelProfile.Base with { Dimensions = 4 });
            var embeddings = new EmbeddingStore(options);
            embeddings.EnsureSchema();
            embeddings.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Detectives", 2, false, "Occupations") });
            for (var id = 1; id <= 8; id++)
            {
                dump.AddSeries(id, $"Series {id}", genresJson: """["Mystery"]""", rating: 80);
                SeedFinishedSeries(id);
                embeddings.UpsertBatch([(id, "h", [1f, 0f, 0f, 0f])]);
                embeddings.UpsertTagsBatch([(id, id <= 2 ? TagMath.Pack([(1, TagMath.Core)]) : [])]);
            }

            var index = new VectorIndexCache(
                options, new MangaBakaDumpOptions(dump.Path, dir), NullLogger<VectorIndexCache>.Instance);
            var ranker = new Maki.Metadata.Ranking.RankerCache(
                new Maki.Metadata.Ranking.RankerOptions(Path.Combine(dir, "no-ranker.db")),
                NullLogger<Maki.Metadata.Ranking.RankerCache>.Instance);
            var settings = new FakeAppSettings();
            var (service, recommender, _) = Create(60, ranker, settings);
            var rails = new SideInterestRailService(
                _db.ScopeFactory(), service,
                new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings),
                index, embeddings);

            await rails.GetAsync(new TestCurrentUser(1), refresh: false);

            Assert.Equal(1, recommender.Builds);
            Assert.Equal(EmbeddingMath.Weights.PersonalShelfRow, recommender.LastChannelWeights);
            Assert.False(recommender.LastUseRanker);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Without_a_ranker_cache_whole_shelf_requests_keep_the_blend()
    {
        var (service, recommender, _) = Create(60);
        SeedFinishedSeries();

        await service.GetAsync(new RecommendationRequest(Page: 0), new TestCurrentUser(1));

        Assert.False(recommender.LastUseRanker);
        Assert.Equal(EmbeddingMath.Weights.PersonalShelf, recommender.LastChannelWeights);
    }

    [Fact]
    public async Task A_new_ranker_bundle_rebuilds_a_cached_whole_shelf_pool()
    {
        var cache = new Maki.Metadata.Ranking.RankerCache(
            new Maki.Metadata.Ranking.RankerOptions(Path.Combine(Path.GetTempPath(), $"maki-no-ranker-{Guid.NewGuid():N}.db")),
            NullLogger<Maki.Metadata.Ranking.RankerCache>.Instance);
        var (service, recommender, _) = Create(60, cache);
        SeedFinishedSeries();
        var user = new TestCurrentUser(1);

        await service.GetAsync(new RecommendationRequest(Page: 0), user);
        var builds = recommender.Builds;
        await service.GetAsync(new RecommendationRequest(Page: 0), user);
        Assert.Equal(builds, recommender.Builds);

        // A swap or invalidation moves the generation, which is in the pool key.
        cache.Invalidate();
        await service.GetAsync(new RecommendationRequest(Page: 0), user);
        Assert.Equal(builds + 1, recommender.Builds);
    }
}
