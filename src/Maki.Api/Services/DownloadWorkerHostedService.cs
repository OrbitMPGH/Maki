using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net;
using System.Security.Authentication;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http.Proxy;
using Maki.Core.Http;
using Maki.Core.Io;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class DownloadWorkerHostedService(DownloadQueueService queue, DownloadBatchNotifier batches,
    IServiceScopeFactory scopeFactory, ILogger<DownloadWorkerHostedService> logger,
    DownloadPauseService? pauses = null, DownloadDiskHold? diskHold = null) : BackgroundService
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
            .Append(SuperviseAsync("cooldown poll", PeriodicWakeAsync, stoppingToken)).ToArray();

        await Task.WhenAll(workers);
    }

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
                try { await Task.Delay(WorkerRestartDelay, ct); }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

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
        if (queue.Busy) return CooldownPollInterval;

        var now = queue.UtcNow;
        var next = now + IdlePollInterval;
        if (queue.EarliestCooldownEnd() is { } cooldown && cooldown < next) next = cooldown;

        if (pauses is not null)
        {
            var state = await pauses.ActiveAsync(ct);
            foreach (var entry in state.Sources.Values.Append(state.All))
            {
                if (entry?.Until is { } until && until < next) next = until;
            }
        }

        var delay = next - now;
        return delay < CooldownPollInterval ? CooldownPollInterval : delay;
    }

    private int _diskHoldVersion;

    private async Task RefreshDiskHoldsAsync(CancellationToken ct)
    {
        if (diskHold is null) return;

        try
        {
            await diskHold.RefreshAsync(ct);
            var version = diskHold.Version;
            if (version == _diskHoldVersion) return;

            _diskHoldVersion = version;
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<EventBroadcaster>() is { } events) await events.QueuePauseChanged();

            await queue.WakeWorkersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not refresh the low disk space holds");
        }
    }

    private async Task LiftElapsedPausesAsync(CancellationToken ct)
    {
        if (pauses is null) return;

        try
        {
            if (!await pauses.ExpireAsync(ct)) return;

            logger.LogInformation("Download pause reached its resume time");
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<EventBroadcaster>() is { } events)
            {
                try { await events.QueuePauseChanged(); }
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

    private async Task<int> ResolveConcurrencyAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
            var raw = await settings.GetAsync(SettingKeys.DownloadConcurrentChapters, ct);

            if (!int.TryParse(raw, out var configured)) return DefaultConcurrentChapters;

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

    private async Task<int> ResolveItemTimeoutMinutesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
            var raw = await settings.GetAsync(SettingKeys.DownloadItemTimeoutMinutes, ct);

            if (!int.TryParse(raw, out var minutes)) return DefaultItemTimeoutMinutes;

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

        // Only scraper items go through the page pipeline; torrent items are
        // tracked externally by CompletedDownloadJob and must keep their status.
        var pending = await db.DownloadQueue
            .Include(q => q.SourceMapping)
            .Where(q => q.Protocol == AcquisitionProtocol.Scraper &&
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
            if (item.Status == QueueStatus.Waiting) continue;

            if (item.Status == QueueStatus.RateLimited)
            {
                if (item.NextAttempt is { } until && item.SourceMapping is { } mapping &&
                    item.ErrorKey != ChapterDownloadProcessor.RootFolderUnavailableKey)
                    queue.RestoreCooldown(mapping.SourceName, until);
                continue;
            }

            item.Status = QueueStatus.Queued;
        }

        await db.SaveChangesAsync(ct);

        foreach (var item in interrupted)
            await queue.SignalAsync(item.Id, ct);

        foreach (var item in stillResolving)
        {
            if (item.ChapterId is { } chapterId)
                _ = queue.ResolveAndActivateAsync(item.Id, chapterId, CancellationToken.None);
        }

        if (pending.Count > 0)
        {
            logger.LogInformation("Recovered {Count} queued downloads from previous run", pending.Count);
        }
    }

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

            if (workerId >= _concurrency || !queue.Reader.TryRead(out var signal)) continue;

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
                    if (await queue.ClaimNextAsync(ct) is not { } claimed) break;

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
                    var processor = scope.ServiceProvider.GetRequiredService<ChapterDownloadProcessor>();

                    // Bounded so one item can never own a worker for the life of the process. The
                    // orphan sweep cannot rescue this case — the row still carries an in-flight
                    // status *and* a live owner, which is exactly what the sweep uses to tell a slow
                    // download from an abandoned one — so the only thing that can end it is the
                    // worker giving up on it.
                    var workCancellation = queue.WorkCancellationToken(queueItemId);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, workCancellation);
                    deadline.CancelAfter(itemTimeout);
                    await processor.ProcessAsync(queueItemId, deadline.Token);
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

    private async Task TryFailAsync(int queueItemId, Exception cause, CancellationToken ct, string? key = null)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

            var item = await db.DownloadQueue
                .Include(q => q.Chapter).Include(q => q.Series).FirstOrDefaultAsync(q => q.Id == queueItemId, ct);

            if (item is null || item.Status is QueueStatus.Completed or QueueStatus.Cancelled or QueueStatus.Failed)
                return;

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

public interface IDownloadQueueLiveness
{
    Task<IReadOnlySet<int>> StillActiveAsync(IReadOnlyCollection<int> queueItemIds, CancellationToken ct = default);
}

