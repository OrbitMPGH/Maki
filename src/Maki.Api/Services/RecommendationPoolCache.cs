namespace Maki.Api.Services;

public enum PoolOrigin { Interactive, Rail, Weekly }
internal sealed record CachedHydratedPage0(IReadOnlyList<MangaBakaRecommendation> Items, int NextCursor, bool HasMore, int TotalCount);

internal sealed record CachedRecommendationPool(
    IReadOnlyList<MangaBakaRecommendation> Related, IReadOnlyList<RankedRecommendationPick>? CompactSimilar,
    IReadOnlyDictionary<long, ReasonSeed>? Seeds, IReadOnlyList<MangaBakaRecommendation>? HydratedSimilar, DateTime GeneratedAt,
    long BuildId, string DumpStamp) {
    public CachedHydratedPage0? Page0;
}

internal sealed class RecommendationPoolCache(int interactiveSlots, int railSlots, TimeSpan ttl, TimeProvider? clock = null, int weeklySlots = 4) {
    private sealed class Entry(CachedRecommendationPool pool, PoolOrigin origin, DateTime lastUsed) {
        public CachedRecommendationPool Pool { get; set; } = pool;
        public PoolOrigin Origin { get; set; } = origin;
        public DateTime LastUsed { get; set; } = lastUsed;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _entries = [];
    public int Count => _entries.Count;
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    public bool TryGet(string key, PoolOrigin origin, out CachedRecommendationPool pool) {
        pool = null!;
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (Now - entry.Pool.GeneratedAt >= ttl) {
            _entries.Remove(key);
            return false;
        }
        entry.LastUsed = Now;
        if (origin == PoolOrigin.Interactive) entry.Origin = PoolOrigin.Interactive;
        pool = entry.Pool;
        return true;
    }

    public void Store(string key, CachedRecommendationPool pool, PoolOrigin origin) {
        if (_entries.TryGetValue(key, out var existing)) {
            existing.Pool = pool;
            existing.LastUsed = Now;
            if (origin == PoolOrigin.Interactive) existing.Origin = PoolOrigin.Interactive;
        } else _entries[key] = new Entry(pool, origin, Now);
        foreach (var stale in _entries.Where(kv => Now - kv.Value.Pool.GeneratedAt >= ttl).Select(kv => kv.Key).ToList())
            _entries.Remove(stale);
        Trim(PoolOrigin.Interactive, interactiveSlots);
        Trim(PoolOrigin.Rail, railSlots);
        Trim(PoolOrigin.Weekly, weeklySlots);
    }

    public int ReleaseIdle(TimeSpan railIdleFor, TimeSpan interactiveIdleFor) {
        var now = Now;
        var stale = _entries
            .Where(kv => now - kv.Value.Pool.GeneratedAt >= ttl
                || now - kv.Value.LastUsed >= (kv.Value.Origin == PoolOrigin.Interactive ? interactiveIdleFor : railIdleFor))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in stale) _entries.Remove(key);
        return stale.Count;
    }

    private void Trim(PoolOrigin origin, int slots) {
        var held = _entries.Where(kv => kv.Value.Origin == origin).ToList();
        foreach (var (key, _) in held.OrderBy(kv => kv.Value.LastUsed).Take(Math.Max(0, held.Count - slots)))
            _entries.Remove(key);
    }
}
