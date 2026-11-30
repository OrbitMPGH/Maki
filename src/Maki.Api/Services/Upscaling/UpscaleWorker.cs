using System.Diagnostics;
using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Maki.Core.Io;
using Maki.Sources.Common;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The one consumer of <see cref="UpscaleQueue"/>. Idles while the server tier is off, and drops
/// whatever was pending when it finds it off. A page that fails is reported as failed and the loop
/// carries on. A page for a model the admin turned off or deleted fails without being cached.
///
/// <para>
/// A page runs in two stages: decode and tiles, then colour pass, encode, cache write and the outcome
/// push. The finish runs in the background while the next page's tiles run, one page at a time: the
/// next page's finish waits for it. A page abandoned during its tiles stops; one abandoned while
/// finishing is still finished and cached.
/// </para>
/// </summary>
public sealed class UpscaleWorker(
    UpscaleQueue queue,
    UpscaleCache cache,
    IPageUpscaler upscaler,
    UpscaleModelStore store,
    ReaderArchiveCache archives,
    AppPaths paths,
    IAppSettings settings,
    EventBroadcaster broadcaster,
    ILogger<UpscaleWorker> logger,
    ArtifactBuildGate? buildGate = null,
    HeadlessBrowserLauncher? browsers = null,
    UpscaleCalibration? calibration = null) : BackgroundService
{
    private static readonly TimeSpan IdleWait = TimeSpan.FromMinutes(1);

    internal TimeSpan BackgroundYieldWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the queue stays empty after a burst before the upscaler frees its working memory. It empties
    /// every time a reader's window is done, every few seconds while someone reads, and freeing on each drain
    /// would put a compile on most page turns.
    /// </summary>
    internal TimeSpan WorkingMemoryReleaseAfter { get; set; } = TimeSpan.FromSeconds(20);

    private long? _releaseAt;

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(
            Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));

    private Task _finishing = Task.CompletedTask;
    private UpscaleWorkKey? _finishingKey;

    /// <summary>The page finishing in the background, or a completed task. Never faults.</summary>
    internal Task Finishing => _finishing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await cache.EnsureSeededAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not index the upscale cache");
        }

        var busy = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await RunOnceAsync(stoppingToken))
                    {
                        busy = true;
                        continue;
                    }

                    if (!_finishing.IsCompleted)
                    {
                        await _finishing;
                        continue;
                    }

                    if (busy)
                    {
                        busy = false;
                        ReleaseMemory();
                        _releaseAt = upscaler is IReleasesWorkingMemory { HoldsWorkingMemory: true }
                            ? Stopwatch.GetTimestamp() + (long)(WorkingMemoryReleaseAfter.TotalSeconds * Stopwatch.Frequency)
                            : null;
                    }

                    var wait = IdleWait;
                    if (_releaseAt is { } due)
                    {
                        var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                        if (left <= TimeSpan.Zero)
                        {
                            _releaseAt = null;
                            ReleaseWorkingMemory();
                            continue;
                        }

                        wait = left < wait ? left : wait;
                    }

                    if (queue.HasBackground)
                    {
                        if (!ShouldYieldBackground())
                        {
                            continue;
                        }

                        await queue.WaitAsync(BackgroundYieldWait < wait ? BackgroundYieldWait : wait, stoppingToken);
                    }
                    else
                    {
                        await queue.WaitAsync(wait, stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Upscale worker loop failed");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            await _finishing;
        }
    }

    /// <summary>
    /// Hands back what a burst of pages left behind once the queue drains: tens to hundreds of MB of
    /// large-object garbage the GC would otherwise keep committed until the next page, and the native
    /// heap ORT and libvips freed.
    /// </summary>
    private static void ReleaseMemory()
    {
        NativeHeap.CollectAndTrim();
    }

    /// <summary>
    /// Once the queue has stayed empty for <see cref="WorkingMemoryReleaseAfter"/>: what the upscaler keeps
    /// between pages and can rebuild (OpenVINO's compiled model, about +105 to +157 MB over ONNX Runtime).
    /// Nothing happens when it held nothing.
    /// </summary>
    private void ReleaseWorkingMemory()
    {
        if (upscaler is IReleasesWorkingMemory releases && releases.ReleaseWorkingMemory())
        {
            NativeHeap.CollectAndTrim();
        }
    }

    /// <summary>
    /// Prepare-ahead yields while an artifact build or headless browser is active so background
    /// upscaling never stacks on top of them, and while the upscale engines are being measured, which it would
    /// skew. Page conversion yields to prepare-ahead instead, so a long conversion pass never starves whoever is
    /// reading. Foreground reader requests never yield.
    /// </summary>
    internal bool ShouldYieldBackground() =>
        buildGate is { IsIdle: false } ||
        calibration is { HoldsBackground: true } ||
        (browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0);

    /// <summary>
    /// Runs the next job's tiles, waits for the previous page's finish, then starts this one's in the
    /// background (<see cref="Finishing"/>). False when there was nothing to run.
    /// </summary>
    internal async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
        {
            queue.Clear();
            return false;
        }

        var job = queue.TryDequeue(allowBackground: !ShouldYieldBackground());
        if (job is null)
        {
            return false;
        }

        if (!UpscaleModelId.TryParse(job.Key.Model, out var model) || !options.Models.Contains(model))
        {
            await CompleteAsync(job, UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable);
            return true;
        }

        // An abandoned run of the same page can finish and cache it after this job was queued.
        if (_finishingKey == job.Key)
        {
            await _finishing;
        }

        if (cache.TryGet(job.Key) is not null)
        {
            await CompleteAsync(job, UpscaleOutcome.Ready, null);
            return true;
        }

        var waiters = queue.WaitersOf(job);
        await TellAsync(waiters, job.Key.Model, "working");
        // A prepare-ahead page nobody waits for runs on half the workers, so a reader beside it keeps its speed.
        var run = new UpscaleRun
        {
            Narrow = job.Background && waiters.Count == 0,
            Widen = job.Widen,
            JpegXl = () => queue.DecodesJpegXl(job),
        };
        var started = await StartAsync(job, run, ct);
        // Abandoned during its tiles: nothing to finish and nobody to tell, so the next page need not wait for
        // the previous one's encode. Read off the result, not job.Abandoned, which a page past its tiles can see too.
        if (started.Result is { Reason: UpscaleReasons.Abandoned })
        {
            await CompleteAsync(job, UpscaleOutcome.Failed, UpscaleReasons.Abandoned);
            return true;
        }

        await _finishing;
        _finishingKey = job.Key;
        _finishing = Task.Run(() => FinishAsync(job, model, started, ct), CancellationToken.None);
        return true;
    }

    private async Task CompleteAsync(UpscaleJob job, UpscaleOutcome outcome, string? reason)
    {
        var state = outcome switch
        {
            UpscaleOutcome.Ready => "ready",
            UpscaleOutcome.Skipped => "skipped",
            _ => "failed"
        };
        await TellAsync(queue.Complete(job, outcome, reason), job.Key.Model, state);
    }

    private async Task TellAsync(IEnumerable<KeyValuePair<int, UpscaleTarget>> waiters, string model, string state)
    {
        foreach (var (userId, target) in waiters)
        {
            try
            {
                await broadcaster.PageEnhanced(userId, target.ChapterId, target.Page, model, state);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not tell user {UserId} about an upscaled page", userId);
            }
        }
    }

    /// <summary>Reads the page and runs its tiles; abandoning the job cancels this stage.</summary>
    private async Task<PendingUpscale> StartAsync(UpscaleJob job, UpscaleRun run, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, job.Abandoned);
        try
        {
            var page = await ReaderPageCache.ReadPageBytesAsync(paths, archives, job.Slice, job.Key.AbsIndex, linked.Token);
            if (page is null)
            {
                return PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.Unreadable));
            }

            return await upscaler.StartAsync(page, job.Key.Model, run, linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            queue.Complete(job, UpscaleOutcome.Failed, null);
            throw;
        }
        catch (OperationCanceledException) when (job.Abandoned.IsCancellationRequested)
        {
            logger.LogDebug("Stopped upscaling page {Page} of chapter file {FileId}: its reader moved on",
                job.Key.AbsIndex, job.Key.ChapterFileId);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.Abandoned));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Upscaling page {Page} of chapter file {FileId} with {Model} failed",
                job.Key.AbsIndex, job.Key.ChapterFileId, job.Key.Model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }
    }

    /// <summary>
    /// Colour pass, encode, cache write and the outcome push. Only shutdown cancels it: a page that got
    /// past its tiles is cached even when its reader left. Never throws.
    /// </summary>
    private async Task FinishAsync(UpscaleJob job, UpscaleModelId model, PendingUpscale started, CancellationToken ct)
    {
        try
        {
            var (outcome, reason) = await FinishPageAsync(job, model, started, ct);
            await CompleteAsync(job, outcome, reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            queue.Complete(job, UpscaleOutcome.Failed, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Finishing page {Page} of chapter file {FileId} failed", job.Key.AbsIndex, job.Key.ChapterFileId);
            queue.Complete(job, UpscaleOutcome.Failed, UpscaleReasons.EncodeFailed);
        }
    }

    private async Task<(UpscaleOutcome Outcome, string? Reason)> FinishPageAsync(
        UpscaleJob job, UpscaleModelId model, PendingUpscale started, CancellationToken ct)
    {
        UpscaleResult result;
        try
        {
            result = await started.FinishAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Encoding page {Page} of chapter file {FileId} with {Model} failed",
                job.Key.AbsIndex, job.Key.ChapterFileId, job.Key.Model);
            return (UpscaleOutcome.Failed, UpscaleReasons.EncodeFailed);
        }

        if (result is not { Outcome: UpscaleOutcome.Ready, Bytes: { } bytes, Extension: { } extension })
        {
            return (result.Outcome == UpscaleOutcome.Ready ? UpscaleOutcome.Failed : result.Outcome, result.Reason);
        }

        if (!store.IsReady(model))
        {
            return (UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable);
        }

        try
        {
            await cache.WriteAsync(job.Key, bytes, extension, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(ex, "Could not cache upscaled page {Page} of chapter file {FileId}",
                job.Key.AbsIndex, job.Key.ChapterFileId);
            return (UpscaleOutcome.Failed, UpscaleReasons.CacheWriteFailed);
        }

        return (UpscaleOutcome.Ready, null);
    }
}

/// <summary>An upscaler that holds memory between pages it can free and rebuild, for <see cref="UpscaleWorker"/>.</summary>
internal interface IReleasesWorkingMemory
{
    /// <summary>Whether anything is held that <see cref="ReleaseWorkingMemory"/> could free. Only then is a release scheduled.</summary>
    bool HoldsWorkingMemory { get; }

    /// <summary>True when anything was freed.</summary>
    bool ReleaseWorkingMemory();
}
