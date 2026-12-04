using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Metadata.Embedding;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Maki.Api.Services.Upscaling;

internal enum UpscaleEngineKind
{
    OnnxCpu,
    OpenVinoCpu,
    OpenVinoGpu,
}

/// <summary>What a page needs to know to plan and run its tiles on one engine.</summary>
/// <param name="SquareContext">Every page uses the full <c>TileSize + 2 * pad</c> square context.</param>
/// <param name="InFlight">GPU: tiles on the device at once; else 0, one per worker.</param>
/// <param name="Streams">OpenVINO CPU: the <c>NUM_STREAMS</c> asked for; else 0.</param>
/// <param name="Pinned">OpenVINO CPU: <c>ENABLE_CPU_PINNING</c>.</param>
/// <param name="Device">The OpenVINO device the GPU worker opens, such as <c>GPU.1</c>; empty otherwise.</param>
/// <param name="InferenceThreads">OpenVINO CPU: the <c>INFERENCE_NUM_THREADS</c> asked for; 0 defaults to <paramref name="Streams"/>.</param>
/// <param name="CacheDir">Optional explicit OpenVINO <c>CACHE_DIR</c> override (used by GPU worker child).</param>
internal sealed record EngineChoice(
    UpscaleEngineKind Kind,
    string DeviceName,
    int TileSize,
    bool SquareContext,
    int InFlight,
    int Streams = 0,
    bool Pinned = false,
    string Device = "",
    string DeviceKey = "",
    string Runtime = "",
    int IntraOpThreads = 1,
    int InferenceThreads = 0,
    string? CacheDir = null)
{
    public static readonly EngineChoice OnnxRuntime = new(UpscaleEngineKind.OnnxCpu, "CPU", UpscaleTiling.TileSize, false, 0);

    /// <summary>Tiles on a GPU at once, a hard limit: more froze the owner's server.</summary>
    public const int GpuInFlight = 2;

    /// <summary>The GPU engine on <paramref name="device"/>: 256 px tiles, the context rounded up to a GPU side, two in flight.</summary>
    /// <param name="key">The device's stable key (<see cref="UpscaleGpu.DeviceKey"/>), which its worker and crashes go by.</param>
    /// <param name="runtime">The identity of Intel's runtime everything about this choice was checked on; the worker must run it.</param>
    public static EngineChoice Gpu(string device, string name, string? key = null, string runtime = "") =>
        new(UpscaleEngineKind.OpenVinoGpu, name, UpscaleTiling.GpuTileSize, false, GpuInFlight, Device: device, DeviceKey: key ?? device,
            Runtime: runtime);
}

/// <summary>One loaded model on one engine.</summary>
internal abstract class TileModel : IDisposable
{
    private readonly TileBufferPool _bufferPool = new();

    public abstract UpscaleEngineKind Kind { get; }

    /// <summary>Source px per side of the context tile the model's output already leaves out.</summary>
    public abstract int ContextCrop { get; }

    public abstract bool HalfInput { get; }

    public abstract bool HalfOutput { get; }

    /// <summary>Pooled worker buffers currently retained for reuse across pages. Tests only.</summary>
    internal int PooledBufferCount => _bufferPool.Count;

    protected PinnedTileBuffers RentPinnedBuffers(int contextWidth, int contextHeight, int modelScale, int outputScale) =>
        _bufferPool.Rent(ContextCrop, HalfInput, HalfOutput, contextWidth, contextHeight, modelScale, outputScale);

    protected bool ClearBufferPool() => _bufferPool.Clear();

    protected void DisposeBufferPool() => _bufferPool.Dispose();

    /// <summary>
    /// Readies the model for one page: its context shape and the most tiles it will run at once.
    /// An engine that compiles per shape compiles here.
    /// </summary>
    public abstract TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers);

    /// <summary>As <see cref="Prepare(int, int, int, int)"/>, for a page that can be cancelled while it waits for the engine.</summary>
    public virtual TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers, CancellationToken ct) =>
        Prepare(contextWidth, contextHeight, modelScale, workers);

    /// <summary>
    /// Frees what a burst left behind and the next page can rebuild cheaply, when no page uses it
    /// (OpenVINO's compiled model). True when something was freed. Nothing for ONNX Runtime.
    /// </summary>
    public virtual bool ReleaseWorkingMemory() => false;

    /// <summary>Whether <see cref="ReleaseWorkingMemory"/> has anything it could free now.</summary>
    public virtual bool HoldsWorkingMemory => false;

    /// <summary>
    /// Drops pooled worker buffers when no page uses this model, coalesced with the worker's drain collect.
    /// True when any pooled buffers were released.
    /// </summary>
    public virtual bool ReleaseTileBuffers() => false;

    /// <summary>Compiles since load, for <c>GET system/memory</c>. 0 for an engine that does not compile.</summary>
    internal virtual int Compiles => 0;

    /// <summary>The context shape compiled now, or null.</summary>
    internal virtual (int Width, int Height)? CompiledShape => null;

    public abstract void Dispose();
}

/// <summary>One page's use of a <see cref="TileModel"/>, at the page's one context shape.</summary>
internal abstract class TilePage : IDisposable
{
    /// <summary>How many tiles this page may infer at once, at least 1.</summary>
    public abstract int Concurrency { get; }

