namespace Maki.Api.Services;

public class KavitaUserResolver(IServiceScopeFactory scopeFactory, SettingsService settings) {
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
    private sealed record CacheEntry(DateTime At, int? UserId);
    private volatile CacheEntry? _cached;
    public async Task<int?> ResolveAsync(CancellationToken ct = default) {
        if (_cached is { } cached && DateTime.UtcNow - cached.At < CacheFor) return cached.UserId;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        int? resolved = null;
        if (int.TryParse(await settings.GetAsync(SettingKeys.KavitaUserId, ct), out var configured) && configured > 0 &&
            await db.Users.AnyAsync(u => u.Id == configured && !u.Disabled && !u.PendingSetup, ct))
            resolved = configured;
        resolved ??= await db.Users.Where(u => !u.Disabled && !u.PendingSetup && (u.Permissions & MakiPermission.Admin) != 0)
            .OrderBy(u => u.Id)
            .Select(u => (int?)u.Id)
            .FirstOrDefaultAsync(ct);
        _cached = new CacheEntry(DateTime.UtcNow, resolved);
        return resolved;
    }

    public void Invalidate() => _cached = null;
}
