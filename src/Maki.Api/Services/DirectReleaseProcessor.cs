using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Services;

/// <summary>
/// Runs one direct release (<see cref="AcquisitionProtocol.Direct"/>): download the archive from its source into
/// staging, then hand it to the import torrents use. A row the user removed or cleared meanwhile is let go: every
/// write is conditional on the status this run last set.
/// </summary>
public class DirectReleaseProcessor(
    MakiDbContext db,
    SourceRegistry sources,
    DirectReleaseService releases,
    DownloadQueueService queue,
    DownloadBatchNotifier batches,
    VolumeSubstitution substitution,
    AppPaths paths,
    IServiceScopeFactory scopes,
    EventBroadcaster events,
    ISchedulerFactory schedulerFactory,
    NotificationService notifications,
    InboxService inbox,
    IMessageCatalog localizer,
    IUserLocaleResolver locales,
    ILogger<DirectReleaseProcessor> logger)
{
    /// <summary>How often a running download writes its progress.</summary>
    internal TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(2);

    private readonly ReleaseImportCoordinator _imports =
        new(db, scopes, events, schedulerFactory, notifications, inbox, localizer, locales, logger);

    public async Task ProcessAsync(int queueItemId, CancellationToken ct)
    {
        var item = await db.DownloadQueue
            .Include(q => q.SourceMapping)
            .Include(q => q.Series)!.ThenInclude(s => s!.RootFolder)
            .FirstOrDefaultAsync(q => q.Id == queueItemId, ct);
        if (item?.Series?.RootFolder is not { } root || item.Status is QueueStatus.Completed or QueueStatus.Cancelled)
        {
            return;
        }

        if (TorrentImportService.ReleaseInfoOf(item)?.Direct is not { } release)
        {
            await FailAsync(item, DownloadFailureReason.Unexpected);
            return;
        }

        try
        {
            await releases.EnsureCurrentAsync(item.SeriesId, release, ct);
            if (!await RootFolders.IsOnlineAsync(db, root, ct))
            {
                await RootFolderUnavailableAsync(item);
                return;
            }

            item.Status = QueueStatus.Downloading;
            item.PagesTotal = 100;
            item.PagesDone = 0;
            item.ClearError();
            if (!await SaveAsync(item))
            {
                return;
            }

            await _imports.BroadcastAsync(item);
            var source = (IArchiveReleaseSource)sources.Find(release.Source)!;
            var file = await DirectStaging.FetchAsync(paths, item.Id, release.Path,
                partial => DownloadAsync(item, release, source, partial, ct));
            queue.ClearRateLimitBackoff(release.Source);
            ct.ThrowIfCancellationRequested();

            item.PagesDone = 100;
            // Cancelling a cleared row must not stop an import between two files.
            if (await _imports.TryImportAsync(item, file, CancellationToken.None))
            {
                await SettleImportAsync(item);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RowTakenException)
        {
            logger.LogInformation("Stopped downloading '{Title}': its queue item was removed or changed", item.Title);
        }
        catch (ReleaseRefusedException ex)
        {
            await FailAsync(item, ex.Key, permanent: DownloadQueueService.PermanentErrorKeys.Contains(ex.Key));
        }
        catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
        {
            var until = queue.EnterRateLimitCooldown(release.Source, retryAfter);
            logger.LogWarning("Rate limited by {Source} on queue item {Id}; backing off until {Until:o}", release.Source, item.Id, until);
            await ParkAsync(item, until, "error.download.rateLimited", new { source = release.Source });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Direct download failed for queue item {Id}", item.Id);
            var (key, detail) = DownloadFailureReason.Classify(ex);
            await FailAsync(item, key, detail: detail);
        }
    }

    private async Task DownloadAsync(
        DownloadQueueItem item, DirectRelease release, IArchiveReleaseSource source, string target, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var percent = 0;
        var download = source.DownloadReleaseAsync(release.Path, target, (received, total) =>
        {
            if ((total ?? release.SizeBytes) is > 0 and var size)
            {
                Volatile.Write(ref percent, (int)Math.Min(99, received * 100 / size));
            }
        }, stop.Token);
        var taken = false;
        while (await Task.WhenAny(download, Task.Delay(ProgressEvery, CancellationToken.None)) != download)
        {
            var now = Volatile.Read(ref percent);
            if (!taken && !await ReportAsync(item, now))
            {
                taken = true;
                await stop.CancelAsync();
            }
        }

        try
        {
            await download;
        }
        catch (OperationCanceledException) when (taken)
        {
            throw new RowTakenException();
        }
    }

    /// <summary>False once the row is no longer this download's.</summary>
    private async Task<bool> ReportAsync(DownloadQueueItem item, int percent)
    {
        try
        {
            if (await db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == QueueStatus.Downloading)
                    .ExecuteUpdateAsync(s => s.SetProperty(q => q.PagesDone, percent), CancellationToken.None) == 0)
            {
                return false;
            }

            if (percent != item.PagesDone)
            {
                item.PagesDone = percent;
                await _imports.BroadcastAsync(item);
            }
        }
        catch (Exception ex)
        {
            // Progress is not worth the download.
            logger.LogDebug(ex, "Could not write the progress of queue item {Id}", item.Id);
        }

        return true;
    }

    /// <summary>What the import left behind: placed and saved already, parked, or failed.</summary>
    private async Task SettleImportAsync(DownloadQueueItem item)
    {
        switch (item.Status)
        {
            // The share went away while this downloaded. The file waits in staging.
            case QueueStatus.Downloading when item.ErrorKey == ChapterDownloadProcessor.RootFolderUnavailableKey:
                await RootFolderUnavailableAsync(item);
                return;
            case QueueStatus.Completed:
                DirectStaging.Delete(paths, item.Id);
                await FallBackAsync(item);
                await batches.CompletedAsync(item.SeriesId, item.Id);
                return;
            case QueueStatus.AwaitingImport:
                if (await SaveAsync(item))
                {
                    await _imports.BroadcastAsync(item);
                    await AnnounceAsync(item, parked: true);
                }

                return;
            case QueueStatus.Failed:
                // The archive holds nothing to import, or not what was asked for, so another try would only fetch it again.
                var permanent = DownloadQueueService.PermanentErrorKeys.Contains(item.ErrorKey);
                if (await FailedAsync(item, permanent) && permanent)
                {
                    DirectStaging.Delete(paths, item.Id);
                    if (CompletedDownloadJob.BlamesRelease(item.ErrorKey))
                    {
                        await TorrentUpgradeService.DeclineAsync(db, item.SeriesId, item.ReleaseInfoJson, null,
                            DateTime.UtcNow, CancellationToken.None);
                        await db.SaveChangesAsync(CancellationToken.None);
                    }
                }

                return;
        }
    }

    private Task RootFolderUnavailableAsync(DownloadQueueItem item)
    {
        logger.LogWarning("Root folder {Path} is not available; queue item {Id} will try again later",
            item.Series?.RootFolder?.Path, item.Id);
        HealthWriteProbe.Shared.Expire();
        return ParkAsync(item, queue.NextRetryAttempt(1), ChapterDownloadProcessor.RootFolderUnavailableKey);
    }

    private async Task ParkAsync(DownloadQueueItem item, DateTime until, string key, object? args = null)
    {
        item.Status = QueueStatus.RateLimited;
        item.NextAttempt = until;
        item.SetError(key, args);
        if (await SaveAsync(item))
        {
            await _imports.BroadcastAsync(item);
        }
    }

    private Task<bool> FailAsync(DownloadQueueItem item, string key, bool permanent = false, string? detail = null)
    {
        item.Status = QueueStatus.Failed;
        item.SetError(key, detail: detail);
        return FailedAsync(item, permanent);
    }

    /// <summary>Schedules the retry of a row that failed, unless nothing would change, and tells people.</summary>
    private async Task<bool> FailedAsync(DownloadQueueItem item, bool permanent)
    {
        if (item.ErrorKey == DownloadFailureReason.Disk) HealthWriteProbe.Shared.Expire();
        if (permanent)
        {
            item.NextAttempt = null;
        }
        else
        {
            item.RetryCount++;
            item.NextAttempt = queue.NextRetryAttempt(item.RetryCount);
        }

        if (!await SaveAsync(item))
        {
            return false;
        }

        await _imports.BroadcastAsync(item);
        if (await FallBackAsync(item))
        {
            // Nothing is lost: its chapters are on their way from their own sources.
            await batches.DiscardAsync(item.SeriesId, item.Id);
        }
        else if (!await batches.FailedAsync(item.SeriesId, item.Id, item.ErrorKey ?? DownloadFailureReason.Unexpected))
        {
            await AnnounceAsync(item, parked: false);
        }

        return true;
    }

    /// <summary>
    /// Whether the chapters the volume was taken for are seen to without it, by this call or by the sweep in
    /// <see cref="RetryFailedDownloadsJob"/>, which also picks up after an error here.
    /// </summary>
    private async Task<bool> FallBackAsync(DownloadQueueItem item)
    {
        if (DirectReleaseService.RequestedIn(item.ReleaseInfoJson).Count == 0)
        {
            return false;
        }

        try
        {
            return await substitution.FallBackAsync(item.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not queue the chapters '{Title}' did not bring", item.Title);
            return false;
        }
    }

    private async Task AnnounceAsync(DownloadQueueItem item, bool parked)
    {
        try
        {
            await _imports.AnnounceAsync(item, parked, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not announce release '{Title}'", item.Title);
        }
    }

    /// <summary>
    /// Writes the row over the status this run read or last wrote. False when something else settled or removed
    /// it, and that stands. Never cancelled: the row has to say how the run ended.
    /// </summary>
    private async Task<bool> SaveAsync(DownloadQueueItem item)
    {
        var entry = db.Entry(item);
        var read = entry.Property(q => q.Status).OriginalValue;
        var written = await db.DownloadQueue.Where(q => q.Id == item.Id && q.Status == read)
            .ExecuteUpdateAsync(s => s
                .SetProperty(q => q.Status, item.Status)
                .SetProperty(q => q.PagesTotal, item.PagesTotal)
                .SetProperty(q => q.PagesDone, item.PagesDone)
                .SetProperty(q => q.RetryCount, item.RetryCount)
                .SetProperty(q => q.NextAttempt, item.NextAttempt)
                .SetProperty(q => q.ErrorKey, item.ErrorKey)
                .SetProperty(q => q.ErrorParamsJson, item.ErrorParamsJson)
                .SetProperty(q => q.ErrorMessage, item.ErrorMessage)
                .SetProperty(q => q.UpgradeInfoJson, item.UpgradeInfoJson), CancellationToken.None);
        if (written == 0)
        {
            logger.LogInformation("Queue item {Id} was removed or changed meanwhile; leaving it as it is", item.Id);
            entry.State = EntityState.Detached;
            return false;
        }

        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;
        return true;
    }

    /// <summary>The queue row stopped being this download's while it ran.</summary>
    private sealed class RowTakenException : Exception;
}
