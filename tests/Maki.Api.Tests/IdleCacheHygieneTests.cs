using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Sources.Suwayomi;
namespace Maki.Api.Tests;
public class IdleCacheHygieneTests {
    [Fact] public void ReviewCache_enforces_lru_cap_and_drops_expired() {
        var clock = new ManualClock(UtcOff(2026, 12, 5, 12, 0, 0));
        var cache = new ReviewCache<int>(Hours(12), maxEntries: 3, time: clock);
        IReadOnlyList<MangaReview> R(string text) => [new MangaReview("Author", 8, text, null, null, [])];
        cache.Set(1, R("one"));
        cache.Set(2, R("two"));
        cache.Set(3, R("three"));
        Equal(3, cache.Count);
        True(cache.TryGet(1, out var hit1));
        Equal("one", hit1[0].Text);
        cache.Set(4, R("four"));
        Equal(3, cache.Count);
        True(cache.TryGet(1, out _));
        False(cache.TryGet(2, out _));
        True(cache.TryGet(3, out _));
        True(cache.TryGet(4, out _));
        clock.Advance(Hours(6));
        cache.Set(5, R("five"));
        clock.Advance(Hours(7));
        var dropped = cache.DropExpired();
        True(dropped >= 2);
        Equal(1, cache.Count);
        True(cache.TryGet(5, out _));
    }
    [Fact] public void SourceMatchSearchCache_enforces_cap_32_and_drops_expired() {
        var clock = new ManualClock(UtcOff(2026, 12, 5, 12, 0, 0));
        var cache = new SourceMatchSearchCache(clock);
        var target = new SourceMatchService.MatchTarget("Title", null, new Dictionary<string, string>(), [], [], []);
        for (var i = 1; i <= SourceMatchSearchCache.MaxEntries + 10; i++) { clock.Advance(Secs(1)); cache.Store(i, target, []); }
        Equal(SourceMatchSearchCache.MaxEntries, cache.Count);
        Null(cache.Take(1, target));
        NotNull(cache.Take(SourceMatchSearchCache.MaxEntries + 10, target));
        clock.Advance(Hours(2));
        Equal(SourceMatchSearchCache.MaxEntries - 1, cache.DropExpired());
        Equal(0, cache.Count);
    }
    [Fact] public async Task ArtifactIdleUnloadJob_sweeps_expired_caches_compacts_memory_cache_and_resets_upscale_pools() {
        var clock = new ManualClock(UtcOff(2026, 12, 5, 12, 0, 0));
        var activity = new AppIdleActivity(clock);
        using var queryCache = new EfQueryCache(Mins(20));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var expiredEvicted = false;
        var liveEvicted = false;
        using (var entry = memoryCache.CreateEntry("expired")) { entry.AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds(-5); entry.RegisterPostEvictionCallback((_, _, _, _) => expiredEvicted = true); entry.Value = new byte[1024]; }
        using (var entry = memoryCache.CreateEntry("live")) { entry.AbsoluteExpiration = DateTimeOffset.UtcNow.AddHours(1); entry.RegisterPostEvictionCallback((_, _, _, _) => liveEvicted = true); entry.Value = "still-alive"; }
        var catalog = new SourceCatalog(Mins(1), clock);
        var catalogFetches = 0;
        await catalog.LoadAsync(_ => { catalogFetches++; return FromResult(new List<SourceSeriesResult> { new("1", "Title", "http://example.test/1", null) }); });
        var searchCache = new SourceMatchSearchCache(clock);
        searchCache.Store(42, new SourceMatchService.MatchTarget("Title", null, new Dictionary<string, string>(), [], [], []), []);
        var suwayomi = new SuwayomiMangaIdCache();
        var server = new Uri("http://suwayomi.local:4567/");
        suwayomi.SetManga(server, "1", "/m/1", 10);
        clock.Advance(Hours(2));
        var busy = true;
        var upscaleResets = 0;
        var staging = GetTempPath();
        var dump = new MangaBakaDumpOptions("", staging);
        var job = new ArtifactIdleUnloadJob(new CatalogueIndexCache(dump, NullLogger<CatalogueIndexCache>.Instance), new VectorIndexCache(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), dump, NullLogger<VectorIndexCache>.Instance), new CoReadCache(new CoReadOptions("", staging), NullLogger<CoReadCache>.Instance), new EaseCache(new EaseOptions(""), NullLogger<EaseCache>.Instance),
            new RecoGraphCache(new RecoGraphOptions("", staging), NullLogger<RecoGraphCache>.Instance),
            new ReaderCohortCache(new ReaderCohortOptions("", staging), NullLogger<ReaderCohortCache>.Instance),
            new SourceChapterListCache(clock, NullLogger<SourceChapterListCache>.Instance),
            NullLogger<ArtifactIdleUnloadJob>.Instance,
            new CoreIdleCleanup(NullLogger<CoreIdleCleanup>.Instance, activity: activity, collect: () => { }, collectIdle: () => { }, trim: () => { }, clearSqlitePools: () => false, isBackgroundBusy: () => busy, readTrimmableBytes: () => 0, resetUpscalePools: () => upscaleResets++),
            queryCache: queryCache,
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            memoryCache: memoryCache,
            suwayomiIds: suwayomi,
            sourceMatchCache: searchCache);
        await job.Execute(null!);
        await catalog.LoadAsync(_ => { catalogFetches++; return FromResult(new List<SourceSeriesResult> { new("1", "Title", "http://example.test/1", null) }); });
        Equal(2, catalogFetches);
        Equal(0, searchCache.Count);
        Equal(0, upscaleResets);
        True(memoryCache.TryGetValue("live", out var liveVal));
        Equal("still-alive", liveVal);
        False(liveEvicted);
        var waited = 0;
        while (!expiredEvicted && waited < 2000) { await Task.Delay(20); waited += 20; }
        True(expiredEvicted);
        busy = false;
        await job.Execute(null!);
        Equal(1, upscaleResets);
    }
    [Fact] public async Task ReaderRecapCache_ReleaseIfIdle_clears_completed_entries_when_idle() {
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var cache = new ReaderRecapCache(archives, NullLogger<ReaderRecapCache>.Instance);
        var series = new Series { Id = 1, Title = "Test" };
        var chapter = new ReaderService.ChapterSlice(new Chapter { Id = 2, Number = 2 }, series, ChapterFileId: 2, ArchivePath: "missing-2.cbz", ArchiveSize: 0, Pages: [], StartPage: 0, PageCount: 0);
        var previous = new ReaderService.ChapterSlice(new Chapter { Id = 1, Number = 1 }, series, ChapterFileId: 1, ArchivePath: "missing-1.cbz", ArchiveSize: 0, Pages: [], StartPage: 0, PageCount: 0);
        Null(await cache.FindAsync(chapter, previous, default));
        Equal(1, cache.Count);
        False(cache.ReleaseIfIdle(Mins(15)));
        Equal(1, cache.Count);
        True(cache.ReleaseIfIdle(TimeSpan.Zero));
        Equal(0, cache.Count);
        False(cache.ReleaseIfIdle(TimeSpan.Zero));
    }
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider { private DateTimeOffset _now = start; public override DateTimeOffset GetUtcNow() => _now; public override long GetTimestamp() => _now.UtcTicks; public override long TimestampFrequency => TimeSpan.TicksPerSecond; public void Advance(TimeSpan delta) => _now += delta; }
}