    /// <summary>One worker's buffers for this page's shape. Pinned arrays unless the engine reads them elsewhere.</summary>
    public virtual TileBuffers CreateBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale) =>
        new PinnedTileBuffers(model, contextWidth, contextHeight, modelScale, outputScale);

    public abstract TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop);

    public virtual void Dispose()
    {
    }
}

/// <summary>Infers one worker's tiles, one at a time, over that worker's <see cref="TileBuffers"/>.</summary>
internal abstract class TileRunner : IDisposable
{
    /// <summary>Infers the buffers' input into their output. Blocks. Throws <see cref="OperationCanceledException"/> once stopped.</summary>
    public abstract void Run(CancellationToken ct);

    public abstract void Dispose();
}

/// <summary>
/// One worker's input, output and scratch for one context shape. The output is the context tile less the
/// model's <see cref="TileModel.ContextCrop"/> per side, at the model's scale. <see cref="PinnedTileBuffers"/>
/// holds tensors an in-process engine binds; <see cref="SharedTileBuffers"/> is a slot the GPU worker reads.
/// </summary>
internal abstract class TileBuffers : IDisposable
{
    protected TileBuffers(int crop, int contextWidth, int contextHeight, int modelScale, int outputScale, byte[]? resized = null)
    {
        ContextWidth = contextWidth;
        ContextHeight = contextHeight;
        ResultWidth = (contextWidth - 2 * crop) * modelScale;
        ResultHeight = (contextHeight - 2 * crop) * modelScale;
        InputLength = contextWidth * contextHeight * 3;
        OutputLength = ResultWidth * ResultHeight * 3;
        ResizedLength = modelScale == outputScale
            ? 0
            : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3;
        Resized = resized ?? (ResizedLength == 0 ? [] : GC.AllocateUninitializedArray<byte>(ResizedLength));
    }

    public int ContextWidth { get; }
    public int ContextHeight { get; }
    public int ResultWidth { get; }
    public int ResultHeight { get; }
    public int InputLength { get; }
    public int OutputLength { get; }
    public int ResizedLength { get; }

    /// <summary>Where a 4x tile is resized to the output scale.</summary>
    public byte[] Resized { get; }

    public abstract void Fill(UpscaleSource source, UpscaleTile tile);

    /// <summary>What the model returned, as interleaved 8-bit RGB at the model's scale.</summary>
    public abstract ReadOnlySpan<byte> ReadSpan(out int width, out int height);

    public virtual void Dispose()
    {
    }
}

/// <summary>The byte and float conversions every engine shares, so rounding is the same code in and out of process.</summary>
internal static class TilePixels
{
    internal static readonly float[] FloatLevels = Enumerable.Range(0, 256).Select(v => v / 255f).ToArray();
    internal static readonly Half[] HalfLevels = FloatLevels.Select(v => (Half)v).ToArray();
    private static byte[]? s_halfToByte;

    /// <summary>Lazily built 64 KB lookup table mapping every IEEE-754 float16 bit pattern to <see cref="ToByte"/>.</summary>
    internal static byte[] HalfToByte => s_halfToByte ?? InitHalfToByte();

    private static byte[] InitHalfToByte()
    {
        var lut = new byte[65536];
        for (var i = 0; i < lut.Length; i++)
        {
            lut[i] = ToByte((float)BitConverter.UInt16BitsToHalf((ushort)i));
        }

        Volatile.Write(ref s_halfToByte, lut);
        return lut;
    }

    internal static byte ToByte(float value) =>
        value > 0f ? value < 1f ? (byte)(value * 255f + 0.5f) : (byte)255 : (byte)0;

    /// <summary>The tile's context as interleaved RGB: a one-band source gives three equal bytes a pixel.</summary>
    internal static unsafe void Gather(UpscaleSource source, UpscaleTile tile, int[] columns, Span<byte> rgb)
    {
        var w = tile.ContextWidth;
        var h = tile.ContextHeight;
        var bands = source.Bands;
        var srcWidth = source.Width;
        var srcHeight = source.Height;
        var stride = source.Stride;
        var pixels = source.Pixels;
        var rowRgbBytes = checked(w * 3);
        if (rgb.Length < checked(h * rowRgbBytes))
        {
            throw new ArgumentOutOfRangeException(nameof(rgb));
        }

        var startX = tile.X - tile.Pad;
        var contiguousX = startX >= 0 && startX + w <= srcWidth;
        if (!contiguousX)
        {
            for (var x = 0; x < w; x++)
            {
                columns[x] = tile.SourceX(x, srcWidth) * bands;
            }
        }

        if (contiguousX && bands == 3)
        {
            var startOff = startX * 3;
            for (var y = 0; y < h; y++)
            {
                var row = tile.SourceY(y, srcHeight) * stride + startOff;
                pixels.Slice(row, rowRgbBytes).CopyTo(rgb.Slice(y * rowRgbBytes, rowRgbBytes));
            }

            return;
        }

        fixed (byte* pPixels = pixels)
        fixed (byte* pRgb = rgb)
        fixed (int* pCols = columns)
        {
            if (bands == 1)
            {
                for (var y = 0; y < h; y++)
                {
                    var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                    var dst = pRgb + (long)y * rowRgbBytes;
                    if (contiguousX)
                    {
                        var s = srcRow + startX;
                        var x = 0;
                        var limit = w - 4;
                        for (; x <= limit; x += 4, dst += 12)
                        {
                            var v0 = s[x];
                            var v1 = s[x + 1];
                            var v2 = s[x + 2];
                            var v3 = s[x + 3];
                            dst[0] = v0; dst[1] = v0; dst[2] = v0;
                            dst[3] = v1; dst[4] = v1; dst[5] = v1;
                            dst[6] = v2; dst[7] = v2; dst[8] = v2;
                            dst[9] = v3; dst[10] = v3; dst[11] = v3;
                        }

                        for (; x < w; x++, dst += 3)
                        {
                            var v = s[x];
                            dst[0] = v;
                            dst[1] = v;
                            dst[2] = v;
                        }
                    }
                    else
                    {
                        for (var x = 0; x < w; x++, dst += 3)
                        {
                            var v = srcRow[pCols[x]];
                            dst[0] = v;
                            dst[1] = v;
                            dst[2] = v;
                        }
                    }
                }

                return;
            }

            for (var y = 0; y < h; y++)
            {
                var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                var dst = pRgb + (long)y * rowRgbBytes;
                for (var x = 0; x < w; x++, dst += 3)
                {
                    var p = srcRow + pCols[x];
                    dst[0] = p[0];
                    dst[1] = p[1];
                    dst[2] = p[2];
                }
            }
        }
    }
}

