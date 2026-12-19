using System.Runtime.ExceptionServices;

namespace Maki.Core.Images.Upscaling;

// Row-banded equivalent of UpscalePixels.TakeColourFrom so pages are coloured in strips with identical arithmetic.
public sealed unsafe class UpscaleColourRows : IDisposable
{
    public delegate Span<byte> OutputRow(int y);

    private const int BandRows = 64;

    private readonly byte[]? _managedSource;
    private readonly NativeRaster? _nativeSource;
    private readonly int _sourceLength, _sourceWidth, _sourceHeight, _scale, _width, _height, _guideLength, _chromaLen, _smoothLen;
    private readonly object _scratchLock = new();
    private readonly Stack<(IntPtr Chroma, IntPtr Smooth)> _scratch = new();
    private IntPtr _guide;
    private int _guideRows;

    public UpscaleColourRows(byte[] source, int sourceWidth, int sourceHeight, int scale)
        : this(Validate(source, sourceWidth, sourceHeight, scale), null, source.Length, sourceWidth, sourceHeight, scale) { }

    // Caller owns NativeRaster and must keep it alive until this instance is no longer used.
    public UpscaleColourRows(NativeRaster source, int scale)
        : this(null, Validate(source, scale), (int)source.ByteLength, source.Width, source.Height, scale) { }

    private UpscaleColourRows(byte[]? managedSource, NativeRaster? nativeSource, int sourceLength, int sourceWidth, int sourceHeight, int scale)
    {
        _managedSource = managedSource;
        _nativeSource = nativeSource;
        _sourceLength = sourceLength;
        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        _scale = scale;
        _width = sourceWidth * scale;
        _height = sourceHeight * scale;
        _guideLength = sourceWidth * sourceHeight;
        var sourceRows = BandRows / scale + 2;
        _chromaLen = (sourceRows + 2 * Reach) * sourceWidth * 2;
        _smoothLen = sourceRows * sourceWidth * 2;
        _guide = Marshal.AllocHGlobal(_guideLength);
    }

    private static byte[] Validate(byte[] source, int sourceWidth, int sourceHeight, int scale) =>
        scale < 1 || source.Length != sourceWidth * sourceHeight * 3
            ? throw new ArgumentException("The source must be interleaved RGB of its size, the scale whole.", nameof(source))
            : source;

    private static NativeRaster Validate(NativeRaster source, int scale)
    {
        if (scale < 1 || source.Bands != 3 || source.ByteLength > int.MaxValue)
            throw new ArgumentException("The source must be interleaved RGB of its size, the scale whole.", nameof(source));
        _ = source.Pointer;
        return source;
    }

    private static int Reach => UpscalePixels.SmoothReach * UpscalePixels.SmoothStep;

    public int RowsNeededFor(int end) =>
        end <= 0 ? 0 : Math.Min(_height, Math.Min(_sourceHeight, LastSourceRow(end) + Reach + 1) * _scale);

    public void AddGuide(int stitched, OutputRow rows, int threads = 1)
    {
        var guidePtr = Volatile.Read(ref _guide);
        ObjectDisposedException.ThrowIf(guidePtr == IntPtr.Zero, this);
        var end = Math.Min(_sourceHeight, stitched / _scale);
        var start = _guideRows;
        if (end <= start) return;

        int scale = _scale, sourceWidth = _sourceWidth, area = scale * scale, halfArea = area / 2;

        void ComputeRow(int y)
        {
            var gRow = (byte*)guidePtr + (long)y * sourceWidth;
            if (scale == 2)
            {
                var r0 = rows(y * 2);
                var r1 = rows(y * 2 + 1);
                var needBytes = checked(sourceWidth * 6);
                if (r0.Length < needBytes || r1.Length < needBytes) throw new ArgumentOutOfRangeException(nameof(rows));

                fixed (byte* p0 = r0)
                fixed (byte* p1 = r1)
                {
                    byte* s0 = p0, s1 = p1;
                    for (var x = 0; x < sourceWidth; x++, s0 += 6, s1 += 6)
                    {
                        var sum = UpscalePixels.LumaFast(s0[0], s0[1], s0[2])
                            + UpscalePixels.LumaFast(s0[3], s0[4], s0[5])
                            + UpscalePixels.LumaFast(s1[0], s1[1], s1[2])
                            + UpscalePixels.LumaFast(s1[3], s1[4], s1[5]);
                        gRow[x] = (byte)((sum + 2) >> 2);
                    }
                }
                return;
            }

            for (var x = 0; x < sourceWidth; x++)
            {
                var sum = 0;
                for (var dy = 0; dy < scale; dy++)
                {
                    var row = rows(y * scale + dy);
                    var o = x * scale * 3;
                    for (var dx = 0; dx < scale; dx++, o += 3)
                        sum += UpscalePixels.Luma(row[o], row[o + 1], row[o + 2]);
                }
                gRow[x] = (byte)((sum + halfArea) / area);
            }
        }

        if (threads > 1 && end - start >= 32)
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
            try { Parallel.For(start, end, options, ComputeRow); }
            catch (AggregateException ex) when (ex.InnerException is not null) { ExceptionDispatchInfo.Throw(ex.InnerException); }
        }
        else
        {
            for (var y = start; y < end; y++) ComputeRow(y);
        }

