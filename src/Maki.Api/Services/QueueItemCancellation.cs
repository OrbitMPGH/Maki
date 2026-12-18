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
    /// Takes every unsettled row <paramref name="scope"/> matches out of play: rows nothing has claimed yet are
    /// removed, the rest are marked Cancelled and stay in history. Run it inside the caller's write transaction
    /// (<c>BEGIN IMMEDIATE</c>), which keeps every row in the status it is read in until the commit, so the rows
    /// go by status class in chunked statements rather than one conditional statement per row. Once committed,
    /// the caller stops their local work (<see cref="DownloadQueueService.CancelWork"/>) and drops them from
    /// their download batches; cancelling inside the transaction can run a worker's continuation inline, which
    /// would then wait on the lock this call holds.
    /// </summary>
    /// <returns>The rows this call removed or cancelled.</returns>
    public static async Task<IReadOnlyList<(int Id, int SeriesId)>> CancelAsync(
        MakiDbContext db,
        Expression<Func<DownloadQueueItem, bool>> scope,
        CancellationToken ct)
    {
        var active = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .Where(scope)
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

    /// <summary>
    /// Removes a pending row or cancels an in-flight one, but only while it is still in the status it was
    /// read in. A worker finishing the row in between must keep its Completed (the file is already in the
    /// library), and a worker that claimed a Queued row must not find it deleted under it. A lost race
    /// re-reads and tries again; a row that has settled by itself is left as it is.
    /// </summary>
    /// <param name="spareImporting">Leave a row reading Importing alone while its import runs: that import writes the outcome.</param>
    public static async Task<RowCancellation> RemoveOrCancelAsync(
        MakiDbContext db, DownloadQueueService queue, int id, CancellationToken ct, bool spareImporting = false) =>
        (await RemoveOrCancelReadingAsync(db, queue, id, ct, spareImporting)).Outcome;

    /// <summary>
    /// <see cref="RemoveOrCancelAsync"/>, also telling which status the row was in when this call removed or
    /// cancelled it (null when it wrote nothing), which can differ from a read made before the call.
    /// </summary>
    public static async Task<(RowCancellation Outcome, QueueStatus? From)> RemoveOrCancelReadingAsync(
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
                return (RowCancellation.Settled, null);
            }

            // Read as Importing before asking: an import registers itself before it claims the row. The check and
            // the write share the claims' gate, so an import claiming the row again in between cannot lose it.
            if (spareImporting && status == QueueStatus.Importing)
            {
                var outcome = await TorrentImportService.UnderImportGateAsync(async () =>
                {
                    if (TorrentImportService.IsImportRunning(id))
                    {
                        return RowCancellation.Importing;
                    }

                    queue.CancelWork(id);
                    return await db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.Importing)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0
                        ? RowCancellation.Cancelled
                        : RowCancellation.Settled;
                }, ct);
                if (outcome == RowCancellation.Cancelled)
                {
                    return (outcome, QueueStatus.Importing);
                }

                if (outcome != RowCancellation.Settled)
                {
                    return (outcome, null);
                }

                continue;
            }

            queue.CancelWork(id);

            var row = db.DownloadQueue.Where(q => q.Id == id && q.Status == status);
            if (Unclaimed.Contains(status.Value))
            {
                if (await row.ExecuteDeleteAsync(ct) > 0)
                {
                    return (RowCancellation.Removed, status);
                }
            }
            else if (await row.ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0)
            {
                return (RowCancellation.Cancelled, status);
            }
        }

        return (RowCancellation.Settled, null);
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
