namespace Maki.Api.Services;

public class UserSettingsService(MakiDbContext db, ICurrentUser currentUser) : IUserSettings {
    public int UserId => currentUser.UserId;
    public Task<string?> GetAsync(string key, CancellationToken ct = default) => UserSettingsStore.GetAsync(db, UserId, key, ct);
    public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
        UserSettingsStore.GetManyAsync(db, UserId, keys, ct);
    public Task SetAsync(string key, string? value, CancellationToken ct = default) =>
        UserSettingsStore.SetAsync(db, UserId, key, value, ct);
}

public class UserSettingsStoreService(IServiceScopeFactory scopeFactory) : IUserSettingsStore {
    public async Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await UserSettingsStore.GetAsync(db, userId, key, ct);
    }

    public async Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await UserSettingsStore.SetAsync(db, userId, key, value, ct);
    }
}

public static class UserSettingsStore {
    public static async Task<string?> GetAsync(MakiDbContext db, int userId, string key, CancellationToken ct = default) {
        var row = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.Key == key, ct);
        return row?.Value;
    }

    public static async Task<Dictionary<string, string>> GetManyAsync(MakiDbContext db, int userId, IReadOnlyCollection<string> keys, CancellationToken ct = default) {
        if (keys.Count == 0) return [];
        var rows = await db.UserSettings.AsNoTracking().Where(s => s.UserId == userId && keys.Contains(s.Key)).ToListAsync(ct);
        return rows.ToDictionary(r => r.Key, r => r.Value);
    }

    public static async Task SetAsync(MakiDbContext db, int userId, string key, string? value, CancellationToken ct = default) {
        var row = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId && s.Key == key, ct);
        if (string.IsNullOrWhiteSpace(value)) {
            if (row is not null) db.UserSettings.Remove(row);
        } else if (row is null) {
            var added = new UserSetting { UserId = userId, Key = key, Value = value };
            db.UserSettings.Add(added);
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) {
                // A concurrent first write of the same key won the insert; write over theirs.
                db.Entry(added).State = EntityState.Detached;
                var raced = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId && s.Key == key, ct);
                if (raced is null) throw;
                raced.Value = value;
                await db.SaveChangesAsync(ct);
            }
            return;
        } else row.Value = value;
        await db.SaveChangesAsync(ct);
    }
}
