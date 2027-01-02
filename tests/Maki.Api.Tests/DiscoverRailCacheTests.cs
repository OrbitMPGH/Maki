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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_restart_reads_the_saved_rails_until_the_dump_changes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-tests", "rails-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dump = Path.Combine(dir, "mangabaka.db");
            File.WriteAllText(dump, "dump");
            var time = new FixedTime(new DateTimeOffset(2026, 12, 22, 23, 0, 0, TimeSpan.Zero));
            var store = new CountingStore();
            DiscoverService Restarted() => new(
                store, null!, null!, null!, NullLogger<DiscoverService>.Instance,
                new BrowseRailFile(new MangaBakaDumpOptions(dump, dir)) { Time = time });

            var discover = Restarted();
            var feeds = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
            var genres = await discover.GetGenreFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
            var perStart = store.Queries;

            // Nothing a rebuild depends on has moved, so neither the restart nor its warm-up scans.
            var again = Restarted();
            var savedFeeds = await again.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
            var savedGenres = await again.GetGenreFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
            await again.WarmAsync(ContentRating.Safe);
            await Restarted().WarmAsync(ContentRating.Safe);
            Assert.Equal(perStart, store.Queries);
            Assert.Equivalent(feeds, savedFeeds, strict: true);
            Assert.Equivalent(genres, savedGenres, strict: true);

            // Another ceiling never reads this one's rails, and a refresh always rebuilds.
            await Restarted().GetFeedsAsync(refresh: false, ContentRating.Suggestive);
            Assert.Equal(perStart + 6, store.Queries);
            await Restarted().GetFeedsAsync(refresh: true, ContentRating.Safe);
            Assert.Equal(perStart + 12, store.Queries);

            // Past midnight only the New rail can differ, for a running server and for a restarted one.
            time.Now = time.Now.AddHours(2);
            await again.WarmAsync(ContentRating.Safe);
            Assert.Equal(perStart + 13, store.Queries);
            Assert.Equivalent(
                feeds, await again.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize), strict: true);
            await Restarted().WarmAsync(ContentRating.Safe);
            Assert.Equal(perStart + 13, store.Queries);
            time.Now = time.Now.AddDays(1);
            await Restarted().WarmAsync(ContentRating.Safe);
            Assert.Equal(perStart + 14, store.Queries);

            File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddMinutes(1));
            await again.WarmAsync(ContentRating.Safe);
            Assert.Equal(perStart * 2 + 14, store.Queries);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_warm_up_does_not_take_over_rails_read_from_the_dump_an_install_replaced()
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-tests", "rails-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dump = Path.Combine(dir, "mangabaka.db");
            File.WriteAllText(dump, "dump");
            var store = new CountingStore();
            var discover = new DiscoverService(
                store, null!, null!, null!, NullLogger<DiscoverService>.Instance,
                new BrowseRailFile(new MangaBakaDumpOptions(dump, dir)));
            await discover.GetGenreFeedsAsync(refresh: false, ContentRating.Suggestive);
            var genres = store.Queries;
            await discover.GetFeedsAsync(refresh: false, ContentRating.Suggestive);
            var feeds = store.Queries - genres;

            store.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
            await store.Entered.Task.WaitAsync(Timeout);
            File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddMinutes(1));
            var warm = discover.WarmAsync(ContentRating.Safe);
            store.Gate.SetResult();
            await reader.WaitAsync(Timeout);
            await warm.WaitAsync(Timeout);

            Assert.Equal((feeds * 3) + (genres * 2), store.Queries);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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

        // Non-trending browse rails drop all descriptions on store; trending keeps every cached item's description
        // so lead cards never lose synopses regardless of how many earlier titles are hidden or suppressed.
        var trending = feeds.Single(r => r.Key == "trending");
        Assert.All(trending.Items, i => Assert.NotNull(i.Description));
        foreach (var other in feeds.Where(r => r.Key != "trending"))
        {
            Assert.All(other.Items, i => Assert.Null(i.Description));
        }

        // First 8 genre rails keep descriptions across the cached refill window; later genre rails drop them.
        for (var idx = 0; idx < genres.Count; idx++)
        {
            if (idx < DiscoverService.GenreLeadRails)
            {
                Assert.All(genres[idx].Items, i => Assert.NotNull(i.Description));
            }
            else
            {
                Assert.All(genres[idx].Items, i => Assert.Null(i.Description));
            }
        }

        // Suppressing 50 items of trending still preserves synopses on the visible lead cards,
        // and SlimForWire returns the same cached instance without cloning.
        var suppressed = Enumerable.Range(1, 50).Select(i => (long)i).ToHashSet();
        var filteredTrending = trending.Items
            .Where(i => !suppressed.Contains(long.Parse(i.ProviderId)))
            .Take(DiscoverService.RailSize)
            .ToList();
        Assert.Equal(30, filteredTrending.Count);
        Assert.Equal("Full synopsis for Trending 51", filteredTrending[0].Description);
        Assert.Equal("Full synopsis for Trending 52", filteredTrending[1].Description);
        Assert.Equal("Full synopsis for Trending 53", filteredTrending[2].Description);
        Assert.Same(filteredTrending[0], filteredTrending[0].SlimForWire(keepDescription: true));
        Assert.Same(feeds[1].Items[0], feeds[1].Items[0].SlimForWire(keepDescription: false));
    }

    [Fact]
    public void ComputeRailsIdentity_matches_recorded_value()
    {
        var identity = DiscoverService.ComputeRailsIdentity();
        Assert.Equal(64, identity.Length);
        Assert.Equal(("rails-1", "38951617afc88ad58fa0d4cdee77d5b266388495e6b3c62483351f8605ec35ba"), (Maki.Metadata.SnapshotFormats.Rails, identity));
    }
}
