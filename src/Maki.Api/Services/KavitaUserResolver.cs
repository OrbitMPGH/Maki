namespace Maki.Api.Services;

public class KavitaUserResolver(IServiceScopeFactory scopeFactory, SettingsService settings) {
    static readonly TimeSpan CacheFor = Mins(1);
    record CacheEntry(DateTime At, int? UserId);
    volatile CacheEntry? _cached;
    public async Task<int?> ResolveAsync(CancellationToken ct = default) {
        if (_cached is { } cached && UtcNow - cached.At < CacheFor) return cached.UserId;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        int? resolved = null;
        if (int.TryParse(await settings.GetAsync(KavitaUserId, ct), out var configured) && configured > 0 &&
            await db.Users.AnyAsync(u => u.Id == configured && !u.Disabled && !u.PendingSetup, ct))
            resolved = configured;
        resolved ??= await db.Users.Where(u => !u.Disabled && !u.PendingSetup && (u.Permissions & MakiPermission.Admin) != 0)
            .OrderBy(u => u.Id)
            .Select(u => (int?)u.Id)
            .FirstOrDefaultAsync(ct);
        _cached = new CacheEntry(UtcNow, resolved);
        return resolved;
    }

    public void Invalidate() => _cached = null;
}