public sealed class DownloadQueueLiveness(IServiceScopeFactory scopes) : IDownloadQueueLiveness
{
    public async Task<IReadOnlySet<int>> StillActiveAsync(IReadOnlyCollection<int> queueItemIds, CancellationToken ct = default)
    {
        if (queueItemIds.Count == 0) return new HashSet<int>();

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        // ActiveChapterId is the computed "not in a terminal status" column that backs the one
        // active row per chapter index, so it is exactly the liveness test the queue itself uses.
        var ids = queueItemIds.ToList();
        var alive = await db.DownloadQueue.IgnoreQueryFilters()
            .Where(i => ids.Contains(i.Id) && i.ActiveChapterId != null).Select(i => i.Id).ToListAsync(ct);
        return alive.ToHashSet();
    }
}

internal sealed class DownloadIdleRelease
{
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    private long _seen;
    private bool _pending;
    private DateTime? _idleSince;

    public bool Due(long handedOut, bool busy, DateTime now)
    {
        if (handedOut != _seen)
        {
            _seen = handedOut;
            _pending = true;
            _idleSince = null;
            return false;
        }

        if (busy || !_pending)
        {
            _idleSince = null;
            return false;
        }

        _idleSince ??= now;
        if (now - _idleSince < Quiet) return false;

        _pending = false;
        _idleSince = null;
        return true;
    }
}

public interface IStalledDownloadResearch
{
    void Request(int seriesId);
}

public sealed class StalledDownloadResearch(IServiceScopeFactory scopeFactory, IHostApplicationLifetime lifetime,
    ILogger<StalledDownloadResearch> logger) : IStalledDownloadResearch
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<int, byte> _running = new();

    public void Request(int seriesId)
    {
        if (_running.TryAdd(seriesId, 0)) _ = Task.Run(() => RunAsync(seriesId), CancellationToken.None);
    }

    internal async Task RunAsync(int seriesId)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            deadline.CancelAfter(Deadline);
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (!await db.Series.AnyAsync(s => s.Id == seriesId && s.ArchivedAt == null, deadline.Token)) return;

            var result = await scope.ServiceProvider.GetRequiredService<TorrentUpgradeService>()
                .SearchSeriesAsync(seriesId, deadline.Token, missing: true);
            if (result.Grabbed is { } grabbed)
            {
                logger.LogInformation("Grabbed another release for series {SeriesId} after a stalled torrent (queue row {Row})",
                    seriesId, grabbed);
            }
            else
            {
                logger.LogInformation("No replacement grabbed for series {SeriesId} after a stalled torrent ({Reason})",
                    seriesId, result.Reason ?? (result.ProposalId is null ? "nothing better found" : "proposed"));
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Search after a stalled torrent for series {SeriesId} did not finish", seriesId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Search after a stalled torrent for series {SeriesId} failed", seriesId);
        }
        finally
        {
            _running.TryRemove(seriesId, out _);
        }
    }
}

public static class DownloadFailureReason
{
    public const string SourceRejected = "error.download.sourceRejected";
    public const string SourceError = "error.download.sourceError";
    public const string Network = "error.download.network";
    public const string Disk = "error.download.disk";
    public const string Unexpected = "error.download.unexpected";
    public const string ChallengeNotSolved = "error.download.challengeNotSolved";

    public const string Proxy = "error.download.proxy";

    public const string GhostChapter = "error.download.ghostChapter";

    public const string NeedsPurchase = "error.download.sourceNeedsPurchase";

    private const int MaxDetailLength = 300;

    public static (string Key, string? Detail) Classify(Exception ex)
    {
        switch (ex)
        {
            // First: it is an HttpRequestException, and the network branch below would word it as the
            // site being unreachable when it is the proxy.
            case SourceProxyException proxy:
                return (Proxy, Trim(proxy.Message));
            case Maki.Core.Download.GhostChapterException ghost:
                return (GhostChapter, Trim(ghost.Message));
            case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } http:
                return (SourceRejected, $"HTTP {(int)http.StatusCode!}");
            case HttpRequestException { StatusCode: { } status }:
                return (SourceError, $"HTTP {(int)status}");
            case ChallengeNotSolvedException challenge:
                return (ChallengeNotSolved, challenge.Host);
            case SourceErrorException:
                return (SourceError, Trim(ex.Message));
            case ChapterUnavailableException unavailable:
                return (unavailable.Key, unavailable.Key == ChapterUnavailableException.NotListed ? Trim(ex.Message) : null);
            case HttpRequestException or HttpIOException or SocketException or AuthenticationException:
                return (Network, Trim(Innermost(ex).Message));
            case TimeoutException or TaskCanceledException:
                return (Network, Trim(ex.Message));
            // The headless browser's navigation wraps its own timeout and Chromium's net::ERR_ codes,
            // and its selector waits time out as a PuppeteerException, none of them a TimeoutException.
            case PuppeteerSharp.NavigationException nav
                when nav.InnerException is TimeoutException || nav.Message.StartsWith("net::", StringComparison.Ordinal):
            case PuppeteerSharp.WaitTaskTimeoutException:
                return (Network, Trim(ex.Message));
            case IOException or UnauthorizedAccessException:
                return (Disk, Trim(ex.Message));
            default:
                return (Unexpected, Trim(ex.Message));
        }
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is { } inner)
            ex = inner;

        return ex;
    }

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;

        message = message.Trim();
        return message.Length <= MaxDetailLength ? message : message[..MaxDetailLength] + "...";
    }
}
