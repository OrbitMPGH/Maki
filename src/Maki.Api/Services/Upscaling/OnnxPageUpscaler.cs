using System.Runtime.ExceptionServices;

namespace Maki.Api.Services.Upscaling;

public sealed class OnnxPageUpscaler(
    UpscaleModelCatalog catalog, UpscaleModelStore store, IAppSettings settings, ILogger<OnnxPageUpscaler> logger,
    UpscaleEngines? engines = null) : IPageUpscaler, IReleasesWorkingMemory, IDisposable {
    internal const long WorkerBudgetBytes = 240L << 20;
    internal const long HeavyOnnxWorkerBudgetBytes = 48L << 20;
    internal const int MaxHeavyIntraOpThreads = 8;
    internal const int MakiOverlapWorkers = 4;
    internal const int MaxMakiOverlapWorkers = 10;
    internal static int MakiOverlapLimit(int threads) =>
        Math.Clamp((threads * 2 + 1) / 3, MakiOverlapWorkers, MaxMakiOverlapWorkers);
    private static int WorkerBytesPerPixel(UpscaleModelInfo info, bool openVino) =>
        info.Id == UpscaleModelId.Maki2x ? openVino ? 960 : 870 : 1600;
    internal const string ContextCropKey = "maki.context_crop";
    internal const long GpuHostBudgetBytes = 40L << 20;
    private readonly object _gate = new();
    private readonly Lock _hooks = new();
    private readonly Dictionary<(UpscaleModelId Id, UpscaleEngineKind Kind), LoadedModel> _sessions = [];
    private readonly SemaphoreSlim _encoderSlot = new(1);
    private readonly SemaphoreSlim _heavyEncodeGate = new(1, 1);
    private readonly HeavyEncodeTracker _heavyTracker = new();
    private readonly TileWorkerPool _workerPool = new();
    internal HeavyEncodeTracker HeavyTracker => _heavyTracker;
    internal Action<int>? TileCompleted { get; set; }
    internal Action<int>? TileSkipped { get; set; }
    internal Action<int>? WorkerStarted { get; set; }
    internal Action<StreamedJpegXlPage>? StreamStarted { get; set; }
    internal Action<StreamedVipsPage>? VipsStreamStarted { get; set; }
    internal const int BackgroundMemoryMegabytes = 192;
    internal Func<int, CancellationToken, Task<IDisposable>> HoldGate { get; set; } = ImageWorkGate.HoldAsync;
    internal Func<int, CancellationToken, Task<IDisposable>> AcquireBackgroundMemory { get; set; } = ImageWorkGate.AcquireBackgroundMemoryAsync;
    internal Func<UpscaleModelInfo, EngineChoice>? ChooseEngine { get; set; }
    internal Func<UpscaleModelInfo, EngineChoice, string, TileModel>? LoadEngine { get; set; }
    internal Func<UpscaleModelInfo, string>? ModelPathOf { get; set; }
    internal bool SkipSnappedTiles { get; set; } = true;
    public Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) =>
        UpscaleModelId.TryParse(modelId, out var id)
            ? UpscaleAsync(page, id, ct)
            : Task.FromResult(UpscaleResult.Failed(UpscaleReasons.UnknownModel));
    public Task<UpscaleResult> UpscaleAsync(byte[] page, UpscaleModelId model, CancellationToken ct) =>
        UpscaleAsync(page, model, UpscaleRun.Default, ct);
    public async Task<UpscaleResult> UpscaleAsync(byte[] page, UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        // The Settings speed test runs both stages back to back; no calibration may start beside either.
        using var foreground = run.Quiet ? null : engines?.ForegroundPage();
        return await (await StartAsync(page, model, run, ct)).FinishAsync(ct);
    }

    private const int PrepareRounds = 5;
    internal async Task<EngineChoice> PrepareAsync(UpscaleModelId model, int width, int height, CancellationToken ct, string? device = null, bool quiet = false) {
        if (!catalog.TryGet(model, out var info) || !store.IsReady(model)) return EngineChoice.OnnxRuntime;
        using var foreground = quiet ? null : engines?.ForegroundPage();
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (device is not null) options = options with { Device = device };
        var page = new GpuPage(options, width, height);
        EngineChoice Pick() {
            var picked = ChooseEngine?.Invoke(info) ?? engines?.Choose(info, options.Threads, options.CpuEngine, page) ?? EngineChoice.OnnxRuntime;
            return picked.Kind == UpscaleEngineKind.OnnxCpu && ChooseEngine is null
                ? TuneOnnxCpuChoice(picked, info, options.Threads)
                : picked;
        }
        var choice = Pick();
        for (var round = 0; round < PrepareRounds && choice.Kind != UpscaleEngineKind.OpenVinoGpu && engines is not null; round++) {
            var probing = engines.GpuProbing;
            if (probing.IsCompleted) break;
            await probing.WaitAsync(ct);
            choice = Pick();
        }
        await Task.Run(() => Warm(info, choice, width, height, options.Threads, ct), ct);
        return choice;
    }

    private void Warm(UpscaleModelInfo info, EngineChoice choice, int width, int height, int threads, CancellationToken ct) {
        var tripwire = engines?.Arm(info, choice) ?? UpscaleEngines.Tripwire.None;
        if (tripwire == UpscaleEngines.Tripwire.Unsaved) return;
        try {
            LoadedModel loaded;
            try { loaded = Acquire(info, choice); } catch (ModelLoadException) { return; }
            try {
                var tile = UpscaleTiling.Plan(width, height, multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4,
                    tile: choice.TileSize, square: choice.SquareContext)[0];
                using var prepared = loaded.Model.Prepare(tile.ContextWidth, tile.ContextHeight, info.ModelScale, Math.Max(1, Math.Min(threads, 2)), ct);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogDebug(ex, "Could not ready {Model} on {Engine} before the speed test", info.Id, choice.Kind);
            } finally { Release(loaded); }
        } finally { if (tripwire == UpscaleEngines.Tripwire.Armed) engines!.Disarm(info, choice, inferred: false); }
    }

    public Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) =>
        UpscaleModelId.TryParse(modelId, out var id)
            ? StartAsync(page, id, run, ct)
            : Task.FromResult(PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.UnknownModel)));
    public Task<PendingUpscale> StartAsync(byte[] page, UpscaleModelId model, CancellationToken ct) =>
        StartAsync(page, model, UpscaleRun.Default, ct);
    public async Task<PendingUpscale> StartAsync(byte[] page, UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        var owned = run.Decoded?.NativeSource;
        try {
            ct.ThrowIfCancellationRequested();
            if (!catalog.TryGet(model, out var info))
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.UnknownModel));
            if (!store.IsReady(model)) return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            // A page someone waits for: a calibration running now stops, and none starts while this one runs.
            using var foreground = run.Narrow || run.Quiet ? null : engines?.ForegroundPage();
            using var backgroundMemory = run.Narrow ? await AcquireBackgroundMemory(BackgroundMemoryMegabytes, ct) : null;

            var decoded = run.Decoded ?? await Decode(page, ct);
            UpscaleSource source;
            if (decoded.NativeSource is { } native) {
                source = native;
                owned = native;
            } else if (decoded.Source is { } managed) source = managed;
            else {
                logger.LogDebug("Skipped upscaling a page with {Model}: {Reason}", model, decoded.SkipReason);
                return PendingUpscale.Done(UpscaleResult.Skipped(decoded.SkipReason ?? UpscaleReasons.Unreadable));
            }
            var grey = source.Bands == 1 || UpscalePixels.IsGreyscale(source.Pixels);
            var luma = source.Bands == 1 || (grey && UpscalePixels.IsExactGrey(source.Pixels));
            var options = await UpscaleOptions.LoadAsync(settings, ct);
            if (run.Device is { } device) options = options with { Device = device };
            var threads = options.Threads;
            var outWidth = source.Width * info.OutputScale;
            var outHeight = source.Height * info.OutputScale;
            var wantsJpegXl = !grey && options.JpegXl && ImageCodec.FitsJpegXl(outWidth, outHeight);
            if (wantsJpegXl) {
                if (run.JpegXl?.Invoke() ?? true) {
                    var pending = await StartStreamedAsync(source, owned, info, threads, options, model, run, ct);
                    owned = null;
                    return pending;
                }
                // A colour page that fits JPEG XL but whose waiting readers said no stays whole so run.JpegXl is checked again at encode.
                var wholeJxl = await StartWholeAsync(source, owned, info, grey, luma, threads, options, options.JpegXl, model, run, gpu: true, ct);
                owned = null;
                return wholeJxl;
            }
            // Stream non-JXL pages whenever tile halving stays out of libvips (2x direct and 4x -> 2x SIMD Lanczos3).
            if (VipsStream.IsAvailable && CanStreamVips(info)) {
                var streamed = await StartStreamedVipsAsync(source, owned, info, grey, luma, threads, options, model, run, ct);
                owned = null;
                return streamed;
            }
            var whole = await StartWholeAsync(source, owned, info, grey, luma, threads, options, options.JpegXl, model, run, gpu: true, ct);
            owned = null;
            return whole;
        } finally { owned?.Dispose(); }
    }

    private static bool CanStreamVips(UpscaleModelInfo info) =>
        info.ModelScale == info.OutputScale || info.ModelScale == info.OutputScale * 2;
    public async Task<DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) => await Decode(page, ct);
    private static async Task<DecodedPage> Decode(byte[] page, CancellationToken ct) {
        var (source, skip) = await ImageWorkGate.RunAsync(() => Task.FromResult(ImageCodec.DecodeForUpscaleNative(page, preserveGrey: true)), ImageWorkGate.Weigh(page), ct);
        return source is not null ? new DecodedPage(source) : new DecodedPage(null, skip);
    }

    internal static int EncodeThreads(EngineChoice choice, int threads, bool deferred = false) =>
        choice.Kind == UpscaleEngineKind.OpenVinoGpu || deferred ? Math.Clamp(threads, 1, MaxGpuEncodeThreads) : 1;
    internal const int MaxGpuEncodeThreads = 6;
    private static void Started(UpscaleRun run, EngineChoice choice, UpscaleSource source, Action<EngineChoice>? chosen) {
        chosen?.Invoke(choice);
        run.Started?.Invoke(new UpscaleStarted(choice.Kind.ToString(), choice.Kind == UpscaleEngineKind.OpenVinoGpu, (long)source.Width * source.Height));
    }

    private static int EffectiveThreads(int threads, UpscaleRun run) =>
        run.NarrowNow ? UpscaleRun.NarrowWorkers(threads) : threads;
    private async Task<PendingUpscale> StartWholeAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options, bool jpegXl, UpscaleModelId model,
        UpscaleRun run, bool gpu, CancellationToken ct) {
        NativeStitchedPage stitched;
        var chosenChoice = EngineChoice.OnnxRuntime;
        try {
            stitched = await Task.Run(() => RunNative(source, info, threads, options, gpu, luma, ct, run, choice => chosenChoice = choice), ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            owned?.Dispose();
            throw;
        } catch (ModelLoadException ex) {
            owned?.Dispose();
            logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
        } catch (Exception ex) {
            owned?.Dispose();
            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }
        return new PendingUpscale(finish => FinishAsync(source, owned, stitched, grey, luma, threads, jpegXl, chosenChoice, model, run, finish));
    }

    private async Task<PendingUpscale> StartStreamedAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, int threads, UpscaleOptions options, UpscaleModelId model, UpscaleRun run,
        CancellationToken ct) {
        var page = new StreamedJpegXlPage(source, info.OutputScale, _encoderSlot,
            () => EffectiveThreads(threads, run), HoldGate, _heavyEncodeGate, _heavyTracker);
        StreamStarted?.Invoke(page);
        page.StartEncode(_workerPool.Run);
        var isLightLowThread = info.Id == UpscaleModelId.Maki2x && threads <= MakiOverlapWorkers;
        var deferCompact = page.CanDeferOnCpu && !isLightLowThread;
        try {
            await Task.Run(() => RunInto(page, bands: 3, source, info, threads, options.CpuEngine, Gpu(options, source), run, rerun: false, ct,
                choice => {
                    if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run)), useHeavyGate: false);
                    else if (deferCompact) page.DeferEncode();
                    else
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run)), useHeavyGate: !isLightLowThread);
                },
                (choice, lease) => {
                    if (deferCompact)
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run), deferred: true),
                            useHeavyGate: true, heavyLease: lease, markTilesDone: true);
                    else if (!isLightLowThread) page.TransferHeavyGate(lease);
                    else lease?.Dispose();
                }), ct);
        } catch (Exception ex) {
            // The encode stops with a cancellation, so only libjxl's own failures ever fault it (EncodeFailure).
            page.Fail(ex as OperationCanceledException ?? new OperationCanceledException("The page's tiles failed.", ex));
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            if (ex is OperationCanceledException && ct.IsCancellationRequested) {
                owned?.Dispose();
                throw;
            }
            if (EncodeFailure(page.Encoded) is { } failed)
                return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, failed, ct);
            if (ex is EngineFailedException engine)
                return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, failure: null, ct,
                    gpu: engine.Choice.Kind != UpscaleEngineKind.OpenVinoGpu);
            owned?.Dispose();
            if (ex is ModelLoadException) {
                logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            }
            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }
        _ = page.Encoded.ContinueWith(_ => page.Dispose(), TaskScheduler.Default);
        if (EncodeFailure(page.Encoded) is { } early) {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, early, ct);
        }
        return new PendingUpscale(finish => FinishStreamedAsync(page, source, owned, info, threads, options, model, run, finish));
    }

    private async Task<PendingUpscale> StartStreamedVipsAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        var page = new StreamedVipsPage(source, info.OutputScale, grey, luma, _encoderSlot,
            () => EffectiveThreads(threads, run), HoldGate, _heavyEncodeGate, _heavyTracker);
        VipsStreamStarted?.Invoke(page);
        page.StartEncode(_workerPool.Run);
        var gateHeavy = page.RequiresHeavyGate && (info.Id != UpscaleModelId.Maki2x || threads > MakiOverlapWorkers);
        try {
            await Task.Run(() => RunInto(page, bands: luma ? 1 : 3, source, info, threads, options.CpuEngine, Gpu(options, source),
                run, rerun: false, ct,
                choice => page.ConfigureHeavyGate(choice.Kind != UpscaleEngineKind.OpenVinoGpu && gateHeavy),
                (_, lease) => {
                    if (gateHeavy) page.TransferHeavyGate(lease);
                    else lease?.Dispose();
                }), ct);
        } catch (Exception ex) {
            page.Fail(ex as OperationCanceledException ?? new OperationCanceledException("The page's tiles failed.", ex));
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            if (ex is OperationCanceledException && ct.IsCancellationRequested) {
                owned?.Dispose();
                throw;
            }
            if (EncodeFailure(page.Encoded) is { } failed)
                return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, failed, ct);
            if (ex is EngineFailedException engine)
                return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, failure: null, ct,
                    gpu: engine.Choice.Kind != UpscaleEngineKind.OpenVinoGpu);
            owned?.Dispose();
            if (ex is ModelLoadException) {
                logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            }
            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }
        _ = page.Encoded.ContinueWith(_ => page.Dispose(), TaskScheduler.Default);
        if (EncodeFailure(page.Encoded) is { } early) {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, early, ct);
        }
        return new PendingUpscale(finish => FinishStreamedVipsAsync(page, source, owned, info, grey, luma, threads, options, model, run, finish));
    }

    private static Exception? EncodeFailure(Task<UpscaledImage> encoded) =>
        encoded.IsFaulted && encoded.Exception?.InnerException is { } ex and not OperationCanceledException ? ex : null;
    private Task<PendingUpscale> RetryWholeAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options,
        bool jpegXl, UpscaleModelId model, UpscaleRun run, Exception? failure, CancellationToken ct, bool gpu = true) {
        if (failure is not null)
            logger.LogInformation(failure, "Streaming a {Width}x{Height} page from {Model} failed; upscaling it again whole",
                source.Width, source.Height, model);
        return StartWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl, model, run, gpu, ct);
    }

    private async Task<UpscaleResult> FinishStreamedAsync(
        StreamedJpegXlPage page, UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, int threads, UpscaleOptions options,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        try {
            UpscaledImage encoded;
            var clock = Stopwatch.StartNew();
            await using (ct.Register(() => page.Fail(new OperationCanceledException(ct))))
                try {
                    encoded = await page.Encoded;
                    logger.LogDebug("Finished a {Width}x{Height} streamed JPEG XL page {Ms} ms after its tiles", source.Width * info.OutputScale,
                        source.Height * info.OutputScale, clock.ElapsedMilliseconds);
                } catch (Exception ex) when (!ct.IsCancellationRequested) {
                    await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
                    page.Dispose();
                    // The tiles run again in the finish, beside the next page's: rare enough not to matter.
                    var transfer = owned;
                    owned = null;
                    var pending = await RetryWholeAsync(source, transfer, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, ex, ct);
                    return await pending.FinishAsync(ct);
                }
            ct.ThrowIfCancellationRequested();
            return UpscaleResult.Ready(encoded);
        } finally {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            owned?.Dispose();
        }
    }

    private async Task<UpscaleResult> FinishStreamedVipsAsync(
        StreamedVipsPage page, UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads,
        UpscaleOptions options, UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        try {
            UpscaledImage encoded;
            var clock = Stopwatch.StartNew();
            await using (ct.Register(() => page.Fail(new OperationCanceledException(ct))))
                try {
                    encoded = await page.Encoded;
                    logger.LogDebug("Finished a {Width}x{Height} streamed {Extension} page {Ms} ms after its tiles",
                        source.Width * info.OutputScale, source.Height * info.OutputScale, encoded.Extension, clock.ElapsedMilliseconds);
                } catch (Exception ex) when (!ct.IsCancellationRequested) {
                    await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
                    page.Dispose();
                    var transfer = owned;
                    owned = null;
                    var pending = await RetryWholeAsync(source, transfer, info, grey, luma, threads, options, jpegXl: false, model, run, ex, ct);
                    return await pending.FinishAsync(ct);
                }
            ct.ThrowIfCancellationRequested();
            return UpscaleResult.Ready(encoded);
        } finally {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            owned?.Dispose();
        }
    }

    private async Task<UpscaleResult> FinishAsync(
        UpscaleSource source, NativeRaster? owned, NativeStitchedPage stitched, bool grey, bool luma, int threads, bool jpegXl, EngineChoice choice,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct) {
        try {
            threads = EffectiveThreads(threads, run);
            var fromGpu = choice.Kind == UpscaleEngineKind.OpenVinoGpu;
            // The slot a streamed page holds from its first strip to its last, taken before the colour pass so the next
            // page's first strip never gets in first: its encode then starts after this one, as when every encode ran
            // in its page's finish, and its tiles carry on meanwhile.
            await _encoderSlot.WaitAsync(ct);
            var clock = Stopwatch.StartNew();
            try {
                var outputWeight = ImageWorkGate.Weigh(stitched.Width, stitched.Height);
                if (luma) {
                    var heavyLuma = !fromGpu && StreamedVipsPage.IsHeavyWebp(stitched.Width, stitched.Height, 1);
                    return UpscaleResult.Ready(await RunWithGateAndHeavyAsync(outputWeight, heavyLuma,
                        () => ImageCodec.EncodeUpscaledGrey(stitched.Buffer, stitched.ByteLength, stitched.Width, stitched.Height), ct));
                }
                source.TakeColourInto(stitched.Buffer, stitched.ByteLength, stitched.Width, stitched.Height, threads);
                jpegXl = jpegXl && (run.JpegXl?.Invoke() ?? true);
                var willJpegXl = !grey && jpegXl && ImageCodec.FitsJpegXl(stitched.Width, stitched.Height);
                var needHeavy = !fromGpu && (willJpegXl || StreamedVipsPage.IsHeavyWebp(stitched.Width, stitched.Height, grey ? 1 : 3));
                var encodeThreads = EncodeThreads(choice, threads, deferred: needHeavy);
                var encoded = await RunWithGateAndHeavyAsync(outputWeight, needHeavy,
                    () => ImageCodec.EncodeUpscaled(stitched.Buffer, stitched.ByteLength, stitched.Width, stitched.Height, grey, jpegXl, encodeThreads), ct);
                logger.LogDebug("Finished a {Width}x{Height} upscaled page as {Extension} in {Ms} ms on {Threads} encode threads",
                    stitched.Width, stitched.Height, encoded.Extension, clock.ElapsedMilliseconds, encodeThreads);
                return UpscaleResult.Ready(encoded);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogInformation(ex, "Encoding an upscaled page from {Model} failed", model);
                return UpscaleResult.Failed(UpscaleReasons.EncodeFailed);
            } finally { _encoderSlot.Release(); }
        } finally {
            stitched.Dispose();
            owned?.Dispose();
        }
    }

    private async Task<T> RunWithGateAndHeavyAsync<T>(int weight, bool needHeavy, Func<T> work, CancellationToken ct) {
        if (!needHeavy) {
            using var gate = await HoldGate(weight, ct);
            return work();
        }
        while (true) {
            await _heavyEncodeGate.WaitAsync(ct);
            using var heavy = new SemaphoreLease(_heavyEncodeGate);
            var gateTask = HoldGate(weight, ct);
            if (gateTask.IsCompleted) {
                using var gate = await gateTask;
                using var tracked = _heavyTracker.Enter();
                return work();
            }
            heavy.Dispose();
            using var waitedGate = await gateTask;
            if (_heavyEncodeGate.Wait(0)) {
                using var acquiredHeavy = new SemaphoreLease(_heavyEncodeGate);
                using var tracked = _heavyTracker.Enter();
                return work();
            }
        }
    }

    public int ReleaseIfIdle(TimeSpan idleFor) {
        var released = 0;
        var allIdle = false;
        var unloaded = new List<(UpscaleModelId Id, LoadedModel Loaded, double Minutes)>();
        lock (_gate) {
            var now = DateTime.UtcNow;
            foreach (var (key, loaded) in _sessions.ToList()) {
                if (loaded.InUse > 0 || now - loaded.LastUsedUtc < idleFor) continue;
                _sessions.Remove(key);
                unloaded.Add((key.Id, loaded, (now - loaded.LastUsedUtc).TotalMinutes));
            }
            allIdle = _sessions.Values.All(loaded => loaded.InUse == 0);
        }
        // Out of the lock: a GPU model's dispose can stop its worker child, which waits up to seconds,
        // and every acquire and diagnostics read would wait behind it. Nothing can reach these any more.
        foreach (var (id, loaded, minutes) in unloaded) {
            loaded.Model.Dispose();
            released++;
            logger.LogInformation("Unloaded upscale model {Model} after {Minutes:F0} idle minute(s)", id, minutes);
        }
        if (allIdle) _workerPool.Trim();
        engines?.ReleaseCoreIfUnused();
        return released;
    }

    public bool ReleaseWorkingMemory() {
        var released = false;
        var allIdle = false;
        lock (_gate) {
            allIdle = true;
            foreach (var loaded in _sessions.Values)
                if (loaded.InUse == 0) {
                    released |= loaded.Model.ReleaseWorkingMemory();
                    loaded.Model.ReleaseTileBuffers();
                } else allIdle = false;
        }
        if (allIdle) _workerPool.Trim();
        return released;
    }

    public bool ReleaseTileBuffers() {
        var released = false;
        var allIdle = false;
        lock (_gate) {
            allIdle = true;
            foreach (var loaded in _sessions.Values)
                if (loaded.InUse == 0) released |= loaded.Model.ReleaseTileBuffers();
                else allIdle = false;
        }
        if (allIdle) _workerPool.Trim();
        return released;
    }

    public bool HoldsWorkingMemory {
        get {
            lock (_gate) return _sessions.Values.Any(loaded => loaded.Model.HoldsWorkingMemory);
        }
    }

    public void ReleaseModel(UpscaleModelId id) {
        var dispose = new List<TileModel>();
        lock (_gate)
            foreach (var key in _sessions.Keys.Where(k => k.Id == id).ToList()) {
                _sessions.Remove(key, out var loaded);
                Retire(loaded!, dispose);
            }
        DisposeAll(dispose);
        engines?.ReleaseCoreIfUnused();
    }

    public void Dispose() {
        _workerPool.Dispose();
        var dispose = new List<TileModel>();
        lock (_gate) {
            foreach (var loaded in _sessions.Values) Retire(loaded, dispose);
            _sessions.Clear();
        }
        DisposeAll(dispose);
        engines?.ReleaseCoreIfUnused();
    }

    internal bool IsLoaded(UpscaleModelId id) {
        lock (_gate) return _sessions.Keys.Any(k => k.Id == id);
    }

    internal object Diagnostics() {
        object[] models;
        lock (_gate) {
            var now = DateTime.UtcNow;
            models = _sessions.Select(
        pair => (object)new { model = pair.Key.Id.Value, engine = pair.Value.Choice.Kind.ToString(), device = pair.Value.Choice.DeviceName, compiledShape = pair.Value.Model.CompiledShape is { } shape ? $"{shape.Width}x{shape.Height}" : null, compiles = pair.Value.Model.Compiles, inUse = pair.Value.InUse, idleSeconds = pair.Value.InUse > 0 ? (long?)null : (long)(now - pair.Value.LastUsedUtc).TotalSeconds}).ToArray();
        }
        return new { models, gpuWorkers = engines?.GpuWorkers() ?? [] };
    }

    internal TileModel? LoadedModelOf(UpscaleModelId id, UpscaleEngineKind kind) {
        lock (_gate) return _sessions.TryGetValue((id, kind), out var loaded) ? loaded.Model : null;
    }

    internal StitchedPage Run(Raster source, UpscaleModelInfo info, int threads, bool luma, CancellationToken ct,
        UpscaleRun? run = null, string? cpuEngine = null, UpscaleOptions? options = null) {
        var scale = info.OutputScale;
        var width = source.Width * scale;
        var height = source.Height * scale;
        var bands = luma ? 1 : 3;
        if ((long)width * height * bands > Array.MaxLength)
            throw new InvalidDataException("The upscaled page does not fit in one buffer.");
        var page = new StitchedPage(new byte[width * height * bands], width, height, bands);
        RunInto(page, bands, source, info, threads, options?.CpuEngine ?? cpuEngine, options is null ? null : Gpu(options, source),
            run ?? UpscaleRun.Default, rerun: true, ct);
        return page;
    }

    private static GpuPage Gpu(UpscaleOptions options, UpscaleSource source) => new(options, source.Width, source.Height);
    private NativeStitchedPage RunNative(UpscaleSource source, UpscaleModelInfo info, int threads, UpscaleOptions options, bool gpu, bool luma,
        CancellationToken ct, UpscaleRun run, Action<EngineChoice> chosen) {
        var scale = info.OutputScale;
        var width = source.Width * scale;
        var height = source.Height * scale;
        var bands = luma ? 1 : 3;
        var byteLength = (long)width * height * bands;
        if (byteLength > Array.MaxLength) throw new InvalidDataException("The upscaled page does not fit in one buffer.");
        var page = new NativeStitchedPage(width, height, bands);
        try {
            RunInto(page, bands, source, info, threads, options.CpuEngine, gpu ? Gpu(options, source) : null, run, rerun: true, ct, chosen);
            return page;
        } catch {
            page.Dispose();
            throw;
        }
    }

    private void RunInto(
        IStitchTarget output, int bands, UpscaleSource source, UpscaleModelInfo info, int threads, string? cpuEngine, GpuPage? gpu,
        UpscaleRun run, bool rerun, CancellationToken ct, Action<EngineChoice>? chosen = null,
        Action<EngineChoice, IDisposable?>? transferHeavyGate = null) {
        // Set when OpenVINO may not be entered for this page at all; nothing was loaded or stitched yet then.
        EngineChoice? instead = null;
        string? gpuFailed = null;
        while (true) {
            var choice = instead ?? ChooseEngine?.Invoke(info) ?? engines?.Choose(info, threads, cpuEngine, gpu) ?? EngineChoice.OnnxRuntime;
            if (choice.Kind == UpscaleEngineKind.OnnxCpu && ChooseEngine is null)
                choice = TuneOnnxCpuChoice(choice, info, threads);
            var declined = choice.Kind == UpscaleEngineKind.OpenVinoGpu ? null : gpu?.Declined ?? gpuFailed;
            if (choice.Kind == UpscaleEngineKind.OpenVinoGpu) {
                // A GPU failure reruns the page on the next engine, never on the GPU again.
                gpu = null;
            }
            var tripwire = engines?.Arm(info, choice) ?? UpscaleEngines.Tripwire.None;
            if (tripwire == UpscaleEngines.Tripwire.Unsaved) {
                instead = EngineChoice.OnnxRuntime;
                continue;
            }
            var inferred = false;
            try {
                LoadedModel loaded;
                try { loaded = Acquire(info, choice); } catch (ModelLoadException ex) when (ex.InnerException is EngineDeclinedException) {
                    instead = EngineChoice.OnnxRuntime;
                    continue;
                } catch (ModelLoadException ex) when (EngineFailed(info, choice, ex.InnerException!, null)) {
                    if (rerun) continue;
                    throw new EngineFailedException(ex.InnerException!, choice);
                }
                SemaphoreLease? heavyLease = null;
                try {
                    // Heavy CPU models take the heavy-encode gate for the full tile stage; Maki 2x caps its
                    // overlap workers dynamically via _heavyTracker instead of blocking idle behind an encode.
                    if (choice.Kind != UpscaleEngineKind.OpenVinoGpu && info.Id != UpscaleModelId.Maki2x)
                        heavyLease = AcquireHeavyGate(ct);
                    Started(run, choice, source, chosen);
                    inferred = RunTiles(loaded, source, info, threads, output, bands, run, declined, ct);
                    if (choice.Kind != UpscaleEngineKind.OpenVinoGpu && transferHeavyGate is not null) {
                        var transfer = heavyLease;
                        heavyLease = null;
                        transferHeavyGate(choice, transfer);
                    }
                    return;
                } catch (Exception ex) when (ex is not OperationCanceledException && EngineFailed(info, choice, ex, loaded)) {
                    if (choice.Kind == UpscaleEngineKind.OpenVinoGpu) gpuFailed = $"failed: {ex.Message}";
                    if (!rerun) throw new EngineFailedException(ex, choice);
                } finally {
                    heavyLease?.Dispose();
                    Release(loaded);
                }
            } finally {
                // Any way out but a native crash: done, cancelled, abandoned or failed. Only a page that ran an inference confirms it.
                if (tripwire == UpscaleEngines.Tripwire.Armed) engines!.Disarm(info, choice, inferred);
            }
        }
    }

    private bool EngineFailed(UpscaleModelInfo info, EngineChoice choice, Exception error, LoadedModel? loaded) {
        if (ChooseEngine is not null || engines is null || !engines.Failed(info, choice, error)) return false;
        if (loaded is not null)
            lock (_gate)
                if (_sessions.TryGetValue((info.Id, choice.Kind), out var current) && current == loaded) {
                    _sessions.Remove((info.Id, choice.Kind));
                    loaded.Retired = true;
                }
        return true;
    }

    private bool RunTiles(
        LoadedModel loaded, UpscaleSource source, UpscaleModelInfo info, int threads, IStitchTarget output, int bands, UpscaleRun run,
        string? declined, CancellationToken ct) {
        var clock = Stopwatch.StartNew();
        var choice = loaded.Choice;
        var model = loaded.Model;
        var tiles = UpscaleTiling.Plan(source.Width, source.Height,
            multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: choice.TileSize, square: choice.SquareContext);
        var scale = info.OutputScale;
        output.Planned(tiles);
        var flats = Flats(source, info, tiles, ct);
        var inferred = flats.Count(flat => flat is null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A streamed page holds tiles back until its encoder catches up, and must let them go when they stop.
        using var stopped = stop.Token.Register(output.Stopped);

        // Flat tiles are filled in tile order with the rest, not all first, so the page is stitched from the top.
        bool Fill(int i) {
            if (flats[i] is not { } flat) return false;
            FillTile(tiles[i], scale, output, bands, flat);
            output.Stitched(tiles[i]);
            Report(TileSkipped, i);
            Report(TileCompleted, i);
            return true;
        }
        var gpu = choice.Kind == UpscaleEngineKind.OpenVinoGpu;
        var poolThreads = gpu ? 0 : Math.Max(0, choice.IntraOpThreads - 1);
        var maxForThreads = Math.Max(1, threads - poolThreads);
        var full = Math.Min(
            gpu ? GpuHostWorkers(threads, tiles[0], info, model.ContextCrop) : Math.Min(maxForThreads, MaxWorkers(tiles[0], info, choice.Kind == UpscaleEngineKind.OpenVinoCpu)),
            inferred);
        if (full == 0) {
            for (var i = 0; i < tiles.Count; i++) {
                ct.ThrowIfCancellationRequested();
                Fill(i);
            }
            return false;
        }
        ct.ThrowIfCancellationRequested();
        var contextWidth = tiles[0].ContextWidth;
        var contextHeight = tiles[0].ContextHeight;
        var compiles = model.Compiles;
        using var page = model.Prepare(contextWidth, contextHeight, info.ModelScale, full, ct);
        var prepared = clock.ElapsedMilliseconds;
        var compiled = model.Compiles != compiles;
        if (!gpu) full = Math.Max(1, Math.Min(full, page.Concurrency));
        // Decoupled OpenVINO streams use multiple inference threads per stream, so scale worker budgets from threads to streams.
        var threadsPerStream = choice.Kind == UpscaleEngineKind.OpenVinoCpu && choice.Streams > 0 && choice.InferenceThreads > choice.Streams
            ? Math.Max(1, choice.InferenceThreads / choice.Streams)
            : 1;
        var narrowMax = Math.Max(1, (UpscaleRun.NarrowWorkers(threads) - poolThreads) / threadsPerStream);
        var capMakiOverlap = !gpu && info.Id == UpscaleModelId.Maki2x;
        int TargetWorkers() => run.NarrowNow ? Math.Min(full, narrowMax) : full;
        var initialTarget = TargetWorkers();
        var overlapLimit = capMakiOverlap ? Math.Max(1, MakiOverlapLimit(threads) / threadsPerStream) : initialTarget;
        var cappedByHeavy = capMakiOverlap && initialTarget > overlapLimit && _heavyTracker.IsActive;
        var workers = cappedByHeavy ? overlapLimit : initialTarget;
        var next = -1;
        Exception? failure = null;
        void Work() {
            try {
                Report(WorkerStarted, 0);
                using var buffers = page.CreateBuffers(model, contextWidth, contextHeight, info.ModelScale, scale);
                using var runner = page.CreateRunner(buffers, stop.Token);
                while (!stop.IsCancellationRequested) {
                    var n = Interlocked.Increment(ref next);
                    if (n >= tiles.Count) return;
                    if (Fill(n)) continue;
                    RunTile(runner, buffers, model.ContextCrop, source, info, tiles[n], output, bands, stop.Token);
                    output.Stitched(tiles[n]);
                    Report(TileCompleted, n);
                }
            } catch (Exception ex) {
                Interlocked.CompareExchange(ref failure, ex, null);
                stop.Cancel();
            }
        }
        // The calling thread is the first worker. A narrow page gets the rest once a reader waits on it.
        var helpers = new List<Task>(full - 1);
        var closed = false;
        var heavyRegistrations = new List<IDisposable>(2);
        void StartHelpers(int upTo) {
            lock (helpers) {
                if (closed) return;
                while (helpers.Count < upTo - 1) helpers.Add(_workerPool.Run(Work));
            }
        }
        void RegisterHeavyIdle() {
            lock (helpers)
                if (closed) return;
            var reg = _heavyTracker.RegisterIdle(() => StartHelpers(TargetWorkers()));
            var disposeNow = false;
            lock (helpers)
                if (closed) disposeNow = true;
                else heavyRegistrations.Add(reg);
            if (disposeNow) reg.Dispose();
        }
        // Every helper that started is joined before the caller frees the model or the stitched page.
        var widen = default(CancellationTokenRegistration);
        try {
            StartHelpers(workers);
            widen = workers < full
                ? run.Widen.Register(() => {
                    if (capMakiOverlap && full > overlapLimit && _heavyTracker.IsActive) {
                        StartHelpers(Math.Min(full, overlapLimit));
                        RegisterHeavyIdle();
                    } else StartHelpers(full);
                })
                : default;
            if (cappedByHeavy) RegisterHeavyIdle();
            Work();
        } catch {
            stop.Cancel();
            throw;
        } finally {
            widen.Dispose();
            Task[] started;
            IDisposable[] regsToDispose;
            lock (helpers) {
                closed = true;
                started = [.. helpers];
                regsToDispose = [.. heavyRegistrations];
                heavyRegistrations.Clear();
            }
            foreach (var reg in regsToDispose) reg.Dispose();
            Task.WaitAll(started);
            // Reusable worker threads do not exit at page end, so purge allocator dirty extents explicitly.
            NativeHeap.PurgeAllocator();
        }
        ct.ThrowIfCancellationRequested();
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        logger.LogDebug(
            "Upscaled the tiles of a {Width}x{Height} page with {Model} on {Engine} ({Device}{Declined}): {Inferred} of {Tiles} tiles at {ContextWidth}x{ContextHeight} on {Workers} workers in {Ms} ms, {PrepareMs} ms of it readying the model{Compiled}",
            source.Width, source.Height, info.Id, choice.Kind, choice.DeviceName, declined is null ? "" : $", GPU not used: {declined}",
            inferred, tiles.Count, contextWidth, contextHeight, workers, clock.ElapsedMilliseconds, prepared, compiled ? " with a compile" : "");
        return true;
    }

    private byte?[] Flats(UpscaleSource source, UpscaleModelInfo info, IReadOnlyList<UpscaleTile> tiles, CancellationToken ct) {
        var flats = new byte?[tiles.Count];
        for (var i = 0; i < tiles.Count; i++) {
            ct.ThrowIfCancellationRequested();
            if (FlatValue(source, info, tiles[i]) is { } flat) flats[i] = flat;
            else if (SkipSnappedTiles && AllSnap(source, info, tiles[i]) is { } snapped) flats[i] = snapped;
        }
        return flats;
    }

    internal int InferredTiles(Raster source, UpscaleModelInfo info, EngineChoice plan) {
        var tiles = UpscaleTiling.Plan(source.Width, source.Height,
            multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: plan.TileSize, square: plan.SquareContext);
        return Flats(source, info, tiles, CancellationToken.None).Count(flat => flat is null);
    }

    internal static int MaxWorkers(UpscaleTile tile, UpscaleModelInfo info, bool openVino = false) {
        var budget = openVino || info.Id == UpscaleModelId.Maki2x ? WorkerBudgetBytes : HeavyOnnxWorkerBudgetBytes;
        return (int)Math.Max(1, budget / ((long)tile.ContextWidth * tile.ContextHeight * WorkerBytesPerPixel(info, openVino)));
    }

    internal static EngineChoice TuneOnnxCpuChoice(EngineChoice choice, UpscaleModelInfo info, int threads) {
        if (info.Id == UpscaleModelId.Maki2x) return choice;
        const int side = UpscaleTiling.TileSize + 2 * UpscaleTiling.ContextPad;
        var maxWorkers = (int)Math.Max(1, HeavyOnnxWorkerBudgetBytes / ((long)side * side * WorkerBytesPerPixel(info, openVino: false)));
        var narrow = UpscaleRun.NarrowWorkers(threads);
        if (threads <= maxWorkers || narrow < 2) return choice;
        var intraOp = Math.Clamp(threads - maxWorkers + 1, 2, Math.Min(narrow, MaxHeavyIntraOpThreads));
        return choice with { IntraOpThreads = intraOp };
    }

    private SemaphoreLease AcquireHeavyGate(CancellationToken ct) {
        _heavyEncodeGate.Wait(ct);
        return new SemaphoreLease(_heavyEncodeGate);
    }

    internal static int GpuHostWorkers(int threads, UpscaleTile tile, UpscaleModelInfo info, int crop) {
        var cropped = (long)(tile.ContextWidth - 2 * crop) * (tile.ContextHeight - 2 * crop) * 3;
        var result = cropped * info.ModelScale * info.ModelScale;
        var resized = info.ModelScale == info.OutputScale ? 0 : cropped * info.OutputScale * info.OutputScale;
        var perWorker = result + resized;
        return (int)Math.Min(Math.Clamp(threads, 1, 4), Math.Max(1, GpuHostBudgetBytes / perWorker));
    }

    private static void RunTile(
        TileRunner runner, TileBuffers buffers, int crop, UpscaleSource source, UpscaleModelInfo info,
        UpscaleTile tile, IStitchTarget output, int bands, CancellationToken ct) {
        var scale = info.OutputScale;
        buffers.Fill(source, tile);
        runner.Run(ct);
        var rgb = buffers.ReadSpan(out var tileWidth, out var tileHeight);
        if (info.ModelScale != scale) {
            if (info.ModelScale != scale * 2)
                throw new NotSupportedException($"A {info.ModelScale}x model with {scale}x output is not supported.");
            var halved = buffers.Resized;
            (tileWidth, tileHeight) = Lanczos3.DownscaleHalfRgb(rgb[..(tileWidth * tileHeight * 3)], tileWidth, tileHeight, halved);
            if ((tileWidth, tileHeight) != ((tile.ContextWidth - 2 * crop) * scale, (tile.ContextHeight - 2 * crop) * scale))
                throw new InvalidDataException($"Resizing a tile gave {tileWidth}x{tileHeight}.");
            rgb = halved.AsSpan(0, tileWidth * tileHeight * 3);
        }
        StitchTile(rgb, tileWidth, tile, crop, scale, output, bands);
        SnapFlat(source, info, tile, scale, output, bands);
    }

    private void Report(Action<int>? hook, int tile) {
        if (hook is null) return;
        lock (_hooks) hook(tile);
    }

    internal static byte? FlatValue(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile) {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.SourceY(0, source.Height) * stride + tile.SourceX(0, source.Width) * bands;
        var value = pixels[first];
        if (!KeepsFlat(info, value)) return null;
        if (bands == 3 && (pixels[first + 1] != value || pixels[first + 2] != value)) return null;
        // Reflect maps any contiguous interval onto a contiguous [min..max] range in [0, n - 1].
        var (x0, x1) = ReflectedBounds(tile.X - tile.Pad, tile.ContextWidth, source.Width);
        var (y0, y1) = ReflectedBounds(tile.Y - tile.Pad, tile.ContextHeight, source.Height);
        var rowOffset = x0 * bands;
        var rowLen = (x1 - x0 + 1) * bands;
        for (var y = y0; y <= y1; y++)
            if (pixels.Slice(y * stride + rowOffset, rowLen).IndexOfAnyExcept(value) >= 0) return null;
        return value;
    }

    private static (int Min, int Max) ReflectedBounds(int start, int count, int limit) {
        var end = start + count - 1;
        if (start >= 0 && end < limit) return (start, end);
        if (limit <= 1) return (0, 0);
        var min = limit - 1;
        var max = 0;
        for (var i = 0; i < count; i++) {
            var p = UpscaleTiling.Reflect(start + i, limit);
            if (p < min) min = p;
            if (p > max) max = p;
            if (min == 0 && max == limit - 1) break;
        }
        return (min, max);
    }

    // Maki 2x drifts like Real-ESRGAN, up to 6 levels across the whole tile on light greys, so only 0 and 255
    // stay exact. Filling other greys would leave its offset only next to edges, a halo around every line.
    private static bool KeepsFlat(UpscaleModelInfo info, byte value) => info.Id == UpscaleModelId.SpanS || value is 0 or 255;
    internal static unsafe void SnapFlat(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile, int scale, IStitchTarget output, int bands) {
        var pixels = source.Pixels;
        int width = source.Width, height = source.Height, srcBands = source.Bands, stride = source.Stride;
        if (width <= 0 || height <= 0 || stride < checked(width * srcBands) || pixels.Length < checked((long)height * stride))
            throw new ArgumentOutOfRangeException(nameof(source));
        if (tile.X < 0 || tile.Y < 0 || tile.Width < 0 || tile.Height < 0 || tile.X + tile.Width > width || tile.Y + tile.Height > height)
            throw new ArgumentOutOfRangeException(nameof(tile));
        var keepAll = info.Id == UpscaleModelId.SpanS;
        var fillLen = scale * bands;
        fixed (byte* pBase = pixels)
            for (var y = tile.Y; y < tile.Y + tile.Height; y++) {
                var interiorY = y > 0 && y < height - 1;
                var pCenter = pBase + (long)y * stride;
                var pPrev = pCenter - stride;
                var pNext = pCenter + stride;
                Span<byte> out0 = default;
                Span<byte> out1 = default;
                var haveScale2Rows = false;
                for (var x = tile.X; x < tile.X + tile.Width; x++) {
                    var p = x * srcBands;
                    var value = pCenter[p];
                    if (!keepAll && value != 0 && value != 255) continue;
                    if (srcBands == 3 && (pCenter[p + 1] != value || pCenter[p + 2] != value)) continue;
                    bool isFlat;
                    if (interiorY && x > 0 && x < width - 1)
                        if (srcBands == 3) {
                            var pat = value * 0x0101010101010101UL;
                            var off = (x - 1) * 3;
                            isFlat = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pPrev + off) == pat && pPrev[off + 8] == value
                                && System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pCenter + off) == pat && pCenter[off + 8] == value
                                && System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pNext + off) == pat && pNext[off + 8] == value;
                        } else
                            isFlat = pPrev[x - 1] == value && pPrev[x] == value && pPrev[x + 1] == value && pCenter[x - 1] == value && pCenter[x + 1] == value
                                && pNext[x - 1] == value && pNext[x] == value && pNext[x + 1] == value;
                    else isFlat = FlatAround(pixels, width, height, srcBands, stride, x, y, value);
                    if (!isFlat) continue;
                    var dstX = x * fillLen;
                    if (scale == 2) {
                        if (!haveScale2Rows) {
                            out0 = output.Row(y * 2);
                            out1 = output.Row(y * 2 + 1);
                            haveScale2Rows = true;
                        }
                        out0.Slice(dstX, fillLen).Fill(value);
                        out1.Slice(dstX, fillLen).Fill(value);
                    } else for (var dy = 0; dy < scale; dy++) output.Row(y * scale + dy).Slice(dstX, fillLen).Fill(value);
                }
            }
    }

    internal static byte? AllSnap(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile) {
        var pixels = source.Pixels;
        int width = source.Width, height = source.Height, srcBands = source.Bands, stride = source.Stride;
        var first = tile.Y * stride + tile.X * srcBands;
        var value = pixels[first];
        if (!KeepsFlat(info, value)) return null;
        if (srcBands == 3 && (pixels[first + 1] != value || pixels[first + 2] != value)) return null;
        // The union of 3x3 neighbourhoods over [tile.X..tile.X+tile.Width) x [tile.Y..tile.Y+tile.Height) is
        // exactly the 1-px expanded clamped rectangle.
        var xMin = Math.Max(0, tile.X - 1);
        var xMax = Math.Min(width - 1, tile.X + tile.Width);
        var yMin = Math.Max(0, tile.Y - 1);
        var yMax = Math.Min(height - 1, tile.Y + tile.Height);
        var rowOffset = xMin * srcBands;
        var rowLen = (xMax - xMin + 1) * srcBands;
        for (var y = yMin; y <= yMax; y++)
            if (pixels.Slice(y * stride + rowOffset, rowLen).IndexOfAnyExcept(value) >= 0) return null;
        return value;
    }

    private static bool FlatAround(ReadOnlySpan<byte> pixels, int width, int height, int bands, int stride, int x, int y, byte value) {
        var bottom = Math.Min(height - 1, y + 1);
        var right = Math.Min(width - 1, x + 1);
        if (bands == 1) {
            for (var ny = Math.Max(0, y - 1); ny <= bottom; ny++) {
                var row = ny * stride;
                for (var nx = Math.Max(0, x - 1); nx <= right; nx++)
                    if (pixels[row + nx] != value) return false;
            }
            return true;
        }
        for (var ny = Math.Max(0, y - 1); ny <= bottom; ny++) {
            var row = ny * stride;
            for (var nx = Math.Max(0, x - 1); nx <= right; nx++) {
                var p = row + nx * 3;
                if (pixels[p] != value || pixels[p + 1] != value || pixels[p + 2] != value) return false;
            }
        }
        return true;
    }

    private static void FillTile(UpscaleTile tile, int scale, IStitchTarget output, int bands, byte value) {
        var rowBytes = tile.Width * scale * bands;
        for (var y = 0; y < tile.Height * scale; y++)
            output.Row(tile.Y * scale + y).Slice(tile.X * scale * bands, rowBytes).Fill(value);
    }

    private static unsafe void StitchTile(ReadOnlySpan<byte> rgb, int rgbWidth, UpscaleTile tile, int crop, int scale, IStitchTarget output, int bands) {
        var offset = (tile.Pad - crop) * scale;
        var rowPixels = tile.Width * scale;
        var outHeight = tile.Height * scale;
        if (bands == 3) {
            var rowBytes = rowPixels * 3;
            for (var y = 0; y < outHeight; y++) {
                var from = ((offset + y) * rgbWidth + offset) * 3;
                var to = output.Row(tile.Y * scale + y).Slice(tile.X * scale * 3, rowBytes);
                rgb.Slice(from, rowBytes).CopyTo(to);
            }
            return;
        }
        var required = ((offset + outHeight - 1) * rgbWidth + offset + rowPixels) * 3;
        if (outHeight > 0 && rowPixels > 0 && rgb.Length < required) throw new ArgumentOutOfRangeException(nameof(rgb));
        fixed (byte* pRgb = rgb)
            for (var y = 0; y < outHeight; y++) {
                var src = pRgb + ((offset + y) * rgbWidth + offset) * 3;
                var to = output.Row(tile.Y * scale + y).Slice(tile.X * scale, rowPixels);
                fixed (byte* pTo = to)
                    for (var x = 0; x < rowPixels; x++, src += 3)
                        pTo[x] = (byte)UpscalePixels.LumaFast(src[0], src[1], src[2]);
            }
    }

    private LoadedModel Acquire(UpscaleModelInfo info, EngineChoice choice) {
        var dispose = new List<TileModel>();
        try { return AcquireLocked(info, choice, dispose); } finally { DisposeAll(dispose); }
    }

    private LoadedModel AcquireLocked(UpscaleModelInfo info, EngineChoice choice, List<TileModel> dispose) {
        lock (_gate) {
            if (_sessions.TryGetValue((info.Id, choice.Kind), out var loaded) && loaded.Choice != choice) {
                _sessions.Remove((info.Id, choice.Kind));
                var retired = loaded;
                loaded = null;
                if (choice.Kind != UpscaleEngineKind.OpenVinoGpu)
                    Retire(retired, dispose);
                else {
                    // A GPU model is a handle on its device's worker. The replacement opens first, so the worker is not
                    // stopped: its next page restarts it if the runtime or device changed.
                    try {
                        loaded = new LoadedModel(Load(info, choice), choice);
                        _sessions[(info.Id, choice.Kind)] = loaded;
                    } finally { Retire(retired, dispose); }
                }
            }
            if (loaded is null) {
                loaded = new LoadedModel(Load(info, choice), choice);
                _sessions[(info.Id, choice.Kind)] = loaded;
            }
            loaded.InUse++;
            return loaded;
        }
    }

    private void Release(LoadedModel loaded) {
        bool disposed;
        lock (_gate) {
            loaded.InUse--;
            loaded.LastUsedUtc = DateTime.UtcNow;
            disposed = loaded.Retired && loaded.InUse == 0;
        }
        if (disposed) {
            loaded.Model.Dispose();
            engines?.ReleaseCoreIfUnused();
        }
    }

    private static void Retire(LoadedModel loaded, List<TileModel> dispose) {
        loaded.Retired = true;
        if (loaded.InUse == 0) dispose.Add(loaded.Model);
    }

    private static void DisposeAll(List<TileModel> models) {
        foreach (var model in models) model.Dispose();
    }

    private TileModel Load(UpscaleModelInfo info, EngineChoice choice) {
        try {
            var path = ModelPathOf?.Invoke(info) ?? store.PathOf(info.Id);
            if (engines is not null && !engines.MayLoad(info, choice, path)) throw new EngineDeclinedException();
            var model = LoadEngine is not null ? LoadEngine(info, choice, path)
                : choice.Kind == UpscaleEngineKind.OnnxCpu ? OnnxTileModel.Load(path, info.InputName, choice.IntraOpThreads)
                : (engines ?? throw new InvalidOperationException($"No loader for the {choice.Kind} engine.")).Load(info, choice, path);
            logger.LogInformation("Loaded upscale model {Model} ({Type}) on {Engine} ({Device})",
                info.Id, model.HalfInput ? "Float16" : "Float", choice.Kind, choice.DeviceName);
            return model;
        } catch (Exception ex) { throw new ModelLoadException(ex); }
    }

    internal interface IStitchTarget {
        void Planned(IReadOnlyList<UpscaleTile> tiles);
        Span<byte> Row(int y);
        void Stitched(UpscaleTile tile);
        void Stopped();
    }

    internal sealed record StitchedPage(byte[] Pixels, int Width, int Height, int Bands) : IStitchTarget {
        public void Planned(IReadOnlyList<UpscaleTile> tiles) { }
        public Span<byte> Row(int y) => Pixels.AsSpan(y * Width * Bands, Width * Bands);
        public void Stitched(UpscaleTile tile) { }
        public void Stopped() { }
    }

    private sealed unsafe class NativeStitchedPage : IStitchTarget, IDisposable {
        private IntPtr _buffer;
        public NativeStitchedPage(int width, int height, int bands) {
            Width = width;
            Height = height;
            Bands = bands;
            ByteLength = (long)width * height * bands;
            _buffer = Marshal.AllocHGlobal((nint)ByteLength);
        }
        public IntPtr Buffer => _buffer;
        public long ByteLength { get; }
        public int Width { get; }
        public int Height { get; }
        public int Bands { get; }
        public void Planned(IReadOnlyList<UpscaleTile> tiles) { }
        public Span<byte> Row(int y) => new((byte*)_buffer + (long)y * Width * Bands, Width * Bands);
        public void Stitched(UpscaleTile tile) { }
        public void Stopped() { }
        public void Dispose() {
            var ptr = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
            if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
            GC.SuppressFinalize(this);
        }
        ~NativeStitchedPage() {
            var ptr = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
            if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        }
    }

    private sealed class ModelLoadException(Exception inner) : Exception(inner.Message, inner);
    private sealed class EngineDeclinedException() : Exception("The engine may not be loaded now.");
    private sealed class EngineFailedException(Exception inner, EngineChoice choice) : Exception(inner.Message, inner) {
        public EngineChoice Choice { get; } = choice;
    }

    private sealed class LoadedModel(TileModel model, EngineChoice choice) {
        public TileModel Model { get; } = model;
        public EngineChoice Choice { get; } = choice;
        public int InUse { get; set; }
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool Retired { get; set; }
    }
}
