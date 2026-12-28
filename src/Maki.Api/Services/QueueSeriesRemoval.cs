using System.Data;
using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Takes a series' waiting and failed chapters off the queue in one go, and puts them back. What is downloading
/// stays, and so do whole releases: removing one also takes it out of the download client, which no Undo can take
/// back, so each of those has a remove of its own.
/// </summary>
public sealed class QueueSeriesRemoval(MakiDbContext db, DownloadQueueService queue, DownloadBatchNotifier batches, RemovedQueueRows removed)
{
    public async Task<QueueSeriesRemovedDto> RemoveAsync(int seriesId, CancellationToken ct)
    {
        List<DownloadQueueItem> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            rows = await db.DownloadQueue.AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.Protocol == AcquisitionProtocol.Scraper &&
                            (q.Status == QueueStatus.Queued || q.Status == QueueStatus.Resolving ||
                             q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.Waiting ||
                             q.Status == QueueStatus.Failed))
                .ToListAsync(ct);
            foreach (var chunk in rows.Select(r => r.Id).Chunk(500))
            {
                await db.DownloadQueue.Where(q => chunk.Contains(q.Id)).ExecuteDeleteAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        if (rows.Count == 0)
        {
            return new QueueSeriesRemovedDto(0, null);
        }

        // Ids first: remembering the rows for Undo may reset the ones that were still resolving.
        var ids = rows.Select(r => r.Id).ToList();
        var repairs = rows.Exists(r => r.HealthOperationId is not null);
        var undo = removed.RememberSeries(seriesId, rows);
        foreach (var id in ids)
        {
            queue.CancelWork(id);
            await batches.DiscardAsync(seriesId, id);
        }

        if (repairs)
        {
            // It ends them, and until then their files can't be repaired again.
            HealthWorker.Wake();
        }

        return new QueueSeriesRemovedDto(ids.Count, undo);
    }

    /// <summary>
    /// Queues the removed chapters again as new rows, with the source, class and place they had. A chapter that was
    /// queued again since, that a volume on the queue brings, that has its file by now or that is gone is left out.
    /// Null when there is nothing left to undo.
    /// </summary>
    public async Task<QueueSeriesRestoredDto?> RestoreAsync(int seriesId, Guid token, CancellationToken ct)
    {
        if (!removed.TryPeekSeries(token, out var peeked) || peeked.SeriesId != seriesId)
        {
            return null;
        }

        var back = new List<DownloadQueueItem>();
        await DirectReleaseService.QueueGate.WaitAsync(ct);
        RemovedQueueRows.Group group;
        try
        {
            if (!removed.TryTakeSeries(token, out group))
            {
                return null;
            }

            // Used up now, so a request that goes away must not leave the chapters nowhere.
            ct = CancellationToken.None;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var hasFile = await db.Chapters.AsNoTracking()
                .Where(c => c.SeriesId == seriesId)
                .Select(c => new { c.Id, HasFile = c.ChapterFileId != null })
                .ToDictionaryAsync(c => c.Id, c => c.HasFile, ct);
            var queued = (await db.DownloadQueue
                    .Where(q => q.SeriesId == seriesId && q.ActiveChapterId != null)
                    .Select(q => q.ActiveChapterId!.Value)
                    .ToListAsync(ct))
                .ToHashSet();
            var queuedSince = queued.ToHashSet();
            var covered = await DirectReleaseService.CoveredChaptersAsync(db, [seriesId], ct);
            var mappings = (await db.SourceMappings.Where(m => m.SeriesId == seriesId).Select(m => m.Id).ToListAsync(ct)).ToHashSet();
            var repairs = await HealthOperationService.ReviveAsync(
                db, group.Rows.Select(r => r.HealthOperationId).OfType<int>().Distinct().ToList(), ct);
            foreach (var row in group.Rows)
            {
                if (row.ChapterId is not { } chapterId || !hasFile.TryGetValue(chapterId, out var onDisk) ||
                    (row.HealthOperationId is { } repair && !repairs.Contains(repair)))
                {
                    continue;
                }

                // A row that wants something of its own (an upgrade, a repair, one source's copy) is not answered by
                // the chapter being there some other way.
                var plain = row is { PreferredMappingId: null, HealthOperationId: null, UpgradeInfoJson: null };
                if ((plain && onDisk) || queuedSince.Contains(chapterId) ||
                    (row.Status != QueueStatus.Failed && (!queued.Add(chapterId) || (plain && covered.Contains(chapterId)))))
                {
                    continue;
                }

                row.Id = 0;
                if (row.SourceMappingId is { } mapping && !mappings.Contains(mapping))
                {
                    row.SourceMappingId = null;
                    row.SourceChapterId = null;
                }

                back.Add(row);
            }

            db.DownloadQueue.AddRange(back);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        await queue.WakeWorkersAsync(CancellationToken.None);
        return new QueueSeriesRestoredDto(back.Count, group.Rows.Count - back.Count);
    }
}
