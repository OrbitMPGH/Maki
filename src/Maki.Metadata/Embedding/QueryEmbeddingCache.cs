namespace Maki.Metadata.Embedding;

/// <summary>
/// Bounded sliding-TTL LRU cache of query embedding vectors keyed by normalized query text and model
/// profile. Keeps repeat queries, filter changes, and pagination off ONNX Runtime while capping RAM.
/// </summary>
internal sealed class QueryEmbeddingCache(
    int capacity = QueryEmbeddingCache.DefaultCapacity,
    TimeSpan? slidingTtl = null,
    TimeProvider? time = null)
{
    public const int DefaultCapacity = 128;

    public static readonly TimeSpan DefaultSlidingTtl = TimeSpan.FromMinutes(5);

    private readonly int _capacity = Math.Max(1, capacity);
    private readonly long _slidingTtlTicks = (slidingTtl ?? DefaultSlidingTtl).Ticks;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _map = new();
    private readonly LinkedList<CacheEntry> _order = new();

    private readonly record struct CacheKey(string Query, string ModelKind, string ModelVersion, string QueryPrefix);

    private sealed class CacheEntry(CacheKey key, float[] vector, long lastAccessTicks)
    {
        public CacheKey Key { get; } = key;
        public float[] Vector { get; set; } = vector;
        public long LastAccessTicks { get; set; } = lastAccessTicks;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(string query, EmbeddingModelProfile model, out float[] vector)
    {
        var key = KeyFor(query, model);
        var nowTicks = _time.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                vector = null!;
                return false;
            }

            if (nowTicks - node.Value.LastAccessTicks > _slidingTtlTicks)
            {
                _order.Remove(node);
                _map.Remove(key);
                vector = null!;
                return false;
            }

            node.Value.LastAccessTicks = nowTicks;
            if (node != _order.First)
            {
                _order.Remove(node);
                _order.AddFirst(node);
            }

            vector = node.Value.Vector;
            return true;
        }
    }

    public void Set(string query, EmbeddingModelProfile model, float[] vector)
    {
        var key = KeyFor(query, model);
        var nowTicks = _time.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value.Vector = vector;
                existing.Value.LastAccessTicks = nowTicks;
                if (existing != _order.First)
                {
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                }

                return;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, vector, nowTicks));
            _order.AddFirst(node);
            _map[key] = node;

            // Prune expired tail entries first, then enforce the hard capacity cap.
            while (_order.Last is { } tail &&
                   (_map.Count > _capacity || nowTicks - tail.Value.LastAccessTicks > _slidingTtlTicks))
            {
                _order.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    private static CacheKey KeyFor(string query, EmbeddingModelProfile model) =>
        new(query.Trim().ToLowerInvariant(), model.Kind, model.Version, model.QueryPrefix);
}
