using System.Collections.Concurrent;
using System.Linq.Expressions;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

internal static class QueueItemCancellation
{
    private static readonly QueueStatus[] Unclaimed =
        [QueueStatus.Queued, QueueStatus.Failed, QueueStatus.RateLimited, QueueStatus.Resolving, QueueStatus.Waiting];

    public static async Task<IReadOnlyList<(int Id, int SeriesId)>> CancelAsync(
        MakiDbContext db,
        Expression<Func<DownloadQueueItem, bool>> scope,
        CancellationToken ct)
    {
        var active = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled).Where(scope)
            .Select(q => new { q.Id, q.SeriesId })
            .ToListAsync(ct);

        foreach (var chunk in active.Select(r => r.Id).Chunk(500))
        {
            var rows = db.DownloadQueue.Where(q => chunk.Contains(q.Id));
            await rows.Where(q => Unclaimed.Contains(q.Status)).ExecuteDeleteAsync(ct);
            await rows
                .Where(q => !Unclaimed.Contains(q.Status) && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
                .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct);
        }

        return active.Select(r => (r.Id, r.SeriesId)).ToList();
    }

    public static async Task<RowCancellation> RemoveOrCancelAsync(
        MakiDbContext db, DownloadQueueService queue, int id, CancellationToken ct, bool spareImporting = false) =>
        (await RemoveOrCancelReadingAsync(db, queue, id, ct, spareImporting)).Outcome;

    public static async Task<(RowCancellation Outcome, QueueStatus? From)> RemoveOrCancelReadingAsync(
        MakiDbContext db, DownloadQueueService queue, int id, CancellationToken ct, bool spareImporting = false)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var status = await db.DownloadQueue.AsNoTracking()
                .Where(q => q.Id == id).Select(q => (QueueStatus?)q.Status).FirstOrDefaultAsync(ct);
            if (status is null or QueueStatus.Completed or QueueStatus.Cancelled)
                return (RowCancellation.Settled, null);

            // Read as Importing before asking: an import registers itself before it claims the row. The check and
            // the write share the claims' gate, so an import claiming the row again in between cannot lose it.
            if (spareImporting && status == QueueStatus.Importing)
            {
                var outcome = await TorrentImportService.UnderImportGateAsync(async () =>
                {
                    if (TorrentImportService.IsImportRunning(id)) return RowCancellation.Importing;

                    queue.CancelWork(id);
                    return await db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.Importing)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0
                        ? RowCancellation.Cancelled
                        : RowCancellation.Settled;
                }, ct);
                if (outcome == RowCancellation.Cancelled) return (outcome, QueueStatus.Importing);

                if (outcome != RowCancellation.Settled) return (outcome, null);

                continue;
            }

            queue.CancelWork(id);

            var row = db.DownloadQueue.Where(q => q.Id == id && q.Status == status);
            if (Unclaimed.Contains(status.Value))
            {
                if (await row.ExecuteDeleteAsync(ct) > 0) return (RowCancellation.Removed, status);
            }
            else if (await row.ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0)
                return (RowCancellation.Cancelled, status);
        }

        return (RowCancellation.Settled, null);
    }
}

internal enum RowCancellation { Settled, Removed, Cancelled, Importing }

public static class QueueHistoryRuns
{
    public static readonly TimeSpan Gap = TimeSpan.FromMinutes(30);

    public enum Kind { Download, Upgrade, Alone }

    public sealed record Row(int Id, int SeriesId, QueueStatus Status, DateTime At, Kind Kind);

    public static List<List<int>> Group(IReadOnlyList<Row> rows)
    {
        var runs = new List<List<int>>();
        var open = new Dictionary<(int, QueueStatus, Kind), (List<int> Ids, DateTime Oldest)>();
        foreach (var row in rows)
        {
            if (row.Kind == Kind.Alone)
            {
                runs.Add([row.Id]);
                continue;
            }

            var key = (row.SeriesId, row.Status, row.Kind);
            if (open.TryGetValue(key, out var run) && run.Oldest - row.At <= Gap)
            {
                run.Ids.Add(row.Id);
                open[key] = (run.Ids, row.At);
                continue;
            }

            var ids = new List<int> { row.Id };
            runs.Add(ids);
            open[key] = (ids, row.At);
        }
        return runs;
    }
}

public sealed class RemovedQueueRows(TimeProvider time)
{
    internal static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    internal const int MaxEntries = 200;

    private static readonly QueueStatus[] KeptAsIs =
        [QueueStatus.Queued, QueueStatus.Failed, QueueStatus.RateLimited, QueueStatus.Waiting];

    private readonly ConcurrentDictionary<int, Entry> _rows = new();

    public sealed record Entry(DownloadQueueItem Row, bool Deleted, DateTimeOffset Until);

    public void Remember(DownloadQueueItem row, QueueStatus removedFrom, bool deleted)
    {
        // As it was only when the remove deleted it in the status it was read in. A cancelled download, or a row a
        // worker moved on between that read and the remove, starts again from Queued: its run fields belong to a
        // run nothing owns any more.
        if (!deleted || removedFrom != row.Status || !KeptAsIs.Contains(row.Status))
        {
            row.Status = QueueStatus.Queued;
            row.PagesDone = 0;
            row.StartedAt = null;
            row.CompletedAt = null;
            row.NextAttempt = null;
            row.ClearError();
        }

        var now = time.GetUtcNow();
        Prune(now);
        _rows[row.Id] = new Entry(row, deleted, now + Keep);

        var over = _rows.Count - MaxEntries;
        if (over > 0)
        {
            foreach (var (id, _) in _rows.OrderBy(r => r.Value.Until).Take(over))
                _rows.TryRemove(id, out _);
        }
    }

    public bool TryPeek(int id, out Entry entry)
    {
        Prune(time.GetUtcNow());
        return _rows.TryGetValue(id, out entry!);
    }

    public bool TryTake(int id, out Entry entry)
    {
        Prune(time.GetUtcNow());
        return _rows.TryRemove(id, out entry!);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (id, entry) in _rows)
        {
            if (entry.Until <= now) _rows.TryRemove(id, out _);
        }
    }
}