        _guideRows = end;
    }

    public void Colour(int from, int end, OutputRow rows, int threads)
    {
        var guidePtr = Volatile.Read(ref _guide);
        ObjectDisposedException.ThrowIf(guidePtr == IntPtr.Zero, this);
        if (end <= from) return;
        if (_guideRows * _scale < RowsNeededFor(end))
            throw new InvalidOperationException("The guide does not reach the rows to colour yet.");

        var nativePtr = _nativeSource is not null ? _nativeSource.Pointer : IntPtr.Zero;
        var bands = (end - from + BandRows - 1) / BandRows;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        Parallel.For(0, bands, options,
            RentScratch,
            (band, _, buffers) =>
            {
                var top = from + band * BandRows;
                var bottom = Math.Min(end, top + BandRows);
                var first = (int)UpscalePixels.SourceY(top, _scale, _sourceHeight);
                var last = LastSourceRow(bottom);
                var chromaTop = Math.Max(0, first - Reach);
                var sourceSpan = _managedSource is not null
                    ? _managedSource.AsSpan()
                    : new ReadOnlySpan<byte>((void*)nativePtr, _sourceLength);
                var chromaSpan = new Span<short>((void*)buffers.Chroma, _chromaLen);
                var smoothSpan = new Span<float>((void*)buffers.Smooth, _smoothLen);
                for (var y = chromaTop; y < Math.Min(_sourceHeight, last + Reach + 1); y++)
                    UpscalePixels.ChromaRow(sourceSpan, chromaSpan, _sourceWidth, y, chromaTop);

                var guideSpan = new ReadOnlySpan<byte>((void*)guidePtr, _guideLength);
                UpscalePixels.SmoothRows(chromaSpan, chromaTop, guideSpan, smoothSpan, first, _sourceWidth, _sourceHeight, first, last + 1);
                for (var y = top; y < bottom; y++)
                    UpscalePixels.ColourRow(rows(y), _width, smoothSpan, first, _sourceWidth, _sourceHeight, _scale, y);
                return buffers;
            },
            ReturnScratch);
    }

    private (IntPtr Chroma, IntPtr Smooth) RentScratch()
    {
        lock (_scratchLock)
            if (_scratch.TryPop(out var existing)) return existing;

        var chroma = Marshal.AllocHGlobal((nint)(_chromaLen * sizeof(short)));
        try
        {
            return (chroma, Marshal.AllocHGlobal((nint)(_smoothLen * sizeof(float))));
        }
        catch
        {
            Marshal.FreeHGlobal(chroma);
            throw;
        }
    }

    private void ReturnScratch((IntPtr Chroma, IntPtr Smooth) buffers)
    {
        lock (_scratchLock)
        {
            if (Volatile.Read(ref _guide) != IntPtr.Zero)
            {
                _scratch.Push(buffers);
                return;
            }
        }

        Marshal.FreeHGlobal(buffers.Chroma);
        Marshal.FreeHGlobal(buffers.Smooth);
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~UpscaleColourRows() => Release();

    private void Release()
    {
        var ptr = Interlocked.Exchange(ref _guide, IntPtr.Zero);
        if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        lock (_scratchLock)
            while (_scratch.TryPop(out var item))
            {
                Marshal.FreeHGlobal(item.Chroma);
                Marshal.FreeHGlobal(item.Smooth);
            }
    }

    private int LastSourceRow(int end) =>
        Math.Min(_sourceHeight - 1, (int)UpscalePixels.SourceY(end - 1, _scale, _sourceHeight) + 1);
}
