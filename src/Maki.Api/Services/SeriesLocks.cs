using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class SeriesLocks
{
    private static readonly KeyedAsyncLock<int> Series = new();
    private static readonly KeyedAsyncLock<int> ProviderIds = new();
    private static readonly KeyedAsyncLock<int> FolderNames = new();

    public static Task<IDisposable> SeriesAsync(int seriesId, CancellationToken ct) =>
        Series.AcquireAsync(seriesId, ct);

    internal static int SeriesUsers(int seriesId) => Series.Users(seriesId);

    public static Task<IDisposable> ProviderIdAsync(int mangaBakaId, CancellationToken ct) =>
        ProviderIds.AcquireAsync(mangaBakaId, ct);

    internal static int ProviderIdUsers(int mangaBakaId) => ProviderIds.Users(mangaBakaId);

    public static Task<IDisposable> FolderNamesAsync(CancellationToken ct) => FolderNames.AcquireAsync(0, ct);

    public static IQueryable<DownloadQueueItem> InFlight(IQueryable<DownloadQueueItem> queue)
    {
        var importing = TorrentImportService.AutomaticImportIds();
        return queue.Where(q => q.Status == QueueStatus.Importing ||
                                (importing.Contains(q.Id) &&
                                 q.Status != QueueStatus.Cancelled &&
                                 q.Status != QueueStatus.Failed &&
                                 q.Status != QueueStatus.Completed) ||
                                (q.Protocol == AcquisitionProtocol.Scraper &&
                                 (q.Status == QueueStatus.FetchingPages ||
                                  q.Status == QueueStatus.Downloading ||
                                  q.Status == QueueStatus.Validating ||
                                  q.Status == QueueStatus.Packaging)));
    }
}

internal sealed class KeyedAsyncLock<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, Entry> _entries = new();

    public async Task<IDisposable> AcquireAsync(TKey key, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }

            entry.Users++;
        }

        try { await entry.Gate.WaitAsync(ct); }
        catch
        {
            Leave(key, entry);
            throw;
        }

        return new Releaser(this, key, entry);
    }

    public int Users(TKey key)
    {
        lock (_entries)
        {
            return _entries.TryGetValue(key, out var entry) ? entry.Users : 0;
        }
    }

    private void Leave(TKey key, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0) _entries.Remove(key);
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private sealed class Releaser(KeyedAsyncLock<TKey> owner, TKey key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                entry.Gate.Release();
                owner.Leave(key, entry);
            }
        }
    }
}

public static class SeriesMetadataLocks
{
    public static void LeaveToApply(MakiDbContext db, Series series) =>
        db.Entry(series).Property(s => s.LockedFields).IsModified = false;

    public static async Task<bool> ReloadAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        await db.Entry(series).ReloadAsync(ct);
        return db.Entry(series).State != EntityState.Detached;
    }

    public static async Task ApplyAsync(
        MakiDbContext db, Series series, SeriesMetadataField set, SeriesMetadataField clear, CancellationToken ct)
    {
        var keep = ~clear;
        await db.Series.Where(s => s.Id == series.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LockedFields, s => (s.LockedFields | set) & keep), ct);

        var stored = await db.Series.Where(s => s.Id == series.Id).Select(s => s.LockedFields).FirstAsync(ct);
        var property = db.Entry(series).Property(s => s.LockedFields);
        property.CurrentValue = stored;
        property.OriginalValue = stored;
        property.IsModified = false;
    }
}
