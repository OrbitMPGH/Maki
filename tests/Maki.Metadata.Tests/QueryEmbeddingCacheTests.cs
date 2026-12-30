using Maki.Metadata.Embedding;

namespace Maki.Metadata.Tests;

public sealed class QueryEmbeddingCacheTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan delta) => _now += delta;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    [Fact]
    public void Normalizes_query_whitespace_and_casing_and_separates_by_model_profile()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var cache = new QueryEmbeddingCache(capacity: 128, slidingTtl: TimeSpan.FromMinutes(5), time: clock);
        var modelA = EmbeddingModelProfile.Base;
        var modelB = EmbeddingModelProfile.Base with { Version = EmbeddingModelProfile.Base.Version + "-alt" };

        var vecA = new[] { 0.1f, 0.2f, 0.3f };
        cache.Set("  Quiet Cooking Fantasy  ", modelA, vecA);

        Assert.True(cache.TryGet("quiet cooking fantasy", modelA, out var hit));
        Assert.Same(vecA, hit);
        Assert.False(cache.TryGet("quiet cooking fantasy", modelB, out _));
    }

    [Fact]
    public void Enforces_lru_capacity_bound_and_sliding_ttl()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var cache = new QueryEmbeddingCache(capacity: 3, slidingTtl: TimeSpan.FromMinutes(5), time: clock);
        var model = EmbeddingModelProfile.Base;

        cache.Set("q1", model, [1f]);
        cache.Set("q2", model, [2f]);
        cache.Set("q3", model, [3f]);

        // Touch q1 so q2 becomes the oldest LRU entry.
        Assert.True(cache.TryGet("q1", model, out _));
        cache.Set("q4", model, [4f]);

        Assert.Equal(3, cache.Count);
        Assert.False(cache.TryGet("q2", model, out _));
        Assert.True(cache.TryGet("q1", model, out _));
        Assert.True(cache.TryGet("q3", model, out _));
        Assert.True(cache.TryGet("q4", model, out _));

        // Sliding TTL renews on hit and expires entries idle past 5 minutes.
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(cache.TryGet("q1", model, out _));

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(cache.TryGet("q1", model, out _));
        Assert.False(cache.TryGet("q3", model, out _));

        cache.Clear();
        Assert.Equal(0, cache.Count);
    }
}
