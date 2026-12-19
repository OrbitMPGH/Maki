using Maki.Core;

namespace Maki.Sources.Suwayomi;

public sealed class SuwayomiMangaIdCache
{
    internal const int MaxEntries = 20_000;

    private readonly IdleStamp _idle;
    private readonly ConcurrentDictionary<(Uri Server, string SourceId, string Url), int> _manga = new();
    private readonly ConcurrentDictionary<(Uri Server, int MangaId, string Url), int> _chapters = new();
    private readonly ConcurrentDictionary<(Uri Server, int MangaId), string> _owners = new();

    public SuwayomiMangaIdCache() : this(null) { }
    internal SuwayomiMangaIdCache(TimeProvider? time) => _idle = new IdleStamp(time);

    public int? Manga(Uri server, string sourceId, string url) => Read(_manga, (server, sourceId, url));
    public void SetManga(Uri server, string sourceId, string url, int id) => Write(_manga, (server, sourceId, url), id);
    public void ForgetManga(Uri server, string sourceId, string url) => _manga.TryRemove((server, sourceId, url), out _);

    public int? Chapter(Uri server, int mangaId, string url) => Read(_chapters, (server, mangaId, url));
    public void SetChapter(Uri server, int mangaId, string url, int id) => Write(_chapters, (server, mangaId, url), id);
    public void ForgetChapter(Uri server, int mangaId, string url) => _chapters.TryRemove((server, mangaId, url), out _);

    public string? Owner(Uri server, int mangaId)
    {
        _idle.Touch();
        return _owners.TryGetValue((server, mangaId), out var sourceId) ? sourceId : null;
    }

    public void SetOwner(Uri server, int mangaId, string sourceId) => Write(_owners, (server, mangaId), sourceId);

    private int? Read<TKey>(ConcurrentDictionary<TKey, int> map, TKey key) where TKey : notnull
    {
        _idle.Touch();
        return map.TryGetValue(key, out var id) ? id : null;
    }

    private void Write<TKey, TValue>(ConcurrentDictionary<TKey, TValue> map, TKey key, TValue value) where TKey : notnull
    {
        _idle.Touch();
        if (map.Count >= MaxEntries) map.Clear();
        map[key] = value;
    }

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        if ((_manga.IsEmpty && _chapters.IsEmpty && _owners.IsEmpty) || _idle.Idle < idleFor) return false;
        Clear();
        return true;
    }

    public void Clear() { _manga.Clear(); _chapters.Clear(); _owners.Clear(); }
}