/// <summary>
/// Reusable backing arrays for <see cref="PinnedTileBuffers"/>: pinned POH tensor arrays plus LOH RGB/resize
/// scratch. Capacity may exceed a single page's exact context shape so pages in a chapter with varying heights
/// share the same pinned arrays without POH churn.
/// </summary>
internal sealed class PinnedTileBacking : IDisposable
{
    public PinnedTileBacking(bool halfInput, bool halfOutput, int inputCapacity, int outputCapacity, int resizedCapacity, int columnsCapacity)
    {
        if (halfInput)
        {
            HalfInput = GC.AllocateUninitializedArray<Float16>(inputCapacity, pinned: true);
        }
        else
        {
            FloatInput = GC.AllocateUninitializedArray<float>(inputCapacity, pinned: true);
        }

        if (halfOutput)
        {
            HalfOutput = GC.AllocateUninitializedArray<Float16>(outputCapacity, pinned: true);
        }
        else
        {
            FloatOutput = GC.AllocateUninitializedArray<float>(outputCapacity, pinned: true);
        }

        Columns = new int[columnsCapacity];
        Rgb = GC.AllocateUninitializedArray<byte>(outputCapacity);
        Resized = resizedCapacity == 0 ? [] : GC.AllocateUninitializedArray<byte>(resizedCapacity);
    }

    public float[]? FloatInput { get; }
    public Float16[]? HalfInput { get; }
    public float[]? FloatOutput { get; }
    public Float16[]? HalfOutput { get; }
    public int[] Columns { get; }
    public byte[] Rgb { get; }
    public byte[] Resized { get; }
    public IDisposable? RunnerState { get; set; }

    public int InputCapacity => HalfInput?.Length ?? FloatInput!.Length;
    public int OutputCapacity => HalfOutput?.Length ?? FloatOutput!.Length;

    public bool Fits(bool halfInput, bool halfOutput, int inputLength, int outputLength, int resizedLength, int contextWidth) =>
        (HalfInput is not null) == halfInput
        && (HalfOutput is not null) == halfOutput
        && InputCapacity >= inputLength
        && OutputCapacity >= outputLength
        && (resizedLength == 0 ? Resized.Length == 0 : Resized.Length >= resizedLength)
        && Columns.Length >= contextWidth;

    public void Dispose()
    {
        var state = RunnerState;
        RunnerState = null;
        state?.Dispose();
    }
}

/// <summary>
/// Bounded per-model pool of <see cref="PinnedTileBacking"/> slots reused across pages to avoid per-page POH
/// and LOH churn. Cleared on idle working-memory release and disposed with the model for zero idle retention.
/// </summary>
internal sealed class TileBufferPool
{
    internal const int MaxEntries = 24;
    private const int StandardContextSide = UpscaleTiling.TileSize + 2 * UpscaleTiling.ContextPad;
    private const int RoundUpMinSide = 64;

