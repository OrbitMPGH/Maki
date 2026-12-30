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
    public void Trims_whitespace_preserves_casing_and_separates_by_model_profile()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var cache = new QueryEmbeddingCache(capacity: 128, slidingTtl: TimeSpan.FromMinutes(5), time: clock);
        var modelA = EmbeddingModelProfile.Base;
        var modelB = EmbeddingModelProfile.Base with { Version = EmbeddingModelProfile.Base.Version + "-alt" };

        var vecUpper = new[] { 0.1f, 0.2f, 0.3f };
        var vecLower = new[] { 0.4f, 0.5f, 0.6f };
        cache.Set("  US history  ", modelA, vecUpper);

        Assert.True(cache.TryGet("US history", modelA, out var hit));
        Assert.Same(vecUpper, hit);
        Assert.False(cache.TryGet("us history", modelA, out _));
        Assert.False(cache.TryGet("US history", modelB, out _));

        cache.Set("us history", modelA, vecLower);
        Assert.True(cache.TryGet("US history", modelA, out var upperAgain));
        Assert.True(cache.TryGet("us history", modelA, out var lowerAgain));
        Assert.Same(vecUpper, upperAgain);
        Assert.Same(vecLower, lowerAgain);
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
