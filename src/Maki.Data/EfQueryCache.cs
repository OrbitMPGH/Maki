using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Primitives;

namespace Maki.Data;

public sealed class MakiModelCacheKey(DbContext context, bool designTime) : ModelCacheKey(context, designTime) {
    public bool DesignTime { get; } = designTime;
}

public sealed class MakiModelCacheKeyFactory : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) => new MakiModelCacheKey(context, designTime);
    public object Create(DbContext context) => new MakiModelCacheKey(context, designTime: false);
}

public sealed class EfQueryCache : IMemoryCache {
    public const string WindowMinutesVariable = "MAKI_EF_QUERY_CACHE_MINUTES";
    public const int DefaultWindowMinutes = 20;
    public const long SizeLimit = 10_240;
    public const int MinEvictionsToCollect = 128;
    public static EfQueryCache Shared { get; } = new(Window(ResolveMinutes(Environment.GetEnvironmentVariable(WindowMinutesVariable))));
    private readonly MemoryCache _inner;
    private long _evicted;
    private int _designTimeBuilt;
    public EfQueryCache(TimeSpan? window, ISystemClock? clock = null, long sizeLimit = SizeLimit) {
        SlidingWindow = window;
        var options = new MemoryCacheOptions { SizeLimit = sizeLimit };
        if (clock is not null) options.Clock = clock;
        _inner = new MemoryCache(options);
    }

    public TimeSpan? SlidingWindow { get; }
    public int Count => _inner.Count;
    public IEnumerable<object> Keys => _inner.Keys;
    public int PendingEvictions => (int)Math.Min(Volatile.Read(ref _evicted), int.MaxValue);
    public int Sweep() {
        _inner.Compact(0);
        return PendingEvictions;
    }

    public void Collected(int evictions) => Interlocked.Add(ref _evicted, -evictions);
    public int EvictDesignTimeModels() {
        // Only migrations and EnsureCreated build one, so the per-minute sweep usually has nothing to scan.
        if (Interlocked.Exchange(ref _designTimeBuilt, 0) == 0) return 0;
        var removed = 0;
        foreach (var key in _inner.Keys.ToList())
            if (key is MakiModelCacheKey { DesignTime: true }) {
                _inner.Remove(key);
                removed++;
            }
        return removed;
    }

    public ICacheEntry CreateEntry(object key) {
        var pinned = IsPinnedModelKey(key);
        if (pinned && _inner.TryGetValue(key, out var existing) && existing is not null) {
            // Keep the already-pinned runtime model instance so rebuilding an evicted design-time
            // model never replaces it and invalidates warm compiled queries keyed on model identity.
            return new PreservedEntry(key, existing);
        }
        return new Entry(this, _inner.CreateEntry(key), pinned);
    }

    private static bool IsPinnedModelKey(object key) => key is ModelCacheKey and not MakiModelCacheKey { DesignTime: true };
    public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);
    public void Remove(object key) => _inner.Remove(key);
    public void Dispose() => _inner.Dispose();
    public static int ResolveMinutes(string? value) {
        if (string.IsNullOrWhiteSpace(value)) return DefaultWindowMinutes;
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            && minutes >= 0
                ? minutes
                : DefaultWindowMinutes;
    }

    private static TimeSpan? Window(int minutes) => minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
    private static void OnEvicted(object key, object? value, EvictionReason reason, object? state) {
        if (reason is EvictionReason.Expired or EvictionReason.Capacity or EvictionReason.TokenExpired)
            Interlocked.Increment(ref ((EfQueryCache)state!)._evicted);
    }

    private sealed class Entry(EfQueryCache owner, ICacheEntry inner, bool pinned) : ICacheEntry {
        private bool _disposed;
        public object Key => inner.Key;
        public object? Value { get => inner.Value; set => inner.Value = value; }
        public DateTimeOffset? AbsoluteExpiration { get => inner.AbsoluteExpiration; set => inner.AbsoluteExpiration = value; }
        public TimeSpan? AbsoluteExpirationRelativeToNow {
            get => inner.AbsoluteExpirationRelativeToNow;
            set => inner.AbsoluteExpirationRelativeToNow = value;
        }
        public TimeSpan? SlidingExpiration { get => inner.SlidingExpiration; set => inner.SlidingExpiration = value; }
        public IList<IChangeToken> ExpirationTokens => inner.ExpirationTokens;
        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => inner.PostEvictionCallbacks;
        public CacheItemPriority Priority { get => inner.Priority; set => inner.Priority = value; }
        public long? Size { get => inner.Size; set => inner.Size = value; }
        public void Dispose() {
            if (_disposed) return;
            _disposed = true;
            if (pinned) {
                if (owner._inner.TryGetValue(inner.Key, out var existing) && existing is not null) return;
                inner.Priority = CacheItemPriority.NeverRemove;
                inner.AbsoluteExpiration = null;
                inner.AbsoluteExpirationRelativeToNow = null;
                inner.SlidingExpiration = null;
            } else {
                if (owner.SlidingWindow is { } window && inner.SlidingExpiration is null && inner.AbsoluteExpiration is null
                    && inner.AbsoluteExpirationRelativeToNow is null)
                    inner.SlidingExpiration = window;
                inner.PostEvictionCallbacks.Add(new PostEvictionCallbackRegistration { EvictionCallback = OnEvicted, State = owner, });
            }
            inner.Dispose();
            // Raised only once the key is in the cache, so a concurrent eviction cannot clear it first.
            if (inner.Key is MakiModelCacheKey { DesignTime: true }) Volatile.Write(ref owner._designTimeBuilt, 1);
        }
    }

    private sealed class PreservedEntry(object key, object existing) : ICacheEntry {
        public object Key => key;
        public object? Value { get; set; } = existing;
        public DateTimeOffset? AbsoluteExpiration { get; set; }
        public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }
        public TimeSpan? SlidingExpiration { get; set; }
        public IList<IChangeToken> ExpirationTokens { get; } = new List<IChangeToken>();
        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks { get; } = new List<PostEvictionCallbackRegistration>();
        public CacheItemPriority Priority { get; set; }
        public long? Size { get; set; }
        public void Dispose() { }
    }
}