    private readonly Lock _gate = new();
    private readonly List<PinnedTileBacking> _entries = [];
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public PinnedTileBuffers Rent(
        int crop, bool halfInput, bool halfOutput, int contextWidth, int contextHeight, int modelScale, int outputScale)
    {
        var reqIn = contextWidth * contextHeight * 3;
        var reqOut = (contextWidth - 2 * crop) * modelScale * (contextHeight - 2 * crop) * modelScale * 3;
        var reqResized = modelScale == outputScale
            ? 0
            : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3;

        PinnedTileBacking? backing = null;
        PinnedTileBacking? evicted = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Fits(halfInput, halfOutput, reqIn, reqOut, reqResized, contextWidth))
                    {
                        backing = _entries[i];
                        _entries.RemoveAt(i);
                        break;
                    }
                }

                // Drop the oldest non-fitting entry if present so incompatible shapes do not pin a slot.
                if (backing is null && _entries.Count > 0)
                {
                    evicted = _entries[0];
                    _entries.RemoveAt(0);
                }
            }
        }

        evicted?.Dispose();

        if (backing is null)
        {
            // Standard CPU pages land in [64..120]; rounding capacity to 120x120 lets varying slice heights reuse one allocation.
            var capW = contextWidth is >= RoundUpMinSide and <= StandardContextSide ? StandardContextSide : contextWidth;
            var capH = contextHeight is >= RoundUpMinSide and <= StandardContextSide ? StandardContextSide : contextHeight;
            var capIn = capW * capH * 3;
            var capOut = (capW - 2 * crop) * modelScale * (capH - 2 * crop) * modelScale * 3;
            var capResized = modelScale == outputScale
                ? 0
                : (capW - 2 * crop) * outputScale * (capH - 2 * crop) * outputScale * 3;
            backing = new PinnedTileBacking(halfInput, halfOutput, capIn, capOut, capResized, capW);
        }

        return new PinnedTileBuffers(backing, this, crop, contextWidth, contextHeight, modelScale, outputScale);
    }

    public void Return(PinnedTileBacking backing)
    {
        var dispose = false;
        lock (_gate)
        {
            if (_disposed || _entries.Count >= MaxEntries)
            {
                dispose = true;
            }
            else
            {
                _entries.Add(backing);
            }
        }

        if (dispose)
        {
            backing.Dispose();
        }
    }

    public bool Clear()
    {
        List<PinnedTileBacking>? toDispose = null;
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return false;
            }

            toDispose = [.. _entries];
            _entries.Clear();
        }

        foreach (var entry in toDispose)
        {
            entry.Dispose();
        }

        return true;
    }

    public void Dispose()
    {
        List<PinnedTileBacking> toDispose;
        lock (_gate)
        {
            _disposed = true;
            toDispose = [.. _entries];
            _entries.Clear();
        }

        foreach (var entry in toDispose)
        {
            entry.Dispose();
        }
    }
}

/// <summary>Tensors in pinned arrays, so an engine can bind them and write each result in place.</summary>
internal sealed class PinnedTileBuffers : TileBuffers
{
    private readonly PinnedTileBacking _backing;
    private readonly TileBufferPool? _pool;
    private readonly int[] _columns;
    private readonly byte[] _rgb;
    private int _returned;

    public PinnedTileBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : this(model.ContextCrop, model.HalfInput, model.HalfOutput, contextWidth, contextHeight, modelScale, outputScale)
    {
    }

