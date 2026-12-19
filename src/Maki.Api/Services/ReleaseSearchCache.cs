using Maki.Core.Indexers;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

// Caches server-returned releases per series+backend so grabs never accept arbitrary client URLs.
public class ReleaseSearchCache(IMemoryCache cache)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public void Remember(int seriesId, IndexerBackend backend, IEnumerable<ReleaseDto> releases)
    {
        foreach (var release in releases)
            cache.Set(Key(seriesId, backend, release.Guid), release with { Parsed = null }, Lifetime);
    }

    public ReleaseDto? Find(int seriesId, IndexerBackend backend, string guid) =>
        cache.TryGetValue(Key(seriesId, backend, guid), out ReleaseDto? release) ? release : null;

    private static (string, int, IndexerBackend, string) Key(int seriesId, IndexerBackend backend, string guid) =>
        ("release-search", seriesId, backend, IndexerLinks.WithoutApiKey(guid)!);
}
