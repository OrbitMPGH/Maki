using Maki.Core.Http;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Core.Tests;

/// <summary>
/// The cache that stops a bulk enqueue listing one series' catalog once per queued chapter. That
/// fan-out is what buried the shared rate limiter, timed the whole batch out against the HttpClient
/// timeout, and left the queue cycling between Failed and the five-minute retry sweep.
/// </summary>
public class SourceChapterListCacheTests
{
    private sealed class CountingSource : ISource
    {
        public string Name => "counting";
        public string DisplayName => Name;
        public string BaseUrl => "https://counting.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;

        public int ListCalls;
        /// <summary>Holds every listing open until completed, so the callers a test starts all overlap it.</summary>
        public TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Held;
        public Exception? Throws;

        public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
            string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ListCalls);
            if (Held)
            {
                await Hold.Task.WaitAsync(ct);
            }

            if (Throws is not null)
            {
                throw Throws;
            }

            return [new(Name, sourceSeriesId, "1", "1", 1m, null, null, languageFilter ?? "en", null)];
        }

        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static SourceChapterListCache NewCache(TimeProvider? time = null) =>
        new(time ?? TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);

    [Fact]
    public async Task Expired_listings_are_dropped_well_below_the_cap()
    {
        var clock = new StoppedClock(DateTimeOffset.UtcNow);
        var source = new CountingSource();
        var cache = NewCache(clock);
        await cache.GetAsync(source, "series-1", "en");
        await cache.GetAsync(source, "series-2", "en");

        Assert.Equal(0, cache.DropExpired());

        clock.Now += SourceChapterListCache.Ttl;
        await cache.GetAsync(source, "series-3", "en");

        // series-3's own fetch already swept the other two.
        Assert.Equal(0, cache.DropExpired());
        clock.Now += SourceChapterListCache.Ttl;
        Assert.Equal(1, cache.DropExpired());
    }

    [Fact]
    public async Task Repeated_lookups_for_one_series_list_it_once()
    {
        var source = new CountingSource();
        var cache = NewCache();

        for (var i = 0; i < 50; i++)
        {
            await cache.GetAsync(source, "series-1", "en");
        }

        Assert.Equal(1, source.ListCalls);
    }

    /// <summary>
    /// The case that actually happens: every chapter of a series is enqueued at once and each fires
    /// its own detached resolve, so the calls overlap rather than arriving one after another. Without
    /// single-flighting, the TTL alone would let all of them miss and go to the network together.
    /// </summary>
    [Fact]
    public async Task Concurrent_lookups_for_one_series_share_a_single_listing()
    {
        var source = new CountingSource { Held = true };
        var cache = NewCache();

        var calls = Enumerable.Range(0, 25).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, source.ListCalls);
        Assert.All(results, r => Assert.Single(r));
    }

    [Fact]
    public async Task Different_series_and_language_are_cached_separately()
    {
        var source = new CountingSource();
        var cache = NewCache();

        await cache.GetAsync(source, "series-1", "en");
        await cache.GetAsync(source, "series-2", "en");
        await cache.GetAsync(source, "series-1", "es");
        await cache.GetAsync(source, "series-1", null);

        Assert.Equal(4, source.ListCalls);
    }

    [Fact]
    public async Task A_listing_is_re_fetched_once_the_ttl_has_passed()
    {
        var clock = new StoppedClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var source = new CountingSource();
        var cache = NewCache(clock);

        await cache.GetAsync(source, "series-1", "en");
        clock.Now = clock.Now.Add(SourceChapterListCache.Ttl - TimeSpan.FromSeconds(1));
        await cache.GetAsync(source, "series-1", "en");
        Assert.Equal(1, source.ListCalls);

        clock.Now = clock.Now.AddSeconds(2);
        await cache.GetAsync(source, "series-1", "en");
        Assert.Equal(2, source.ListCalls);
    }

    /// <summary>
    /// A source that was briefly down must not be remembered as broken for the rest of the TTL —
    /// that would fail every remaining chapter of the batch for the same stale reason.
    /// </summary>
    [Fact]
    public async Task A_failed_listing_is_not_cached()
    {
        var source = new CountingSource { Throws = new HttpRequestException("boom") };
        var cache = NewCache();

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, "series-1", "en"));
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(source, "series-1", "en"));
        Assert.Equal(2, source.ListCalls);

        source.Throws = null;
        var chapters = await cache.GetAsync(source, "series-1", "en");
        Assert.Single(chapters);
        Assert.Equal(3, source.ListCalls);
    }

    /// <summary>
    /// Callers queued behind a listing that fails get its exception rather than each re-running a
    /// fetch that just timed out; a 429 stays a RateLimitException so the item is still parked.
    /// </summary>
    [Fact]
    public async Task Callers_queued_behind_a_failing_listing_share_its_failure()
    {
        var source = new CountingSource
        {
            Held = true,
            Throws = new RateLimitException("429", TimeSpan.FromSeconds(30)),
        };
        var cache = NewCache();

        var calls = Enumerable.Range(0, 5).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();
        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<RateLimitException>(() => call);
        }

        Assert.Equal(1, source.ListCalls);
    }

    /// <summary>
    /// An HttpClient timeout surfaces as a TaskCanceledException. The callers queued behind it never
    /// had their own token cancelled, so they get the shared failure as a timeout, not a cancellation.
    /// </summary>
    [Fact]
    public async Task Callers_queued_behind_a_timed_out_listing_get_a_timeout_not_a_cancellation()
    {
        var source = new CountingSource
        {
            Held = true,
            Throws = new TaskCanceledException("HttpClient.Timeout", new TimeoutException()),
        };
        var cache = NewCache();

        var calls = Enumerable.Range(0, 4).Select(_ => cache.GetAsync(source, "series-1", "en")).ToList();
        source.Hold.SetResult();

        await Assert.ThrowsAsync<TaskCanceledException>(() => calls[0]);
        foreach (var call in calls.Skip(1))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }

        Assert.Equal(1, source.ListCalls);
    }

    /// <summary>
    /// ChapterSyncService lists uncached and seeds the result here, so the enqueues a monitored
    /// refresh fires straight afterwards resolve against the listing that just found their chapter
    /// rather than a stale one that predates it.
    /// </summary>
    [Fact]
    public async Task A_stored_listing_is_served_without_going_to_the_source()
    {
        var source = new CountingSource();
        var cache = NewCache();
        var fresh = new SourceChapter[]
        {
            new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null)
        };

        cache.Store(source, "series-1", "en", fresh);
        var served = await cache.GetAsync(source, "series-1", "en");

        Assert.Equal(0, source.ListCalls);
        Assert.Equal("99", Assert.Single(served).SourceChapterId);
    }

    [Fact]
    public async Task Store_replaces_an_already_cached_listing()
    {
        var source = new CountingSource();
        var cache = NewCache();

        await cache.GetAsync(source, "series-1", "en");
        cache.Store(source, "series-1", "en",
            [new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null)]);

        var served = await cache.GetAsync(source, "series-1", "en");
        Assert.Equal(1, source.ListCalls);
        Assert.Equal("99", Assert.Single(served).SourceChapterId);
    }

    private sealed class GroupSource : IScanlationGroupSource
    {
        public string Name => "groups";
        public string DisplayName => Name;
        public string BaseUrl => "https://groups.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public int UploadCalls;
        public int ChapterCalls;

        public static SourceChapter Upload(string id, string group, int day) =>
            new("groups", "s", id, "1", 1m, null, null, "en", new DateTime(2025, 1, day, 0, 0, 0, DateTimeKind.Utc), Group: group);

        public Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(string sourceSeriesId, string? languageFilter, CancellationToken ct = default)
        {
            Interlocked.Increment(ref UploadCalls);
            return Task.FromResult<IReadOnlyList<SourceChapter>>([Upload("a", "Alpha", 1), Upload("b", "Beta", 2)]);
        }

        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ChapterCalls);
            throw new InvalidOperationException("The cache lists uploads for a group source.");
        }

        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task A_group_source_is_listed_once_and_each_read_picks_under_its_own_lists()
    {
        var source = new GroupSource();
        var cache = NewCache();

        var plain = await cache.GetAsync(source, "s", null);
        var preferred = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of(["Beta"], []));
        var kept = await cache.GetAsync(source, "s", null, null, new HashSet<string> { "b" });

        Assert.Equal("a", Assert.Single(plain).SourceChapterId);
        Assert.Equal("b", Assert.Single(preferred).SourceChapterId);
        Assert.Equal("b", Assert.Single(kept).SourceChapterId);
        Assert.Equal("a", Assert.Single(cache.TryGetFresh(source, "s", null)!).SourceChapterId);
        Assert.Equal((1, 0), (source.UploadCalls, source.ChapterCalls));
        Assert.Same(preferred, await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of(["beta"], [])));
    }

    [Fact]
    public async Task Two_lists_that_would_once_have_shared_a_key_get_their_own_pick()
    {
        var source = new GroupSource();
        var cache = NewCache();
        cache.Store(source, "s", null,
            [GroupSource.Upload("x", "A|B", 1), GroupSource.Upload("y", "A", 2), GroupSource.Upload("z", "C", 3)]);

        var oneName = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of([], ["A|B"]));
        var twoNames = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of([], ["A", "B"]));

        Assert.Equal("y", Assert.Single(oneName).SourceChapterId);
        Assert.Equal("x", Assert.Single(twoNames).SourceChapterId);
    }

    [Fact]
    public async Task A_fetch_that_began_before_a_store_does_not_replace_it()
    {
        var source = new CountingSource { Held = true };
        var cache = NewCache();
        var fetching = cache.GetAsync(source, "series-1", "en");
        await WaitUntilAsync(() => Volatile.Read(ref source.ListCalls) == 1);

        cache.Store(source, "series-1", "en", [new(source.Name, "series-1", "99", "99", 99m, null, null, "en", null)]);
        source.Hold.SetResult();

        Assert.Equal("99", Assert.Single(await fetching).SourceChapterId);
        Assert.Equal("99", Assert.Single(cache.TryGetFresh(source, "series-1", "en")!).SourceChapterId);
    }

    [Fact]
    public async Task A_new_listing_drops_the_picks_made_from_the_old_one()
    {
        var source = new GroupSource();
        var cache = NewCache();
        var groups = ScanlationGroupPreference.Of(["Beta"], []);
        var before = await cache.GetAsync(source, "s", null, groups);

        cache.Store(source, "s", null, [GroupSource.Upload("n", "Alpha", 1), GroupSource.Upload("m", "Beta", 2)]);
        var after = await cache.GetAsync(source, "s", null, groups);

        Assert.Equal("b", Assert.Single(before).SourceChapterId);
        Assert.Equal("m", Assert.Single(after).SourceChapterId);
    }

    private static async Task WaitUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(done());
    }

    [Fact]
    public async Task Stored_uploads_of_a_group_source_are_picked_on_read()
    {
        var source = new GroupSource();
        var cache = NewCache();

        cache.Store(source, "s", null, [GroupSource.Upload("x", "Alpha", 3), GroupSource.Upload("y", "Beta", 1)]);
        var served = await cache.GetAsync(source, "s", null, ScanlationGroupPreference.Of([], ["Beta"]));

        Assert.Equal("x", Assert.Single(served).SourceChapterId);
        Assert.Equal(0, source.UploadCalls);
    }
}
