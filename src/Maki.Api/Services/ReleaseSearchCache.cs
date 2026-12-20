namespace Maki.Api.Services;

public class ReleaseSearchCache(IMemoryCache cache) {
    static readonly TimeSpan Lifetime = Hours(1);
    public void Remember(int seriesId, IndexerBackend backend, IEnumerable<ReleaseDto> releases) {
        foreach (var release in releases)
            cache.Set(Key(seriesId, backend, release.Guid), release with { Parsed = null }, Lifetime);
    }

    public ReleaseDto? Find(int seriesId, IndexerBackend backend, string guid) =>
        cache.TryGetValue(Key(seriesId, backend, guid), out ReleaseDto? release) ? release : null;
    static (string, int, IndexerBackend, string) Key(int seriesId, IndexerBackend backend, string guid) =>
        ("release-search", seriesId, backend, IndexerLinks.WithoutApiKey(guid)!);
}
