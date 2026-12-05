using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The shared Discover rail caches: one build per ceiling serves readers with and without feedback.
/// </summary>
public class DiscoverRailCacheTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Answers every browse query with as many picks as asked for, and counts them.</summary>
    private sealed class CountingStore() : MangaBakaLocalStore(
        new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance)
    {
        private int _queries;
        public int Queries => _queries;
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public override async Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(
            BrowseFeed feed, int limit, string? genre = null,
            RecommendationFilters? filters = null, CancellationToken ct = default, DateOnly? releasedSince = null)
        {
            Interlocked.Increment(ref _queries);
            if (Gate is { } gate)
            {
                Entered.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            return [.. Enumerable.Range(1, limit).Select(i => new MangaBakaRecommendation(
                $"{i}", $"Pick {i}", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null))];
        }
    }

    private static DiscoverService Service(CountingStore store) =>
        new(store, null!, null!, null!, NullLogger<DiscoverService>.Instance);

    [Fact]
    public async Task One_build_serves_both_rail_depths()
    {
        var store = new CountingStore();
        var discover = Service(store);

        var shallow = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        var queries = store.Queries;
        var deep = await discover.GetFeedsAsync(
            refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);

        Assert.Equal(queries, store.Queries);
        Assert.All(shallow, r => Assert.Equal(DiscoverService.RailSize, r.Items.Count));
        Assert.All(deep, r => Assert.Equal(DiscoverService.RefillRailSize, r.Items.Count));
    }

    [Fact]
    public async Task A_rebuild_in_progress_does_not_stall_readers_of_the_previous_set()
    {
        var store = new CountingStore();
        var discover = Service(store);
        var before = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        var perBuild = store.Queries;

        store.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuild = discover.GetFeedsAsync(refresh: true, ContentRating.Safe);
        await store.Entered.Task.WaitAsync(Timeout);

        var during = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe).WaitAsync(Timeout);
        // A second refresh waits for the running one and takes its result rather than scanning again.
        var refreshDuring = discover.GetFeedsAsync(refresh: true, ContentRating.Safe);

        Assert.Equal(before.Count, during.Count);
        Assert.False(rebuild.IsCompleted);
        store.Gate.SetResult();
        await rebuild.WaitAsync(Timeout);
        await refreshDuring.WaitAsync(Timeout);
        // The rebuild's scans are throttled below the rail count on a small runner, so some only
        // start once the gate opens; count whole builds rather than snapshotting mid-build.
        Assert.Equal(perBuild * 2, store.Queries);
    }

    [Fact]
    public async Task A_refresh_rebuilds_even_while_another_ceilings_build_runs()
    {
        var store = new CountingStore();
        var discover = Service(store);
        await discover.GetFeedsAsync(refresh: false, ContentRating.Suggestive);
        var warm = store.Queries;

        store.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cold = discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        await store.Entered.Task.WaitAsync(Timeout);

        // Queued behind the cold build rather than served from the warm entry.
        var refresh = discover.GetFeedsAsync(refresh: true, ContentRating.Suggestive);
        Assert.False(refresh.IsCompleted);

        store.Gate.SetResult();
        await cold.WaitAsync(Timeout);
        await refresh.WaitAsync(Timeout);
        Assert.Equal(warm * 3, store.Queries);
    }

    private sealed class RichBrowseStore() : MangaBakaLocalStore(
        new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance)
    {
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        private static List<MangaBakaRecommendation> MakeItems(int limit, string prefix) =>
            [.. Enumerable.Range(1, limit).Select(i => new MangaBakaRecommendation(
                ProviderId: $"{i}",
                Title: $"{prefix} {i}",
                CoverUrl: $"https://cdn.mangabaka.dev/covers/{i}.jpg",
                Year: 2024,
                Description: $"Full synopsis for {prefix} {i}",
                Status: SeriesStatus.Completed,
                Rating: 85,
                TotalChapters: 50,
                MatchedGenres: ["Action"],
                MatchedTags: [],
                AuthorMatch: false,
                RelationKind: null,
                RelatedToTitle: null,
                ThumbUrl: $"https://cdn.mangabaka.dev/imgproxy/plain/x250@1/{i}.jpg",
                ThumbUrlHiDpi: $"https://cdn.mangabaka.dev/imgproxy/plain/x250@2/{i}.jpg"))];

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(
            BrowseFeed feed, int limit, string? genre = null, RecommendationFilters? filters = null,
            CancellationToken ct = default, DateOnly? releasedSince = null) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(MakeItems(limit, feed.ToString()));

        public override Task<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>> GetGenreBrowseBatchAsync(
            IReadOnlyList<string> genres, int limit, RecommendationFilters? filters = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>>(
                genres.ToDictionary(g => g, g => (IReadOnlyList<MangaBakaRecommendation>)MakeItems(limit, g), StringComparer.Ordinal));
    }

    [Fact]
    public async Task Cached_rails_slim_wire_fields_while_preserving_lead_descriptions_under_suppression()
    {
        var discover = new DiscoverService(
            new RichBrowseStore(), null!, null!, null!, NullLogger<DiscoverService>.Instance);

        var feeds = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
        var genres = await discover.GetGenreFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);

        // Redundant CoverUrl and derivable ThumbUrlHiDpi are stripped on every cached item.
        foreach (var item in feeds.SelectMany(r => r.Items).Concat(genres.SelectMany(r => r.Items)))
        {
            Assert.Null(item.CoverUrl);
            Assert.Null(item.ThumbUrlHiDpi);
            Assert.NotNull(item.ThumbUrl);
        }

        // Non-trending browse rails drop all descriptions on store; trending keeps lead + refill headroom.
        var trending = feeds.Single(r => r.Key == "trending");
        var trendingKeep = DiscoverService.TrendingLeadDescriptions + DiscoverService.DescriptionRefillHeadroom;
        Assert.All(trending.Items.Take(trendingKeep), i => Assert.NotNull(i.Description));
        Assert.All(trending.Items.Skip(trendingKeep), i => Assert.Null(i.Description));
        foreach (var other in feeds.Where(r => r.Key != "trending"))
        {
            Assert.All(other.Items, i => Assert.Null(i.Description));
        }

        // First 8 genre rails keep lead + refill headroom; later genre rails drop all descriptions.
        var genreKeep = DiscoverService.GenreLeadDescriptions + DiscoverService.DescriptionRefillHeadroom;
        for (var idx = 0; idx < genres.Count; idx++)
        {
            if (idx < DiscoverService.GenreLeadRails)
            {
                Assert.All(genres[idx].Items.Take(genreKeep), i => Assert.NotNull(i.Description));
                Assert.All(genres[idx].Items.Skip(genreKeep), i => Assert.Null(i.Description));
            }
            else
            {
                Assert.All(genres[idx].Items, i => Assert.Null(i.Description));
            }
        }

        // Suppressing the first 40 items of trending still yields 40 visible items whose top 3 keep descriptions.
        var suppressed = Enumerable.Range(1, 40).Select(i => (long)i).ToHashSet();
        var filteredTrending = trending.Items
            .Where(i => !suppressed.Contains(long.Parse(i.ProviderId)))
            .Take(DiscoverService.RailSize)
            .ToList();
        Assert.Equal(DiscoverService.RailSize, filteredTrending.Count);
        Assert.Equal("Full synopsis for Trending 41", filteredTrending[0].Description);
        Assert.Equal("Full synopsis for Trending 42", filteredTrending[1].Description);
        Assert.Equal("Full synopsis for Trending 43", filteredTrending[2].Description);
    }
}
