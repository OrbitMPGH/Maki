using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

// Decoded 8-bit pixels in native memory rather than managed LOH, freed deterministically on Dispose.
public sealed unsafe class NativeRaster : IDisposable
{
    private enum Allocator : byte { Vips, HGlobal, Native }

    private IntPtr _pointer;
    private readonly Allocator _allocator;

    private NativeRaster(IntPtr pointer, long byteLength, int width, int height, int bands, Allocator allocator)
    {
        _pointer = pointer;
        ByteLength = byteLength;
        Width = width;
        Height = height;
        Bands = bands;
        _allocator = allocator;
    }

    public int Width { get; }
    public int Height { get; }
    public int Bands { get; }
    public int Stride => Width * Bands;
    public long ByteLength { get; }

    public IntPtr Pointer
    {
        get
        {
            var ptr = Volatile.Read(ref _pointer);
            ObjectDisposedException.ThrowIf(ptr == IntPtr.Zero, this);
            return ptr;
        }
    }

    public ReadOnlySpan<byte> Span => ByteLength <= int.MaxValue
        ? new ReadOnlySpan<byte>((void*)Pointer, (int)ByteLength)
        : throw new InvalidOperationException("The raster is larger than one span.");

    public Span<byte> WritableSpan => ByteLength <= int.MaxValue
        ? new Span<byte>((void*)Pointer, (int)ByteLength)
        : throw new InvalidOperationException("The raster is larger than one span.");

    public ReadOnlySpan<byte> Row(int y) => (uint)y < (uint)Height
        ? new ReadOnlySpan<byte>((byte*)Pointer + (long)y * Stride, Stride)
        : throw new ArgumentOutOfRangeException(nameof(y));

    public Span<byte> WritableRow(int y) => (uint)y < (uint)Height
        ? new Span<byte>((byte*)Pointer + (long)y * Stride, Stride)
        : throw new ArgumentOutOfRangeException(nameof(y));

    public void CopyFrom(NativeRaster source, int sourceX, int sourceY, int width, int height, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Bands != Bands) throw new ArgumentException("Band counts differ", nameof(source));
        if (width <= 0 || height <= 0) return;
        if (sourceX < 0 || sourceY < 0 || x < 0 || y < 0 ||
            (long)sourceX + width > source.Width || (long)sourceY + height > source.Height ||
            (long)x + width > Width || (long)y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(width), "Copy region falls outside raster bounds.");

        var srcStride = (long)source.Stride;
        var dstStride = (long)Stride;
        var srcPtr = (byte*)source.Pointer;
        var dstPtr = (byte*)Pointer;

        if (sourceX == 0 && x == 0 && width == Width && width == source.Width)
        {
            var totalBytes = (long)height * dstStride;
            Buffer.MemoryCopy(srcPtr + (long)sourceY * srcStride, dstPtr + (long)y * dstStride, totalBytes, totalBytes);
            return;
        }

        var rowBytes = (long)width * Bands;
        var srcBase = srcPtr + (long)sourceY * srcStride + (long)sourceX * Bands;
        var dstBase = dstPtr + (long)y * dstStride + (long)x * Bands;
        for (var row = 0; row < height; row++)
            Buffer.MemoryCopy(srcBase + (long)row * srcStride, dstBase + (long)row * dstStride, rowBytes, rowBytes);
    }

    public static NativeRaster Allocate(int width, int height, int bands, bool zeroInitialize = false, bool opaqueAlpha = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (bands is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(bands), bands, "1, 3 or 4 bands");

        var stride = checked(width * bands);
        var byteLength = checked((long)stride * height);
        var ptr = (byte*)(zeroInitialize ? NativeMemory.AllocZeroed((nuint)byteLength) : NativeMemory.Alloc((nuint)byteLength));
        try
        {
            if (opaqueAlpha && bands == 4)
                for (long i = 3; i < byteLength; i += 4)
                    ptr[i] = 255;

            return new NativeRaster((IntPtr)ptr, byteLength, width, height, bands, Allocator.Native);
        }
        catch
        {
            NativeMemory.Free(ptr);
            throw;
        }
    }

    public ReadOnlySpan<byte> Rows(int top, int count)
    {
        if (top < 0 || count < 0 || (long)top + count > Height)
            throw new ArgumentOutOfRangeException(nameof(top));

        var bytes = (long)count * Stride;
        if (bytes > int.MaxValue)
            throw new InvalidOperationException("The row slice is larger than one span.");

        return new ReadOnlySpan<byte>((byte*)Pointer + (long)top * Stride, (int)bytes);
    }

    public static NativeRaster FromVips(VipsImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Format != Enums.BandFormat.Uchar)
            throw new ArgumentException("Expected an 8-bit image.", nameof(image));

        var ptr = image.WriteToMemory(out var size);
        return FromVipsMemory(ptr, size, image.Width, image.Height, image.Bands);
    }

    internal static NativeRaster FromVipsMemory(IntPtr pointer, ulong byteLength, int width, int height, int bands) =>
        FromOwned(pointer, (long)byteLength, width, height, bands, Allocator.Vips);

    internal static NativeRaster FromHGlobal(IntPtr pointer, long byteLength, int width, int height, int bands) =>
        FromOwned(pointer, byteLength, width, height, bands, Allocator.HGlobal);

    private static NativeRaster FromOwned(IntPtr pointer, long byteLength, int width, int height, int bands, Allocator allocator)
    {
        var expected = (long)width * height * bands;
        if (pointer == IntPtr.Zero || byteLength != expected)
        {
            if (pointer != IntPtr.Zero) FreePointer(pointer, allocator);
            throw new ArgumentException("Pixel count does not match the size.", nameof(byteLength));
        }

        try
        {
            return new NativeRaster(pointer, expected, width, height, bands, allocator);
        }
        catch
        {
            FreePointer(pointer, allocator);
            throw;
        }
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~NativeRaster() => Release();

    private void Release()
    {
        var ptr = Interlocked.Exchange(ref _pointer, IntPtr.Zero);
        if (ptr != IntPtr.Zero) FreePointer(ptr, _allocator);
    }

    private static void FreePointer(IntPtr ptr, Allocator allocator)
    {
        switch (allocator)
        {
            case Allocator.Vips: global::NetVips.NetVips.Free(ptr); break;
            case Allocator.HGlobal: Marshal.FreeHGlobal(ptr); break;
            case Allocator.Native: NativeMemory.Free((void*)ptr); break;
        }
    }
}
