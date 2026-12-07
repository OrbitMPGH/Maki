using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Sources.Suwayomi;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class IdleCacheHygieneTests
{
    [Fact]
    public void ReviewCache_enforces_lru_cap_and_drops_expired()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var cache = new ReviewCache<int>(TimeSpan.FromHours(12), maxEntries: 3, time: clock);
        IReadOnlyList<MangaReview> R(string text) => [new MangaReview("Author", 8, text, null, null, [])];

        cache.Set(1, R("one"));
        cache.Set(2, R("two"));
        cache.Set(3, R("three"));
        Assert.Equal(3, cache.Count);

        // Touch 1 so 2 becomes the LRU entry.
        Assert.True(cache.TryGet(1, out var hit1));
        Assert.Equal("one", hit1[0].Text);

        cache.Set(4, R("four"));
        Assert.Equal(3, cache.Count);
        Assert.True(cache.TryGet(1, out _));
        Assert.False(cache.TryGet(2, out _));
        Assert.True(cache.TryGet(3, out _));
        Assert.True(cache.TryGet(4, out _));

        // Advance past TTL and add a fresh entry; DropExpired drops only the stale ones.
        clock.Advance(TimeSpan.FromHours(6));
        cache.Set(5, R("five"));
        clock.Advance(TimeSpan.FromHours(7));

        var dropped = cache.DropExpired();
        Assert.True(dropped >= 2);
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet(5, out _));
    }

    [Fact]
    public void SourceMatchSearchCache_enforces_cap_32_and_drops_expired()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var cache = new SourceMatchSearchCache(clock);
        var target = new SourceMatchService.MatchTarget("Title", null, new Dictionary<string, string>(), [], [], []);

        for (var i = 1; i <= SourceMatchSearchCache.MaxEntries + 10; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            cache.Store(i, target, []);
        }

        Assert.Equal(SourceMatchSearchCache.MaxEntries, cache.Count);
        // Oldest 10 entries (1..10) were evicted; newest survive.
        Assert.Null(cache.Take(1, target));
        Assert.NotNull(cache.Take(SourceMatchSearchCache.MaxEntries + 10, target));

        // Remaining entries expire after 1 hour.
        clock.Advance(TimeSpan.FromHours(2));
        var dropped = cache.DropExpired();
        Assert.Equal(SourceMatchSearchCache.MaxEntries - 1, dropped);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task ArtifactIdleUnloadJob_sweeps_expired_caches_compacts_memory_cache_and_resets_upscale_pools()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var queryCache = new EfQueryCache(TimeSpan.FromMinutes(20));

        // MemoryCache with 1 expired entry (with eviction callback) and 1 live entry.
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var expiredEvicted = false;
        var liveEvicted = false;
        using (var entry = memoryCache.CreateEntry("expired"))
        {
            entry.AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds(-5);
            entry.RegisterPostEvictionCallback((_, _, _, _) => expiredEvicted = true);
            entry.Value = new byte[1024];
        }
        using (var entry = memoryCache.CreateEntry("live"))
        {
            entry.AbsoluteExpiration = DateTimeOffset.UtcNow.AddHours(1);
            entry.RegisterPostEvictionCallback((_, _, _, _) => liveEvicted = true);
            entry.Value = "still-alive";
        }

        // Expired SourceCatalog and SourceMatchSearchCache.
        var catalog = new SourceCatalog(TimeSpan.FromMinutes(1), clock);
        var catalogFetches = 0;
        await catalog.LoadAsync(_ =>
        {
            catalogFetches++;
            return Task.FromResult(new List<SourceSeriesResult> { new("1", "Title", "http://example.test/1", null) });
        });
        var searchCache = new SourceMatchSearchCache(clock);
        searchCache.Store(42, new SourceMatchService.MatchTarget("Title", null, new Dictionary<string, string>(), [], [], []), []);

        var suwayomi = new SuwayomiMangaIdCache();
        var server = new Uri("http://suwayomi.local:4567/");
        suwayomi.SetManga(server, "1", "/m/1", 10);

        clock.Advance(TimeSpan.FromHours(2));

        var busy = true;
        var upscaleResets = 0;
        var staging = Path.GetTempPath();
        var dump = new MangaBakaDumpOptions("", staging);
        var job = new ArtifactIdleUnloadJob(
            new CatalogueIndexCache(dump, NullLogger<CatalogueIndexCache>.Instance),
            new VectorIndexCache(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), dump, NullLogger<VectorIndexCache>.Instance),
            new CoReadCache(new CoReadOptions("", staging), NullLogger<CoReadCache>.Instance),
            new EaseCache(new EaseOptions(""), NullLogger<EaseCache>.Instance),
            new RecoGraphCache(new RecoGraphOptions("", staging), NullLogger<RecoGraphCache>.Instance),
            new ReaderCohortCache(new ReaderCohortOptions("", staging), NullLogger<ReaderCohortCache>.Instance),
            new SourceChapterListCache(clock, NullLogger<SourceChapterListCache>.Instance),
            NullLogger<ArtifactIdleUnloadJob>.Instance,
            new CoreIdleCleanup(
                NullLogger<CoreIdleCleanup>.Instance,
                activity: activity,
                collect: () => { },
                collectIdle: () => { },
                trim: () => { },
                clearSqlitePools: () => false,
                isBackgroundBusy: () => busy,
                readTrimmableBytes: () => 0,
                resetUpscalePools: () => upscaleResets++),
            queryCache: queryCache,
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            memoryCache: memoryCache,
            suwayomiIds: suwayomi,
            sourceMatchCache: searchCache);

        // Tick 1: background busy -> expired sweeps run, UpscaleDetector.ResetPools is held back.
        await job.Execute(null!);
        // Expired catalog was dropped, so the next load refetches.
        await catalog.LoadAsync(_ =>
        {
            catalogFetches++;
            return Task.FromResult(new List<SourceSeriesResult> { new("1", "Title", "http://example.test/1", null) });
        });
        Assert.Equal(2, catalogFetches);
        Assert.Equal(0, searchCache.Count);
        Assert.Equal(0, upscaleResets);
        Assert.True(memoryCache.TryGetValue("live", out var liveVal));
        Assert.Equal("still-alive", liveVal);
        Assert.False(liveEvicted);
        // Post-eviction callback fires on the thread pool; wait briefly for it.
        var waited = 0;
        while (!expiredEvicted && waited < 2000)
        {
            await Task.Delay(20);
            waited += 20;
        }
        Assert.True(expiredEvicted);

        // Tick 2: background quiet -> UpscaleDetector.ResetPools runs.
        busy = false;
        await job.Execute(null!);
        Assert.Equal(1, upscaleResets);
    }

    [Fact]
    public async Task ReaderRecapCache_ReleaseIfIdle_clears_completed_entries_when_idle()
    {
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var cache = new ReaderRecapCache(archives, NullLogger<ReaderRecapCache>.Instance);
        var series = new Maki.Core.Entities.Series { Id = 1, Title = "Test" };
        var chapter = new ReaderService.ChapterSlice(
            new Maki.Core.Entities.Chapter { Id = 2, Number = 2 },
            series,
            ChapterFileId: 2,
            ArchivePath: "missing-2.cbz",
            ArchiveSize: 0,
            Pages: [],
            StartPage: 0,
            PageCount: 0);
        var previous = new ReaderService.ChapterSlice(
            new Maki.Core.Entities.Chapter { Id = 1, Number = 1 },
            series,
            ChapterFileId: 1,
            ArchivePath: "missing-1.cbz",
            ArchiveSize: 0,
            Pages: [],
            StartPage: 0,
            PageCount: 0);

        Assert.Null(await cache.FindAsync(chapter, previous, default));
        Assert.Equal(1, cache.Count);

        // Within idle window: kept.
        Assert.False(cache.ReleaseIfIdle(TimeSpan.FromMinutes(15)));
        Assert.Equal(1, cache.Count);

        // Past idle window: completed entry is released.
        Assert.True(cache.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Equal(0, cache.Count);
        Assert.False(cache.ReleaseIfIdle(TimeSpan.Zero));
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
