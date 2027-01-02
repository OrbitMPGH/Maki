using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Runs on its own: the snapshot keys hold <see cref="StatsEventService.VisibilityVersion"/>, which any
/// test in the process can move, and then two readers of one key build it twice.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RecommendationServiceConcurrencyCollection
{
    public const string Name = "recommendation-service-concurrency";
}

/// <summary>
/// How pool builds share the service: a warm hit must not queue behind somebody else's scan, one key
/// is built once however many readers ask for it, and a reader who leaves does not abort the scan.
/// </summary>
[Collection(RecommendationServiceConcurrencyCollection.Name)]
public class RecommendationServiceConcurrencyTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TestDb _db = new();

    public RecommendationServiceConcurrencyTests() => _db.SeedUser();

    public void Dispose() => _db.Dispose();

    /// <summary>Holds any scan seeded with <see cref="Blocked"/> until the test releases it.</summary>
    private sealed class GatedRecommender() : SemanticRecommender(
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
        public const long Blocked = 999;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _scans;
        public int Scans => _scans;

        public override bool IsReady() => true;

        public override Task<IReadOnlyDictionary<long, int>> FranchisesAsync(
            IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());

        public override async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            int limit, RecommendationFilters? filters = null, double obscurity = 0,
            IReadOnlyDictionary<long, double>? seedWeights = null,
            IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool? feel = null,
            CancellationToken ct = default,
            bool useRanker = false, bool rankerOnLanes = false)
        {
            Interlocked.Increment(ref _scans);
            if (seedIds.Contains(Blocked))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }

            return [new("77", "Title", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null)];
        }
    }

    private sealed class EmptyStore() : MangaBakaLocalStore(
        new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance)
    {
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>([]);

        /// <summary>Every chosen seed is within the ceiling here.</summary>
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(
            IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(ids
                .Select(id => new MangaBakaRecommendation(
                    id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Seed", null, null, null,
                    SeriesStatus.Completed, 80, null, [], [], false, null, null))
                .ToList());
    }

    private (RecommendationService Service, GatedRecommender Recommender) Service()
    {
        var recommender = new GatedRecommender();
        var settings = new FakeAppSettings();
        return (new RecommendationService(
            _db.ScopeFactory(),
            new EmptyStore(),
            recommender,
            new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings),
            settings,
            NullLogger<RecommendationService>.Instance), recommender);
    }

    private static RecommendationRequest Seeded(long seed) => new(SeedIds: [seed]);

    [Fact]
    public async Task A_warm_hit_does_not_wait_for_another_keys_scan()
    {
        var (service, recommender) = Service();
        var user = new TestCurrentUser(1);
        await service.GetAsync(Seeded(1), user);

        var blocked = service.GetAsync(Seeded(GatedRecommender.Blocked), user);
        await recommender.Entered.Task.WaitAsync(Timeout);

        var warm = await service.GetAsync(Seeded(1), user).WaitAsync(Timeout);

        Assert.Single(warm.Similar);
        Assert.False(blocked.IsCompleted);
        recommender.Release.SetResult();
        await blocked.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Readers_asking_for_one_cold_key_share_a_scan_that_survives_one_leaving()
    {
        var (service, recommender) = Service();
        var user = new TestCurrentUser(1);

        using var cts = new CancellationTokenSource();
        var leaving = service.GetAsync(Seeded(GatedRecommender.Blocked), user, cts.Token);
        await recommender.Entered.Task.WaitAsync(Timeout);
        var staying = service.GetAsync(Seeded(GatedRecommender.Blocked), user);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);

        recommender.Release.SetResult();
        Assert.Single((await staying.WaitAsync(Timeout)).Similar);
        Assert.Single((await service.GetAsync(Seeded(GatedRecommender.Blocked), user)).Similar);
        Assert.Equal(1, recommender.Scans);
    }

    [Fact]
    public async Task A_queued_build_whose_readers_all_left_never_scans()
    {
        var (service, recommender) = Service();
        var user = new TestCurrentUser(1);
        var blocked = service.GetAsync(Seeded(GatedRecommender.Blocked), user);
        await recommender.Entered.Task.WaitAsync(Timeout);

        using var cts = new CancellationTokenSource();
        var abandoned = service.GetAsync(Seeded(5), user, cts.Token);
        var deadline = DateTime.UtcNow + Timeout;
        while (service.PendingBuilds < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, service.PendingBuilds);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.Equal(1, service.PendingBuilds);

        recommender.Release.SetResult();
        await blocked.WaitAsync(Timeout);
        Assert.Equal(1, recommender.Scans);

        Assert.Single((await service.GetAsync(Seeded(5), user).WaitAsync(Timeout)).Similar);
        Assert.Equal(2, recommender.Scans);
    }

    private sealed class BlockingSettings : IAppSettings
    {
        private readonly FakeAppSettings _inner = new();
        private int _reads;
        public int Reads => _reads;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (key == Maki.Core.Configuration.SettingKeys.RecommendationsPersonalAddWeighting)
            {
                if (Interlocked.Increment(ref _reads) == 1)
                {
                    Entered.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                }
            }

            return await _inner.GetAsync(key, ct);
        }

        public Task SetAsync(string key, string? value, CancellationToken ct = default) =>
            _inner.SetAsync(key, value, ct);
    }

    [Fact]
    public async Task SeedWeightService_coalesces_concurrent_snapshot_builds_and_recovers_if_leader_cancels()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var settings = new BlockingSettings();
        var service = new SeedWeightService(
            new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings, cache: cache);
        var user = new TestCurrentUser(1);

        using var db1 = _db.NewContext();
        using var db2 = _db.NewContext();
        using var db3 = _db.NewContext();
        db1.Scope.SetUser(user.UserId, user.AllRootFolders);
        db2.Scope.SetUser(user.UserId, user.AllRootFolders);
        db3.Scope.SetUser(user.UserId, user.AllRootFolders);

        using var leaderCts = new CancellationTokenSource();
        var waitersJoined = 0;
        var bothJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnWaiterJoinedForTest = () =>
        {
            if (Interlocked.Increment(ref waitersJoined) == 2)
            {
                bothJoined.TrySetResult();
            }
        };

        var t1 = service.SnapshotAsync(db1, user, leaderCts.Token);
        await settings.Entered.Task.WaitAsync(Timeout);
        var t2 = service.SnapshotAsync(db2, user);
        var t3 = service.SnapshotAsync(db3, user);

        await bothJoined.Task.WaitAsync(Timeout);
        Assert.Equal(1, settings.Reads);

        // Cancel the leader; waiters must recover on their own DbContexts rather than failing.
        leaderCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);

        var snap2 = await t2.WaitAsync(Timeout);
        var snap3 = await t3.WaitAsync(Timeout);
        Assert.Same(snap2, snap3);
        Assert.Equal(2, settings.Reads);
    }
}
