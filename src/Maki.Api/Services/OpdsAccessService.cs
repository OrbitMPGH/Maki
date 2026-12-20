using Microsoft.Extensions.Primitives;

namespace Maki.Api.Services;

public record OpdsAccess(bool TrackProgress, int UserId, bool AllRootFolders, bool Komga = false);

public class OpdsAccessService(MakiDbContext db, TimeProvider clock, IMemoryCache? cache = null) {
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<int, CancellationTokenSource> UserEntries = new();
    private static readonly Lock Gate = new();
    private static long _evictions;
    public static void EvictUser(int userId) {
        CancellationTokenSource? entries;
        lock (Gate) {
            _evictions++;
            UserEntries.TryRemove(userId, out entries);
        }
        entries?.Cancel();
    }

    private static readonly TimeSpan LastUsedGranularity = TimeSpan.FromMinutes(5);
    public async Task<OpdsAccess?> ResolveAsync(string? token, CancellationToken ct) {
        if (string.IsNullOrEmpty(token)) return null;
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
        // An eviction while this was reading may have been about this key, so the answer is not kept.
        // Checked and stored under the lock EvictUser takes, so one cannot land in between.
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

    private readonly record struct Switches(bool TrackProgress, bool Komga);
    private async Task<Switches?> SwitchesAsync(int userId, CancellationToken ct) {
        // IgnoreQueryFilters, and it is load-bearing. An OPDS request carries no cookie and no API-key
        // header, so CurrentUserMiddleware has already narrowed the scope to *nobody*. Without this the
        // user-owned filter ANDs with the predicate below, finds no rows, and every valid feed URL
        // answers 404. The predicate names the user instead.
        var settings = await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(
            x => x.UserId == userId && (x.Key == SettingKeys.OpdsEnabled || x.Key == SettingKeys.OpdsTrackProgress || x.Key == SettingKeys.KomgaEnabled))
            .ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        if (settings.GetValueOrDefault(SettingKeys.OpdsEnabled) != "true") return null;
        // Absent means on: only an explicit "false" is the user having turned tracking off.
        return new Switches(settings.GetValueOrDefault(SettingKeys.OpdsTrackProgress) != "false",
            settings.GetValueOrDefault(SettingKeys.KomgaEnabled) == "true");
    }
}
