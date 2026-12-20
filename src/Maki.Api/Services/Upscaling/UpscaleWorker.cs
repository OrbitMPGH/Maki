namespace Maki.Api.Services.Upscaling;

public sealed class UpscaleWorker(
    UpscaleQueue queue, UpscaleCache cache, IPageUpscaler upscaler, UpscaleModelStore store, ReaderArchiveCache archives,
    AppPaths paths, IAppSettings settings, EventBroadcaster broadcaster, ILogger<UpscaleWorker> logger,
    ArtifactBuildGate? buildGate = null, HeadlessBrowserLauncher? browsers = null, UpscaleCalibration? calibration = null,
    Watermarks.WatermarkPages? watermarks = null) : BackgroundService {
    private async Task<(byte[]? Page, DecodedPage? Decoded, string Marks)> ReadAsync(ReaderService.PageSlice slice, int absIndex, CancellationToken ct) {
        var page = await ReaderPageCache.ReadPageBytesAsync(paths, archives, slice, absIndex, ct);
        if (page is null)
            return (null, null, watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize)?.Suffix ?? string.Empty);
        var (decoded, marks) = await CleanPageNativeAsync(slice, absIndex, page, ct);
        return (page, decoded, marks);
    }

    private async Task<(DecodedPage? Decoded, string Marks)> CleanPageNativeAsync(ReaderService.PageSlice slice, int absIndex, byte[] page, CancellationToken ct) {
        var marks = watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize);
        if (marks is null) return (null, string.Empty);
        if (ImageCodec.TryShape(page) is { } shape &&
            (Math.Max(shape.Width, shape.Height) > PageConversion.MaxEdge ||
             (long)shape.Width * shape.Height > ImageCodec.MaxUpscalePixels))
            return (null, marks.Suffix);
        var native = await watermarks!.CleanToNativeAsync(marks, slice.ChapterFileId, absIndex, page, ct);
        if (native is null) return (null, marks.Suffix);
        if (Math.Max(native.Width, native.Height) > PageConversion.MaxEdge ||
            (long)native.Width * native.Height > ImageCodec.MaxUpscalePixels) {
            native.Dispose();
            return (new DecodedPage(null, UpscaleReasons.TooLarge), marks.Suffix);
        }
        return (new DecodedPage(native), marks.Suffix);
    }

    private async Task<PendingUpscale> StartWithDecodedAsync(byte[] page, string model, UpscaleRun run, DecodedPage? decoded, CancellationToken ct) {
        if (decoded is null) return await upscaler.StartAsync(page, model, run, ct);
        try {
            var started = await upscaler.StartAsync(page, model, run with { Decoded = decoded }, ct);
            if (started.Result is not null) decoded.Dispose();
            return started;
        } catch {
            decoded.Dispose();
            throw;
        }
    }

    private static readonly TimeSpan IdleWait = TimeSpan.FromMinutes(1);
    internal TimeSpan BackgroundYieldWait { get; set; } = TimeSpan.FromSeconds(2);
    internal TimeSpan WorkingMemoryReleaseAfter { get; set; } = TimeSpan.FromSeconds(20);
    private long? _releaseAt;
    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));
    private Task _finishing = Task.CompletedTask;
    private UpscaleWorkKey? _finishingKey;
    internal const long PrefetchMaxSourcePixels = 6_000_000;
    internal const int PrefetchMaxRawBytes = 4 << 20;
    private readonly Lock _prefetchGate = new();
    private Prefetch? _prefetch;
    private Task _prefetchSettling = Task.CompletedTask;
    private CancellationToken _stopping;
    private sealed record Prefetch(UpscaleWorkKey Key, bool Decodes, Task<(byte[] Page, DecodedPage? Decoded, string Marks)?> Work, CancellationTokenSource Stop);
    internal UpscaleWorkKey? PrefetchedKey {
        get {
            lock (_prefetchGate) return _prefetch is { Decodes: true } p ? p.Key : null;
        }
    }

    internal UpscaleWorkKey? PrefetchedRawKey {
        get {
            lock (_prefetchGate) return _prefetch is { Decodes: false } p ? p.Key : null;
        }
    }

    internal Task PrefetchWork {
        get {
            lock (_prefetchGate) return _prefetch?.Work ?? Task.CompletedTask;
        }
    }

    internal Task PrefetchSettled {
        get {
            lock (_prefetchGate) return _prefetchSettling;
        }
    }

    internal Action<UpscaleWorkKey>? PrefetchUsed { get; set; }
    internal Task Finishing => _finishing;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try { await cache.EnsureSeededAsync(); } catch (Exception ex) { logger.LogDebug(ex, "Could not index the upscale cache"); }
        var busy = false;
        _stopping = stoppingToken;
        try {
            while (!stoppingToken.IsCancellationRequested)
                try {
                    if (await RunOnceAsync(stoppingToken)) {
                        busy = true;
                        continue;
                    }
                    if (!_finishing.IsCompleted) {
                        await _finishing;
                        continue;
                    }
                    if (busy) {
                        busy = false;
                        await SettlePrefetchAsync();
                        ReleaseMemory();
                        _releaseAt = upscaler is IReleasesWorkingMemory { HoldsWorkingMemory: true }
                            ? Stopwatch.GetTimestamp() + (long)(WorkingMemoryReleaseAfter.TotalSeconds * Stopwatch.Frequency)
                            : null;
                    }
                    var wait = IdleWait;
                    if (_releaseAt is { } due) {
                        var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                        if (left <= TimeSpan.Zero) {
                            _releaseAt = null;
                            if (!ReleaseWorkingMemory() && upscaler is IReleasesWorkingMemory { HoldsWorkingMemory: true }) {
                                // Deferred while an out-of-queue benchmark or page held the model; retry after another idle span.
                                _releaseAt = Stopwatch.GetTimestamp() + (long)(WorkingMemoryReleaseAfter.TotalSeconds * Stopwatch.Frequency);
                            }
                            continue;
                        }
                        wait = left < wait ? left : wait;
                    }
                    if (queue.HasBackground) {
                        if (!ShouldYieldBackground()) continue;
                        await queue.WaitAsync(BackgroundYieldWait < wait ? BackgroundYieldWait : wait, stoppingToken);
                    } else await queue.WaitAsync(wait, stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; } catch (Exception ex) {
                    logger.LogError(ex, "Upscale worker loop failed");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
        } finally {
            DropPrefetch();
            await _finishing;
        }
    }

    private void ReleaseMemory() {
        if (upscaler is IReleasesWorkingMemory releases) releases.ReleaseTileBuffers();
        NativeHeap.CollectAndTrim();
    }

    private bool ReleaseWorkingMemory() {
        if (upscaler is IReleasesWorkingMemory releases && releases.ReleaseWorkingMemory()) {
            NativeHeap.CollectAndTrim();
            return true;
        }
        return false;
    }

    internal bool ShouldYieldBackground() =>
        buildGate is { IsIdle: false } || calibration is { HoldsBackground: true } ||
        (browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0);
    internal async Task<bool> RunOnceAsync(CancellationToken ct) {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled) {
            queue.Clear();
            DropPrefetch();
            return false;
        }
        var job = queue.TryDequeue(allowBackground: !ShouldYieldBackground());
        if (job is null) {
            // Drained, or yielding to something else: the page decoded ahead is not coming next, so it is not held.
            DropPrefetch();
            return false;
        }
        // A page decoded ahead is used only by the job it was decoded for; any other is dropped.
        var prefetched = TakePrefetch(job.Key);
        if (!UpscaleModelId.TryParse(job.Key.Model, out var model) || !options.Models.Contains(model)) {
            Drop(prefetched);
            await CompleteAsync(job, UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable);
            return true;
        }
        // An abandoned run of the same page can finish and cache it after this job was queued.
        if (_finishingKey == job.Key) await _finishing;
        if (cache.TryGet(job.Key) is not null) {
            Drop(prefetched);
            await CompleteAsync(job, UpscaleOutcome.Ready, null);
            return true;
        }
        var waiters = queue.WaitersOf(job);
        await TellAsync(waiters, job.Key.Model, "working");
        // A prepare-ahead page nobody waits for runs on half the workers, so a reader beside it keeps its speed.
        var run = new UpscaleRun {
            Narrow = job.Background && waiters.Count == 0,
            Widen = job.Widen,
            JpegXl = () => queue.DecodesJpegXl(job),
            Started = start => StartPrefetch(job.Key, decode: start.Gpu),
        };
        var (started, marks) = await StartAsync(job, run, prefetched, ct);
        // Abandoned during its tiles: nothing to finish and nobody to tell, so the next page need not wait for
        // the previous one's encode. Read off the result, not job.Abandoned, which a page past its tiles can see too.
        if (started.Result is { Reason: UpscaleReasons.Abandoned }) {
            await CompleteAsync(job, UpscaleOutcome.Failed, UpscaleReasons.Abandoned);
            return true;
        }
        await _finishing;
        _finishingKey = job.Key;
        _finishing = Task.Run(() => FinishAsync(job, model, started, marks, ct), CancellationToken.None);
        return true;
    }

    private async Task CompleteAsync(UpscaleJob job, UpscaleOutcome outcome, string? reason) {
        var state = outcome switch {
            UpscaleOutcome.Ready => "ready",
            UpscaleOutcome.Skipped => "skipped",
            _ => "failed"
        };
        await TellAsync(queue.Complete(job, outcome, reason), job.Key.Model, state);
    }

    private async Task TellAsync(IEnumerable<KeyValuePair<int, UpscaleTarget>> waiters, string model, string state) {
        foreach (var (userId, target) in waiters)
            try { await broadcaster.PageEnhanced(userId, target.ChapterId, target.Page, model, state); } catch (Exception ex) { logger.LogDebug(ex, "Could not tell user {UserId} about an upscaled page", userId); }
    }

    private async Task<(PendingUpscale Started, string Marks)> StartAsync(UpscaleJob job, UpscaleRun run, Prefetch? prefetched, CancellationToken ct) {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, job.Abandoned);
        try {
            if (prefetched is not null && await UsePrefetchAsync(prefetched, linked.Token) is var (bytes, decoded, marks))
                if (decoded is not null) {
                    if (marks == job.Key.Marks) {
                        PrefetchUsed?.Invoke(job.Key);
                        return (await StartWithDecodedAsync(bytes, job.Key.Model, run, decoded, linked.Token), marks);
                    }
                    decoded.Dispose();
                } else {
                    PrefetchUsed?.Invoke(job.Key);
                    var (cleaned, readMarks) = await CleanPageNativeAsync(job.Slice, job.Key.AbsIndex, bytes, linked.Token);
                    return (await StartWithDecodedAsync(bytes, job.Key.Model, run, cleaned, linked.Token), readMarks);
                }
            var (page, cleanedPage, read) = await ReadAsync(job.Slice, job.Key.AbsIndex, linked.Token);
            if (page is null) {
                cleanedPage?.Dispose();
                return (PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.Unreadable)), read);
            }
            return (await StartWithDecodedAsync(page, job.Key.Model, run, cleanedPage, linked.Token), read);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            queue.Complete(job, UpscaleOutcome.Failed, null);
            throw;
        } catch (OperationCanceledException) when (job.Abandoned.IsCancellationRequested) {
            logger.LogDebug("Stopped upscaling page {Page} of chapter file {FileId}: its reader moved on",
                job.Key.AbsIndex, job.Key.ChapterFileId);
            return (PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.Abandoned)), string.Empty);
        } catch (Exception ex) {
            logger.LogWarning(ex, "Upscaling page {Page} of chapter file {FileId} with {Model} failed",
                job.Key.AbsIndex, job.Key.ChapterFileId, job.Key.Model);
            return (PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed)), string.Empty);
        }
    }

    private void StartPrefetch(UpscaleWorkKey current, bool decode) {
        try {
            lock (_prefetchGate) {
                if (_prefetch is not null || !_prefetchSettling.IsCompleted || _stopping.IsCancellationRequested) return;
                if (queue.PeekNext(allowBackground: !ShouldYieldBackground()) is not { } next || next.Key == current
                    || cache.TryGet(next.Key) is not null)
                    return;
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                var token = stop.Token;
                _prefetch = new Prefetch(next.Key, decode, Task.Run(async () => {
                    if (!decode) {
                        var raw = await TryReadBoundedRawPageAsync(next.Slice, next.Key.AbsIndex, PrefetchMaxRawBytes, token);
                        return raw is not null
                            ? (raw, (DecodedPage?)null, string.Empty)
                            : ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                    }
                    var page = await ReaderPageCache.ReadPageBytesAsync(paths, archives, next.Slice, next.Key.AbsIndex, token);
                    if (page is null || !SmallEnoughToDecodeAhead(page))
                        return ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                    var (cleaned, marks) = await CleanPageNativeAsync(next.Slice, next.Key.AbsIndex, page, token);
                    if (cleaned is not null) return (page, cleaned, marks);
                    return await upscaler.DecodeAsync(page, token) is { } decoded
                        ? (page, decoded, marks)
                        : ((byte[] Page, DecodedPage? Decoded, string Marks)?)null;
                }, token), stop);
            }
        } catch (Exception ex) { logger.LogDebug(ex, "Could not prefetch the next page ahead"); }
    }

    private async Task<byte[]?> TryReadBoundedRawPageAsync(ReaderService.PageSlice slice, int absoluteIndex, int maxBytes, CancellationToken ct) {
        if (ComicFile.IsPdf(slice.ArchivePath)) {
            var cached = Path.Combine(paths.ReaderCacheDir, slice.ChapterFileId.ToString(), $"{slice.ArchiveVersion}-{absoluteIndex}.full.jpg");
            if (!File.Exists(cached)) return null;
            try {
                var info = new FileInfo(cached);
                if (!info.Exists || info.Length > maxBytes) return null;
                await using var file = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await ReadBoundedStreamAsync(file, maxBytes, ct);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        var entry = slice.Pages[absoluteIndex];
        await using var stream = await archives.OpenPageAsync(slice.ArchivePath, entry, ct, forReader: false);
        if (stream is null) return null;
        return await ReadBoundedStreamAsync(stream, maxBytes, ct);
    }

    internal static async Task<byte[]?> ReadBoundedStreamAsync(Stream stream, int maxBytes, CancellationToken ct) {
        if (stream.CanSeek) {
            var remaining = stream.Length - stream.Position;
            if (remaining > maxBytes) return null;
        }
        var initialCapacity = stream.CanSeek ? (int)Math.Clamp(stream.Length - stream.Position, 0, maxBytes) : 65536;
        using var buffer = new MemoryStream(initialCapacity);
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        try {
            var total = 0;
            while (true) {
                var read = await stream.ReadAsync(chunk.AsMemory(0, 16384), ct);
                if (read == 0) return buffer.ToArray();
                total += read;
                if (total > maxBytes) return null;
                buffer.Write(chunk, 0, read);
            }
        } finally { System.Buffers.ArrayPool<byte>.Shared.Return(chunk); }
    }

    private static bool SmallEnoughToDecodeAhead(byte[] page) {
        try { return ImageCodec.TryShape(page) is { } shape && (long)shape.Width * shape.Height <= PrefetchMaxSourcePixels; } catch (Exception) { return false; }
    }

    private Prefetch? TakePrefetch(UpscaleWorkKey key) {
        Prefetch? held;
        lock (_prefetchGate) {
            held = _prefetch;
            _prefetch = null;
        }
        if (held is null || held.Key == key) return held;
        Drop(held);
        return null;
    }

    private void DropPrefetch() {
        Prefetch? held;
        lock (_prefetchGate) {
            held = _prefetch;
            _prefetch = null;
        }
        if (held is not null) Drop(held);
    }

    private void Drop(Prefetch? prefetch) {
        if (prefetch is null) return;
        prefetch.Stop.Cancel();
        Settle(prefetch, disposeDecoded: true);
    }

    private void Settle(Prefetch prefetch, bool disposeDecoded) {
        var settled = prefetch.Work.ContinueWith(static (task, state) => {
            var (stop, dispose) = ((CancellationTokenSource, bool))state!;
            if (dispose && task.IsCompletedSuccessfully && task.Result is { } completed) completed.Decoded?.Dispose();
            stop.Dispose();
        }, (prefetch.Stop, disposeDecoded),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        lock (_prefetchGate)
            _prefetchSettling = _prefetchSettling.IsCompleted ? settled : Task.WhenAll(_prefetchSettling, settled);
    }

    private async Task SettlePrefetchAsync() {
        Task settling;
        lock (_prefetchGate) settling = _prefetchSettling;
        try { await settling.WaitAsync(TimeSpan.FromSeconds(30), _stopping); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
    }

    private async Task<(byte[] Page, DecodedPage? Decoded, string Marks)?> UsePrefetchAsync(Prefetch prefetch, CancellationToken ct) {
        var handedOver = false;
        try {
            var result = await prefetch.Work.WaitAsync(ct);
            handedOver = result is not null;
            return result;
        } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogDebug(ex, "Decoding page {Page} of chapter file {FileId} ahead failed", prefetch.Key.AbsIndex, prefetch.Key.ChapterFileId);
            return null;
        } finally {
            if (!prefetch.Work.IsCompleted) prefetch.Stop.Cancel();
            Settle(prefetch, disposeDecoded: !handedOver);
        }
    }

    private async Task FinishAsync(UpscaleJob job, UpscaleModelId model, PendingUpscale started, string marks, CancellationToken ct) {
        try {
            var (outcome, reason) = await FinishPageAsync(job, model, started, marks, ct);
            await CompleteAsync(job, outcome, reason);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { queue.Complete(job, UpscaleOutcome.Failed, null); } catch (Exception ex) {
            logger.LogError(ex, "Finishing page {Page} of chapter file {FileId} failed", job.Key.AbsIndex, job.Key.ChapterFileId);
            queue.Complete(job, UpscaleOutcome.Failed, UpscaleReasons.EncodeFailed);
        }
    }

    private async Task<(UpscaleOutcome Outcome, string? Reason)> FinishPageAsync(UpscaleJob job, UpscaleModelId model, PendingUpscale started, string marks, CancellationToken ct) {
        UpscaleResult result;
        try { result = await started.FinishAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Encoding page {Page} of chapter file {FileId} with {Model} failed",
                job.Key.AbsIndex, job.Key.ChapterFileId, job.Key.Model);
            return (UpscaleOutcome.Failed, UpscaleReasons.EncodeFailed);
        }
        if (result is not { Outcome: UpscaleOutcome.Ready, Bytes: { } bytes, Extension: { } extension })
            return (result.Outcome == UpscaleOutcome.Ready ? UpscaleOutcome.Failed : result.Outcome, result.Reason);
        if (!store.IsReady(model)) return (UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable);
        // The page was read under another watermark state than its key names (the switch flipped, or its file
        // was scanned again, after the reader asked): its bytes do not belong under that name.
        if (marks != job.Key.Marks) return (UpscaleOutcome.Failed, UpscaleReasons.Abandoned);
        try { await cache.WriteAsync(job.Key, bytes, extension, ct); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogInformation(ex, "Could not cache upscaled page {Page} of chapter file {FileId}", job.Key.AbsIndex, job.Key.ChapterFileId);
            return (UpscaleOutcome.Failed, UpscaleReasons.CacheWriteFailed);
        }
        return (UpscaleOutcome.Ready, null);
    }
}

internal interface IReleasesWorkingMemory {
    bool HoldsWorkingMemory { get; }
    bool ReleaseWorkingMemory();
    bool ReleaseTileBuffers() => false;
}
