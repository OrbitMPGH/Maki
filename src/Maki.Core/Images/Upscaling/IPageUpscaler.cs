namespace Maki.Core.Images.Upscaling;

public interface IPageUpscaler
{
    Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct);

    async Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) =>
        PendingUpscale.Done(await UpscaleAsync(page, modelId, ct));

    Task<DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) => Task.FromResult<DecodedPage?>(null);
}

public sealed record DecodedPage(Raster? Source, string? SkipReason) : IDisposable
{
    public DecodedPage(NativeRaster nativeSource) : this(null, null) => NativeSource = nativeSource;

    public NativeRaster? NativeSource { get; }
    public int? Width => NativeSource?.Width ?? Source?.Width;
    public int? Height => NativeSource?.Height ?? Source?.Height;
    public void Dispose() => NativeSource?.Dispose();
}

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
            UpscalePixels.TakeColourFrom(output, outputLength, width, height, _native.Pointer, _native.ByteLength, _native.Width, _native.Height, threads);
        else
            UpscalePixels.TakeColourFrom(output, outputLength, width, height, _managed!.Pixels, _managed.Width, _managed.Height, threads);
    }
}

public sealed record UpscaleStarted(string Engine, bool Gpu, long SourcePixels);

public sealed record UpscaleRun
{
    public static readonly UpscaleRun Default = new();

    public bool Narrow { get; init; }
    public CancellationToken Widen { get; init; }
    public Func<bool>? JpegXl { get; init; }
    public Action<UpscaleStarted>? Started { get; init; }
    public string? Device { get; init; }
    public bool Quiet { get; init; }
    public DecodedPage? Decoded { get; init; }
    public bool NarrowNow => Narrow && !Widen.IsCancellationRequested;
    public static int NarrowWorkers(int threads) => Math.Max(1, threads / 2);
}

public sealed class PendingUpscale(Func<CancellationToken, Task<UpscaleResult>> finish)
{
    public static PendingUpscale Done(UpscaleResult result) => new(_ => Task.FromResult(result)) { Result = result };
    public UpscaleResult? Result { get; private init; }
    public Task<UpscaleResult> FinishAsync(CancellationToken ct) => finish(ct);
}
