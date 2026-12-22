using Maki.Metadata.MangaBaka;

namespace Maki.Api.Services;

/// <summary>Who asked for a recommendation pool, which decides whose slot budget it counts against.</summary>
public enum PoolOrigin
{
    /// <summary>The Recommended tab, Home's "You might like" and the Discover rails built on the recommender.</summary>
    Interactive,

    /// <summary>A custom rail. Each one is its own filter set, so a reader with several can fill a cache.</summary>
    Rail,

    /// <summary>
    /// Discover Weekly's generation, which runs for every reader on a Monday. Its own small budget, so
    /// that run never evicts the pools readers are paging through; a pool it finds already cached by
    /// Recommended is shared as usual.
    /// </summary>
    Weekly,
}

internal sealed record CachedHydratedPage0(
    IReadOnlyList<MangaBakaRecommendation> Items,
    int NextCursor,
    bool HasMore,
    int TotalCount);

internal sealed record CachedRecommendationPool(
    IReadOnlyList<MangaBakaRecommendation> Related,
    IReadOnlyList<RankedRecommendationPick>? CompactSimilar,
    IReadOnlyDictionary<long, ReasonSeed>? Seeds,
    IReadOnlyList<MangaBakaRecommendation>? HydratedSimilar,
    DateTime GeneratedAt,
    long BuildId,
    string DumpStamp)
{
    public CachedHydratedPage0? Page0;
}

/// <summary>
/// <see cref="RecommendationService"/>'s pool cache: one dictionary with a separate slot budget per
/// <see cref="PoolOrigin"/>, least recently used first out within each. The split exists so a page of
/// custom rails can never evict the pool the Recommended tab is paging through. A key asked for by
/// both kinds of caller counts as interactive, which is also what lets "Show more" from a rail land
/// on the pool the rail already built.
/// <para>Not thread-safe: the service calls it under its own lock.</para>
/// </summary>
internal sealed class RecommendationPoolCache(
    int interactiveSlots, int railSlots, TimeSpan ttl, TimeProvider? clock = null, int weeklySlots = 4)
{
    private sealed class Entry(CachedRecommendationPool pool, PoolOrigin origin, DateTime lastUsed)
    {
        public CachedRecommendationPool Pool { get; set; } = pool;
        public PoolOrigin Origin { get; set; } = origin;
        public DateTime LastUsed { get; set; } = lastUsed;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _entries = [];

    public int Count => _entries.Count;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public bool TryGet(string key, PoolOrigin origin, out CachedRecommendationPool pool)
    {
        pool = null!;
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (Now - entry.Pool.GeneratedAt >= ttl)
        {
            _entries.Remove(key);
            return false;
        }

        entry.LastUsed = Now;
        if (origin == PoolOrigin.Interactive)
        {
            entry.Origin = PoolOrigin.Interactive;
        }

        pool = entry.Pool;
        return true;
    }

    public void Store(string key, CachedRecommendationPool pool, PoolOrigin origin)
    {
        if (_entries.TryGetValue(key, out var existing))
        {
            existing.Pool = pool;
            existing.LastUsed = Now;
            if (origin == PoolOrigin.Interactive)
            {
                existing.Origin = PoolOrigin.Interactive;
            }
        }
        else
        {
            _entries[key] = new Entry(pool, origin, Now);
        }

        foreach (var stale in _entries.Where(kv => Now - kv.Value.Pool.GeneratedAt >= ttl).Select(kv => kv.Key).ToList())
        {
            _entries.Remove(stale);
        }

        Trim(PoolOrigin.Interactive, interactiveSlots);
        Trim(PoolOrigin.Rail, railSlots);
        Trim(PoolOrigin.Weekly, weeklySlots);
    }

    /// <summary>
    /// Drops expired pools and pools unread for their origin's window. Interactive pools get the longer
    /// one: a rebuilt pool has a new version, which restarts a feed the reader already scrolled.
    /// </summary>
    public int ReleaseIdle(TimeSpan railIdleFor, TimeSpan interactiveIdleFor)
    {
        var now = Now;
        var stale = _entries
            .Where(kv => now - kv.Value.Pool.GeneratedAt >= ttl
                || now - kv.Value.LastUsed >= (kv.Value.Origin == PoolOrigin.Interactive ? interactiveIdleFor : railIdleFor))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in stale)
        {
            _entries.Remove(key);
        }

        return stale.Count;
    }

    private void Trim(PoolOrigin origin, int slots)
    {
        var held = _entries.Where(kv => kv.Value.Origin == origin).ToList();
        foreach (var (key, _) in held.OrderBy(kv => kv.Value.LastUsed).Take(Math.Max(0, held.Count - slots)))
        {
            _entries.Remove(key);
        }
    }
}
