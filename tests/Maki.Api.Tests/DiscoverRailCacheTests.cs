namespace Maki.Api.Tests;
public class DiscoverRailCacheTests {
    private static readonly TimeSpan Timeout = Secs(10);
    private sealed class CountingStore() : MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance) {
        private int _queries;
        public int Queries => _queries;
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => FromResult(true);
        public override async Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(BrowseFeed feed, int limit, string? genre = null, RecommendationFilters? filters = null, CancellationToken ct = default, DateOnly? releasedSince = null) {
            Interlocked.Increment(ref _queries);
            if (Gate is { } gate) { Entered.TrySetResult(); await gate.Task.WaitAsync(ct); }
            return [.. Enumerable.Range(1, limit).Select(i => new MangaBakaRecommendation($"{i}", $"Pick {i}", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null))];
        }
    }
    private static DiscoverService Service(CountingStore store) => new(store, null!, null!, null!, NullLogger<DiscoverService>.Instance);
    [Fact] public async Task One_build_serves_both_rail_depths() {
        var store = new CountingStore();
        var discover = Service(store);
        var shallow = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        var queries = store.Queries;
        var deep = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
        Equal(queries, store.Queries);
        All(shallow, r => Equal(DiscoverService.RailSize, r.Items.Count));
        All(deep, r => Equal(DiscoverService.RefillRailSize, r.Items.Count));
    }
    [Fact] public async Task A_rebuild_in_progress_does_not_stall_readers_of_the_previous_set() {
        var store = new CountingStore();
        var discover = Service(store);
        var before = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        var perBuild = store.Queries;
        store.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuild = discover.GetFeedsAsync(refresh: true, ContentRating.Safe);
        await store.Entered.Task.WaitAsync(Timeout);
        var during = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe).WaitAsync(Timeout);
        var refreshDuring = discover.GetFeedsAsync(refresh: true, ContentRating.Safe);
        Equal(before.Count, during.Count);
        False(rebuild.IsCompleted);
        store.Gate.SetResult();
        await rebuild.WaitAsync(Timeout);
        await refreshDuring.WaitAsync(Timeout);
        Equal(perBuild * 2, store.Queries);
    }
    [Fact] public async Task A_refresh_rebuilds_even_while_another_ceilings_build_runs() {
        var store = new CountingStore();
        var discover = Service(store);
        await discover.GetFeedsAsync(refresh: false, ContentRating.Suggestive);
        var warm = store.Queries;
        store.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cold = discover.GetFeedsAsync(refresh: false, ContentRating.Safe);
        await store.Entered.Task.WaitAsync(Timeout);
        var refresh = discover.GetFeedsAsync(refresh: true, ContentRating.Suggestive);
        False(refresh.IsCompleted);
        store.Gate.SetResult();
        await cold.WaitAsync(Timeout);
        await refresh.WaitAsync(Timeout);
        Equal(warm * 3, store.Queries);
    }
    private sealed class RichBrowseStore() : MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance) {
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => FromResult(true);
        private static List<MangaBakaRecommendation> MakeItems(int limit, string prefix) =>
            [.. Enumerable.Range(1, limit).Select(i => new MangaBakaRecommendation(ProviderId: $"{i}", Title: $"{prefix} {i}", CoverUrl: $"https://cdn.mangabaka.dev/covers/{i}.jpg", Year: 2024, Description: $"Full synopsis for {prefix} {i}", Status: SeriesStatus.Completed, Rating: 85, TotalChapters: 50, MatchedGenres: ["Action"], MatchedTags: [], AuthorMatch: false, RelationKind: null,
                RelatedToTitle: null,
                ThumbUrl: $"https://cdn.mangabaka.dev/imgproxy/plain/x250@1/{i}.jpg",
                ThumbUrlHiDpi: $"https://cdn.mangabaka.dev/imgproxy/plain/x250@2/{i}.jpg"))];
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetBrowseAsync(BrowseFeed feed, int limit, string? genre = null, RecommendationFilters? filters = null, CancellationToken ct = default, DateOnly? releasedSince = null) => Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(MakeItems(limit, feed.ToString()));
        public override Task<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>> GetGenreBrowseBatchAsync(IReadOnlyList<string> genres, int limit, RecommendationFilters? filters = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<MangaBakaRecommendation>>>(genres.ToDictionary(g => g, g => (IReadOnlyList<MangaBakaRecommendation>)MakeItems(limit, g), StringComparer.Ordinal));
    }
    [Fact] public async Task Cached_rails_slim_wire_fields_while_preserving_lead_descriptions_under_suppression() {
        var discover = new DiscoverService(new RichBrowseStore(), null!, null!, null!, NullLogger<DiscoverService>.Instance);
        var feeds = await discover.GetFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
        var genres = await discover.GetGenreFeedsAsync(refresh: false, ContentRating.Safe, depth: DiscoverService.RefillRailSize);
        foreach (var item in feeds.SelectMany(r => r.Items).Concat(genres.SelectMany(r => r.Items))) { Null(item.CoverUrl); Null(item.ThumbUrlHiDpi); NotNull(item.ThumbUrl); }
        var trending = feeds.Single(r => r.Key == "trending");
        All(trending.Items, i => NotNull(i.Description));
        foreach (var other in feeds.Where(r => r.Key != "trending")) { All(other.Items, i => Null(i.Description)); }
        for (var idx = 0; idx < genres.Count; idx++) {
            if (idx < DiscoverService.GenreLeadRails) { All(genres[idx].Items, i => NotNull(i.Description)); }
            else { All(genres[idx].Items, i => Null(i.Description)); }
        }
        var suppressed = Enumerable.Range(1, 50).Select(i => (long)i).ToHashSet();
        var filteredTrending = trending.Items.Where(i => !suppressed.Contains(long.Parse(i.ProviderId))).Take(DiscoverService.RailSize).ToList();
        Equal(30, filteredTrending.Count);
        Equal("Full synopsis for Trending 51", filteredTrending[0].Description);
        Equal("Full synopsis for Trending 52", filteredTrending[1].Description);
        Equal("Full synopsis for Trending 53", filteredTrending[2].Description);
        Same(filteredTrending[0], filteredTrending[0].SlimForWire(keepDescription: true));
        Same(feeds[1].Items[0], feeds[1].Items[0].SlimForWire(keepDescription: false));
    }
}
