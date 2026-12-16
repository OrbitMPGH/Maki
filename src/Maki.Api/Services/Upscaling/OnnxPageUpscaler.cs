using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Io;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Runs pages through the upscale models on whichever engine <see cref="UpscaleEngines"/> picks (a
/// <see cref="TileModel"/>; ONNX Runtime on the CPU without one). One model per engine,
/// loaded on first use and dropped by <see cref="ReleaseIfIdle"/>. Decode and encode take
/// <see cref="ImageWorkGate"/>; inference does not, the caller bounds it.
///
/// <para>
/// A page's tiles go to up to <see cref="UpscaleOptions.Threads"/> workers, each running one tile at
/// a time on one thread and taking the next when it is done. ORT's own threading splits every layer
/// of a tile into equal chunks and waits for the slowest, which on a CPU with efficiency cores is
/// the slow core at every layer; independent tiles balance themselves. Each worker holds its tile's
/// activations, so the count is capped by <see cref="WorkerBudgetBytes"/>.
/// </para>
/// </summary>
public sealed class OnnxPageUpscaler(
    UpscaleModelCatalog catalog,
    UpscaleModelStore store,
    IAppSettings settings,
    ILogger<OnnxPageUpscaler> logger,
    UpscaleEngines? engines = null) : IPageUpscaler, IReleasesWorkingMemory, IDisposable
{
    /// <summary>What the workers of one run may hold in activations (Maki 2x ONNX CPU and OpenVINO CPU).</summary>
    internal const long WorkerBudgetBytes = 240L << 20;

    /// <summary>
    /// ONNX Runtime CPU activation budget for heavy models (Real-ESRGAN, SPAN-S): 140 MiB caps 120 px tiles
    /// at 6 concurrent workers while handing remaining threads (up to <see cref="MaxHeavyIntraOpThreads"/>
    /// and never exceeding <see cref="UpscaleRun.NarrowWorkers"/>) to <c>IntraOpNumThreads</c> with
    /// <c>EnableCpuMemArena = false</c> and <c>EnableMemoryPattern = true</c>.
    /// </summary>
    internal const long HeavyOnnxWorkerBudgetBytes = 48L << 20;

    /// <summary>Upper bound on <c>IntraOpNumThreads</c> for tuned heavy ONNX CPU sessions.</summary>
    internal const int MaxHeavyIntraOpThreads = 8;

    /// <summary>
    /// Floor and ceiling on concurrent workers Maki 2x runs while another page's heavy encode (libjxl or large WebP)
    /// is active: scales with <c>threads</c> (<see cref="MakiOverlapLimit"/>) so cores stay utilized without stacking
    /// full 20-worker activations on top of the encoder, widening to full concurrency the moment that encode finishes.
    /// </summary>
    internal const int MakiOverlapWorkers = 4;
    internal const int MaxMakiOverlapWorkers = 10;

    internal static int MakiOverlapLimit(int threads) =>
        Math.Clamp((threads * 2 + 1) / 3, MakiOverlapWorkers, MaxMakiOverlapWorkers);

    /// <summary>
    /// A worker's peak per context pixel: SPAN-S measured 22 MB on 120 px contexts (fp32 activations
    /// of 48 channels in ORT's blocked layout), Real-ESRGAN 18 MB. A Maki 2x worker measured 1.08 to 1.10
    /// of the 800 bytes a pixel the retired Maki 2x HQ took (raw sessions in WSL, 7 to 21 workers); its
    /// OpenVINO stream is the ONNX Runtime figure plus 10%, an estimate. waifu2x ArtScan N2 peaked 376 MB over its session
    /// on one 280 px tile (Windows, one thread, no arena); it runs on ONNX Runtime only for the GPU checks' reference tiles.
    /// </summary>
    private static int WorkerBytesPerPixel(UpscaleModelInfo info, bool openVino) =>
        info.Id == UpscaleModelId.Maki2x ? openVino ? 960 : 870
        : info.Id == UpscaleModelId.ArtScanN2 ? 4800
        : 1600;

    /// <summary>
    /// Model metadata: the output is already cropped by this many source px per side of the context
    /// tile (Maki 2x, built by <c>distribution/upscale-models/crop_maki_2x.py</c>). Absent means 0.
    /// The crop is baked into the file for one pad, so it may not exceed <see cref="UpscaleTiling.ContextPad"/>.
    /// </summary>
    internal const string ContextCropKey = "maki.context_crop";

    /// <summary>
    /// What the host workers of a GPU page may hold in tile buffers. At a 280 px context a worker holds
    /// about 0.8 MB for Maki 2x and 4.7 MB for Real-ESRGAN's 4x output and its halving.
    /// </summary>
    internal const long GpuHostBudgetBytes = 40L << 20;

    private readonly object _gate = new();
    private readonly Lock _hooks = new();
    private readonly Dictionary<(UpscaleModelId Id, UpscaleEngineKind Kind), LoadedModel> _sessions = [];

    /// <summary>One streamed JPEG XL encode working at a time; see <see cref="StreamedJpegXlPage"/>.</summary>
    private readonly SemaphoreSlim _encoderSlot = new(1);

    /// <summary>
    /// Serialises heavy CPU encodes (libjxl and large WebP) against heavy-model CPU tile inference so neither stacks
    /// on top of ORT activations. Lock order as in <see cref="HeavyEncodeCoordinator"/>. Never taken by GPU pages,
    /// normal WebP encodes, or streamed JPEG encodes.
    /// </summary>
    private readonly SemaphoreSlim _heavyEncodeGate = new(1, 1);

    private readonly HeavyEncodeTracker _heavyTracker = new();

    /// <summary>Reusable background worker threads for tile inference and streamed encoders.</summary>
    private readonly TileWorkerPool _workerPool = new();

    /// <summary>Exposes the tracker for deterministic concurrency tests.</summary>
    internal HeavyEncodeTracker HeavyTracker => _heavyTracker;

    /// <summary>Called after each tile with its index. Tests only.</summary>
    internal Action<int>? TileCompleted { get; set; }

    /// <summary>Called with the index of each tile filled without inference. Tests only.</summary>
    internal Action<int>? TileSkipped { get; set; }

    /// <summary>Called as each tile worker of a run starts. Tests only.</summary>
    internal Action<int>? WorkerStarted { get; set; }

    /// <summary>Called with each streamed JPEG XL page before its encode starts. Tests only.</summary>
    internal Action<StreamedJpegXlPage>? StreamStarted { get; set; }

    /// <summary>Called with each streamed JPEG/WebP page before its encode starts. Tests only.</summary>
    internal Action<StreamedVipsPage>? VipsStreamStarted { get; set; }

    /// <summary>
    /// Memory reserved from <see cref="ImageWorkGate.BackgroundConversionBudgetMegabytes"/> while a
    /// narrow (background prepare-ahead) upscale runs its tiles, throttling concurrent background
    /// conversions without blocking foreground reader/preview upscales or starving conversions.
    /// </summary>
    internal const int BackgroundMemoryMegabytes = 192;

    /// <summary>How a streamed page takes its <see cref="ImageWorkGate"/> share. Tests replace it to count or hold it.</summary>
    internal Func<int, CancellationToken, Task<IDisposable>> HoldGate { get; set; } = ImageWorkGate.HoldAsync;

    /// <summary>How a narrow background upscale reserves <see cref="ImageWorkGate"/> conversion memory. Tests replace it to observe or hold the lease.</summary>
    internal Func<int, CancellationToken, Task<IDisposable>> AcquireBackgroundMemory { get; set; } = ImageWorkGate.AcquireBackgroundMemoryAsync;

    /// <summary>Which engine a model runs on, over <see cref="UpscaleEngines"/>. Tests only.</summary>
    internal Func<UpscaleModelInfo, EngineChoice>? ChooseEngine { get; set; }

    /// <summary>Loads a model for any choice, over <see cref="UpscaleEngines"/>. Tests only.</summary>
    internal Func<UpscaleModelInfo, EngineChoice, string, TileModel>? LoadEngine { get; set; }

    /// <summary>Where a model's file is, over the store. The probe child only.</summary>
    internal Func<UpscaleModelInfo, string>? ModelPathOf { get; set; }

    /// <summary>Off fills only tiles whose whole context is flat, as before the all-snap skip. Tests only.</summary>
    internal bool SkipSnappedTiles { get; set; } = true;

    public Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) =>
        UpscaleModelId.TryParse(modelId, out var id)
            ? UpscaleAsync(page, id, ct)
            : Task.FromResult(UpscaleResult.Failed(UpscaleReasons.UnknownModel));

    public Task<UpscaleResult> UpscaleAsync(byte[] page, UpscaleModelId model, CancellationToken ct) =>
        UpscaleAsync(page, model, UpscaleRun.Default, ct);

    public async Task<UpscaleResult> UpscaleAsync(byte[] page, UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        // The Settings speed test runs both stages back to back; no calibration may start beside either.
        using var foreground = run.Quiet ? null : engines?.ForegroundPage();
        return await (await StartAsync(page, model, run, ct)).FinishAsync(ct);
    }

    /// <summary>How many times <see cref="PrepareAsync"/> lets the GPU's probes run before it settles for the engine it has.</summary>
    private const int PrepareRounds = 5;

    /// <summary>
    /// Readies <paramref name="model"/> for a <paramref name="width"/> x <paramref name="height"/> page without timing
    /// anything, so a speed test measures pages and not a load: on the GPU it first waits for the probes that page still
    /// needs (the device list, the model's probe, the shape's <c>verify</c>), then loads the model on the engine the page
    /// would take and compiles its context shape. Returns that engine. A failure here is left to the page that follows.
    /// </summary>
    /// <param name="device">The device setting to prepare under instead of the stored one; null keeps the stored one.</param>
    /// <param name="quiet">Takes no foreground lease (<see cref="UpscaleRun.Quiet"/>).</param>
    internal async Task<EngineChoice> PrepareAsync(
        UpscaleModelId model, int width, int height, CancellationToken ct, string? device = null, bool quiet = false)
    {
        if (!catalog.TryGet(model, out var info) || !store.IsReady(model))
        {
            return EngineChoice.OnnxRuntime;
        }

        using var foreground = quiet ? null : engines?.ForegroundPage();
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (device is not null)
        {
            options = options with { Device = device };
        }

        var page = new GpuPage(options, width, height);
        EngineChoice Pick()
        {
            var picked = ChooseEngine?.Invoke(info) ?? engines?.Choose(info, options.Threads, options.CpuEngine, page)
                ?? EngineChoice.OnnxRuntime;
            return picked.Kind == UpscaleEngineKind.OnnxCpu && ChooseEngine is null
                ? TuneOnnxCpuChoice(picked, info, options.Threads)
                : picked;
        }

        var choice = Pick();
        for (var round = 0; round < PrepareRounds && choice.Kind != UpscaleEngineKind.OpenVinoGpu && engines is not null; round++)
        {
            var probing = engines.GpuProbing;
            if (probing.IsCompleted)
            {
                break;
            }

            await probing.WaitAsync(ct);
            choice = Pick();
        }

        if (info.GpuOnly && choice.Kind != UpscaleEngineKind.OpenVinoGpu)
        {
            return choice;
        }

        await Task.Run(() => Warm(info, choice, width, height, options.Threads, ct), ct);
        return choice;
    }

    private void Warm(UpscaleModelInfo info, EngineChoice choice, int width, int height, int threads, CancellationToken ct)
    {
        var tripwire = engines?.Arm(info, choice) ?? UpscaleEngines.Tripwire.None;
        if (tripwire == UpscaleEngines.Tripwire.Unsaved)
        {
            return;
        }

        try
        {
            LoadedModel loaded;
            try
            {
                loaded = Acquire(info, choice);
            }
            catch (ModelLoadException)
            {
                return;
            }

            try
            {
                var tile = info.Plan(width, height, tile: choice.TileSize, square: choice.SquareContext)[0];
                using var prepared = loaded.Model.Prepare(tile.ContextWidth, tile.ContextHeight, info.ModelScale,
                    Math.Max(1, Math.Min(threads, 2)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not ready {Model} on {Engine} before the speed test", info.Id, choice.Kind);
            }
            finally
            {
                Release(loaded);
            }
        }
        finally
        {
            if (tripwire == UpscaleEngines.Tripwire.Armed)
            {
                engines!.Disarm(info, choice, inferred: false);
            }
        }
    }

    public Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) =>
        UpscaleModelId.TryParse(modelId, out var id)
            ? StartAsync(page, id, run, ct)
            : Task.FromResult(PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.UnknownModel)));

    public Task<PendingUpscale> StartAsync(byte[] page, UpscaleModelId model, CancellationToken ct) =>
        StartAsync(page, model, UpscaleRun.Default, ct);

    /// <summary>Decode and inference. The colour pass and encode wait for <see cref="PendingUpscale.FinishAsync"/>.</summary>
    public async Task<PendingUpscale> StartAsync(byte[] page, UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        var owned = run.Decoded?.NativeSource;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!catalog.TryGet(model, out var info))
            {
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.UnknownModel));
            }

            if (!store.IsReady(model))
            {
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            }

            if (await GpuSkipAsync(info, run, ct) is { } skip)
            {
                return PendingUpscale.Done(skip);
            }

            // A page someone waits for: a calibration running now stops, and none starts while this one runs.
            using var foreground = run.Narrow || run.Quiet ? null : engines?.ForegroundPage();
            using var backgroundMemory = run.Narrow
                ? await AcquireBackgroundMemory(BackgroundMemoryMegabytes, ct)
                : null;

            var decoded = run.Decoded ?? await Decode(page, ct);
            UpscaleSource source;
            if (decoded.NativeSource is { } native)
            {
                source = native;
                owned = native;
            }
            else if (decoded.Source is { } managed)
            {
                source = managed;
            }
            else
            {
                logger.LogDebug("Skipped upscaling a page with {Model}: {Reason}", model, decoded.SkipReason);
                return PendingUpscale.Done(UpscaleResult.Skipped(decoded.SkipReason ?? UpscaleReasons.Unreadable));
            }

            var grey = source.Bands == 1 || UpscalePixels.IsGreyscale(source.Pixels);
            var luma = source.Bands == 1 || (grey && UpscalePixels.IsExactGrey(source.Pixels));
            var options = await UpscaleOptions.LoadAsync(settings, ct);
            if (run.Device is { } device)
            {
                options = options with { Device = device };
            }

            var threads = options.Threads;
            var outWidth = source.Width * info.OutputScale;
            var outHeight = source.Height * info.OutputScale;
            var wantsJpegXl = !grey && options.JpegXl && ImageCodec.FitsJpegXl(outWidth, outHeight);
            if (wantsJpegXl)
            {
                if (run.JpegXl?.Invoke() ?? true)
                {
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
            if (VipsStream.IsAvailable && CanStreamVips(info))
            {
                var streamed = await StartStreamedVipsAsync(source, owned, info, grey, luma, threads, options, model, run, ct);
                owned = null;
                return streamed;
            }

            var whole = await StartWholeAsync(source, owned, info, grey, luma, threads, options, options.JpegXl, model, run, gpu: true, ct);
            owned = null;
            return whole;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static bool CanStreamVips(UpscaleModelInfo info) =>
        info.ModelScale == info.OutputScale || info.ModelScale == info.OutputScale * 2;

    /// <summary>The page's pixels, converted to sRGB, under <see cref="ImageWorkGate"/>; or why it cannot be upscaled.</summary>
    public async Task<DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) => await Decode(page, ct);

    private static async Task<DecodedPage> Decode(byte[] page, CancellationToken ct)
    {
        var (source, skip) = await ImageWorkGate.RunAsync(
            () => Task.FromResult(ImageCodec.DecodeForUpscaleNative(page, preserveGrey: true)), ImageWorkGate.Weigh(page), ct);
        return source is not null ? new DecodedPage(source) : new DecodedPage(null, skip);
    }

    /// <summary>
    /// libjxl threads for a page's JPEG XL encode: on a GPU or when a compact CPU page defers its encode until
    /// tiles finish, ORT is idle so libjxl uses up to <see cref="MaxGpuEncodeThreads"/> threads (1.5x faster,
    /// identical bytes); when streaming concurrently with CPU tiles on a tall multi-strip page, it stays on one.
    /// </summary>
    internal static int EncodeThreads(EngineChoice choice, int threads, bool deferred = false) =>
        choice.Kind == UpscaleEngineKind.OpenVinoGpu || deferred
            ? Math.Clamp(threads, 1, MaxGpuEncodeThreads)
            : 1;

    internal const int MaxGpuEncodeThreads = 6;

    /// <summary>Tells the run, and <paramref name="chosen"/>, which engine the tiles start on.</summary>
    private static void Started(UpscaleRun run, EngineChoice choice, UpscaleSource source, Action<EngineChoice>? chosen)
    {
        chosen?.Invoke(choice);
        run.Started?.Invoke(new UpscaleStarted(choice.Kind.ToString(), choice.Kind == UpscaleEngineKind.OpenVinoGpu,
            (long)source.Width * source.Height));
    }

    private static int EffectiveThreads(int threads, UpscaleRun run) =>
        run.NarrowNow ? UpscaleRun.NarrowWorkers(threads) : threads;

    /// <summary>The tiles into one buffer for the whole page; <see cref="FinishAsync"/> colours and encodes it.</summary>
    /// <param name="gpu">Whether the GPU may run it; not after the GPU already failed this page.</param>
    private async Task<PendingUpscale> StartWholeAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options, bool jpegXl, UpscaleModelId model,
        UpscaleRun run, bool gpu, CancellationToken ct)
    {
        NativeStitchedPage stitched;
        var chosenChoice = EngineChoice.OnnxRuntime;
        try
        {
            stitched = await Task.Run(() => RunNative(source, info, threads, options, gpu, luma, ct, run,
                choice => chosenChoice = choice), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            owned?.Dispose();
            throw;
        }
        catch (ModelLoadException ex)
        {
            owned?.Dispose();
            logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
        }
        catch (GpuRequiredException ex)
        {
            owned?.Dispose();
            logger.LogDebug("Skipped upscaling a page with {Model}: the GPU did not take it ({Why})", model, ex.Message);
            return PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.GpuUnavailable));
        }
        catch (Exception ex)
        {
            owned?.Dispose();
            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }

        return new PendingUpscale(finish => FinishAsync(source, owned, stitched, grey, luma, threads, jpegXl, chosenChoice, model, run, finish));
    }

    /// <summary>
    /// A colour page that will be JPEG XL, encoded strip by strip while its tiles run, so the whole upscaled page
    /// never sits in one buffer. The finish waits for the strips the tiles completed last. A failed encode has no
    /// pixels left to fall back on, so the page is run again whole, which can still fall back to WebP. So is a page
    /// whose engine failed, on the next engine.
    /// </summary>
    private async Task<PendingUpscale> StartStreamedAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, int threads, UpscaleOptions options, UpscaleModelId model, UpscaleRun run,
        CancellationToken ct)
    {
        var page = new StreamedJpegXlPage(source, info.OutputScale, _encoderSlot,
            () => EffectiveThreads(threads, run), HoldGate, _heavyEncodeGate, _heavyTracker);
        StreamStarted?.Invoke(page);
        page.StartEncode(_workerPool.Run);
        var isLightLowThread = info.Id == UpscaleModelId.Maki2x && threads <= MakiOverlapWorkers;
        var deferCompact = page.CanDeferOnCpu && !isLightLowThread;
        try
        {
            await Task.Run(() => RunInto(page, bands: 3, source, info, threads, options.CpuEngine, Gpu(options, source), run, rerun: false, ct,
                choice =>
                {
                    if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
                    {
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run)), useHeavyGate: false);
                    }
                    else if (deferCompact)
                    {
                        page.DeferEncode();
                    }
                    else
                    {
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run)), useHeavyGate: !isLightLowThread);
                    }
                },
                (choice, lease) =>
                {
                    if (deferCompact)
                    {
                        page.EngineChosen(EncodeThreads(choice, EffectiveThreads(threads, run), deferred: true),
                            useHeavyGate: true, heavyLease: lease, markTilesDone: true);
                    }
                    else if (!isLightLowThread)
                    {
                        page.TransferHeavyGate(lease);
                    }
                    else
                    {
                        lease?.Dispose();
                    }
                }), ct);
        }
        catch (Exception ex)
        {
            // The encode stops with a cancellation, so only libjxl's own failures ever fault it (EncodeFailure).
            page.Fail(ex as OperationCanceledException ?? new OperationCanceledException("The page's tiles failed.", ex));
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                owned?.Dispose();
                throw;
            }

            if (EncodeFailure(page.Encoded) is { } failed)
            {
                return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, failed, ct);
            }

            if (ex is EngineFailedException engine)
            {
                return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, failure: null, ct,
                    gpu: engine.Choice.Kind != UpscaleEngineKind.OpenVinoGpu);
            }

            owned?.Dispose();
            if (ex is ModelLoadException)
            {
                logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            }

            if (ex is GpuRequiredException)
            {
                logger.LogDebug("Skipped upscaling a page with {Model}: the GPU did not take it ({Why})", model, ex.Message);
                return PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.GpuUnavailable));
            }

            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }

        _ = page.Encoded.ContinueWith(_ => page.Dispose(), TaskScheduler.Default);
        if (EncodeFailure(page.Encoded) is { } early)
        {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            return await RetryWholeAsync(source, owned, info, grey: false, luma: false, threads, options, jpegXl: true, model, run, early, ct);
        }

        return new PendingUpscale(finish => FinishStreamedAsync(page, source, owned, info, threads, options, model, run, finish));
    }

    /// <summary>
    /// A non-JXL page (tall JPEG q90 or WebP), streamed strip by strip into libvips while its tiles run,
    /// avoiding a whole-page native stitch buffer. A failed encode or engine failure falls back to running whole.
    /// </summary>
    private async Task<PendingUpscale> StartStreamedVipsAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        var page = new StreamedVipsPage(source, info.OutputScale, grey, luma, _encoderSlot,
            () => EffectiveThreads(threads, run), HoldGate, _heavyEncodeGate, _heavyTracker);
        VipsStreamStarted?.Invoke(page);
        page.StartEncode(_workerPool.Run);
        var gateHeavy = page.RequiresHeavyGate && (info.Id != UpscaleModelId.Maki2x || threads > MakiOverlapWorkers);
        try
        {
            await Task.Run(() => RunInto(page, bands: luma ? 1 : 3, source, info, threads, options.CpuEngine, Gpu(options, source),
                run, rerun: false, ct,
                choice => page.ConfigureHeavyGate(choice.Kind != UpscaleEngineKind.OpenVinoGpu && gateHeavy),
                (_, lease) =>
                {
                    if (gateHeavy)
                    {
                        page.TransferHeavyGate(lease);
                    }
                    else
                    {
                        lease?.Dispose();
                    }
                }), ct);
        }
        catch (Exception ex)
        {
            page.Fail(ex as OperationCanceledException ?? new OperationCanceledException("The page's tiles failed.", ex));
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                owned?.Dispose();
                throw;
            }

            if (EncodeFailure(page.Encoded) is { } failed)
            {
                return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, failed, ct);
            }

            if (ex is EngineFailedException engine)
            {
                return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, failure: null, ct,
                    gpu: engine.Choice.Kind != UpscaleEngineKind.OpenVinoGpu);
            }

            owned?.Dispose();
            if (ex is ModelLoadException)
            {
                logger.LogInformation(ex.InnerException, "Upscale model {Model} could not be loaded", model);
                return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.ModelUnavailable));
            }

            if (ex is GpuRequiredException)
            {
                logger.LogDebug("Skipped upscaling a page with {Model}: the GPU did not take it ({Why})", model, ex.Message);
                return PendingUpscale.Done(UpscaleResult.Skipped(UpscaleReasons.GpuUnavailable));
            }

            logger.LogInformation(ex, "Upscaling a {Width}x{Height} page with {Model} failed", source.Width, source.Height, model);
            return PendingUpscale.Done(UpscaleResult.Failed(UpscaleReasons.InferenceFailed));
        }

        _ = page.Encoded.ContinueWith(_ => page.Dispose(), TaskScheduler.Default);
        if (EncodeFailure(page.Encoded) is { } early)
        {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            return await RetryWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl: false, model, run, early, ct);
        }

        return new PendingUpscale(finish => FinishStreamedVipsAsync(page, source, owned, info, grey, luma, threads, options, model, run, finish));
    }

    /// <summary>The encode's own failure, or null when it has not failed or only stopped because the page did.</summary>
    private static Exception? EncodeFailure(Task<UpscaledImage> encoded) =>
        encoded.IsFaulted && encoded.Exception?.InnerException is { } ex and not OperationCanceledException ? ex : null;

    /// <param name="failure">The encode's failure, logged; null when the engine failed, which logged itself.</param>
    /// <param name="gpu">False after the GPU failed this page, which then runs on the CPU.</param>
    private Task<PendingUpscale> RetryWholeAsync(
        UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads, UpscaleOptions options,
        bool jpegXl, UpscaleModelId model, UpscaleRun run, Exception? failure, CancellationToken ct, bool gpu = true)
    {
        if (failure is not null)
        {
            logger.LogInformation(failure, "Streaming a {Width}x{Height} page from {Model} failed; upscaling it again whole",
                source.Width, source.Height, model);
        }

        return StartWholeAsync(source, owned, info, grey, luma, threads, options, jpegXl, model, run, gpu, ct);
    }

    /// <remarks>
    /// Readers who said no to JPEG XL only after the tiles started get the page converted on each GET, as any JPEG XL
    /// page is: converting it here would store a second lossy generation under the name of a direct encode.
    /// </remarks>
    private async Task<UpscaleResult> FinishStreamedAsync(
        StreamedJpegXlPage page, UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, int threads, UpscaleOptions options,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        try
        {
            UpscaledImage encoded;
            var clock = Stopwatch.StartNew();
            await using (ct.Register(() => page.Fail(new OperationCanceledException(ct))))
            {
                try
                {
                    encoded = await page.Encoded;
                    logger.LogDebug("Finished a {Width}x{Height} streamed JPEG XL page {Ms} ms after its tiles", source.Width * info.OutputScale,
                        source.Height * info.OutputScale, clock.ElapsedMilliseconds);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
                    page.Dispose();
                    // The tiles run again in the finish, beside the next page's: rare enough not to matter.
                    var transfer = owned;
                    owned = null;
                    var pending = await RetryWholeAsync(source, transfer, info, grey: false, luma: false, threads, options, jpegXl: true,
                        model, run, ex, ct);
                    return await pending.FinishAsync(ct);
                }
            }

            ct.ThrowIfCancellationRequested();
            return UpscaleResult.Ready(encoded);
        }
        finally
        {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            owned?.Dispose();
        }
    }

    private async Task<UpscaleResult> FinishStreamedVipsAsync(
        StreamedVipsPage page, UpscaleSource source, NativeRaster? owned, UpscaleModelInfo info, bool grey, bool luma, int threads,
        UpscaleOptions options, UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        try
        {
            UpscaledImage encoded;
            var clock = Stopwatch.StartNew();
            await using (ct.Register(() => page.Fail(new OperationCanceledException(ct))))
            {
                try
                {
                    encoded = await page.Encoded;
                    logger.LogDebug("Finished a {Width}x{Height} streamed {Extension} page {Ms} ms after its tiles",
                        source.Width * info.OutputScale, source.Height * info.OutputScale, encoded.Extension, clock.ElapsedMilliseconds);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
                    page.Dispose();
                    var transfer = owned;
                    owned = null;
                    var pending = await RetryWholeAsync(source, transfer, info, grey, luma, threads, options, jpegXl: false,
                        model, run, ex, ct);
                    return await pending.FinishAsync(ct);
                }
            }

            ct.ThrowIfCancellationRequested();
            return UpscaleResult.Ready(encoded);
        }
        finally
        {
            await page.Encoded.ContinueWith(_ => { }, TaskScheduler.Default);
            page.Dispose();
            owned?.Dispose();
        }
    }

    private async Task<UpscaleResult> FinishAsync(
        UpscaleSource source, NativeRaster? owned, NativeStitchedPage stitched, bool grey, bool luma, int threads, bool jpegXl, EngineChoice choice,
        UpscaleModelId model, UpscaleRun run, CancellationToken ct)
    {
        try
        {
            threads = EffectiveThreads(threads, run);
            var fromGpu = choice.Kind == UpscaleEngineKind.OpenVinoGpu;

            // The slot a streamed page holds from its first strip to its last, taken before the colour pass so the next
            // page's first strip never gets in first: its encode then starts after this one, as when every encode ran
            // in its page's finish, and its tiles carry on meanwhile.
            await _encoderSlot.WaitAsync(ct);
            var clock = Stopwatch.StartNew();
            try
            {
                var outputWeight = ImageWorkGate.Weigh(stitched.Width, stitched.Height);
                if (luma)
                {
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
                    () => ImageCodec.EncodeUpscaled(stitched.Buffer, stitched.ByteLength, stitched.Width, stitched.Height, grey, jpegXl,
                        encodeThreads), ct);
                logger.LogDebug("Finished a {Width}x{Height} upscaled page as {Extension} in {Ms} ms on {Threads} encode threads",
                    stitched.Width, stitched.Height, encoded.Extension, clock.ElapsedMilliseconds, encodeThreads);
                return UpscaleResult.Ready(encoded);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Encoding an upscaled page from {Model} failed", model);
                return UpscaleResult.Failed(UpscaleReasons.EncodeFailed);
            }
            finally
            {
                _encoderSlot.Release();
            }
        }
        finally
        {
            stitched.Dispose();
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Runs a whole-buffer encode under <see cref="ImageWorkGate"/> and, when <paramref name="needHeavy"/> is set,
    /// <see cref="_heavyEncodeGate"/> without ever holding one while waiting on the other.
    /// </summary>
    private async Task<T> RunWithGateAndHeavyAsync<T>(int weight, bool needHeavy, Func<T> work, CancellationToken ct)
    {
        if (!needHeavy)
        {
            using var gate = await HoldGate(weight, ct);
            return work();
        }

        while (true)
        {
            await _heavyEncodeGate.WaitAsync(ct);
            using var heavy = new SemaphoreLease(_heavyEncodeGate);
            var gateTask = HoldGate(weight, ct);
            if (gateTask.IsCompleted)
            {
                using var gate = await gateTask;
                using var tracked = _heavyTracker.Enter();
                return work();
            }

            heavy.Dispose();
            using var waitedGate = await gateTask;
            if (_heavyEncodeGate.Wait(0))
            {
                using var acquiredHeavy = new SemaphoreLease(_heavyEncodeGate);
                using var tracked = _heavyTracker.Enter();
                return work();
            }
        }
    }

    /// <summary>Disposes every session nothing has used for <paramref name="idleFor"/>. Returns how many went.</summary>
    public int ReleaseIfIdle(TimeSpan idleFor)
    {
        var released = 0;
        var allIdle = false;
        var unloaded = new List<(UpscaleModelId Id, LoadedModel Loaded, double Minutes)>();
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var (key, loaded) in _sessions.ToList())
            {
                if (loaded.InUse > 0 || now - loaded.LastUsedUtc < idleFor)
                {
                    continue;
                }

                _sessions.Remove(key);
                unloaded.Add((key.Id, loaded, (now - loaded.LastUsedUtc).TotalMinutes));
            }

            allIdle = _sessions.Values.All(loaded => loaded.InUse == 0);
        }

        // Out of the lock: a GPU model's dispose can stop its worker child, which waits up to seconds,
        // and every acquire and diagnostics read would wait behind it. Nothing can reach these any more.
        foreach (var (id, loaded, minutes) in unloaded)
        {
            loaded.Model.Dispose();
            released++;
            logger.LogInformation("Unloaded upscale model {Model} after {Minutes:F0} idle minute(s)", id, minutes);
        }

        if (allIdle)
        {
            _workerPool.Trim();
        }

        engines?.ReleaseCoreIfUnused();
        return released;
    }

    /// <summary>
    /// Frees what each idle model can rebuild for its next page (OpenVINO's compiled model) and drops any
    /// idle pooled tile buffers. The worker calls it once the queue has been empty a while. True when an
    /// engine compile was freed.
    /// </summary>
    public bool ReleaseWorkingMemory()
    {
        var released = false;
        var allIdle = false;
        lock (_gate)
        {
            allIdle = true;
            foreach (var loaded in _sessions.Values)
            {
                if (loaded.InUse == 0)
                {
                    released |= loaded.Model.ReleaseWorkingMemory();
                    loaded.Model.ReleaseTileBuffers();
                }
                else
                {
                    allIdle = false;
                }
            }
        }

        if (allIdle)
        {
            _workerPool.Trim();
        }

        return released;
    }

    /// <summary>
    /// Drops pooled worker buffers on every idle model so the worker's drain collect reclaims them without
    /// scheduling a second blocking collection later. True when any buffers were freed.
    /// </summary>
    public bool ReleaseTileBuffers()
    {
        var released = false;
        var allIdle = false;
        lock (_gate)
        {
            allIdle = true;
            foreach (var loaded in _sessions.Values)
            {
                if (loaded.InUse == 0)
                {
                    released |= loaded.Model.ReleaseTileBuffers();
                }
                else
                {
                    allIdle = false;
                }
            }
        }

        if (allIdle)
        {
            _workerPool.Trim();
        }

        return released;
    }

    /// <summary>Whether a loaded model holds memory <see cref="ReleaseWorkingMemory"/> could free (OpenVINO's compile).</summary>
    public bool HoldsWorkingMemory
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Values.Any(loaded => loaded.Model.HoldsWorkingMemory);
            }
        }
    }

    /// <summary>
    /// Drops the model's session so its file can be deleted. A run still using it keeps it until it
    /// finishes; the next run loads the file again.
    /// </summary>
    public void ReleaseModel(UpscaleModelId id)
    {
        var dispose = new List<TileModel>();
        lock (_gate)
        {
            foreach (var key in _sessions.Keys.Where(k => k.Id == id).ToList())
            {
                _sessions.Remove(key, out var loaded);
                Retire(loaded!, dispose);
            }
        }

        DisposeAll(dispose);
        engines?.ReleaseCoreIfUnused();
    }

    public void Dispose()
    {
        _workerPool.Dispose();
        var dispose = new List<TileModel>();
        lock (_gate)
        {
            foreach (var loaded in _sessions.Values)
            {
                Retire(loaded, dispose);
            }

            _sessions.Clear();
        }

        DisposeAll(dispose);
        engines?.ReleaseCoreIfUnused();
    }

    internal bool IsLoaded(UpscaleModelId id)
    {
        lock (_gate)
        {
            return _sessions.Keys.Any(k => k.Id == id);
        }
    }

    /// <summary>
    /// For <c>GET system/memory</c>: the engine and device of each loaded model, its compiled shape and compile count,
    /// and each GPU worker with its own memory.
    /// </summary>
    internal object Diagnostics()
    {
        object[] models;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            models = _sessions.Select(pair => (object)new
            {
                model = pair.Key.Id.Value,
                engine = pair.Value.Choice.Kind.ToString(),
                device = pair.Value.Choice.DeviceName,
                compiledShape = pair.Value.Model.CompiledShape is { } shape ? $"{shape.Width}x{shape.Height}" : null,
                compiles = pair.Value.Model.Compiles,
                inUse = pair.Value.InUse,
                idleSeconds = pair.Value.InUse > 0 ? (long?)null : (long)(now - pair.Value.LastUsedUtc).TotalSeconds,
            }).ToArray();
        }

        return new { models, gpuWorkers = engines?.GpuWorkers() ?? [] };
    }

    /// <summary>The model loaded for <paramref name="id"/> on <paramref name="kind"/>, or null. Tests only.</summary>
    internal TileModel? LoadedModelOf(UpscaleModelId id, UpscaleEngineKind kind)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue((id, kind), out var loaded) ? loaded.Model : null;
        }
    }

    /// <param name="luma">
    /// Stitch one band, the luma of the model output, instead of RGB. Only for an exact-grey source
    /// (<see cref="UpscalePixels.IsExactGrey"/>), where it equals the colour pass and band average.
    /// </param>
    /// <param name="options">The settings, which let the GPU step run; null keeps the page off the GPU.</param>
    internal StitchedPage Run(Raster source, UpscaleModelInfo info, int threads, bool luma, CancellationToken ct,
        UpscaleRun? run = null, string? cpuEngine = null, UpscaleOptions? options = null)
    {
        var scale = info.OutputScale;
        var width = source.Width * scale;
        var height = source.Height * scale;
        var bands = luma ? 1 : 3;
        if ((long)width * height * bands > Array.MaxLength)
        {
            throw new InvalidDataException("The upscaled page does not fit in one buffer.");
        }

        var page = new StitchedPage(new byte[width * height * bands], width, height, bands);
        RunInto(page, bands, source, info, threads, options?.CpuEngine ?? cpuEngine, options is null ? null : Gpu(options, source),
            run ?? UpscaleRun.Default, rerun: true, ct);
        return page;
    }

    private static GpuPage Gpu(UpscaleOptions options, UpscaleSource source) => new(options, source.Width, source.Height);

    public async Task<UpscaleResult?> PrecheckAsync(string modelId, UpscaleRun run, CancellationToken ct) =>
        catalog.TryGet(modelId, out var info) && store.IsReady(info.Id) ? await GpuSkipAsync(info, run, ct) : null;

    /// <summary>
    /// The skip for a page of GPU-only <paramref name="info"/> the GPU would not take now; null for any other model. Its pages
    /// all take one shape, so the answer is known before the page is read or decoded.
    /// </summary>
    private async Task<UpscaleResult?> GpuSkipAsync(UpscaleModelInfo info, UpscaleRun run, CancellationToken ct)
    {
        if (!info.GpuOnly)
        {
            return null;
        }

        var current = await UpscaleOptions.LoadAsync(settings, ct);
        if (GpuDeclines(info, run.Device is { } asked ? current with { Device = asked } : current) is not { } why)
        {
            return null;
        }

        logger.LogDebug("Skipped upscaling a page with {Model}: the GPU did not take it ({Why})", info.Id, why);
        return UpscaleResult.Skipped(UpscaleReasons.GpuUnavailable);
    }

    /// <summary>
    /// Why the GPU step would not take a page of GPU-only <paramref name="info"/> now, or null when it would. Asks as a page
    /// does, so whatever check is missing is scheduled. Always null with a forced engine (tests and probes).
    /// </summary>
    private string? GpuDeclines(UpscaleModelInfo info, UpscaleOptions options)
    {
        if (ChooseEngine is not null)
        {
            return null;
        }

        if (engines is null)
        {
            return "noEngines";
        }

        var page = new GpuPage(options, UpscaleModelPlans.LatticeInterior, UpscaleModelPlans.LatticeInterior);
        return engines.Choose(info, options.Threads, options.CpuEngine, page).Kind == UpscaleEngineKind.OpenVinoGpu
            ? null
            : page.Declined ?? "cpu";
    }

    private NativeStitchedPage RunNative(UpscaleSource source, UpscaleModelInfo info, int threads, UpscaleOptions options, bool gpu, bool luma,
        CancellationToken ct, UpscaleRun run, Action<EngineChoice> chosen)
    {
        var scale = info.OutputScale;
        var width = source.Width * scale;
        var height = source.Height * scale;
        var bands = luma ? 1 : 3;
        var byteLength = (long)width * height * bands;
        if (byteLength > Array.MaxLength)
        {
            throw new InvalidDataException("The upscaled page does not fit in one buffer.");
        }

        var page = new NativeStitchedPage(width, height, bands);
        try
        {
            RunInto(page, bands, source, info, threads, options.CpuEngine, gpu ? Gpu(options, source) : null, run, rerun: true, ct, chosen);
            return page;
        }
        catch
        {
            page.Dispose();
            throw;
        }
    }

    /// <param name="rerun">
    /// When the engine fails, run the page again on the next one into the same <paramref name="output"/>, which every
    /// tile overwrites. Off for a streamed page, whose strips may be encoded already: it throws
    /// <see cref="EngineFailedException"/> and the caller runs it again whole.
    /// </param>
    /// <param name="gpu">The page for the GPU step; null keeps it on the CPU. A GPU failure reruns it with null.</param>
    /// <param name="chosen">Called with the engine as the tiles start on it, again on a rerun.</param>
    private void RunInto(
        IStitchTarget output, int bands, UpscaleSource source, UpscaleModelInfo info, int threads, string? cpuEngine, GpuPage? gpu,
        UpscaleRun run, bool rerun, CancellationToken ct, Action<EngineChoice>? chosen = null,
        Action<EngineChoice, IDisposable?>? transferHeavyGate = null)
    {
        // Set when OpenVINO may not be entered for this page at all; nothing was loaded or stitched yet then.
        EngineChoice? instead = null;
        string? gpuFailed = null;
        while (true)
        {
            var choice = instead ?? ChooseEngine?.Invoke(info) ?? engines?.Choose(info, threads, cpuEngine, gpu) ?? EngineChoice.OnnxRuntime;
            if (choice.Kind == UpscaleEngineKind.OnnxCpu && ChooseEngine is null)
            {
                choice = TuneOnnxCpuChoice(choice, info, threads);
            }

            var declined = choice.Kind == UpscaleEngineKind.OpenVinoGpu ? null : gpu?.Declined ?? gpuFailed;
            if (info.GpuOnly && choice.Kind != UpscaleEngineKind.OpenVinoGpu && ChooseEngine is null)
            {
                throw new GpuRequiredException(declined ?? "cpu");
            }

            if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
            {
                // A GPU failure reruns the page on the next engine, never on the GPU again.
                gpu = null;
            }

            var tripwire = engines?.Arm(info, choice) ?? UpscaleEngines.Tripwire.None;
            if (tripwire == UpscaleEngines.Tripwire.Unsaved)
            {
                instead = EngineChoice.OnnxRuntime;
                continue;
            }

            var inferred = false;
            try
            {
                LoadedModel loaded;
                try
                {
                    loaded = Acquire(info, choice);
                }
                catch (ModelLoadException ex) when (ex.InnerException is EngineDeclinedException)
                {
                    instead = EngineChoice.OnnxRuntime;
                    continue;
                }
                catch (ModelLoadException ex) when (EngineFailed(info, choice, ex.InnerException!, null))
                {
                    if (rerun)
                    {
                        continue;
                    }

                    throw new EngineFailedException(ex.InnerException!, choice);
                }

                SemaphoreLease? heavyLease = null;
                try
                {
                    // Heavy CPU models take the heavy-encode gate for the full tile stage; Maki 2x caps its
                    // overlap workers dynamically via _heavyTracker instead of blocking idle behind an encode.
                    if (choice.Kind != UpscaleEngineKind.OpenVinoGpu && info.Id != UpscaleModelId.Maki2x)
                    {
                        heavyLease = AcquireHeavyGate(ct);
                    }

                    Started(run, choice, source, chosen);
                    inferred = RunTiles(loaded, source, info, threads, output, bands, run, declined, ct);
                    if (choice.Kind != UpscaleEngineKind.OpenVinoGpu && transferHeavyGate is not null)
                    {
                        var transfer = heavyLease;
                        heavyLease = null;
                        transferHeavyGate(choice, transfer);
                    }

                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && EngineFailed(info, choice, ex, loaded))
                {
                    if (choice.Kind == UpscaleEngineKind.OpenVinoGpu)
                    {
                        gpuFailed = $"failed: {ex.Message}";
                    }

                    if (!rerun)
                    {
                        throw new EngineFailedException(ex, choice);
                    }
                }
                finally
                {
                    heavyLease?.Dispose();
                    Release(loaded);
                }
            }
            finally
            {
                // Any way out but a native crash: done, cancelled, abandoned or failed. Only a page that ran an inference confirms it.
                if (tripwire == UpscaleEngines.Tripwire.Armed)
                {
                    engines!.Disarm(info, choice, inferred);
                }
            }
        }
    }

    /// <summary>
    /// Whether the engine, not the page or the model, failed: <see cref="UpscaleEngines.Failed"/> then marks the
    /// configuration so the next choice skips it, and a loaded model is retired. Never with a forced choice, which
    /// would choose the same engine again.
    /// </summary>
    private bool EngineFailed(UpscaleModelInfo info, EngineChoice choice, Exception error, LoadedModel? loaded)
    {
        if (ChooseEngine is not null || engines is null || !engines.Failed(info, choice, error))
        {
            return false;
        }

        if (loaded is not null)
        {
            lock (_gate)
            {
                if (_sessions.TryGetValue((info.Id, choice.Kind), out var current) && current == loaded)
                {
                    _sessions.Remove((info.Id, choice.Kind));
                    loaded.Retired = true;
                }
            }
        }

        return true;
    }

    /// <param name="declined">Why the GPU step sent the page here, for the Debug line; null when it did not.</param>
    /// <returns>Whether any tile was inferred; false when every tile was filled.</returns>
    private bool RunTiles(
        LoadedModel loaded, UpscaleSource source, UpscaleModelInfo info, int threads, IStitchTarget output, int bands, UpscaleRun run,
        string? declined, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var choice = loaded.Choice;
        var model = loaded.Model;
        var tiles = info.Plan(source.Width, source.Height, tile: choice.TileSize, square: choice.SquareContext);
        var scale = info.OutputScale;
        output.Planned(tiles);
        var flats = Flats(source, info, tiles, ct);
        var inferred = flats.Count(flat => flat is null);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A streamed page holds tiles back until its encoder catches up, and must let them go when they stop.
        using var stopped = stop.Token.Register(output.Stopped);

        // Flat tiles are filled in tile order with the rest, not all first, so the page is stitched from the top.
        bool Fill(int i)
        {
            if (flats[i] is not { } flat)
            {
                return false;
            }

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
            gpu ? GpuHostWorkers(threads, tiles[0], info, model.ContextCrop)
            : Math.Min(maxForThreads, MaxWorkers(tiles[0], info, choice.Kind == UpscaleEngineKind.OpenVinoCpu)),
            inferred);
        if (full == 0)
        {
            for (var i = 0; i < tiles.Count; i++)
            {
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
        if (!gpu)
        {
            full = Math.Max(1, Math.Min(full, page.Concurrency));
        }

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

        void Work()
        {
            try
            {
                Report(WorkerStarted, 0);
                using var buffers = page.CreateBuffers(model, contextWidth, contextHeight, info.ModelScale, scale);
                using var runner = page.CreateRunner(buffers, stop.Token);
                while (!stop.IsCancellationRequested)
                {
                    var n = Interlocked.Increment(ref next);
                    if (n >= tiles.Count)
                    {
                        return;
                    }

                    if (Fill(n))
                    {
                        continue;
                    }

                    RunTile(runner, buffers, model.ContextCrop, source, info, tiles[n], output, bands, stop.Token);
                    output.Stitched(tiles[n]);
                    Report(TileCompleted, n);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                stop.Cancel();
            }
        }

        // The calling thread is the first worker. A narrow page gets the rest once a reader waits on it.
        var helpers = new List<Task>(full - 1);
        var closed = false;
        var heavyRegistrations = new List<IDisposable>(2);

        void StartHelpers(int upTo)
        {
            lock (helpers)
            {
                if (closed)
                {
                    return;
                }

                while (helpers.Count < upTo - 1)
                {
                    helpers.Add(_workerPool.Run(Work));
                }
            }
        }

        void RegisterHeavyIdle()
        {
            lock (helpers)
            {
                if (closed)
                {
                    return;
                }
            }

            var reg = _heavyTracker.RegisterIdle(() => StartHelpers(TargetWorkers()));
            var disposeNow = false;
            lock (helpers)
            {
                if (closed)
                {
                    disposeNow = true;
                }
                else
                {
                    heavyRegistrations.Add(reg);
                }
            }

            if (disposeNow)
            {
                reg.Dispose();
            }
        }

        // Every helper that started is joined before the caller frees the model or the stitched page.
        var widen = default(CancellationTokenRegistration);
        try
        {
            StartHelpers(workers);
            widen = workers < full
                ? run.Widen.Register(() =>
                {
                    if (capMakiOverlap && full > overlapLimit && _heavyTracker.IsActive)
                    {
                        StartHelpers(Math.Min(full, overlapLimit));
                        RegisterHeavyIdle();
                    }
                    else
                    {
                        StartHelpers(full);
                    }
                })
                : default;
            if (cappedByHeavy)
            {
                RegisterHeavyIdle();
            }

            Work();
        }
        catch
        {
            stop.Cancel();
            throw;
        }
        finally
        {
            widen.Dispose();
            Task[] started;
            IDisposable[] regsToDispose;
            lock (helpers)
            {
                closed = true;
                started = [.. helpers];
                regsToDispose = [.. heavyRegistrations];
                heavyRegistrations.Clear();
            }

            foreach (var reg in regsToDispose)
            {
                reg.Dispose();
            }

            Task.WaitAll(started);
            // Reusable worker threads do not exit at page end, so purge allocator dirty extents explicitly.
            NativeHeap.PurgeAllocator();
        }

        ct.ThrowIfCancellationRequested();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        logger.LogDebug(
            "Upscaled the tiles of a {Width}x{Height} page with {Model} on {Engine} ({Device}{Declined}): {Inferred} of {Tiles} tiles at {ContextWidth}x{ContextHeight} on {Workers} workers in {Ms} ms, {PrepareMs} ms of it readying the model{Compiled}",
            source.Width, source.Height, info.Id, choice.Kind, choice.DeviceName, declined is null ? "" : $", GPU not used: {declined}",
            inferred, tiles.Count, contextWidth, contextHeight, workers, clock.ElapsedMilliseconds, prepared, compiled ? " with a compile" : "");
        return true;
    }

    /// <summary>Each tile's fill value when it is filled without inference, null when it is inferred.</summary>
    private byte?[] Flats(UpscaleSource source, UpscaleModelInfo info, IReadOnlyList<UpscaleTile> tiles, CancellationToken ct)
    {
        var flats = new byte?[tiles.Count];
        for (var i = 0; i < tiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (FlatValue(source, info, tiles[i]) is { } flat)
            {
                flats[i] = flat;
            }
            else if (SkipSnappedTiles && AllSnap(source, info, tiles[i]) is { } snapped)
            {
                flats[i] = snapped;
            }
        }

        return flats;
    }

    /// <summary>How many tiles of <paramref name="source"/> a run on <paramref name="plan"/> infers.</summary>
    internal int InferredTiles(Raster source, UpscaleModelInfo info, EngineChoice plan)
    {
        var tiles = info.Plan(source.Width, source.Height, tile: plan.TileSize, square: plan.SquareContext);
        return Flats(source, info, tiles, CancellationToken.None).Count(flat => flat is null);
    }

    /// <summary>How many tiles of this shape may run at once inside the engine's activation budget.</summary>
    internal static int MaxWorkers(UpscaleTile tile, UpscaleModelInfo info, bool openVino = false)
    {
        var budget = openVino || info.Id == UpscaleModelId.Maki2x
            ? WorkerBudgetBytes
            : HeavyOnnxWorkerBudgetBytes;
        return (int)Math.Max(1, budget / ((long)tile.ContextWidth * tile.ContextHeight * WorkerBytesPerPixel(info, openVino)));
    }

    /// <summary>
    /// Chooses <see cref="EngineChoice.IntraOpThreads"/> for an ONNX CPU session using the canonical 120 px tile
    /// shape so varying page heights reuse one session. When a heavy model's worker cap is below
    /// <paramref name="threads"/>, the remaining threads go into intra-op parallelism (capped at
    /// <see cref="MaxHeavyIntraOpThreads"/> and <see cref="UpscaleRun.NarrowWorkers"/> so narrow prepare-ahead
    /// runs stay within half the thread budget without reloading the session), keeping <c>EnableCpuMemArena = false</c>.
    /// </summary>
    internal static EngineChoice TuneOnnxCpuChoice(EngineChoice choice, UpscaleModelInfo info, int threads)
    {
        if (info.Id == UpscaleModelId.Maki2x)
        {
            return choice;
        }

        const int side = UpscaleTiling.TileSize + 2 * UpscaleTiling.ContextPad;
        var maxWorkers = (int)Math.Max(1, HeavyOnnxWorkerBudgetBytes / ((long)side * side * WorkerBytesPerPixel(info, openVino: false)));
        var narrow = UpscaleRun.NarrowWorkers(threads);
        if (threads <= maxWorkers || narrow < 2)
        {
            return choice;
        }

        var intraOp = Math.Clamp(threads - maxWorkers + 1, 2, Math.Min(narrow, MaxHeavyIntraOpThreads));
        return choice with { IntraOpThreads = intraOp };
    }

    private SemaphoreLease AcquireHeavyGate(CancellationToken ct)
    {
        _heavyEncodeGate.Wait(ct);
        return new SemaphoreLease(_heavyEncodeGate);
    }

    /// <summary>
    /// Host workers for a GPU page: each fills, reads and stitches its own tile while the device runs
    /// another, so up to 4 of them keep it fed, no more than <paramref name="threads"/> and bounded by their
    /// buffers inside <see cref="GpuHostBudgetBytes"/>. A worker holds only what <see cref="SharedTileBuffers"/>
    /// allocates, the result's bytes and a 4x model's resized tile; the float tensors are the child's, one set per slot.
    /// </summary>
    internal static int GpuHostWorkers(int threads, UpscaleTile tile, UpscaleModelInfo info, int crop)
    {
        var cropped = (long)(tile.ContextWidth - 2 * crop) * (tile.ContextHeight - 2 * crop) * 3;
        var result = cropped * info.ModelScale * info.ModelScale;
        var resized = info.ModelScale == info.OutputScale ? 0 : cropped * info.OutputScale * info.OutputScale;
        var perWorker = result + resized;
        return (int)Math.Min(Math.Clamp(threads, 1, 4), Math.Max(1, GpuHostBudgetBytes / perWorker));
    }

    private static void RunTile(
        TileRunner runner, TileBuffers buffers, int crop, UpscaleSource source, UpscaleModelInfo info,
        UpscaleTile tile, IStitchTarget output, int bands, CancellationToken ct)
    {
        var scale = info.OutputScale;
        buffers.Fill(source, tile);
        runner.Run(ct);
        var rgb = buffers.ReadSpan(out var tileWidth, out var tileHeight);
        if (info.ModelScale != scale)
        {
            if (info.ModelScale != scale * 2)
            {
                throw new NotSupportedException($"A {info.ModelScale}x model with {scale}x output is not supported.");
            }

            var halved = buffers.Resized;
            (tileWidth, tileHeight) = Lanczos3.DownscaleHalfRgb(
                rgb[..(tileWidth * tileHeight * 3)], tileWidth, tileHeight, halved);
            if ((tileWidth, tileHeight) != ((tile.ContextWidth - 2 * crop) * scale, (tile.ContextHeight - 2 * crop) * scale))
            {
                throw new InvalidDataException($"Resizing a tile gave {tileWidth}x{tileHeight}.");
            }

            rgb = halved.AsSpan(0, tileWidth * tileHeight * 3);
        }

        StitchTile(rgb, tileWidth, tile, crop, scale, output, bands);
        SnapFlat(source, info, tile, scale, output, bands);
    }

    private void Report(Action<int>? hook, int tile)
    {
        if (hook is null)
        {
            return;
        }

        lock (_hooks)
        {
            hook(tile);
        }
    }

    /// <summary>
    /// The grey value of a context tile whose every pixel is that one grey and <see cref="KeepsFlat"/> allows
    /// skipping it, or null. SPAN-S returns such a tile unchanged at every level; Real-ESRGAN and Maki 2x only at
    /// 0 and 255 and drift a few levels on mid-grey.
    /// </summary>
    internal static byte? FlatValue(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.SourceY(0, source.Height) * stride + tile.SourceX(0, source.Width) * bands;
        var value = pixels[first];
        if (!KeepsFlat(info, value))
        {
            return null;
        }

        if (bands == 3 && (pixels[first + 1] != value || pixels[first + 2] != value))
        {
            return null;
        }

        // Reflect maps any contiguous interval onto a contiguous [min..max] range in [0, n - 1].
        var (x0, x1) = ReflectedBounds(tile.X - tile.Pad, tile.ContextWidth, source.Width);
        var (y0, y1) = ReflectedBounds(tile.Y - tile.Pad, tile.ContextHeight, source.Height);
        var rowOffset = x0 * bands;
        var rowLen = (x1 - x0 + 1) * bands;
        for (var y = y0; y <= y1; y++)
        {
            if (pixels.Slice(y * stride + rowOffset, rowLen).IndexOfAnyExcept(value) >= 0)
            {
                return null;
            }
        }

        return value;
    }

    private static (int Min, int Max) ReflectedBounds(int start, int count, int limit)
    {
        var end = start + count - 1;
        if (start >= 0 && end < limit)
        {
            return (start, end);
        }

        if (limit <= 1)
        {
            return (0, 0);
        }

        var min = limit - 1;
        var max = 0;
        for (var i = 0; i < count; i++)
        {
            var p = UpscaleTiling.Reflect(start + i, limit);
            if (p < min) min = p;
            if (p > max) max = p;
            if (min == 0 && max == limit - 1)
            {
                break;
            }
        }

        return (min, max);
    }

    // Maki 2x drifts like Real-ESRGAN, up to 6 levels across the whole tile on light greys, so only 0 and 255
    // stay exact. Filling other greys would leave its offset only next to edges, a halo around every line.
    private static bool KeepsFlat(UpscaleModelInfo info, byte value) =>
        KeepsEveryFlat(info) || value is 0 or 255;

    // waifu2x ArtScan N2 at its one 280 px shape answered black, 16, 64, 128 and 255 tiles exactly.
    private static bool KeepsEveryFlat(UpscaleModelInfo info) =>
        info.Id == UpscaleModelId.SpanS || info.Id == UpscaleModelId.ArtScanN2;

    /// <summary>
    /// Sets each output pixel whose source pixel and its eight neighbours are one grey value the model
    /// keeps flat to exactly that value, the same value <see cref="FillTile"/> gives a whole flat tile.
    /// The first Maki 2x answered flats about a level off (black came back with green at 1), so on an OLED
    /// screen a black panel showed every inferred tile as a lit box beside the filled ones.
    /// </summary>
    internal static unsafe void SnapFlat(
        UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile, int scale, IStitchTarget output, int bands)
    {
        var pixels = source.Pixels;
        int width = source.Width, height = source.Height, srcBands = source.Bands, stride = source.Stride;
        if (width <= 0 || height <= 0 || stride < checked(width * srcBands) || pixels.Length < checked((long)height * stride))
        {
            throw new ArgumentOutOfRangeException(nameof(source));
        }

        if (tile.X < 0 || tile.Y < 0 || tile.Width < 0 || tile.Height < 0
            || tile.X + tile.Width > width || tile.Y + tile.Height > height)
        {
            throw new ArgumentOutOfRangeException(nameof(tile));
        }

        var keepAll = KeepsEveryFlat(info);
        var fillLen = scale * bands;
        fixed (byte* pBase = pixels)
        {
            for (var y = tile.Y; y < tile.Y + tile.Height; y++)
            {
                var interiorY = y > 0 && y < height - 1;
                var pCenter = pBase + (long)y * stride;
                var pPrev = pCenter - stride;
                var pNext = pCenter + stride;
                Span<byte> out0 = default;
                Span<byte> out1 = default;
                var haveScale2Rows = false;

                for (var x = tile.X; x < tile.X + tile.Width; x++)
                {
                    var p = x * srcBands;
                    var value = pCenter[p];
                    if (!keepAll && value != 0 && value != 255)
                    {
                        continue;
                    }

                    if (srcBands == 3 && (pCenter[p + 1] != value || pCenter[p + 2] != value))
                    {
                        continue;
                    }

                    bool isFlat;
                    if (interiorY && x > 0 && x < width - 1)
                    {
                        if (srcBands == 3)
                        {
                            var pat = value * 0x0101010101010101UL;
                            var off = (x - 1) * 3;
                            isFlat = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pPrev + off) == pat && pPrev[off + 8] == value
                                && System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pCenter + off) == pat && pCenter[off + 8] == value
                                && System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(pNext + off) == pat && pNext[off + 8] == value;
                        }
                        else
                        {
                            isFlat = pPrev[x - 1] == value && pPrev[x] == value && pPrev[x + 1] == value
                                && pCenter[x - 1] == value && pCenter[x + 1] == value
                                && pNext[x - 1] == value && pNext[x] == value && pNext[x + 1] == value;
                        }
                    }
                    else
                    {
                        isFlat = FlatAround(pixels, width, height, srcBands, stride, x, y, value);
                    }

                    if (!isFlat)
                    {
                        continue;
                    }

                    var dstX = x * fillLen;
                    if (scale == 2)
                    {
                        if (!haveScale2Rows)
                        {
                            out0 = output.Row(y * 2);
                            out1 = output.Row(y * 2 + 1);
                            haveScale2Rows = true;
                        }

                        out0.Slice(dstX, fillLen).Fill(value);
                        out1.Slice(dstX, fillLen).Fill(value);
                    }
                    else
                    {
                        for (var dy = 0; dy < scale; dy++)
                        {
                            output.Row(y * scale + dy).Slice(dstX, fillLen).Fill(value);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The grey value of a tile whose every interior pixel <see cref="SnapFlat"/> would set, or null.
    /// Nothing the model returns for such a tile survives, so it is filled like a flat tile.
    /// </summary>
    internal static byte? AllSnap(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        int width = source.Width, height = source.Height, srcBands = source.Bands, stride = source.Stride;
        var first = tile.Y * stride + tile.X * srcBands;
        var value = pixels[first];
        if (!KeepsFlat(info, value))
        {
            return null;
        }

        if (srcBands == 3 && (pixels[first + 1] != value || pixels[first + 2] != value))
        {
            return null;
        }

        // The union of 3x3 neighbourhoods over [tile.X..tile.X+tile.Width) x [tile.Y..tile.Y+tile.Height) is
        // exactly the 1-px expanded clamped rectangle.
        var xMin = Math.Max(0, tile.X - 1);
        var xMax = Math.Min(width - 1, tile.X + tile.Width);
        var yMin = Math.Max(0, tile.Y - 1);
        var yMax = Math.Min(height - 1, tile.Y + tile.Height);
        var rowOffset = xMin * srcBands;
        var rowLen = (xMax - xMin + 1) * srcBands;
        for (var y = yMin; y <= yMax; y++)
        {
            if (pixels.Slice(y * stride + rowOffset, rowLen).IndexOfAnyExcept(value) >= 0)
            {
                return null;
            }
        }

        return value;
    }

    private static bool FlatAround(ReadOnlySpan<byte> pixels, int width, int height, int bands, int stride, int x, int y, byte value)
    {
        var bottom = Math.Min(height - 1, y + 1);
        var right = Math.Min(width - 1, x + 1);
        if (bands == 1)
        {
            for (var ny = Math.Max(0, y - 1); ny <= bottom; ny++)
            {
                var row = ny * stride;
                for (var nx = Math.Max(0, x - 1); nx <= right; nx++)
                {
                    if (pixels[row + nx] != value)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        for (var ny = Math.Max(0, y - 1); ny <= bottom; ny++)
        {
            var row = ny * stride;
            for (var nx = Math.Max(0, x - 1); nx <= right; nx++)
            {
                var p = row + nx * 3;
                if (pixels[p] != value || pixels[p + 1] != value || pixels[p + 2] != value)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void FillTile(UpscaleTile tile, int scale, IStitchTarget output, int bands, byte value)
    {
        var rowBytes = tile.Width * scale * bands;
        for (var y = 0; y < tile.Height * scale; y++)
        {
            output.Row(tile.Y * scale + y).Slice(tile.X * scale * bands, rowBytes).Fill(value);
        }
    }

    /// <summary>
    /// Copies the tile's interior into the page, past the <c>(Pad - crop) × scale</c> px of context
    /// the model's output still carries: as RGB, or as its luma when the page has one band.
    /// </summary>
    private static unsafe void StitchTile(
        ReadOnlySpan<byte> rgb, int rgbWidth, UpscaleTile tile, int crop, int scale, IStitchTarget output, int bands)
    {
        var offset = (tile.Pad - crop) * scale;
        var rowPixels = tile.Width * scale;
        var outHeight = tile.Height * scale;
        if (bands == 3)
        {
            var rowBytes = rowPixels * 3;
            for (var y = 0; y < outHeight; y++)
            {
                var from = ((offset + y) * rgbWidth + offset) * 3;
                var to = output.Row(tile.Y * scale + y).Slice(tile.X * scale * 3, rowBytes);
                rgb.Slice(from, rowBytes).CopyTo(to);
            }

            return;
        }

        var required = ((offset + outHeight - 1) * rgbWidth + offset + rowPixels) * 3;
        if (outHeight > 0 && rowPixels > 0 && rgb.Length < required)
        {
            throw new ArgumentOutOfRangeException(nameof(rgb));
        }

        fixed (byte* pRgb = rgb)
        {
            for (var y = 0; y < outHeight; y++)
            {
                var src = pRgb + ((offset + y) * rgbWidth + offset) * 3;
                var to = output.Row(tile.Y * scale + y).Slice(tile.X * scale, rowPixels);
                fixed (byte* pTo = to)
                {
                    for (var x = 0; x < rowPixels; x++, src += 3)
                    {
                        pTo[x] = (byte)UpscalePixels.LumaFast(src[0], src[1], src[2]);
                    }
                }
            }
        }
    }

    private LoadedModel Acquire(UpscaleModelInfo info, EngineChoice choice)
    {
        var dispose = new List<TileModel>();
        try
        {
            return AcquireLocked(info, choice, dispose);
        }
        finally
        {
            DisposeAll(dispose);
        }
    }

    private LoadedModel AcquireLocked(UpscaleModelInfo info, EngineChoice choice, List<TileModel> dispose)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue((info.Id, choice.Kind), out var loaded) && loaded.Choice != choice)
            {
                _sessions.Remove((info.Id, choice.Kind));
                var retired = loaded;
                loaded = null;
                if (choice.Kind != UpscaleEngineKind.OpenVinoGpu)
                {
                    Retire(retired, dispose);
                }
                else
                {
                    // A GPU model is a handle on its device's worker. The replacement opens first, so the worker is not
                    // stopped: its next page restarts it if the runtime or device changed.
                    try
                    {
                        loaded = new LoadedModel(Load(info, choice), choice);
                        _sessions[(info.Id, choice.Kind)] = loaded;
                    }
                    finally
                    {
                        Retire(retired, dispose);
                    }
                }
            }

            if (loaded is null)
            {
                loaded = new LoadedModel(Load(info, choice), choice);
                _sessions[(info.Id, choice.Kind)] = loaded;
            }

            loaded.InUse++;
            return loaded;
        }
    }

    private void Release(LoadedModel loaded)
    {
        bool disposed;
        lock (_gate)
        {
            loaded.InUse--;
            loaded.LastUsedUtc = DateTime.UtcNow;
            disposed = loaded.Retired && loaded.InUse == 0;
        }

        if (disposed)
        {
            loaded.Model.Dispose();
            engines?.ReleaseCoreIfUnused();
        }
    }

    /// <summary>
    /// Marks a model gone from <see cref="_sessions"/>. One no page holds goes on <paramref name="dispose"/>, for
    /// the caller to dispose once out of <see cref="_gate"/>; otherwise its last <see cref="Release"/> does.
    /// </summary>
    private static void Retire(LoadedModel loaded, List<TileModel> dispose)
    {
        loaded.Retired = true;
        if (loaded.InUse == 0)
        {
            dispose.Add(loaded.Model);
        }
    }

    private static void DisposeAll(List<TileModel> models)
    {
        foreach (var model in models)
        {
            model.Dispose();
        }
    }

    private TileModel Load(UpscaleModelInfo info, EngineChoice choice)
    {
        try
        {
            var path = ModelPathOf?.Invoke(info) ?? store.PathOf(info.Id);
            if (engines is not null && !engines.MayLoad(info, choice, path))
            {
                throw new EngineDeclinedException();
            }

            var model = LoadEngine is not null ? LoadEngine(info, choice, path)
                : choice.Kind == UpscaleEngineKind.OnnxCpu ? OnnxTileModel.Load(path, info.InputName, choice.IntraOpThreads)
                : (engines ?? throw new InvalidOperationException($"No loader for the {choice.Kind} engine.")).Load(info, choice, path);
            logger.LogInformation("Loaded upscale model {Model} ({Type}) on {Engine} ({Device})",
                info.Id, model.HalfInput ? "Float16" : "Float", choice.Kind, choice.DeviceName);
            return model;
        }
        catch (Exception ex)
        {
            throw new ModelLoadException(ex);
        }
    }

    /// <summary>Where a run's tiles go, a row at a time, and when each tile is in.</summary>
    internal interface IStitchTarget
    {
        /// <summary>Called once, before any tile is stitched.</summary>
        void Planned(IReadOnlyList<UpscaleTile> tiles);

        /// <summary>Output row <paramref name="y"/>, the whole width.</summary>
        Span<byte> Row(int y);

        /// <summary>Every row of the tile's interior is written. Called from the tile workers.</summary>
        void Stitched(UpscaleTile tile);

        /// <summary>The tiles stopped early: cancelled, or one failed. No more will be stitched.</summary>
        void Stopped();
    }

    /// <param name="Bands">3 for interleaved RGB, 1 for luma.</param>
    internal sealed record StitchedPage(byte[] Pixels, int Width, int Height, int Bands) : IStitchTarget
    {
        public void Planned(IReadOnlyList<UpscaleTile> tiles)
        {
        }

        public Span<byte> Row(int y) => Pixels.AsSpan(y * Width * Bands, Width * Bands);

        public void Stitched(UpscaleTile tile)
        {
        }

        public void Stopped()
        {
        }
    }

    private sealed unsafe class NativeStitchedPage : IStitchTarget, IDisposable
    {
        private IntPtr _buffer;

        public NativeStitchedPage(int width, int height, int bands)
        {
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

        public void Planned(IReadOnlyList<UpscaleTile> tiles)
        {
        }

        public Span<byte> Row(int y) => new((byte*)_buffer + (long)y * Width * Bands, Width * Bands);

        public void Stitched(UpscaleTile tile)
        {
        }

        public void Stopped()
        {
        }

        public void Dispose()
        {
            var ptr = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
            }

            GC.SuppressFinalize(this);
        }

        ~NativeStitchedPage()
        {
            var ptr = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }

    private sealed class ModelLoadException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>A GPU-only model's page the GPU did not take or failed: it is skipped, never run on the CPU.</summary>
    private sealed class GpuRequiredException(string why) : Exception(why);

    /// <summary><see cref="UpscaleEngines.MayLoad"/> said no: the page runs on ONNX Runtime, and nothing failed.</summary>
    private sealed class EngineDeclinedException() : Exception("The engine may not be loaded now.");

    /// <summary>A streamed page's engine failed and was marked; the page runs again whole on the next engine.</summary>
    private sealed class EngineFailedException(Exception inner, EngineChoice choice) : Exception(inner.Message, inner)
    {
        public EngineChoice Choice { get; } = choice;
    }

    private sealed class LoadedModel(TileModel model, EngineChoice choice)
    {
        public TileModel Model { get; } = model;
        public EngineChoice Choice { get; } = choice;
        public int InUse { get; set; }
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool Retired { get; set; }
    }
}
