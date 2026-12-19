using System.Text.Json;

namespace Maki.Api.Services;

// Author null = anonymous; Tags are localization keys (cached across callers). Score is 0-10; Date is yyyy-MM-dd when parsed.
public record MangaReview(
    string? Author, double? Score, string Text, string? Url, string? Date,
    IReadOnlyList<string> Tags, string Source = ReviewSource.MyAnimeList, string? Title = null, int? Likes = null);

public static class ReviewSource
{
    public const string MyAnimeList = "myanimelist";
    public const string AniList = "anilist";
    public const string Kitsu = "kitsu";
}

// LRU+TTL cache of successful review fetches; failures are never cached.
internal sealed class ReviewCache<TKey>(
    TimeSpan ttl, int maxEntries = ReviewCache<TKey>.DefaultMaxEntries, TimeProvider? time = null) where TKey : notnull
{
    internal const int DefaultMaxEntries = 128;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<TKey, (DateTimeOffset At, IReadOnlyList<MangaReview> Reviews, LinkedListNode<TKey> Node)> _entries = new();
    private readonly LinkedList<TKey> _order = [];

    internal int Count { get { lock (_lock) return _entries.Count; } }

    public async Task<IReadOnlyList<MangaReview>?> GetOrFetchAsync(TKey key, Func<Task<IReadOnlyList<MangaReview>?>> fetch)
    {
        if (TryGet(key, out var cached)) return cached;
        var reviews = await fetch();
        if (reviews is not null) Set(key, reviews);
        return reviews;
    }

    public bool TryGet(TKey key, out IReadOnlyList<MangaReview> reviews)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var hit))
            {
                if (_time.GetUtcNow() - hit.At < ttl)
                {
                    _order.Remove(hit.Node);
                    _order.AddFirst(hit.Node);
                    reviews = hit.Reviews;
                    return true;
                }
                _order.Remove(hit.Node);
                _entries.Remove(key);
            }
        }
        reviews = [];
        return false;
    }

    public void Set(TKey key, IReadOnlyList<MangaReview> reviews)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            DropExpiredLocked(now);
            if (_entries.TryGetValue(key, out var existing))
            {
                _order.Remove(existing.Node);
                _order.AddFirst(existing.Node);
                _entries[key] = (now, reviews, existing.Node);
                return;
            }
            while (_entries.Count >= maxEntries && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _entries.Remove(oldest.Value);
            }
            _entries[key] = (now, reviews, _order.AddFirst(key));
        }
    }

    public int DropExpired() { lock (_lock) return DropExpiredLocked(_time.GetUtcNow()); }

    private int DropExpiredLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0) return 0;
        List<TKey>? expired = null;
        foreach (var (key, value) in _entries)
            if (now - value.At >= ttl) (expired ??= []).Add(key);
        if (expired is null) return 0;
        foreach (var key in expired)
            if (_entries.Remove(key, out var entry)) _order.Remove(entry.Node);
        return expired.Count;
    }
}

internal static class ReviewText
{
    public const int MaxLength = 1400;
    public static string Truncate(string text, int max = MaxLength) => text.Length > max ? text[..max].TrimEnd() + "…" : text;
    public static string? JsonString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static int? JsonInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
