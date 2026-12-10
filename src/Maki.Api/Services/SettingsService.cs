using System.Collections.Concurrent;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Singleton IAppSettings over the AppConfig table (short-lived scopes per read), cached in
/// process. Every runtime write goes through <see cref="SetAsync"/>; the startup marker rows and
/// migrations that write AppConfig directly finish before <see cref="Invalidate"/> runs at boot.
/// </summary>
public class SettingsService(IServiceScopeFactory scopeFactory) : IAppSettings
{
    private readonly ConcurrentDictionary<string, string?> _cache = new();
    private readonly Lock _gate = new();

    // Bumped by every write. A read that started before a write may have fetched the old row, so it
    // only fills the cache if no write landed while it was querying.
    private long _version;
    private bool _preloaded;

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (Volatile.Read(ref _preloaded))
        {
            return null;
        }

        var version = Interlocked.Read(ref _version);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        try
        {
            var entries = await db.AppConfig
                .AsNoTracking()
                .Select(c => new { c.Key, c.Value })
                .ToListAsync(ct);

            string? result = null;
            lock (_gate)
            {
                if (_version == version)
                {
                    foreach (var entry in entries)
                    {
                        _cache[entry.Key] = entry.Value;
                    }

                    Volatile.Write(ref _preloaded, true);
                }
            }

            foreach (var entry in entries)
            {
                if (entry.Key == key)
                {
                    result = entry.Value;
                    break;
                }
            }

            return result;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table"))
        {
            // Fresh DB, migrations haven't created the schema yet (e.g. pre-migrate backup).
            return null;
        }
    }

    public async Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var entry = await db.AppConfig.FirstOrDefaultAsync(c => c.Key == key, ct);

        if (string.IsNullOrWhiteSpace(value))
        {
            if (entry != null)
            {
                db.AppConfig.Remove(entry);
            }
        }
        else if (entry is null)
        {
            db.AppConfig.Add(new AppConfigEntry { Key = key, Value = value });
        }
        else
        {
            entry.Value = value;
        }

        var succeeded = false;
        try
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException) when (entry is null && !string.IsNullOrWhiteSpace(value))
            {
                // A concurrent first write of the same key inserted the row between our read and
                // our insert; the value still has to land, so write it over theirs.
                db.ChangeTracker.Clear();
                var raced = await db.AppConfig.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (raced is null) throw;
                raced.Value = value;
                await db.SaveChangesAsync(ct);
            }

            succeeded = true;
        }
        finally
        {
            lock (_gate)
            {
                _version++;
                if (succeeded)
                {
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        _cache.TryRemove(key, out _);
                    }
                    else
                    {
                        _cache[key] = value;
                    }
                }
                else
                {
                    Volatile.Write(ref _preloaded, false);
                    _cache.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>Writes every key in one transaction: all of them land or none.</summary>
    public async Task SetManyAsync(IReadOnlyList<KeyValuePair<string, string?>> values, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var keys = values.Select(v => v.Key).ToList();
        var succeeded = false;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var rows = await db.AppConfig.Where(c => keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, ct);
            foreach (var (key, value) in values)
            {
                rows.TryGetValue(key, out var entry);
                if (string.IsNullOrWhiteSpace(value))
                {
                    if (entry is not null)
                    {
                        db.AppConfig.Remove(entry);
                        rows.Remove(key);
                    }
                }
                else if (entry is null)
                {
                    rows[key] = db.AppConfig.Add(new AppConfigEntry { Key = key, Value = value }).Entity;
                }
                else
                {
                    entry.Value = value;
                }
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            succeeded = true;
        }
        finally
        {
            lock (_gate)
            {
                _version++;
                if (succeeded)
                {
                    foreach (var (key, value) in values)
                    {
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            _cache.TryRemove(key, out _);
                        }
                        else
                        {
                            _cache[key] = value;
                        }
                    }
                }
                else
                {
                    Volatile.Write(ref _preloaded, false);
                    foreach (var key in keys)
                    {
                        _cache.TryRemove(key, out _);
                    }
                }
            }
        }
    }

    /// <summary>Forgets every cached value, for anything that wrote AppConfig behind this service.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _version++;
            Volatile.Write(ref _preloaded, false);
            _cache.Clear();
        }
    }
}