    public PinnedTileBuffers(
        int crop, bool halfInput, bool halfOutput, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : this(
            new PinnedTileBacking(
                halfInput,
                halfOutput,
                contextWidth * contextHeight * 3,
                (contextWidth - 2 * crop) * modelScale * (contextHeight - 2 * crop) * modelScale * 3,
                modelScale == outputScale
                    ? 0
                    : (contextWidth - 2 * crop) * outputScale * (contextHeight - 2 * crop) * outputScale * 3,
                contextWidth),
            pool: null,
            crop, contextWidth, contextHeight, modelScale, outputScale)
    {
    }

    internal PinnedTileBuffers(
        PinnedTileBacking backing, TileBufferPool? pool, int crop, int contextWidth, int contextHeight, int modelScale, int outputScale)
        : base(crop, contextWidth, contextHeight, modelScale, outputScale, backing.Resized)
    {
        _backing = backing;
        _pool = pool;
        FloatInput = backing.FloatInput;
        HalfInput = backing.HalfInput;
        FloatOutput = backing.FloatOutput;
        HalfOutput = backing.HalfOutput;
        _columns = backing.Columns;
        _rgb = backing.Rgb;
    }

    public float[]? FloatInput { get; }
    public Float16[]? HalfInput { get; }
    public float[]? FloatOutput { get; }
    public Float16[]? HalfOutput { get; }
    internal PinnedTileBacking Backing => _backing;
    internal bool IsPooled => _pool is not null;

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0)
        {
            if (_pool is not null)
            {
                _pool.Return(_backing);
            }
            else
            {
                _backing.Dispose();
            }
        }
    }

    public override unsafe void Fill(UpscaleSource source, UpscaleTile tile)
    {
        var w = tile.ContextWidth;
        var h = tile.ContextHeight;
        if (w != ContextWidth || h != ContextHeight)
        {
            throw new ArgumentException($"Tile context {w}x{h} does not match prepared buffers {ContextWidth}x{ContextHeight}.", nameof(tile));
        }

        var plane = checked(w * h);
        var tensorLen = checked(plane * 3);
        var bands = source.Bands;
        var srcWidth = source.Width;
        var srcHeight = source.Height;
        var stride = source.Stride;
        var pixels = source.Pixels;
        if (srcWidth <= 0 || srcHeight <= 0 || stride < checked(srcWidth * bands) || pixels.Length < checked((long)srcHeight * stride))
        {
            throw new ArgumentOutOfRangeException(nameof(source));
        }

        var startX = tile.X - tile.Pad;
        var contiguousX = startX >= 0 && startX + w <= srcWidth;
        if (!contiguousX)
        {
            for (var x = 0; x < w; x++)
            {
                _columns[x] = tile.SourceX(x, srcWidth) * bands;
            }
        }

        if (HalfInput is not null)
        {
            var halves = MemoryMarshal.Cast<Float16, Half>(HalfInput.AsSpan(0, tensorLen));
            var levels = TilePixels.HalfLevels;
            fixed (byte* pPixels = pixels)
            fixed (Half* pHalves = halves)
            fixed (Half* pLevels = levels)
            fixed (int* pCols = _columns)
            {
                var pG = pHalves + plane;
                var pB = pHalves + 2 * plane;
                if (bands == 1)
                {
                    for (var y = 0; y < h; y++)
                    {
                        var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                        var o = y * w;
                        if (contiguousX)
                        {
                            var s = srcRow + startX;
                            for (var x = 0; x < w; x++)
                            {
                                var v = pLevels[s[x]];
                                pHalves[o + x] = v;
                                pG[o + x] = v;
                                pB[o + x] = v;
                            }
                        }
                        else
                        {
                            for (var x = 0; x < w; x++)
                            {
                                var v = pLevels[srcRow[pCols[x]]];
                                pHalves[o + x] = v;
                                pG[o + x] = v;
                                pB[o + x] = v;
                            }
                        }
                    }

                    return;
                }

                for (var y = 0; y < h; y++)
                {
                    var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                    var o = y * w;
                    if (contiguousX)
                    {
                        var s = srcRow + startX * 3;
                        for (var x = 0; x < w; x++, s += 3)
                        {
                            pHalves[o + x] = pLevels[s[0]];
                            pG[o + x] = pLevels[s[1]];
                            pB[o + x] = pLevels[s[2]];
                        }
                    }
                    else
                    {
                        for (var x = 0; x < w; x++)
                        {
                            var p = srcRow + pCols[x];
                            pHalves[o + x] = pLevels[p[0]];
                            pG[o + x] = pLevels[p[1]];
                            pB[o + x] = pLevels[p[2]];
                        }
                    }
                }
            }

            return;
        }

        var floats = FloatInput.AsSpan(0, tensorLen);
        var floatLevels = TilePixels.FloatLevels;
        fixed (byte* pPixels = pixels)
        fixed (float* pFloats = floats)
        fixed (float* pLevels = floatLevels)
        fixed (int* pCols = _columns)
        {
            var pG = pFloats + plane;
            var pB = pFloats + 2 * plane;
            if (bands == 1)
            {
                for (var y = 0; y < h; y++)
                {
                    var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                    var o = y * w;
                    if (contiguousX)
                    {
                        var s = srcRow + startX;
                        for (var x = 0; x < w; x++)
                        {
                            var v = pLevels[s[x]];
                            pFloats[o + x] = v;
                            pG[o + x] = v;
                            pB[o + x] = v;
                        }
                    }
                    else
                    {
                        for (var x = 0; x < w; x++)
                        {
                            var v = pLevels[srcRow[pCols[x]]];
                            pFloats[o + x] = v;
                            pG[o + x] = v;
                            pB[o + x] = v;
                        }
                    }
                }

                return;
            }

            for (var y = 0; y < h; y++)
            {
                var srcRow = pPixels + (long)tile.SourceY(y, srcHeight) * stride;
                var o = y * w;
                if (contiguousX)
                {
                    var s = srcRow + startX * 3;
                    for (var x = 0; x < w; x++, s += 3)
                    {
                        pFloats[o + x] = pLevels[s[0]];
                        pG[o + x] = pLevels[s[1]];
                        pB[o + x] = pLevels[s[2]];
                    }
                }
                else
                {
                    for (var x = 0; x < w; x++)
                    {
                        var p = srcRow + pCols[x];
                        pFloats[o + x] = pLevels[p[0]];
                        pG[o + x] = pLevels[p[1]];
                        pB[o + x] = pLevels[p[2]];
                    }
                }
            }
        }
    }

    /// <summary>The input from an interleaved RGB context, as <see cref="Fill"/> makes it from the page.</summary>
    public unsafe void FillInterleaved(ReadOnlySpan<byte> rgb)
    {
        var plane = checked(ContextWidth * ContextHeight);
        var tensorLen = checked(plane * 3);
        if (rgb.Length < tensorLen)
        {
            throw new ArgumentOutOfRangeException(nameof(rgb));
        }

        if (HalfInput is not null)
        {
            var halves = MemoryMarshal.Cast<Float16, Half>(HalfInput.AsSpan(0, tensorLen));
            var levels = TilePixels.HalfLevels;
            fixed (byte* pRgb = rgb)
            fixed (Half* pR = halves)
            fixed (Half* pLevels = levels)
            {
                var pG = pR + plane;
                var pB = pR + 2 * plane;
                var src = pRgb;
                var s = 0;
                var limit = plane - 4;
                for (; s <= limit; s += 4, src += 12)
                {
                    pR[s] = pLevels[src[0]]; pG[s] = pLevels[src[1]]; pB[s] = pLevels[src[2]];
                    pR[s + 1] = pLevels[src[3]]; pG[s + 1] = pLevels[src[4]]; pB[s + 1] = pLevels[src[5]];
                    pR[s + 2] = pLevels[src[6]]; pG[s + 2] = pLevels[src[7]]; pB[s + 2] = pLevels[src[8]];
                    pR[s + 3] = pLevels[src[9]]; pG[s + 3] = pLevels[src[10]]; pB[s + 3] = pLevels[src[11]];
                }

                for (; s < plane; s++, src += 3)
                {
                    pR[s] = pLevels[src[0]];
                    pG[s] = pLevels[src[1]];
                    pB[s] = pLevels[src[2]];
                }
            }

            return;
        }

        var floats = FloatInput.AsSpan(0, tensorLen);
        var floatLevels = TilePixels.FloatLevels;
        fixed (byte* pRgb = rgb)
        fixed (float* pR = floats)
        fixed (float* pLevels = floatLevels)
        {
            var pG = pR + plane;
            var pB = pR + 2 * plane;
            var src = pRgb;
            var s = 0;
            var limit = plane - 4;
            for (; s <= limit; s += 4, src += 12)
            {
                pR[s] = pLevels[src[0]]; pG[s] = pLevels[src[1]]; pB[s] = pLevels[src[2]];
                pR[s + 1] = pLevels[src[3]]; pG[s + 1] = pLevels[src[4]]; pB[s + 1] = pLevels[src[5]];
                pR[s + 2] = pLevels[src[6]]; pG[s + 2] = pLevels[src[7]]; pB[s + 2] = pLevels[src[8]];
                pR[s + 3] = pLevels[src[9]]; pG[s + 3] = pLevels[src[10]]; pB[s + 3] = pLevels[src[11]];
            }

            for (; s < plane; s++, src += 3)
            {
                pR[s] = pLevels[src[0]];
                pG[s] = pLevels[src[1]];
                pB[s] = pLevels[src[2]];
            }
        }
    }

    public override ReadOnlySpan<byte> ReadSpan(out int width, out int height)
    {
        var span = _rgb.AsSpan(0, OutputLength);
        ReadInto(span);
        width = ResultWidth;
        height = ResultHeight;
        return span;
    }

    /// <summary>The output as interleaved 8-bit RGB into <paramref name="rgb"/>.</summary>
    public void ReadInto(Span<byte> rgb)
    {
        rgb = rgb[..OutputLength];
        var plane = ResultWidth * ResultHeight;
        if (HalfOutput is not null)
        {
            var bits = MemoryMarshal.Cast<Float16, ushort>(HalfOutput.AsSpan(0, plane * 3));
            var lut = TilePixels.HalfToByte;
            ref var bRef = ref MemoryMarshal.GetReference(bits);
            ref var lRef = ref MemoryMarshal.GetArrayDataReference(lut);
            ref var rgbRef = ref MemoryMarshal.GetReference(rgb);
            var plane2 = plane * 2;
            for (var i = 0; i < plane; i++)
            {
                var o = i * 3;
                System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o) =
                    System.Runtime.CompilerServices.Unsafe.Add(ref lRef, System.Runtime.CompilerServices.Unsafe.Add(ref bRef, i));
                System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 1) =
                    System.Runtime.CompilerServices.Unsafe.Add(ref lRef, System.Runtime.CompilerServices.Unsafe.Add(ref bRef, plane + i));
                System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 2) =
                    System.Runtime.CompilerServices.Unsafe.Add(ref lRef, System.Runtime.CompilerServices.Unsafe.Add(ref bRef, plane2 + i));
            }

            return;
        }

        var floats = FloatOutput.AsSpan(0, plane * 3);
        var s = 0;
        if (Vector256.IsHardwareAccelerated && plane >= Vector256<float>.Count)
        {
            var zero = Vector256<float>.Zero;
            var one = Vector256.Create(1f);
            var scale255 = Vector256.Create(255f);
            var half = Vector256.Create(0.5f);
            var maxByte = Vector256.Create(255);
            var zeroInt = Vector256<int>.Zero;
            Span<int> rLane = stackalloc int[8];
            Span<int> gLane = stackalloc int[8];
            Span<int> bLane = stackalloc int[8];
            ref var fRef = ref MemoryMarshal.GetReference(floats);
            ref var rgbRef = ref MemoryMarshal.GetReference(rgb);
            var limit = plane - Vector256<float>.Count;
            for (; s <= limit; s += Vector256<float>.Count)
            {
                var vr = Vector256.LoadUnsafe(ref fRef, (nuint)s);
                var vg = Vector256.LoadUnsafe(ref fRef, (nuint)(plane + s));
                var vb = Vector256.LoadUnsafe(ref fRef, (nuint)(2 * plane + s));
                ToByteLane256(vr, zero, one, scale255, half, maxByte, zeroInt).CopyTo(rLane);
                ToByteLane256(vg, zero, one, scale255, half, maxByte, zeroInt).CopyTo(gLane);
                ToByteLane256(vb, zero, one, scale255, half, maxByte, zeroInt).CopyTo(bLane);
                var o = s * 3;
                for (var k = 0; k < 8; k++, o += 3)
                {
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o) = (byte)rLane[k];
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 1) = (byte)gLane[k];
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 2) = (byte)bLane[k];
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && plane >= Vector128<float>.Count)
        {
            var zero = Vector128<float>.Zero;
            var one = Vector128.Create(1f);
            var scale255 = Vector128.Create(255f);
            var half = Vector128.Create(0.5f);
            var maxByte = Vector128.Create(255);
            var zeroInt = Vector128<int>.Zero;
            Span<int> rLane = stackalloc int[4];
            Span<int> gLane = stackalloc int[4];
            Span<int> bLane = stackalloc int[4];
            ref var fRef = ref MemoryMarshal.GetReference(floats);
            ref var rgbRef = ref MemoryMarshal.GetReference(rgb);
            var limit = plane - Vector128<float>.Count;
            for (; s <= limit; s += Vector128<float>.Count)
            {
                var vr = Vector128.LoadUnsafe(ref fRef, (nuint)s);
                var vg = Vector128.LoadUnsafe(ref fRef, (nuint)(plane + s));
                var vb = Vector128.LoadUnsafe(ref fRef, (nuint)(2 * plane + s));
                ToByteLane128(vr, zero, one, scale255, half, maxByte, zeroInt).CopyTo(rLane);
                ToByteLane128(vg, zero, one, scale255, half, maxByte, zeroInt).CopyTo(gLane);
                ToByteLane128(vb, zero, one, scale255, half, maxByte, zeroInt).CopyTo(bLane);
                var o = s * 3;
                for (var k = 0; k < 4; k++, o += 3)
                {
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o) = (byte)rLane[k];
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 1) = (byte)gLane[k];
                    System.Runtime.CompilerServices.Unsafe.Add(ref rgbRef, o + 2) = (byte)bLane[k];
                }
            }
        }

        for (; s < plane; s++)
        {
            rgb[s * 3] = TilePixels.ToByte(floats[s]);
            rgb[s * 3 + 1] = TilePixels.ToByte(floats[plane + s]);
            rgb[s * 3 + 2] = TilePixels.ToByte(floats[2 * plane + s]);
        }
    }

    private static Vector256<int> ToByteLane256(
        Vector256<float> v, Vector256<float> zero, Vector256<float> one,
        Vector256<float> scale255, Vector256<float> half, Vector256<int> maxByte, Vector256<int> zeroInt)
    {
        var gt0 = Vector256.GreaterThan(v, zero);
        var lt1 = Vector256.LessThan(v, one);
        var inRange = Vector256.BitwiseAnd(gt0, lt1);
        var safe = Vector256.ConditionalSelect(inRange, v, zero);
        var scaled = Vector256.ConvertToInt32(safe * scale255 + half);
        return Vector256.ConditionalSelect(gt0.AsInt32(),
            Vector256.ConditionalSelect(lt1.AsInt32(), scaled, maxByte),
            zeroInt);
    }

    private static Vector128<int> ToByteLane128(
        Vector128<float> v, Vector128<float> zero, Vector128<float> one,
        Vector128<float> scale255, Vector128<float> half, Vector128<int> maxByte, Vector128<int> zeroInt)
    {
        var gt0 = Vector128.GreaterThan(v, zero);
        var lt1 = Vector128.LessThan(v, one);
        var inRange = Vector128.BitwiseAnd(gt0, lt1);
        var safe = Vector128.ConditionalSelect(inRange, v, zero);
        var scaled = Vector128.ConvertToInt32(safe * scale255 + half);
        return Vector128.ConditionalSelect(gt0.AsInt32(),
            Vector128.ConditionalSelect(lt1.AsInt32(), scaled, maxByte),
            zeroInt);
    }
}

