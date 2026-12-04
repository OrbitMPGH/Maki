using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Maki.Core.Images.Upscaling;

/// <summary>
/// <see cref="UpscalePixels.TakeColourFrom(byte[], int, int, byte[], int, int, int)"/> for an output that is
/// stitched and encoded a few rows at a time, so the whole page never has to be in one buffer. Rows are
/// read and written through <see cref="OutputRow"/>. Every pixel gets the same arithmetic as the
/// whole-page pass, so the bytes are the same.
/// </summary>
public sealed unsafe class UpscaleColourRows : IDisposable
{
    /// <summary>Output row <c>y</c>, interleaved RGB.</summary>
    public delegate Span<byte> OutputRow(int y);

    /// <summary>Output rows per parallel band.</summary>
    private const int BandRows = 64;

    private readonly byte[]? _managedSource;
    private readonly NativeRaster? _nativeSource;
    private readonly int _sourceLength;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly int _scale;
    private readonly int _width;
    private readonly int _height;
    private readonly int _guideLength;
    private readonly int _chromaLen;
    private readonly int _smoothLen;
    private readonly object _scratchLock = new();
    private readonly Stack<(IntPtr Chroma, IntPtr Smooth)> _scratch = new();
    private IntPtr _guide;
    private int _guideRows;

    public UpscaleColourRows(byte[] source, int sourceWidth, int sourceHeight, int scale)
    {
        if (scale < 1 || source.Length != sourceWidth * sourceHeight * 3)
        {
            throw new ArgumentException("The source must be interleaved RGB of its size, the scale whole.", nameof(source));
        }

        _managedSource = source;
        _sourceLength = source.Length;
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

    /// <summary>
    /// Uses <paramref name="source"/> without copying. The caller owns <paramref name="source"/> and must keep it
    /// undisposed until this instance is no longer used.
    /// </summary>
    public UpscaleColourRows(NativeRaster source, int scale)
    {
        if (scale < 1 || source.Bands != 3 || source.ByteLength > int.MaxValue)
        {
            throw new ArgumentException("The source must be interleaved RGB of its size, the scale whole.", nameof(source));
        }

        _ = source.Pointer;
        _nativeSource = source;
        _sourceLength = (int)source.ByteLength;
        _sourceWidth = source.Width;
        _sourceHeight = source.Height;
        _scale = scale;
        _width = source.Width * scale;
        _height = source.Height * scale;
        _guideLength = source.Width * source.Height;
        var sourceRows = BandRows / scale + 2;
        _chromaLen = (sourceRows + 2 * Reach) * source.Width * 2;
        _smoothLen = sourceRows * source.Width * 2;
        _guide = Marshal.AllocHGlobal(_guideLength);
    }

    private static int Reach => UpscalePixels.SmoothReach * UpscalePixels.SmoothStep;

    /// <summary>How many output rows from the top must be stitched before the rows above <paramref name="end"/> can be coloured.</summary>
    public int RowsNeededFor(int end)
    {
        if (end <= 0)
        {
            return 0;
        }

        var last = LastSourceRow(end);
        return Math.Min(_height, Math.Min(_sourceHeight, last + Reach + 1) * _scale);
    }

    /// <summary>
    /// Takes the model's luma at source size from the output rows above <paramref name="stitched"/>, which must
    /// all be stitched and none of them coloured yet. Rows already taken are skipped.
    /// </summary>
    public void AddGuide(int stitched, OutputRow rows, int threads = 1)
    {
        var guidePtr = Volatile.Read(ref _guide);
        ObjectDisposedException.ThrowIf(guidePtr == IntPtr.Zero, this);
        var end = Math.Min(_sourceHeight, stitched / _scale);
        var start = _guideRows;
        if (end <= start)
        {
            return;
        }

        var scale = _scale;
        var sourceWidth = _sourceWidth;
        var area = scale * scale;
        var halfArea = area / 2;

        void ComputeRow(int y)
        {
            var gRow = (byte*)guidePtr + (long)y * sourceWidth;
            if (scale == 2)
            {
                var r0 = rows(y * 2);
                var r1 = rows(y * 2 + 1);
                var needBytes = checked(sourceWidth * 6);
                if (r0.Length < needBytes || r1.Length < needBytes)
                {
                    throw new ArgumentOutOfRangeException(nameof(rows));
                }

                fixed (byte* p0 = r0)
                fixed (byte* p1 = r1)
                {
                    var s0 = p0;
                    var s1 = p1;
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
                    {
                        sum += UpscalePixels.Luma(row[o], row[o + 1], row[o + 2]);
                    }
                }

                gRow[x] = (byte)((sum + halfArea) / area);
            }
        }

        if (threads > 1 && end - start >= 32)
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
            try
            {
                Parallel.For(start, end, options, ComputeRow);
            }
            catch (AggregateException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException);
            }
        }
        else
        {
            for (var y = start; y < end; y++)
            {
                ComputeRow(y);
            }
        }

        _guideRows = end;
    }

    /// <summary>
    /// Colours output rows <paramref name="from"/> up to <paramref name="end"/> in place. The guide must reach
    /// <see cref="RowsNeededFor"/> of <paramref name="end"/>.
    /// </summary>
    public void Colour(int from, int end, OutputRow rows, int threads)
    {
        var guidePtr = Volatile.Read(ref _guide);
        ObjectDisposedException.ThrowIf(guidePtr == IntPtr.Zero, this);
        if (end <= from)
        {
            return;
        }

        if (_guideRows * _scale < RowsNeededFor(end))
        {
            throw new InvalidOperationException("The guide does not reach the rows to colour yet.");
        }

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
                {
                    UpscalePixels.ChromaRow(sourceSpan, chromaSpan, _sourceWidth, y, chromaTop);
                }

                var guideSpan = new ReadOnlySpan<byte>((void*)guidePtr, _guideLength);
                UpscalePixels.SmoothRows(chromaSpan, chromaTop, guideSpan, smoothSpan, first, _sourceWidth, _sourceHeight,
                    first, last + 1);
                for (var y = top; y < bottom; y++)
                {
                    UpscalePixels.ColourRow(rows(y), _width, smoothSpan, first, _sourceWidth, _sourceHeight, _scale, y);
                }

                return buffers;
            },
            ReturnScratch);
    }

    private (IntPtr Chroma, IntPtr Smooth) RentScratch()
    {
        lock (_scratchLock)
        {
            if (_scratch.TryPop(out var existing))
            {
                return existing;
            }
        }

        var chroma = Marshal.AllocHGlobal((nint)(_chromaLen * sizeof(short)));
        try
        {
            var smooth = Marshal.AllocHGlobal((nint)(_smoothLen * sizeof(float)));
            return (chroma, smooth);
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
        if (ptr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(ptr);
        }

        lock (_scratchLock)
        {
            while (_scratch.TryPop(out var item))
            {
                Marshal.FreeHGlobal(item.Chroma);
                Marshal.FreeHGlobal(item.Smooth);
            }
        }
    }

    /// <summary>The last source row the bilinear of output rows above <paramref name="end"/> reads.</summary>
    private int LastSourceRow(int end) =>
        Math.Min(_sourceHeight - 1, (int)UpscalePixels.SourceY(end - 1, _scale, _sourceHeight) + 1);
}
