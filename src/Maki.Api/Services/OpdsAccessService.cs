using Microsoft.Extensions.Primitives;

namespace Maki.Api.Services;

public record OpdsAccess(bool TrackProgress, int UserId, bool AllRootFolders, bool Komga = false);

public class OpdsAccessService(MakiDbContext db, TimeProvider clock, IMemoryCache? cache = null) {
    static readonly TimeSpan CacheFor = Secs(30);
    static readonly ConcurrentDictionary<int, CancellationTokenSource> UserEntries = new();
    static readonly Lock Gate = new();
    static long _evictions;
    public static void EvictUser(int userId) {
        CancellationTokenSource? entries;
        lock (Gate) {
            _evictions++;
            UserEntries.TryRemove(userId, out entries);
        }
        entries?.Cancel();
    }

    static readonly TimeSpan LastUsedGranularity = Mins(5);
    public async Task<OpdsAccess?> ResolveAsync(string? token, CancellationToken ct) {
        if (Empty(token)) return null;
        var hash = ApiKeyCrypto.Hash(token);
        var cacheKey = (typeof(OpdsAccess), hash);
        if (cache?.TryGetValue(cacheKey, out OpdsAccess? cached) == true) return cached;
        long evictionsBefore;
        lock (Gate) evictionsBefore = _evictions;
        var match = await db.UserApiKeys.Where(k => k.KeyHash == hash && k.RevokedAt == null && k.Scope == UserApiKeyScope.Opds)
            .Join(db.Users, k => k.UserId, u => u.Id, (k, u) => new { KeyId = k.Id, k.LastUsedAt, u.Id, u.Disabled, u.PendingSetup, u.Permissions, u.AllRootFolders })
            .FirstOrDefaultAsync(ct);
        if (match is null || match.Disabled || match.PendingSetup || !match.Permissions.Grants(MakiPermission.UseOpds))
            return null;
        if (await SwitchesAsync(match.Id, ct) is not { } switches) return null;
        var now = clock.GetUtcNow().UtcDateTime;
        if (match.LastUsedAt is null || now - match.LastUsedAt > LastUsedGranularity)
            await db.UserApiKeys.Where(k => k.Id == match.KeyId)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now), ct);
        var access = new OpdsAccess(switches.TrackProgress, match.Id, match.AllRootFolders, switches.Komga);

        if (cache is not null)
            lock (Gate)
                if (_evictions == evictionsBefore) {
                    var entries = UserEntries.GetOrAdd(match.Id, _ => new CancellationTokenSource());
                    cache.Set(cacheKey, access, new MemoryCacheEntryOptions().SetAbsoluteExpiration(CacheFor)
                        .AddExpirationToken(new CancellationChangeToken(entries.Token)));
                }
        return access;
    }

    public async Task<OpdsAccess?> ForUserAsync(int userId, CancellationToken ct) {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.Disabled, u.PendingSetup, u.Permissions, u.AllRootFolders })
            .FirstOrDefaultAsync(ct);
        if (user is null || user.Disabled || user.PendingSetup || !user.Permissions.Grants(MakiPermission.UseOpds)) return null;
        return await SwitchesAsync(userId, ct) is { } switches
            ? new OpdsAccess(switches.TrackProgress, userId, user.AllRootFolders, switches.Komga)
            : null;
    }

    readonly record struct Switches(bool TrackProgress, bool Komga);
    async Task<Switches?> SwitchesAsync(int userId, CancellationToken ct) {

        var settings = await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(
            x => x.UserId == userId && (x.Key == OpdsEnabled || x.Key == OpdsTrackProgress || x.Key == KomgaEnabled))
            .ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        if (settings.GetValueOrDefault(OpdsEnabled) != "true") return null;

        return new Switches(settings.GetValueOrDefault(OpdsTrackProgress) != "false",
            settings.GetValueOrDefault(KomgaEnabled) == "true");
    }
}
