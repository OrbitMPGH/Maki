using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Quality;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Consumes the download queue channel with a bounded number of concurrent
/// chapter workers. On startup, in-flight items from a previous run are reset
/// to Queued and re-signaled.
/// <para>
/// The worker count and the per-item timeout are re-read on every cooldown poll, and saving them
/// wakes the poll, so a change in Settings applies at once. All <see cref="MaxConcurrentChapters"/>
/// loops exist from the start; the ones above the configured count wait for the count to change
/// and read nothing from the channel.
/// </para>
/// </summary>
public class DownloadWorkerHostedService(
    DownloadQueueService queue,
    DownloadBatchNotifier batches,
    IServiceScopeFactory scopeFactory,
    ILogger<DownloadWorkerHostedService> logger,
    DownloadPauseService? pauses = null,
    DownloadDiskHold? diskHold = null) : BackgroundService
{
    private const int DefaultConcurrentChapters = 2;
    private const int MaxConcurrentChapters = 8;
    private const int DefaultItemTimeoutMinutes = 120;
    private static readonly TimeSpan CooldownPollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkerRestartDelay = TimeSpan.FromSeconds(10);
    private const int MaxRecoveryAttempts = 6;

    private volatile int _concurrency = DefaultConcurrentChapters;

    private readonly DownloadIdleRelease _idleRelease = new();

    private TaskCompletionSource _concurrencyChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Minutes rather than a TimeSpan so it can be volatile; 0 means no limit.
    private volatile int _itemTimeoutMinutes = DefaultItemTimeoutMinutes;

    private TimeSpan ItemTimeout =>
        _itemTimeoutMinutes > 0 ? TimeSpan.FromMinutes(_itemTimeoutMinutes) : Timeout.InfiniteTimeSpan;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A transient database error here (another startup task holding the write lock) must not
        // fault the service: the default host behaviour would stop the whole application. Bounded,
        // because no worker starts until it returns, and SweepOrphanedAsync re-queues whatever
        // recovery did not get to.
        await SuperviseAsync("startup recovery", RecoverAsync, stoppingToken, maxAttempts: MaxRecoveryAttempts);
        await RefreshSettingsAsync(stoppingToken);

        var workers = Enumerable.Range(0, MaxConcurrentChapters)
            .Select(i => SuperviseAsync($"worker {i}", ct => WorkerLoopAsync(i, ct), stoppingToken))
            .Append(SuperviseAsync("cooldown poll", PeriodicWakeAsync, stoppingToken))
            .ToArray();

        await Task.WhenAll(workers);
    }

    /// <summary>
    /// Keeps one loop alive for the life of the service. A loop that throws used to fault its Task
    /// silently: <see cref="Task.WhenAll(Task[])"/> can't surface it while the cooldown poller is
    /// still running, and that poller never finishes, so a dead worker produced no log line and no
    /// host shutdown — the queue simply stopped dispatching until someone restarted the app.
    /// Everything here is retryable (a transient DB error, a bad row), so log it and start over
    /// after a pause rather than losing a worker permanently.
    /// </summary>
    private async Task SuperviseAsync(
        string name, Func<CancellationToken, Task> loop, CancellationToken ct, int? maxAttempts = null)
    {
        for (var attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                await loop(ct);
                return; // clean exit: the channel completed
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= maxAttempts)
                {
                    logger.LogError(ex, "Download {Name} failed {Attempts} times; giving up on it", name, attempt);
                    return;
                }

                logger.LogError(ex, "Download {Name} loop faulted; restarting in {Delay}s",
                    name, WorkerRestartDelay.TotalSeconds);
                try
                {
                    await Task.Delay(WorkerRestartDelay, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// A per-tracker cooldown lifting doesn't itself produce a channel signal, so a RateLimited item
    /// parked on a source that just cleared could otherwise sit until unrelated queue activity wakes
    /// a worker. Poking the channel periodically bounds how long that can stall.
    /// <para>
    /// Every five seconds while the queue is busy. Idle, it sleeps until the next cooldown or pause
    /// ends, at most a minute: new work signals the channel itself, so the short tick was twelve
    /// claim queries a minute on an empty queue for nothing.
    /// </para>
    /// </summary>
    private async Task PeriodicWakeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wake = queue.PollWake;
            await Task.WhenAny(Task.Delay(await NextPollDelayAsync(ct), ct), wake);
            ct.ThrowIfCancellationRequested();
            await RefreshSettingsAsync(ct);
            await LiftElapsedPausesAsync(ct);
            await RefreshDiskHoldsAsync(ct);
            if (_idleRelease.Due(queue.HandedOut, queue.Busy, queue.UtcNow))
            {
                UpscaleDetector.ResetPools();
                NativeHeap.CollectAndTrim();
            }

            await queue.SignalAsync(0, ct);
        }
    }

    internal async Task<TimeSpan> NextPollDelayAsync(CancellationToken ct)
    {
        if (queue.Busy)
        {
            return CooldownPollInterval;
        }

        var now = queue.UtcNow;
        var next = now + IdlePollInterval;
        if (queue.EarliestCooldownEnd() is { } cooldown && cooldown < next)
        {
            next = cooldown;
        }

        if (pauses is not null)
        {
            var state = await pauses.ActiveAsync(ct);
            foreach (var entry in state.Sources.Values.Append(state.All))
            {
                if (entry?.Until is { } until && until < next)
                {
                    next = until;
                }
            }
        }

        var delay = next - now;
        return delay < CooldownPollInterval ? CooldownPollInterval : delay;
    }

    private int _diskHoldVersion;

    /// <summary>
    /// Reads free space again once the last reading has aged out, and tells the open Activity pages
    /// when a root folder became held or was let go. A lift needs no wake of its own: this tick
    /// signals the workers right after.
    /// </summary>
    private async Task RefreshDiskHoldsAsync(CancellationToken ct)
    {
        if (diskHold is null)
        {
            return;
        }

        try
        {
            await diskHold.RefreshAsync(ct);
            var version = diskHold.Version;
            if (version == _diskHoldVersion)
            {
                return;
            }

            _diskHoldVersion = version;
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<EventBroadcaster>() is { } events)
            {
                await events.QueuePauseChanged();
            }

            await queue.WakeWorkersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not refresh the low disk space holds");
        }
    }

    /// <summary>
    /// A pause with a resume time lifts on the next poll tick, which is also the signal that wakes the
    /// workers, so no timer of its own is needed. Claiming already ignores an elapsed pause; this
    /// clears the stored copy and tells the open Activity pages.
    /// </summary>
    private async Task LiftElapsedPausesAsync(CancellationToken ct)
    {
        if (pauses is null)
        {
            return;
        }

        try
        {
            if (!await pauses.ExpireAsync(ct))
            {
                return;
            }

            logger.LogInformation("Download pause reached its resume time");
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<EventBroadcaster>() is { } events)
            {
                try
                {
                    await events.QueuePauseChanged();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not broadcast the lifted download pause");
                }
            }

            await queue.WakeWorkersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not lift an elapsed download pause");
        }
    }

    /// <summary>Both resolvers swallow their own failures, so this never throws out of the poll loop.</summary>
    private async Task RefreshSettingsAsync(CancellationToken ct)
    {
        var concurrency = await ResolveConcurrencyAsync(ct);
        if (concurrency != _concurrency)
        {
            logger.LogInformation("Download concurrency now {Concurrency}", concurrency);
            _concurrency = concurrency;
            Interlocked.Exchange(
                ref _concurrencyChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult();
        }

        _itemTimeoutMinutes = await ResolveItemTimeoutMinutesAsync(ct);
    }

    /// <summary>
    /// Reads the configured worker count. Clamped because each worker is a live scraper
    /// connection — too many is a fast route to a site-wide rate limit, which stalls every
    /// download rather than speeding any up.
    /// </summary>
    private async Task<int> ResolveConcurrencyAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
            var raw = await settings.GetAsync(SettingKeys.DownloadConcurrentChapters, ct);

            if (!int.TryParse(raw, out var configured))
            {
                return DefaultConcurrentChapters;
            }

            // No warning when out of range: this runs every few seconds, and the settings endpoint
            // already refuses values outside 1..MaxConcurrentChapters.
            return Math.Clamp(configured, 1, MaxConcurrentChapters);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return DefaultConcurrentChapters;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read download concurrency setting; using {Default}", DefaultConcurrentChapters);
            return DefaultConcurrentChapters;
        }
    }

    /// <summary>
    /// Reads the per-item wall-clock cap in minutes. A non-positive value means no cap, which is the
    /// escape hatch for somebody whose source is legitimately slower than any number we'd pick.
    /// </summary>
    private async Task<int> ResolveItemTimeoutMinutesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
            var raw = await settings.GetAsync(SettingKeys.DownloadItemTimeoutMinutes, ct);

            if (!int.TryParse(raw, out var minutes))
            {
                return DefaultItemTimeoutMinutes;
            }

            return Math.Max(minutes, 0);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return DefaultItemTimeoutMinutes;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the download item timeout; using {Default} min",
                DefaultItemTimeoutMinutes);
            return DefaultItemTimeoutMinutes;
        }
    }

    internal async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // Torrent items are tracked externally by CompletedDownloadJob and must keep their status.
        var pending = await db.DownloadQueue
            .Include(q => q.SourceMapping)
            .Where(q => q.Protocol != AcquisitionProtocol.Torrent &&
                        q.Status != QueueStatus.Completed &&
                        q.Status != QueueStatus.Failed &&
                        q.Status != QueueStatus.Cancelled)
            .ToListAsync(ct);

        // Resolving items never got a mapping before the restart — ClaimNextAsync requires one, so
        // flipping them straight to Queued would crash it. Resume resolution for each instead.
        var stillResolving = pending.Where(item => item.Status == QueueStatus.Resolving).ToList();
        var interrupted = pending.Except(stillResolving).ToList();

        // RateLimited rows keep their status and NextAttempt, and their source's cooldown is put
        // back, so a restart straight after a 429 doesn't hit the source again at once. A row parked
        // for a missing root folder says nothing about its source and must not cool it down.
        foreach (var item in interrupted)
        {
            if (item.Status is QueueStatus.Waiting or QueueStatus.AwaitingImport)
            {
                continue;
            }

            // A release import that died halfway may have placed some of its files, so the user decides.
            if (item is { Protocol: AcquisitionProtocol.Direct, Status: QueueStatus.Importing })
            {
                item.Status = QueueStatus.AwaitingImport;
                item.PagesDone = item.PagesTotal;
                continue;
            }

            if (item.Status == QueueStatus.RateLimited)
            {
                if (item.NextAttempt is { } until && item.SourceMapping is { } mapping &&
                    item.ErrorKey != ChapterDownloadProcessor.RootFolderUnavailableKey)
                {
                    queue.RestoreCooldown(mapping.SourceName, until);
                }
                continue;
            }

            item.Status = QueueStatus.Queued;
        }

        await db.SaveChangesAsync(ct);

        foreach (var item in interrupted)
        {
            await queue.SignalAsync(item.Id, ct);
        }

        foreach (var item in stillResolving)
        {
            if (item.ChapterId is { } chapterId)
            {
                _ = queue.ResolveAndActivateAsync(item.Id, chapterId, CancellationToken.None);
            }
        }

        if (pending.Count > 0)
        {
            logger.LogInformation("Recovered {Count} queued downloads from previous run", pending.Count);
        }
    }

    /// <summary>
    /// A channel write is just a wake-up, not a specific item — the actual next item is decided by
    /// <see cref="DownloadQueueService.ClaimNextAsync"/> off <c>SortOrder</c>, so a manual reorder
    /// takes effect on the very next dispatch. On each wake, drain every claimable item before
    /// going back to sleep, since several signals can land for work one wake-up already covers.
    /// </summary>
    private async Task WorkerLoopAsync(int workerId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Parked above the configured count: read nothing, so the signal goes to a live worker.
            // Taken before the check, so a change landing between the two still wakes this worker.
            var concurrencyChanged = Volatile.Read(ref _concurrencyChanged).Task;
            if (workerId >= _concurrency)
            {
                await concurrencyChanged.WaitAsync(ct);
                continue;
            }

            if (!await queue.Reader.WaitToReadAsync(ct))
            {
                return; // clean exit: the channel completed
            }

            if (workerId >= _concurrency || !queue.Reader.TryRead(out var signal))
            {
                continue;
            }

            // Parked between the wait and the read: hand the wake-up back for a live worker rather
            // than leaving its item for the next periodic poll.
            if (workerId >= _concurrency)
            {
                await queue.SignalAsync(signal, ct);
                continue;
            }

            // Re-checked per item so lowering the count retires a worker after its current download.
            while (workerId < _concurrency)
            {
                int queueItemId;
                try
                {
                    // Claiming sits in the loop *condition* no more: a throw here (transient DB
                    // error, a row the claim logic can't cope with) escaped the whole method and
                    // killed the worker for good. Drop back to waiting for the next signal instead;
                    // a claim that threw keeps the queue Busy, so PeriodicWakeAsync sends one within
                    // CooldownPollInterval.
                    if (await queue.ClaimNextAsync(ct) is not { } claimed)
                    {
                        break;
                    }

                    queueItemId = claimed;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Worker {Worker} could not claim the next queue item", workerId);
                    break;
                }

                var itemTimeout = ItemTimeout;
                try
                {
                    // A RateLimited outcome means ChapterDownloadProcessor already parked the item
                    // and started that tracker's cooldown — nothing more for this worker to do. It
                    // loops straight back to ClaimNextAsync, which will skip that tracker in favor of
                    // the next-highest-priority item on a different one.
                    using var scope = scopeFactory.CreateScope();

                    // Bounded so one item can never own a worker for the life of the process. The
                    // orphan sweep cannot rescue this case — the row still carries an in-flight
                    // status *and* a live owner, which is exactly what the sweep uses to tell a slow
                    // download from an abandoned one — so the only thing that can end it is the
                    // worker giving up on it.
                    var workCancellation = queue.WorkCancellationToken(queueItemId);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, workCancellation);
                    if (await scope.ServiceProvider.GetRequiredService<MakiDbContext>().DownloadQueue
                            .AnyAsync(q => q.Id == queueItemId && q.Protocol == AcquisitionProtocol.Direct, deadline.Token))
                    {
                        // No deadline: a whole pack can rightly take hours and would start over, and a download
                        // that stops moving ends itself (IArchiveReleaseSource.DownloadReleaseAsync).
                        await scope.ServiceProvider.GetRequiredService<DirectReleaseProcessor>()
                            .ProcessAsync(queueItemId, deadline.Token);
                    }
                    else
                    {
                        deadline.CancelAfter(itemTimeout);
                        await scope.ServiceProvider.GetRequiredService<ChapterDownloadProcessor>()
                            .ProcessAsync(queueItemId, deadline.Token);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (queue.WorkCancellationToken(queueItemId).IsCancellationRequested)
                {
                    // Clear queue cancelled this item. Its row is already removed or marked Cancelled.
                }
                catch (OperationCanceledException)
                {
                    // The per-item deadline, not a shutdown. Fail it so the retry backoff owns what
                    // happens next, and free the worker for the rest of the queue.
                    logger.LogError("Worker {Worker} abandoned queue item {Id} after {Minutes} min",
                        workerId, queueItemId, itemTimeout.TotalMinutes);
                    await TryFailAsync(queueItemId, new TimeoutException(), ct, "error.download.itemTimedOut");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Worker {Worker} crashed on queue item {Id}", workerId, queueItemId);

                    // ChapterDownloadProcessor fails the item itself for anything thrown inside its
                    // pipeline. Reaching here means the failure escaped that handling — the item load
                    // threw before the try, or FailAsync/CooldownAsync itself did — so the item is
                    // still mid-flight. Without this it would sit "Downloading" forever with no
                    // user-facing error.
                    await TryFailAsync(queueItemId, ex, ct);
                }
                finally
                {
                    // Whatever happened, this worker no longer owns the row. Leaving it registered
                    // would hide it from the orphan sweep for the rest of the process's life.
                    queue.ReleaseClaim(queueItemId);
                }
            }
        }
    }

    /// <summary>
    /// Last-resort fail for an item whose processing blew up outside the processor's own handling.
    /// Uses a fresh scope because the one that threw may hold a broken DbContext. Best-effort: if
    /// even this fails the DB is unreachable, and startup recovery re-queues the item.
    /// </summary>
    private async Task TryFailAsync(int queueItemId, Exception cause, CancellationToken ct, string? key = null)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

            var item = await db.DownloadQueue
                .Include(q => q.Chapter)
                .Include(q => q.Series)
                .FirstOrDefaultAsync(q => q.Id == queueItemId, ct);

            if (item is null || item.Status is QueueStatus.Completed or QueueStatus.Cancelled or QueueStatus.Failed)
            {
                return;
            }

            var (classified, detail) = key is null ? DownloadFailureReason.Classify(cause) : (key, null);
            key = classified;
            if (key == DownloadFailureReason.Disk) HealthWriteProbe.Shared.Expire();
            item.Status = QueueStatus.Failed;
            item.SetError(key, detail: detail);
            item.RetryCount++;
            item.NextAttempt = queue.NextRetryAttempt(item.RetryCount);
            await db.SaveChangesAsync(ct);

            // This path bypasses ChapterDownloadProcessor.FailAsync, so report the outcome
            // ourselves — an unreported item would hold its batch open until the stale sweep.
            await batches.FailedAsync(item.SeriesId, item.Id, key);

            if (item.Series is { } series)
            {
                var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();
                await events.QueueUpdated(QueueItemDto.FromEntity(item, item.Chapter, series, "?"));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark queue item {Id} as failed", queueItemId);
        }
    }

}
