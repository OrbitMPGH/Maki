namespace Maki.Api.Services;

/// <summary>
/// A single reader review, surfaced on the Discover detail card and the series page.
/// <para>
/// A null <see cref="Author"/> means "anonymous", and each of <see cref="Tags"/> is a catalogue
/// key rather than display text: the review clients are singletons caching per series id across
/// every caller, so they cannot render "Anonymous" or a sentiment label without freezing one
/// language into the cache for everyone who hits it before it expires. The controller renders them
/// with the caller's own <c>ILocalizer</c>.
/// </para>
/// <para>
/// <see cref="Score"/> is on a 10-point scale whatever the site uses. <see cref="Source"/> is one of
/// the <see cref="ReviewSource"/> keys, which match the <c>MetadataLink</c> site keys so the UI can
/// reuse its provider icons. <see cref="Title"/> is the review's own headline (AniList has one),
/// <see cref="Likes"/> its upvote count where the site exposes it, and <see cref="Date"/> is
/// <c>yyyy-MM-dd</c> when the site's date could be read, the site's raw text otherwise.
/// </para>
/// </summary>
public record MangaReview(
    string? Author,
    double? Score,
    string Text,
    string? Url,
    string? Date,
    IReadOnlyList<string> Tags,
    string Source = ReviewSource.MyAnimeList,
    string? Title = null,
    int? Likes = null);

public static class ReviewSource
{
    public const string MyAnimeList = "myanimelist";
    public const string AniList = "anilist";
    public const string Kitsu = "kitsu";
}

/// <summary>
/// Successful review fetches per series id, held for <paramref name="ttl"/> with an LRU cap.
/// Failures are never stored, so reopening a card after an outage retries instead of staying stuck until expiry.
/// </summary>
internal sealed class ReviewCache<TKey>(
    TimeSpan ttl,
    int maxEntries = ReviewCache<TKey>.DefaultMaxEntries,
    TimeProvider? time = null) where TKey : notnull
{
    internal const int DefaultMaxEntries = 128;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<TKey, (DateTimeOffset At, IReadOnlyList<MangaReview> Reviews, LinkedListNode<TKey> Node)> _entries = new();
    private readonly LinkedList<TKey> _order = [];

    internal int Count
    {
        get { lock (_lock) return _entries.Count; }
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

            var node = _order.AddFirst(key);
            _entries[key] = (now, reviews, node);
        }
    }

    public int DropExpired()
    {
        lock (_lock)
        {
            return DropExpiredLocked(_time.GetUtcNow());
        }
    }

    private int DropExpiredLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0)
        {
            return 0;
        }

        List<TKey>? expired = null;
        foreach (var (key, value) in _entries)
        {
            if (now - value.At >= ttl)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is null)
        {
            return 0;
        }

        foreach (var key in expired)
        {
            if (_entries.Remove(key, out var entry))
            {
                _order.Remove(entry.Node);
            }
        }

        return expired.Count;
    }
}

internal static class ReviewText
{
    public const int MaxLength = 1400;

    public static string Truncate(string text, int max = MaxLength) =>
        text.Length > max ? text[..max].TrimEnd() + "…" : text;
}
