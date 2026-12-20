namespace Maki.Api.Services;

public class CoverAccentCache {
    readonly CoverService covers;
    readonly ILogger<CoverAccentCache> logger;
    readonly ConcurrentDictionary<int, (long Version, string? Hex)> cache = new();
    readonly ConcurrentDictionary<int, byte> queued = new();
    readonly Channel<int> pending = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
    int workerStarted;
    public CoverAccentCache(CoverService covers, ILogger<CoverAccentCache> logger) {
        this.covers = covers;
        this.logger = logger;
        covers.CoverDeleted += Remove;
    }

    public void Remove(int seriesId) => cache.TryRemove(seriesId, out _);
    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;
    public string? CachedAccentFor(int seriesId) {
        var version = CoverVersionCache.Get(covers.CoverPathFor(seriesId));
        if (version is null) return null;
        var known = cache.TryGetValue(seriesId, out var hit);
        if (known && hit.Version == version) return hit.Hex;
        if (queued.TryAdd(seriesId, 0)) {
            pending.Writer.TryWrite(seriesId);
            if (Interlocked.Exchange(ref workerStarted, 1) == 0) _ = Task.Run(DrainAsync);
        }
        return known ? hit.Hex : null;
    }

    async Task DrainAsync() {
        await foreach (var seriesId in pending.Reader.ReadAllAsync())
            try {

                AccentFor(seriesId, dropAfterRead: true);
            } catch (Exception ex) when (ex is not OutOfMemoryException) {
                logger.LogDebug(ex, "Could not work out the cover colour of series {SeriesId}", seriesId);
            } finally { queued.TryRemove(seriesId, out _); }
    }

    public string? AccentFor(int seriesId) => AccentFor(seriesId, dropAfterRead: false);
    string? AccentFor(int seriesId, bool dropAfterRead) {
        var path = covers.CoverPathFor(seriesId);
        var version = CoverVersionCache.Get(path);
        if (version is null) return null;
        if (cache.TryGetValue(seriesId, out var hit) && hit.Version == version) return hit.Hex;
        string? hex = null;
        try { hex = CoverAccent.FromImage(File.ReadAllBytes(path)); } catch (Exception ex) when (ex is not OutOfMemoryException) {

            logger.LogDebug(ex, "Could not read a colour from the cover of series {SeriesId}", seriesId);
        } finally { if (dropAfterRead) DropCache(path); }
        cache[seriesId] = (version.Value, hex);
        return hex;
    }
}
