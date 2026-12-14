using System.Diagnostics;
using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Io;
using Maki.Core.Reading;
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
    UpscaleCalibration? calibration = null,
    Watermarks.WatermarkPages? watermarks = null) : BackgroundService
{
    /// <summary>
    /// A page as the reader is served it: with any aggregator stamp taken out into a native sRGB raster so
    /// the upscaler never sharpens a watermark and avoids a lossy WebP encode/decode round-trip.
    /// <c>Marks</c> names the watermark state it was read under; the result is cached only under a key naming that state.
    /// </summary>
    private async Task<(byte[]? Page, DecodedPage? Decoded, string Marks)> ReadAsync(ReaderService.PageSlice slice, int absIndex, CancellationToken ct)
    {
        var page = await ReaderPageCache.ReadPageBytesAsync(paths, archives, slice, absIndex, ct);
        if (page is null)
        {
            return (null, null, watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize)?.Suffix ?? string.Empty);
        }

        var (decoded, marks) = await CleanPageNativeAsync(slice, absIndex, page, ct);
        return (page, decoded, marks);
    }

    private async Task<(DecodedPage? Decoded, string Marks)> CleanPageNativeAsync(
        ReaderService.PageSlice slice, int absIndex, byte[] page, CancellationToken ct)
    {
        var marks = watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize);
        if (marks is null)
        {
            return (null, string.Empty);
        }

        if (ImageCodec.TryShape(page) is { } shape &&
            (Math.Max(shape.Width, shape.Height) > PageConversion.MaxEdge ||
             (long)shape.Width * shape.Height > ImageCodec.MaxUpscalePixels))
        {
            return (null, marks.Suffix);
        }

        var native = await watermarks!.CleanToNativeAsync(marks, slice.ChapterFileId, absIndex, page, ct);
        if (native is null)
        {
            return (null, marks.Suffix);
        }

        if (Math.Max(native.Width, native.Height) > PageConversion.MaxEdge ||
            (long)native.Width * native.Height > ImageCodec.MaxUpscalePixels)
        {
            native.Dispose();
            return (new DecodedPage(null, UpscaleReasons.TooLarge), marks.Suffix);
        }

        return (new DecodedPage(native), marks.Suffix);
    }

    private async Task<PendingUpscale> StartWithDecodedAsync(
        byte[] page, string model, UpscaleRun run, DecodedPage? decoded, CancellationToken ct)
    {
        if (decoded is null)
        {
            return await upscaler.StartAsync(page, model, run, ct);
        }

        try
        {
            var started = await upscaler.StartAsync(page, model, run with { Decoded = decoded }, ct);
            if (started.Result is not null)
            {
                decoded.Dispose();
            }

            return started;
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
    }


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

    /// <summary>
    /// A next page whose header says more than this many pixels is not decoded ahead: a tall webtoon slice decodes to
    /// four copies of a large raster, on top of the page whose tiles are running.
    /// </summary>
    internal const long PrefetchMaxSourcePixels = 6_000_000;

    /// <summary>
    /// Maximum compressed page size prefetched as raw zip bytes on CPU engines (4 MiB), overlapping archive
    /// decompression with inference without ever holding decoded rasters or oversized files in RAM.
    /// </summary>
    internal const int PrefetchMaxRawBytes = 4 << 20;

    private readonly Lock _prefetchGate = new();
    private Prefetch? _prefetch;

    /// <summary>Dropped prefetches that have not ended yet. No new one starts until they have, so one runs at most.</summary>
    private Task _prefetchSettling = Task.CompletedTask;

    private CancellationToken _stopping;

    /// <summary>The next page, read and decoded while the GPU runs this one's tiles, or read as bounded raw zip bytes on the CPU.</summary>
    private sealed record Prefetch(UpscaleWorkKey Key, bool Decodes, Task<(byte[] Page, DecodedPage? Decoded, string Marks)?> Work, CancellationTokenSource Stop);

    /// <summary>The key of the page decoded ahead, or null. Tests only.</summary>
    internal UpscaleWorkKey? PrefetchedKey
    {
        get
        {
            lock (_prefetchGate)
            {
                return _prefetch is { Decodes: true } p ? p.Key : null;
            }
        }
    }

    /// <summary>The key of the page prefetched as raw bytes ahead on a CPU engine, or null. Tests only.</summary>
    internal UpscaleWorkKey? PrefetchedRawKey
    {
        get
        {
            lock (_prefetchGate)
            {
                return _prefetch is { Decodes: false } p ? p.Key : null;
            }
        }
    }

    /// <summary>The decode ahead held now, or a completed task. Tests only.</summary>
    internal Task PrefetchWork
    {
        get
        {
            lock (_prefetchGate)
            {
                return _prefetch?.Work ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>Completes once every dropped decode has ended. Tests only.</summary>
    internal Task PrefetchSettled
    {
        get
        {
            lock (_prefetchGate)
            {
                return _prefetchSettling;
            }
        }
    }

    /// <summary>Called with each page the worker starts from a prefetch. Tests only.</summary>
    internal Action<UpscaleWorkKey>? PrefetchUsed { get; set; }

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
        _stopping = stoppingToken;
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
                        await SettlePrefetchAsync();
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
                            if (!ReleaseWorkingMemory() && upscaler is IReleasesWorkingMemory { HoldsWorkingMemory: true })
                            {
                                // Deferred while an out-of-queue benchmark or page held the model; retry after another idle span.
                                _releaseAt = Stopwatch.GetTimestamp() + (long)(WorkingMemoryReleaseAfter.TotalSeconds * Stopwatch.Frequency);
                            }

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
            DropPrefetch();
            await _finishing;
        }
    }

    /// <summary>
    /// Hands back what a burst of pages left behind once the queue drains: pooled worker tile buffers,
    /// tens to hundreds of MB of large-object garbage the GC would otherwise keep committed until the
    /// next page, and the native heap ORT and libvips freed.
    /// </summary>
    private void ReleaseMemory()
    {
        if (upscaler is IReleasesWorkingMemory releases)
        {
            releases.ReleaseTileBuffers();
        }

        NativeHeap.CollectAndTrim();
    }

    /// <summary>
    /// Once the queue has stayed empty for <see cref="WorkingMemoryReleaseAfter"/>: what the upscaler keeps
    /// between pages and can rebuild (OpenVINO's compiled model, about +105 to +157 MB over ONNX Runtime).
    /// Nothing happens when it held nothing or an active benchmark deferred the release.
    /// </summary>
    private bool ReleaseWorkingMemory()
    {
        if (upscaler is IReleasesWorkingMemory releases && releases.ReleaseWorkingMemory())
        {
            NativeHeap.CollectAndTrim();
            return true;
        }

        return false;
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
            DropPrefetch();
            return false;
        }

        var job = queue.TryDequeue(allowBackground: !ShouldYieldBackground());
        if (job is null)
        {
            // Drained, or yielding to something else: the page decoded ahead is not coming next, so it is not held.
            DropPrefetch();
            return false;
        }

        // A page decoded ahead is used only by the job it was decoded for; any other is dropped.
        var prefetched = TakePrefetch(job.Key);

        if (!UpscaleModelId.TryParse(job.Key.Model, out var model) || !options.Models.Contains(model))
        {
            Drop(prefetched);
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
            Drop(prefetched);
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
            Started = start => StartPrefetch(job.Key, decode: start.Gpu),
        };
        var (started, marks) = await StartAsync(job, run, prefetched, ct);
        // Abandoned during its tiles: nothing to finish and nobody to tell, so the next page need not wait for
        // the previous one's encode. Read off the result, not job.Abandoned, which a page past its tiles can see too.
        if (started.Result is { Reason: UpscaleReasons.Abandoned })
        {
            await CompleteAsync(job, UpscaleOutcome.Failed, UpscaleReasons.Abandoned);
            return true;
        }

        await _finishing;
        _finishingKey = job.Key;
        _finishing = Task.Run(() => FinishAsync(job, model, started, marks, ct), CancellationToken.None);
        return true;
    }

    private async Task CompleteAsync(UpscaleJob job, UpscaleOutcome outcome, string? reason)
    {
        var state = outcome switch
        {
            UpscaleOutcome.Ready => "ready",
            // Not for good: the reader shows its fallback and asks for the page again on its next request.
            UpscaleOutcome.Skipped when reason == UpscaleReasons.GpuUnavailable => "unavailable",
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

    /// <summary>
    /// Reads the page and runs its tiles, or takes the page <paramref name="prefetched"/> read and decoded already;
    /// abandoning the job cancels this stage.
    /// </summary>
    private async Task<(PendingUpscale Started, string Marks)> StartAsync(UpscaleJob job, UpscaleRun run, Prefetch? prefetched, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, job.Abandoned);
        try
        {
            // A page that would be skipped whatever it holds is not read; a prefetch made for it is dropped unused.
            if (await upscaler.PrecheckAsync(job.Key.Model, run, linked.Token) is { } skipped)
            {
                Drop(prefetched);
                return (PendingUpscale.Done(skipped), job.Key.Marks);
            }

            if (prefetched is not null && await UsePrefetchAsync(prefetched, linked.Token) is var (bytes, decoded, marks))
            {
                if (decoded is not null)
                {
                    if (marks == job.Key.Marks)
                    {
                        PrefetchUsed?.Invoke(job.Key);
                        return (await StartWithDecodedAsync(bytes, job.Key.Model, run, decoded, linked.Token), marks);
                    }

                    decoded.Dispose();
                }
                else
                {
                    PrefetchUsed?.Invoke(job.Key);
                    var (cleaned, readMarks) = await CleanPageNativeAsync(job.Slice, job.Key.AbsIndex, bytes, linked.Token);
                    return (await StartWithDecodedAsync(bytes, job.Key.Model, run, cleaned, linked.Token), readMarks);
                }
            }

            var (page, cleanedPage, read) = await ReadAsync(job.Slice, job.Key.AbsIndex, linked.Token);
            if (page is null)
            {
                cleanedPage?.Dispose();
                return (PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.Unreadable)), read);
            }

            return (await StartWithDecodedAsync(page, job.Key.Model, run, cleanedPage, linked.Token), read);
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
            return (PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.Abandoned)), string.Empty);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Upscaling page {Page} of chapter file {FileId} with {Model} failed",
                job.Key.AbsIndex, job.Key.ChapterFileId, job.Key.Model);
            return (PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed)), string.Empty);
        }
    }

    /// <summary>
    /// Prefetches the next queued page while this page's tiles run, holding at most one and starting none while
    /// a dropped one is still settling. On the GPU (<paramref name="decode"/> true), reads and decodes up to
    /// <see cref="PrefetchMaxSourcePixels"/>; on CPU engines (<paramref name="decode"/> false), reads only bounded
    /// raw archive bytes (up to <see cref="PrefetchMaxRawBytes"/>) without decoding or watermark cleaning.
    /// </summary>
    private void StartPrefetch(UpscaleWorkKey current, bool decode)
    {
        try
        {
            lock (_prefetchGate)
            {
                if (_prefetch is not null || !_prefetchSettling.IsCompleted || _stopping.IsCancellationRequested)
                {
                    return;
                }

                if (queue.PeekNext(allowBackground: !ShouldYieldBackground()) is not { } next || next.Key == current
                    || cache.TryGet(next.Key) is not null)
                {
                    return;
                }

                var stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                var token = stop.Token;
                _prefetch = new Prefetch(next.Key, decode, Task.Run(async () =>
                {
                    // A page the upscaler would skip unread is not read ahead either.
                    if (await upscaler.PrecheckAsync(next.Key.Model, UpscaleRun.Default, token) is not null)
                    {
                        return ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                    }

                    if (!decode)
                    {
                        var raw = await TryReadBoundedRawPageAsync(next.Slice, next.Key.AbsIndex, PrefetchMaxRawBytes, token);
                        return raw is not null
                            ? (raw, (DecodedPage?)null, string.Empty)
                            : ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                    }

                    var page = await ReaderPageCache.ReadPageBytesAsync(paths, archives, next.Slice, next.Key.AbsIndex, token);
                    if (page is null || !SmallEnoughToDecodeAhead(page))
                    {
                        return ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                    }

                    var (cleaned, marks) = await CleanPageNativeAsync(next.Slice, next.Key.AbsIndex, page, token);
                    if (cleaned is not null)
                    {
                        return (page, cleaned, marks);
                    }

                    return await upscaler.DecodeAsync(page, token) is { } decoded
                        ? (page, decoded, marks)
                        : ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                }, token), stop);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not prefetch the next page ahead");
        }
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of raw page bytes without inflating past the cap or triggering an
    /// uncached PDF render. Returns null when the page is missing, uncached (PDF), or larger than <paramref name="maxBytes"/>.
    /// </summary>
    private async Task<byte[]?> TryReadBoundedRawPageAsync(
        ReaderService.PageSlice slice, int absoluteIndex, int maxBytes, CancellationToken ct)
    {
        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            var cached = Path.Combine(
                paths.ReaderCacheDir,
                slice.ChapterFileId.ToString(),
                $"{slice.ArchiveVersion}-{absoluteIndex}.full.jpg");
            if (!File.Exists(cached))
            {
                return null;
            }

            try
            {
                var info = new FileInfo(cached);
                if (!info.Exists || info.Length > maxBytes)
                {
                    return null;
                }

                await using var file = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await ReadBoundedStreamAsync(file, maxBytes, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        var entry = slice.Pages[absoluteIndex];
        await using var stream = await archives.OpenPageAsync(slice.ArchivePath, entry, ct, forReader: false);
        if (stream is null)
        {
            return null;
        }

        return await ReadBoundedStreamAsync(stream, maxBytes, ct);
    }

    internal static async Task<byte[]?> ReadBoundedStreamAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining > maxBytes)
            {
                return null;
            }
        }

        var initialCapacity = stream.CanSeek
            ? (int)Math.Clamp(stream.Length - stream.Position, 0, maxBytes)
            : 65536;
        using var buffer = new MemoryStream(initialCapacity);
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, 16384), ct);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                total += read;
                if (total > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Whether the page's header says it is at most <see cref="PrefetchMaxSourcePixels"/>; false when it cannot be read.</summary>
    private static bool SmallEnoughToDecodeAhead(byte[] page)
    {
        try
        {
            return ImageCodec.TryShape(page) is { } shape && (long)shape.Width * shape.Height <= PrefetchMaxSourcePixels;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The prefetch, taken off the worker, when it is for <paramref name="key"/>; any other is cancelled and dropped.</summary>
    private Prefetch? TakePrefetch(UpscaleWorkKey key)
    {
        Prefetch? held;
        lock (_prefetchGate)
        {
            held = _prefetch;
            _prefetch = null;
        }

        if (held is null || held.Key == key)
        {
            return held;
        }

        Drop(held);
        return null;
    }

    private void DropPrefetch()
    {
        Prefetch? held;
        lock (_prefetchGate)
        {
            held = _prefetch;
            _prefetch = null;
        }

        if (held is not null)
        {
            Drop(held);
        }
    }

    private void Drop(Prefetch? prefetch)
    {
        if (prefetch is null)
        {
            return;
        }

        prefetch.Stop.Cancel();
        Settle(prefetch, disposeDecoded: true);
    }

    /// <summary>
    /// Keeps the prefetch slot taken until <paramref name="prefetch"/>'s decode has ended: a cancelled decode can still be
    /// inside libvips. Its pixels are freed once the decode ends when the prefetch was dropped or unused.
    /// </summary>
    private void Settle(Prefetch prefetch, bool disposeDecoded)
    {
        var settled = prefetch.Work.ContinueWith(static (task, state) =>
        {
            var (stop, dispose) = ((CancellationTokenSource, bool))state!;
            if (dispose && task.IsCompletedSuccessfully && task.Result is { } completed)
            {
                completed.Decoded?.Dispose();
            }

            stop.Dispose();
        }, (prefetch.Stop, disposeDecoded),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        lock (_prefetchGate)
        {
            _prefetchSettling = _prefetchSettling.IsCompleted ? settled : Task.WhenAll(_prefetchSettling, settled);
        }
    }

    /// <summary>Waits for every dropped decode to end, so the collect after a burst finds their pixels already garbage.</summary>
    private async Task SettlePrefetchAsync()
    {
        Task settling;
        lock (_prefetchGate)
        {
            settling = _prefetchSettling;
        }

        try
        {
            await settling.WaitAsync(TimeSpan.FromSeconds(30), _stopping);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
    }

    /// <summary>The prefetched page and its optional decoded pixels; null when the prefetch failed, and the page is read again.</summary>
    private async Task<(byte[] Page, DecodedPage? Decoded, string Marks)?> UsePrefetchAsync(Prefetch prefetch, CancellationToken ct)
    {
        var handedOver = false;
        try
        {
            var result = await prefetch.Work.WaitAsync(ct);
            handedOver = result is not null;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Decoding page {Page} of chapter file {FileId} ahead failed", prefetch.Key.AbsIndex, prefetch.Key.ChapterFileId);
            return null;
        }
        finally
        {
            if (!prefetch.Work.IsCompleted)
            {
                prefetch.Stop.Cancel();
            }

            Settle(prefetch, disposeDecoded: !handedOver);
        }
    }

    /// <summary>
    /// Colour pass, encode, cache write and the outcome push. Only shutdown cancels it: a page that got
    /// past its tiles is cached even when its reader left. Never throws.
    /// </summary>
    private async Task FinishAsync(UpscaleJob job, UpscaleModelId model, PendingUpscale started, string marks, CancellationToken ct)
    {
        try
        {
            var (outcome, reason) = await FinishPageAsync(job, model, started, marks, ct);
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
        UpscaleJob job, UpscaleModelId model, PendingUpscale started, string marks, CancellationToken ct)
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

        // The page was read under another watermark state than its key names (the switch flipped, or its file
        // was scanned again, after the reader asked): its bytes do not belong under that name.
        if (marks != job.Key.Marks)
        {
            return (UpscaleOutcome.Failed, UpscaleReasons.Abandoned);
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

    /// <summary>Drops idle pooled tile buffers before the drain collection. True when any were freed.</summary>
    bool ReleaseTileBuffers() => false;
}
