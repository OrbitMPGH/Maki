namespace Maki.Core.Tests;
public class SourceChapterListCacheTests {
    private sealed class CountingSource : ISource {
        public string Name => "counting";
        public string DisplayName => Name;
        public string BaseUrl => "https://counting.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public int ListCalls;
        public TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Held;
        public Exception? Throws;
        public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
            Interlocked.Increment(ref ListCalls);
            if (Held) { await Hold.Task.WaitAsync(ct); }
            if (Throws is not null) { throw Throws; }
            return [new(Name, sourceSeriesId, "1", "1", 1m, null, null, languageFilter ?? "en", null)];
        }
        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static SourceChapterListCache NewCache(TimeProvider? time = null) => new(time ?? TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);
    [Fact] public async Task Expired_listings_are_dropped_well_below_the_cap() {
        var clock = new StoppedClock(DateTimeOffset.UtcNow);
        var source = new CountingSource();
        var cache = NewCache(clock);
        await cache.GetAsync(source, "series-1", "en");
        await cache.GetAsync(source, "series-2", "en");
        Equal(0, cache.DropExpired());
        clock.Now += SourceChapterListCache.Ttl;
        await cache.GetAsync(source, "series-3", "en");
        Equal(0, cache.DropExpired());
        clock.Now += SourceChapterListCache.Ttl;
        Equal(1, cache.DropExpired());
    }
    [Fact] public async Task Repeated_lookups_for_one_series_list_it_once() {
        var source = new CountingSource();
        var cache = NewCache();
        for (var i = 0; i < 50; i++) { await cache.GetAsync(source, "series-1", "en"); }
        Equal(1, source.ListCalls);
    }
    [Fact] public async Task Concurrent_lookups_for_one_series_share_a_single_listing() {
        var source = new CountingSource { Held = true };
        var cache = NewCache();
        var calls = Enumerable.Range(0, 25).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();
        var results = await WhenAll(calls);
        Equal(1, source.ListCalls);
        All(results, r => Single(r));
    }
    [Fact] public async Task Different_series_and_language_are_cached_separately() {
        var source = new CountingSource();
        var cache = NewCache();
        await cache.GetAsync(source, "series-1", "en");
        await cache.GetAsync(source, "series-2", "en");
        await cache.GetAsync(source, "series-1", "es");
        await cache.GetAsync(source, "series-1", null);
        Equal(4, source.ListCalls);
    }
    [Fact] public async Task A_listing_is_re_fetched_once_the_ttl_has_passed() {
        var clock = new StoppedClock(UtcOff(2026, 1, 1));
        var source = new CountingSource();
        var cache = NewCache(clock);
        await cache.GetAsync(source, "series-1", "en");
        clock.Now = clock.Now.Add(SourceChapterListCache.Ttl - Secs(1));
        await cache.GetAsync(source, "series-1", "en");
        Equal(1, source.ListCalls);
        clock.Now = clock.Now.AddSeconds(2);
        await cache.GetAsync(source, "series-1", "en");
        Equal(2, source.ListCalls);
    }
    [Fact] public async Task A_failed_listing_is_not_cached() {
        var source = new CountingSource { Throws = new HttpRequestException("boom") };
        var cache = NewCache();
        await ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, "series-1", "en"));
        await ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, "series-1", "en"));
        Equal(2, source.ListCalls);
        source.Throws = null;
        Single(await cache.GetAsync(source, "series-1", "en"));
        Equal(3, source.ListCalls);
    }
    [Fact] public async Task Callers_queued_behind_a_failing_listing_share_its_failure() {
        var source = new CountingSource { Held = true, Throws = new RateLimitException("429", Secs(30)), };
        var cache = NewCache();
        var calls = Enumerable.Range(0, 5).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();
        foreach (var call in calls) { await ThrowsAsync<RateLimitException>(() => call); }
        Equal(1, source.ListCalls);
    }
    [Fact] public async Task Callers_queued_behind_a_timed_out_listing_get_a_timeout_not_a_cancellation() {
        var source = new CountingSource { Held = true, Throws = new TaskCanceledException("HttpClient.Timeout", new TimeoutException()), };
        var cache = NewCache();
        var calls = Enumerable.Range(0, 4).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();
        await ThrowsAsync<TaskCanceledException>(() => calls[0]);
        foreach (var call in calls.Skip(1)) { await ThrowsAsync<TimeoutException>(() => call); }
        Equal(1, source.ListCalls);
    }
    [Fact] public async Task A_stored_listing_is_served_without_going_to_the_source() {
        var source = new CountingSource();
        var cache = NewCache();
        var fresh = new SourceChapter[] { new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null) };
        cache.Store(source, "series-1", "en", fresh);
        var served = await cache.GetAsync(source, "series-1", "en");
        Equal(0, source.ListCalls);
        Equal("99", Single(served).SourceChapterId);
    }
    [Fact] public async Task Store_replaces_an_already_cached_listing() {
        var source = new CountingSource();
        var cache = NewCache();
        await cache.GetAsync(source, "series-1", "en");
        cache.Store(source, "series-1", "en", [new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null)]);
        var served = await cache.GetAsync(source, "series-1", "en");
        Equal(1, source.ListCalls);
        Equal("99", Single(served).SourceChapterId);
    }
    private sealed class GroupSource : IScanlationGroupSource {
        public string Name => "groups";
        public string DisplayName => Name;
        public string BaseUrl => "https://groups.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public int UploadCalls;
        public int ChapterCalls;
        public static SourceChapter Upload(string id, string group, int day) => new("groups", "s", id, "1", 1m, null, null, "en", new DateTime(2025, 1, day, 0, 0, 0, DateTimeKind.Utc), Group: group);
        public Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(string sourceSeriesId, string? languageFilter, CancellationToken ct = default) { Interlocked.Increment(ref UploadCalls); return Task.FromResult<IReadOnlyList<SourceChapter>>([Upload("a", "Alpha", 1), Upload("b", "Beta", 2)]); }
        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) { Interlocked.Increment(ref ChapterCalls); throw new InvalidOperationException("The cache lists uploads for a group source."); }
        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
    }
    [Fact] public async Task A_group_source_is_listed_once_and_each_read_picks_under_its_own_lists() {
        var source = new GroupSource();
        var cache = NewCache();
        var plain = await cache.GetAsync(source, "s", null);
        var preferred = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of(["Beta"], []));
        var kept = await cache.GetAsync(source, "s", null, null, new HashSet<string> { "b" });
        Equal("a", Single(plain).SourceChapterId);
        Equal("b", Single(preferred).SourceChapterId);
        Equal("b", Single(kept).SourceChapterId);
        Equal("a", Single(cache.TryGetFresh(source, "s", null)!).SourceChapterId);
        Equal((1, 0), (source.UploadCalls, source.ChapterCalls));
        Same(preferred, await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of(["beta"], [])));
    }
    [Fact] public async Task Two_lists_that_would_once_have_shared_a_key_get_their_own_pick() {
        var source = new GroupSource();
        var cache = NewCache();
        cache.Store(source, "s", null, [GroupSource.Upload("x", "A|B", 1), GroupSource.Upload("y", "A", 2), GroupSource.Upload("z", "C", 3)]);
        var oneName = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of([], ["A|B"]));
        var twoNames = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of([], ["A", "B"]));
        Equal("y", Single(oneName).SourceChapterId);
        Equal("x", Single(twoNames).SourceChapterId);
    }
    [Fact] public async Task A_fetch_that_began_before_a_store_does_not_replace_it() {
        var source = new CountingSource { Held = true };
        var cache = NewCache();
        var fetching = cache.GetAsync(source, "series-1", "en");
        await WaitUntilAsync(() => Volatile.Read(ref source.ListCalls) == 1);
        cache.Store(source, "series-1", "en", [new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null)]);
        source.Hold.SetResult();
        Equal("99", Single(await fetching).SourceChapterId);
        Equal("99", Single(cache.TryGetFresh(source, "series-1", "en")!).SourceChapterId);
    }
    [Fact] public async Task A_new_listing_drops_the_picks_made_from_the_old_one() {
        var source = new GroupSource();
        var cache = NewCache();
        var groups = ScanlationGroupPreference.Of(["Beta"], []);
        var before = await cache.GetAsync(source, "s", null, groups);
        cache.Store(source, "s", null, [GroupSource.Upload("n", "Alpha", 1), GroupSource.Upload("m", "Beta", 2)]);
        var after = await cache.GetAsync(source, "s", null, groups);
        Equal("b", Single(before).SourceChapterId);
        Equal("m", Single(after).SourceChapterId);
    }
    private static async Task WaitUntilAsync(Func<bool> done) {
        for (var i = 0; i < 200 && !done(); i++) { await Task.Delay(10); }
        True(done());
    }
}
