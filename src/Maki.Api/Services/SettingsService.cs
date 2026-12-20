namespace Maki.Api.Services;

public class SettingsService(IServiceScopeFactory scopeFactory) : IAppSettings {
    readonly ConcurrentDictionary<string, string?> _cache = new();
    readonly Lock _gate = new();

    long _version;
    bool _preloaded;
    public async Task<string?> GetAsync(string key, CancellationToken ct = default) {
        if (_cache.TryGetValue(key, out var cached)) return cached;
        if (Volatile.Read(ref _preloaded)) return null;
        var version = Interlocked.Read(ref _version);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        try {
            var entries = await db.AppConfig.AsNoTracking().Select(c => new { c.Key, c.Value }).ToListAsync(ct);
            string? result = null;
            lock (_gate)
                if (_version == version) {
                    foreach (var entry in entries) _cache[entry.Key] = entry.Value;
                    Volatile.Write(ref _preloaded, true);
                }
            foreach (var entry in entries)
                if (entry.Key == key) {
                    result = entry.Value;
                    break;
                }
            return result;
        } catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table")) {

            return null;
        }
    }

    public async Task SetAsync(string key, string? value, CancellationToken ct = default) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var entry = await db.AppConfig.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (Blank(value)) {
            if (entry != null) db.AppConfig.Remove(entry);
        } else if (entry is null) db.AppConfig.Add(new AppConfigEntry { Key = key, Value = value });
        else entry.Value = value;
        try {
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) when (entry is null && !Blank(value)) {

                db.ChangeTracker.Clear();
                var raced = await db.AppConfig.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (raced is null) throw;
                raced.Value = value;
                await db.SaveChangesAsync(ct);
            }
        } finally { lock (_gate) { _version++; Volatile.Write(ref _preloaded, false); _cache.TryRemove(key, out _); } }
    }

    public async Task SetManyAsync(IReadOnlyList<KeyValuePair<string, string?>> values, CancellationToken ct = default) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var keys = values.Select(v => v.Key).ToList();
        try {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var rows = await db.AppConfig.Where(c => keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, ct);
            foreach (var (key, value) in values) {
                rows.TryGetValue(key, out var entry);
                if (Blank(value)) {
                    if (entry is not null) {
                        db.AppConfig.Remove(entry);
                        rows.Remove(key);
                    }
                } else if (entry is null) rows[key] = db.AppConfig.Add(new AppConfigEntry { Key = key, Value = value }).Entity;
                else entry.Value = value;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        } finally {
            lock (_gate) {
                _version++;
                Volatile.Write(ref _preloaded, false);
                foreach (var key in keys) _cache.TryRemove(key, out _);
            }
        }
    }

    public void Invalidate() {
        lock (_gate) {
            _version++;
            Volatile.Write(ref _preloaded, false);
            _cache.Clear();
        }
    }
}
