using Maki.Sources.Custom;
using Maki.Sources.MangaDex;
using Maki.Sources.Suwayomi;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Sources.Tests;

public class BoundedSourceCachesTests
{
    [Fact]
    public void SuwayomiMangaIdCache_ReleaseIfIdle_clears_only_past_window()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var cache = new SuwayomiMangaIdCache(clock);
        var server = new Uri("http://suwayomi.local:4567/");

        cache.SetManga(server, "1", "/manga/a", 10);
        cache.SetChapter(server, 10, "/ch/1", 100);
        cache.SetOwner(server, 10, "1");

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(cache.ReleaseIfIdle(TimeSpan.FromMinutes(15)));
        Assert.Equal(10, cache.Manga(server, "1", "/manga/a"));

        // Touching resets the idle clock.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(cache.ReleaseIfIdle(TimeSpan.FromMinutes(15)));

        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(cache.ReleaseIfIdle(TimeSpan.FromMinutes(15)));
        Assert.Null(cache.Manga(server, "1", "/manga/a"));
        Assert.Null(cache.Chapter(server, 10, "/ch/1"));
        Assert.Null(cache.Owner(server, 10));
        Assert.False(cache.ReleaseIfIdle(TimeSpan.Zero));
    }

    [Fact]
    public void MangaDexSource_published_cache_is_bounded_with_lru_eviction()
    {
        var source = new MangaDexSource(new DummyClientFactory());

        for (var i = 0; i < MangaDexSource.MaxPublishedEntries; i++)
        {
            source.SetPublished($"id-{i}", [i]);
        }

        Assert.Equal(MangaDexSource.MaxPublishedEntries, source.PublishedCount);

        // Touch id-0 so it moves to the MRU head; id-1 becomes the LRU victim.
        Assert.Equal([0m], source.PublisherNumbers("id-0"));

        source.SetPublished("id-new", [999m]);

        Assert.Equal(MangaDexSource.MaxPublishedEntries, source.PublishedCount);
        Assert.Equal([0m], source.PublisherNumbers("id-0"));
        Assert.Null(source.PublisherNumbers("id-1"));
        Assert.Equal([999m], source.PublisherNumbers("id-new"));
    }

    [Fact]
    public void CustomExtractor_compiled_regex_cache_is_bounded()
    {
        var uniquePrefix = $"maki_cap_{Guid.NewGuid():N}_";
        for (var i = 0; i < CustomExtractor.MaxCompiledPatterns + 100; i++)
        {
            var regex = CustomExtractor.Compile($"^{uniquePrefix}{i}$");
            Assert.Matches(regex, $"{uniquePrefix}{i}");
        }

        Assert.True(CustomExtractor.CompiledCount <= CustomExtractor.MaxCompiledPatterns);
    }

    private sealed class DummyClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