/// <summary>
/// A model on ONNX Runtime's CPU provider. Light models run with one intra-op thread per worker; heavy
/// models at higher thread counts cap concurrent workers inside a tighter activation budget and share
/// the remaining threads through <c>IntraOpNumThreads</c> with <c>EnableCpuMemArena = false</c> and
/// <c>EnableMemoryPattern = true</c>.
/// </summary>
internal sealed class OnnxTileModel : TileModel
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly Lock _gate = new();
    private int _activePages;
    private bool _disposed;

    private OnnxTileModel(
        InferenceSession session, string inputName, string outputName,
        bool halfInput, bool halfOutput, int crop, int intraOpThreads)
    {
        _session = session;
        _inputName = inputName;
        _outputName = outputName;
        HalfInput = halfInput;
        HalfOutput = halfOutput;
        ContextCrop = crop;
        IntraOpThreads = intraOpThreads;
    }

    public override UpscaleEngineKind Kind => UpscaleEngineKind.OnnxCpu;
    public override int ContextCrop { get; }
    public override bool HalfInput { get; }
    public override bool HalfOutput { get; }
    internal int IntraOpThreads { get; }

    public override bool ReleaseTileBuffers()
    {
        lock (_gate)
        {
            return _activePages == 0 && ClearBufferPool();
        }
    }

    public static OnnxTileModel Load(string path, string inputName, int intraOpThreads = 1)
    {
        var threads = Math.Max(1, intraOpThreads);
        using var options = OnnxMemoryOptions.Create(intraOpThreads: threads, fixedShapes: true);
        var session = new InferenceSession(path, options);
        try
        {
            var output = session.OutputNames[0];
            var inputType = ElementType(session.InputMetadata[inputName]);
            var outputType = ElementType(session.OutputMetadata[output]);
            var crop = ReadContextCrop(session);
            return new OnnxTileModel(session, inputName, output,
                inputType == TensorElementType.Float16, outputType == TensorElementType.Float16, crop, threads);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activePages++;
        }

        return new Page(this, workers);
    }

    private void ReleasePage()
    {
        var disposeNow = false;
        lock (_gate)
        {
            _activePages--;
            if (_activePages == 0 && _disposed)
            {
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            DisposeBufferPool();
            _session.Dispose();
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activePages > 0)
            {
                // Wait for active pages to release before disposing pooled bindings and the ORT session.
                return;
            }
        }

        DisposeBufferPool();
        _session.Dispose();
    }

    private static int ReadContextCrop(InferenceSession session)
    {
        if (!session.ModelMetadata.CustomMetadataMap.TryGetValue(OnnxPageUpscaler.ContextCropKey, out var text))
        {
            return 0;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var crop))
        {
            throw new InvalidDataException($"The model's {OnnxPageUpscaler.ContextCropKey} '{text}' is not a number.");
        }

        return crop <= UpscaleTiling.ContextPad
            ? crop
            : throw new InvalidDataException(
                $"The model crops {crop} px of context per side but tiles carry {UpscaleTiling.ContextPad}.");
    }

    private static TensorElementType ElementType(NodeMetadata metadata) =>
        metadata.ElementDataType is TensorElementType.Float or TensorElementType.Float16
            ? metadata.ElementDataType
            : throw new InvalidDataException($"Unsupported tensor type {metadata.ElementDataType}.");

    private sealed class Page(OnnxTileModel model, int workers) : TilePage
    {
        private int _disposed;

        public override int Concurrency => workers;

        public override TileBuffers CreateBuffers(TileModel _, int contextWidth, int contextHeight, int scale, int outputScale) =>
            model.RentPinnedBuffers(contextWidth, contextHeight, scale, outputScale);

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new Runner(model, (PinnedTileBuffers)buffers, stop);

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                model.ReleasePage();
            }
        }
    }

    /// <summary>
    /// Reusable ORT native binding over a worker's pinned buffers, cached on <see cref="PinnedTileBacking.RunnerState"/>
    /// across pages of the same context shape so ORT writes each result in place without per-page native setup churn.
    /// Disposed immediately on cancellation, shape change, buffer pool clear, or model disposal.
    /// </summary>
    private sealed class CachedBinding : IDisposable
    {
        public CachedBinding(OnnxTileModel model, PinnedTileBuffers buffers)
        {
            Model = model;
            ContextWidth = buffers.ContextWidth;
            ContextHeight = buffers.ContextHeight;
            long[] inputShape = [1, 3, buffers.ContextHeight, buffers.ContextWidth];
            long[] outputShape = [1, 3, buffers.ResultHeight, buffers.ResultWidth];
            OrtValue? input = null;
            OrtValue? output = null;
            OrtIoBinding? binding = null;
            RunOptions? runOptions = null;
            try
            {
                input = buffers.HalfInput is not null
                    ? OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.HalfInput.AsMemory(0, buffers.InputLength), inputShape)
                    : OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.FloatInput.AsMemory(0, buffers.InputLength), inputShape);
                output = buffers.HalfOutput is not null
                    ? OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.HalfOutput.AsMemory(0, buffers.OutputLength), outputShape)
                    : OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.FloatOutput.AsMemory(0, buffers.OutputLength), outputShape);
                binding = model._session.CreateIoBinding();
                binding.BindInput(model._inputName, input);
                binding.BindOutput(model._outputName, output);
                runOptions = new RunOptions();
            }
            catch
            {
                runOptions?.Dispose();
                binding?.Dispose();
                input?.Dispose();
                output?.Dispose();
                throw;
            }

            Input = input;
            Output = output;
            Binding = binding;
            RunOptions = runOptions;
        }

        public OnnxTileModel Model { get; }
        public int ContextWidth { get; }
        public int ContextHeight { get; }
        public OrtValue Input { get; }
        public OrtValue Output { get; }
        public OrtIoBinding Binding { get; }
        public RunOptions RunOptions { get; }
        public volatile bool Terminated;

        public bool Matches(OnnxTileModel model, int contextWidth, int contextHeight) =>
            ReferenceEquals(Model, model) && ContextWidth == contextWidth && ContextHeight == contextHeight && !Terminated;

        public void Dispose()
        {
            RunOptions.Dispose();
            Binding.Dispose();
            Input.Dispose();
            Output.Dispose();
        }
    }

    /// <summary>One <see cref="OrtValue"/> pair over the worker's buffers, bound once and reused across same-shape pages.</summary>
    private sealed class Runner : TileRunner
    {
        private readonly OnnxTileModel _model;
        private readonly PinnedTileBuffers _buffers;
        private readonly CachedBinding _cached;
        private readonly bool _ownsCached;
        private readonly CancellationTokenRegistration _terminate;
        private int _disposed;

        public Runner(OnnxTileModel model, PinnedTileBuffers buffers, CancellationToken stop)
        {
            _model = model;
            _buffers = buffers;
            if (buffers.IsPooled && buffers.Backing.RunnerState is CachedBinding existing && existing.Matches(model, buffers.ContextWidth, buffers.ContextHeight))
            {
                _cached = existing;
                _ownsCached = false;
            }
            else
            {
                var old = buffers.Backing.RunnerState;
                buffers.Backing.RunnerState = null;
                old?.Dispose();
                _cached = new CachedBinding(model, buffers);
                if (buffers.IsPooled)
                {
                    buffers.Backing.RunnerState = _cached;
                    _ownsCached = false;
                }
                else
                {
                    _ownsCached = true;
                }
            }

            var cached = _cached;
            _terminate = stop.Register(() =>
            {
                cached.Terminated = true;
                cached.RunOptions.Terminate = true;
            });
        }

        public override void Run(CancellationToken ct)
        {
            try
            {
                _model._session.RunWithBinding(_cached.RunOptions, _cached.Binding);
            }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _terminate.Dispose();
            if (_ownsCached || _cached.Terminated)
            {
                if (ReferenceEquals(_buffers.Backing.RunnerState, _cached))
                {
                    _buffers.Backing.RunnerState = null;
                }

                _cached.Dispose();
            }
        }
    }
}
