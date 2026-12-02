using System.Linq.Expressions;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Takes queue rows out of play when the thing they download for goes away (a removed source
/// mapping, an archived series, the user's remove). Shared so all of them agree on what happens to each status.
/// </summary>
internal static class QueueItemCancellation
{
    private static readonly QueueStatus[] Unclaimed =
        [QueueStatus.Queued, QueueStatus.Failed, QueueStatus.RateLimited, QueueStatus.Resolving, QueueStatus.Waiting];

    /// <summary>
    /// Stops the local work on every unsettled row <paramref name="scope"/> matches. Rows nothing has claimed
    /// yet are removed; the rest are marked Cancelled and stay in history. Each row is written by a statement
    /// conditional on the status it was read in, so run it inside the caller's transaction to commit it with
    /// the caller's own save. The caller drops the returned rows from their download batches once committed.
    /// </summary>
    /// <returns>The rows this call removed or cancelled.</returns>
    public static async Task<IReadOnlyList<(int Id, int SeriesId)>> CancelAsync(
        MakiDbContext db,
        DownloadQueueService queue,
        Expression<Func<DownloadQueueItem, bool>> scope,
        CancellationToken ct)
    {
        var active = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .Where(scope)
            .Select(q => new { q.Id, q.SeriesId })
            .ToListAsync(ct);

        var settled = new List<(int, int)>();
        foreach (var row in active)
        {
            if (await RemoveOrCancelAsync(db, queue, row.Id, ct) is not RowCancellation.Settled)
            {
                settled.Add((row.Id, row.SeriesId));
            }
        }

        return settled;
    }

    /// <summary>
    /// Removes a pending row or cancels an in-flight one, but only while it is still in the status it was
    /// read in. A worker finishing the row in between must keep its Completed (the file is already in the
    /// library), and a worker that claimed a Queued row must not find it deleted under it. A lost race
    /// re-reads and tries again; a row that has settled by itself is left as it is.
    /// </summary>
    /// <param name="spareImporting">Leave a row reading Importing alone while its import runs: that import writes the outcome.</param>
    public static async Task<RowCancellation> RemoveOrCancelAsync(
        MakiDbContext db, DownloadQueueService queue, int id, CancellationToken ct, bool spareImporting = false)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var status = await db.DownloadQueue.AsNoTracking()
                .Where(q => q.Id == id)
                .Select(q => (QueueStatus?)q.Status)
                .FirstOrDefaultAsync(ct);
            if (status is null or QueueStatus.Completed or QueueStatus.Cancelled)
            {
                return RowCancellation.Settled;
            }

            // Read as Importing before asking: an import registers itself before it claims the row.
            if (spareImporting && status == QueueStatus.Importing && TorrentImportService.IsImportRunning(id))
            {
                return RowCancellation.Importing;
            }

            queue.CancelWork(id);

            var row = db.DownloadQueue.Where(q => q.Id == id && q.Status == status);
            if (Unclaimed.Contains(status.Value))
            {
                if (await row.ExecuteDeleteAsync(ct) > 0)
                {
                    return RowCancellation.Removed;
                }
            }
            else if (await row.ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0)
            {
                return RowCancellation.Cancelled;
            }
        }

        return RowCancellation.Settled;
    }
}

internal enum RowCancellation
{
    /// <summary>Already gone or settled, or it kept changing under the call; nothing was written.</summary>
    Settled,
    Removed,
    Cancelled,

    /// <summary>Left alone because it is being imported.</summary>
    Importing
}
