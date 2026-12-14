namespace Maki.Core.Images.Upscaling;

/// <summary>Runs one page through a server-side upscale model.</summary>
public interface IPageUpscaler
{
    /// <summary>
    /// Never throws for a bad page or a failing model: those come back as <see cref="UpscaleOutcome.Skipped"/>
    /// or <see cref="UpscaleOutcome.Failed"/>. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct);

    /// <summary>
    /// <see cref="UpscaleAsync"/> in two stages: this runs the decode and inference, and
    /// <see cref="PendingUpscale.FinishAsync"/> the rest, so a caller can start the next page while
    /// this one finishes. Same errors and cancellation as <see cref="UpscaleAsync"/>.
    /// </summary>
    async Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) =>
        PendingUpscale.Done(await UpscaleAsync(page, modelId, ct));

    /// <summary>
    /// The decode <see cref="StartAsync"/> runs first, on its own, so a caller can decode the next page while this one's
    /// tiles run and hand it over through <see cref="UpscaleRun.Decoded"/>. Null when this upscaler cannot.
    /// </summary>
    Task<DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) => Task.FromResult<DecodedPage?>(null);

    /// <summary>
    /// Why a page for <paramref name="modelId"/> would be skipped whatever it holds, asked before the page is read; null when
    /// it may run. A GPU-only model the GPU can't take now answers here, so a whole chapter is not read only to be skipped.
    /// </summary>
    Task<UpscaleResult?> PrecheckAsync(string modelId, UpscaleRun run, CancellationToken ct) => Task.FromResult<UpscaleResult?>(null);
}

/// <summary>A page decoded for upscaling: the pixels, or why the page cannot be upscaled.</summary>
public sealed record DecodedPage(Raster? Source, string? SkipReason) : IDisposable
{
    public DecodedPage(NativeRaster nativeSource) : this(null, null) => NativeSource = nativeSource;

    public NativeRaster? NativeSource { get; }

    public int? Width => NativeSource?.Width ?? Source?.Width;

    public int? Height => NativeSource?.Height ?? Source?.Height;

    public void Dispose() => NativeSource?.Dispose();
}

/// <summary>Read-only view over either a native or managed decoded source page for upscaling.</summary>
public readonly struct UpscaleSource
{
    private readonly Raster? _managed;
    private readonly NativeRaster? _native;

    public UpscaleSource(Raster managed) => _managed = managed;

    public UpscaleSource(NativeRaster native) => _native = native;

    public static implicit operator UpscaleSource(Raster managed) => new(managed);

    public static implicit operator UpscaleSource(NativeRaster native) => new(native);

    public int Width => _native?.Width ?? _managed!.Width;
    public int Height => _native?.Height ?? _managed!.Height;
    public int Bands => _native?.Bands ?? _managed!.Bands;
    public int Stride => _native?.Stride ?? _managed!.Stride;
    public ReadOnlySpan<byte> Pixels => _native is not null ? _native.Span : _managed!.Pixels;
    public NativeRaster? Native => _native;
    public Raster? Managed => _managed;

    public UpscaleColourRows CreateColourRows(int scale) =>
        _native is not null
            ? new UpscaleColourRows(_native, scale)
            : new UpscaleColourRows(_managed!.Pixels, _managed.Width, _managed.Height, scale);

    public void TakeColourInto(IntPtr output, long outputLength, int width, int height, int threads)
    {
        if (_native is not null)
        {
            UpscalePixels.TakeColourFrom(output, outputLength, width, height, _native.Pointer, _native.ByteLength,
                _native.Width, _native.Height, threads);
        }
        else
        {
            UpscalePixels.TakeColourFrom(output, outputLength, width, height, _managed!.Pixels,
                _managed.Width, _managed.Height, threads);
        }
    }
}

/// <summary>The engine a page's tiles started on, reported through <see cref="UpscaleRun.Started"/>.</summary>
/// <param name="Engine">The engine's name, such as <c>OnnxCpu</c> or <c>OpenVinoGpu</c>.</param>
/// <param name="Gpu">Whether the tiles run on a GPU, which leaves the CPU free while they do.</param>
/// <param name="SourcePixels">The source page's pixels.</param>
public sealed record UpscaleStarted(string Engine, bool Gpu, long SourcePixels);

/// <summary>How the worker wants one page run.</summary>
public sealed record UpscaleRun
{
    public static readonly UpscaleRun Default = new();

    /// <summary>
    /// Nobody waits on the page (prepare-ahead): its tiles and colour pass take half the workers, so a
    /// reader's page beside it is not slowed, until <see cref="Widen"/> fires.
    /// </summary>
    public bool Narrow { get; init; }

    /// <summary>Cancelled when a reader starts waiting on a narrow page: the rest of it runs at full width.</summary>
    public CancellationToken Widen { get; init; }

    /// <summary>
    /// Asked before the tiles, since a JPEG XL page is encoded while they run, and for a page that is not, again at
    /// the encode. False when nobody who will see the page can decode JPEG XL, so a colour page is stored as WebP
    /// instead of being converted on every request. Null allows it.
    /// </summary>
    public Func<bool>? JpegXl { get; init; }

    /// <summary>
    /// Called on a worker thread as the tiles start, with the engine they run on: again, with the next engine, when a
    /// failed engine makes the page run again.
    /// </summary>
    public Action<UpscaleStarted>? Started { get; init; }

    /// <summary>
    /// The device setting the page runs under instead of the stored one, such as <c>gpu:discrete</c> while setup times a
    /// device it has not saved yet. Null keeps the stored setting.
    /// </summary>
    public string? Device { get; init; }

    /// <summary>
    /// Takes no foreground lease, so the CPU calibration and readers' priority are left as they are: setup's own timed
    /// sample page on a GPU.
    /// </summary>
    public bool Quiet { get; init; }

    /// <summary>This page, decoded already by <see cref="IPageUpscaler.DecodeAsync"/>; null decodes it from the bytes.</summary>
    public DecodedPage? Decoded { get; init; }

    /// <summary>Whether the page should run narrow at this moment.</summary>
    public bool NarrowNow => Narrow && !Widen.IsCancellationRequested;

    /// <summary>The worker count a narrow page gets out of <paramref name="threads"/>.</summary>
    public static int NarrowWorkers(int threads) => Math.Max(1, threads / 2);
}

/// <summary>A page past inference whose colour pass and encode may still be left to do.</summary>
public sealed class PendingUpscale(Func<CancellationToken, Task<UpscaleResult>> finish)
{
    public static PendingUpscale Done(UpscaleResult result) => new(_ => Task.FromResult(result)) { Result = result };

    /// <summary>The result when nothing is left to finish (made by <see cref="Done"/>), else null.</summary>
    public UpscaleResult? Result { get; private init; }

    /// <summary>Call once. Never throws for a failing encode; throws when <paramref name="ct"/> is cancelled.</summary>
    public Task<UpscaleResult> FinishAsync(CancellationToken ct) => finish(ct);
}
