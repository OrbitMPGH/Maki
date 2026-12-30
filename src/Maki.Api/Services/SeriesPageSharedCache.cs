using Maki.Api.Dtos;
using Maki.Data;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

/// <summary>
/// Short-TTL, version-invalidated cache over <see cref="IMemoryCache"/> for the rarely-changing
/// shared lookups aggregated by <c>GET api/v1/series/{id}/page</c>. Every entry is keyed by its
/// visibility scope (<c>UserId</c>, <c>DataScope</c>, or admin role) and overwrites in place on
/// invalidation so total memory stays under ~100 KB.
/// </summary>
public static class SeriesPageSharedCache
{
    private static readonly TimeSpan QueuePauseTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SourcesTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UpgradeProfilesTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RatingsTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SourcePriorityTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TagsTtl = TimeSpan.FromSeconds(60);

    private static long _queuePauseVersion;
    private static long _sourcesVersion;
    private static long _upgradeProfilesVersion;
    private static long _ratingsVersion;
    private static long _sourcePriorityVersion;
    private static long _tagsVersion;

    private sealed record VersionedEntry(long Version, object? Value);

    public static void InvalidateQueuePause() => Interlocked.Increment(ref _queuePauseVersion);
    public static void InvalidateSources() => Interlocked.Increment(ref _sourcesVersion);
    public static void InvalidateUpgradeProfiles() => Interlocked.Increment(ref _upgradeProfilesVersion);
    public static void InvalidateRatings() => Interlocked.Increment(ref _ratingsVersion);
    public static void InvalidateSourcePriority() => Interlocked.Increment(ref _sourcePriorityVersion);
    public static void InvalidateTags() => Interlocked.Increment(ref _tagsVersion);

    public static int ScopeKey(DataScope scope) =>
        scope.Unrestricted || scope.AllRootFolders ? -1 : scope.UserId;

    public static async Task<object?> GetQueuePauseAsync(
        IMemoryCache cache, int scopeKey, IReadOnlyList<DiskHold>? diskHolds, Func<Task<object?>> load)
    {
        // Disk holds change independently of DownloadPauseService, so skip caching while any hold is active.
        if (diskHolds is { Count: > 0 })
        {
            return await load();
        }

        var version = Volatile.Read(ref _queuePauseVersion);
        var key = ("seriespage:queuePause", scopeKey);
        if (cache.TryGetValue(key, out VersionedEntry? cached) && cached is not null && cached.Version == version)
        {
            return cached.Value;
        }

        var value = await load();
        var ttl = QueuePauseTtl;
        if (value is QueuePauseDto dto)
        {
            var earliest = EarliestResumeAt(dto);
            if (earliest is { } resumeAt)
            {
                var remaining = resumeAt - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return value;
                }

                if (remaining < ttl)
                {
                    ttl = remaining;
                }
            }
        }

        cache.Set(key, new VersionedEntry(version, value), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl
        });
        return value;
    }

    public static Task<object?> GetSourcesAsync(IMemoryCache cache, bool isAdmin, Func<Task<object?>> load) =>
        GetOrLoadAsync(cache, ("seriespage:sources", isAdmin), Volatile.Read(ref _sourcesVersion), SourcesTtl, load);

    public static Task<object?> GetUpgradeProfilesAsync(IMemoryCache cache, int scopeKey, Func<Task<object?>> load) =>
        GetOrLoadAsync(cache, ("seriespage:upgradeProfiles", scopeKey), Volatile.Read(ref _upgradeProfilesVersion), UpgradeProfilesTtl, load);

    public static Task<object?> GetRatingsAsync(IMemoryCache cache, int userId, Func<Task<object?>> load) =>
        GetOrLoadAsync(cache, ("seriespage:ratings", userId), Volatile.Read(ref _ratingsVersion), RatingsTtl, load);

    public static Task<object?> GetSourcePriorityAsync(IMemoryCache cache, Func<Task<object?>> load) =>
        GetOrLoadAsync(cache, "seriespage:sourcePriority", Volatile.Read(ref _sourcePriorityVersion), SourcePriorityTtl, load);

    public static Task<object?> GetTagsAsync(IMemoryCache cache, int scopeKey, Func<Task<object?>> load) =>
        GetOrLoadAsync(cache, ("seriespage:tags", scopeKey), Volatile.Read(ref _tagsVersion), TagsTtl, load);

    private static async Task<object?> GetOrLoadAsync(
        IMemoryCache cache, object key, long version, TimeSpan ttl, Func<Task<object?>> load)
    {
        if (cache.TryGetValue(key, out VersionedEntry? cached) && cached is not null && cached.Version == version)
        {
            return cached.Value;
        }

        var value = await load();
        cache.Set(key, new VersionedEntry(version, value), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl
        });
        return value;
    }

    private static DateTime? EarliestResumeAt(QueuePauseDto dto)
    {
        DateTime? earliest = dto.All?.Until;
        foreach (var s in dto.Sources)
        {
            if (s.Until is { } at && (earliest is null || at < earliest.Value))
            {
                earliest = at;
            }
        }

        foreach (var s in dto.Series)
        {
            if (s.Until is { } at && (earliest is null || at < earliest.Value))
            {
                earliest = at;
            }
        }

        return earliest;
    }
}
