using Maki.Core.Entities;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public sealed record DiskHold(int RootFolderId, string Path, long FreeBytes, long MinFreeBytes);

public class DownloadDiskHold
{
    public static readonly TimeSpan ReadInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;
    private readonly Func<string, long?> _freeSpace;
    private readonly ILogger<DownloadDiskHold> _logger;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    private volatile Snapshot _snapshot = new([], []);
    private long _readAtTicks = -1;
    private volatile bool _expired;
    private int _version;
    private sealed record Snapshot(IReadOnlyList<DiskHold> Holds, IReadOnlyList<int> RootIds);

    public DownloadDiskHold(
        IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<DownloadDiskHold> logger,
        Func<string, long?>? freeSpace = null)
    {
        _scopeFactory = scopeFactory;
        _time = time;
        _logger = logger;
        _freeSpace = freeSpace ?? DiskSpace.AvailableFor;
        HealthWriteProbe.Shared.Expired += Expire;
    }

    public IReadOnlyList<DiskHold> Current => _snapshot.Holds;

    public IReadOnlyList<int> HeldRootIds => _snapshot.RootIds;

    public int Version => Volatile.Read(ref _version);

    public void Expire() => _expired = true;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var readAt = Interlocked.Read(ref _readAtTicks);
        if (!_expired && readAt >= 0 && now.Ticks - readAt < ReadInterval.Ticks) return;

        if (!await _refresh.WaitAsync(0, ct)) return;

        try
        {
            _expired = false;
            List<RootFolder> roots;
            using (var scope = _scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                roots = await db.RootFolders.AsNoTracking().ToListAsync(ct);
            }

            var holds = new List<DiskHold>();
            foreach (var root in roots)
            {
                var min = root.EffectiveMinFreeBytes;
                if (min <= 0) continue;

                var path = root.Path;
                if (await Task.Run(() => _freeSpace(path), ct) is { } free && free < min)
                    holds.Add(new DiskHold(root.Id, root.Path, free, min));
            }

            Interlocked.Exchange(ref _readAtTicks, now.Ticks);
            var previous = _snapshot.RootIds;
            var ids = holds.Select(h => h.RootFolderId).Order().ToList();
            _snapshot = new Snapshot(holds, ids);
            if (!previous.SequenceEqual(ids))
            {
                Interlocked.Increment(ref _version);
                foreach (var hold in holds.Where(h => !previous.Contains(h.RootFolderId)))
                {
                    _logger.LogWarning("Holding downloads into {Path}: {Free} bytes free, below {Min}",
                        hold.Path, hold.FreeBytes, hold.MinFreeBytes);
                }

                foreach (var lifted in previous.Where(id => !ids.Contains(id)))
                {
                    _logger.LogInformation("Downloads into root folder {Id} resumed, free space is back", lifted);
                }
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    public async Task<DiskHold?> ForSeriesAsync(MakiDbContext db, int seriesId, CancellationToken ct = default)
    {
        await RefreshAsync(ct);
        var holds = Current;
        if (holds.Count == 0) return null;

        var rootId = await db.Series.IgnoreQueryFilters()
            .Where(s => s.Id == seriesId).Select(s => (int?)s.RootFolderId).FirstOrDefaultAsync(ct);
        return holds.FirstOrDefault(h => h.RootFolderId == rootId);
    }

    public async Task ThrowIfGrabHeldAsync(MakiDbContext db, int seriesId, CancellationToken ct = default)
    {
        if (await ForSeriesAsync(db, seriesId, ct) is not null)
            throw new ReleaseRefusedException(DiskLowKey, "The series' root folder is low on free space");
    }

    public const string DiskLowKey = "error.release.diskLow";
}
