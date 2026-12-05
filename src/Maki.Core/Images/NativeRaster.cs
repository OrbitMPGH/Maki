using System.Runtime.InteropServices;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

/// <summary>
/// Decoded 8-bit pixels held in native memory rather than the managed large-object heap, freed
/// deterministically on <see cref="Dispose"/>. Used by the server upscaler and credit page OCR so
/// decoded pages never accumulate across a burst waiting for a gen2 collection and libvips output
/// needs no managed copy.
/// </summary>
public sealed unsafe class NativeRaster : IDisposable
{
    private enum Allocator : byte
    {
        Vips,
        HGlobal,
        Native
    }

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

    public ReadOnlySpan<byte> Span
    {
        get
        {
            if (ByteLength > int.MaxValue)
            {
                throw new InvalidOperationException("The raster is larger than one span.");
            }

            return new ReadOnlySpan<byte>((void*)Pointer, (int)ByteLength);
        }
    }

    /// <summary>Writable view of the native pixel buffer for in-place edits.</summary>
    public Span<byte> WritableSpan
    {
        get
        {
            if (ByteLength > int.MaxValue)
            {
                throw new InvalidOperationException("The raster is larger than one span.");
            }

            return new Span<byte>((void*)Pointer, (int)ByteLength);
        }
    }

    public ReadOnlySpan<byte> Row(int y)
    {
        if ((uint)y >= (uint)Height)
        {
            throw new ArgumentOutOfRangeException(nameof(y));
        }

        return new ReadOnlySpan<byte>((byte*)Pointer + (long)y * Stride, Stride);
    }

    /// <summary>Writable view of row <paramref name="y"/>.</summary>
    public Span<byte> WritableRow(int y)
    {
        if ((uint)y >= (uint)Height)
        {
            throw new ArgumentOutOfRangeException(nameof(y));
        }

        return new Span<byte>((byte*)Pointer + (long)y * Stride, Stride);
    }

    /// <summary>Copies a <paramref name="width"/> x <paramref name="height"/> block of <paramref name="source"/> into this raster. Both must have the same band count.</summary>
    public void CopyFrom(NativeRaster source, int sourceX, int sourceY, int width, int height, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Bands != Bands)
        {
            throw new ArgumentException("Band counts differ", nameof(source));
        }

        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (sourceX < 0 || sourceY < 0 || x < 0 || y < 0 ||
            (long)sourceX + width > source.Width || (long)sourceY + height > source.Height ||
            (long)x + width > Width || (long)y + height > Height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Copy region falls outside raster bounds.");
        }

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
        {
            Buffer.MemoryCopy(srcBase + (long)row * srcStride, dstBase + (long)row * dstStride, rowBytes, rowBytes);
        }
    }

    /// <summary>Allocates an unowned native pixel buffer freed on <see cref="Dispose"/>.</summary>
    public static NativeRaster Allocate(int width, int height, int bands, bool zeroInitialize = false, bool opaqueAlpha = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (bands is not (1 or 3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(bands), bands, "1, 3 or 4 bands");
        }

        var stride = checked(width * bands);
        var byteLength = checked((long)stride * height);
        var ptr = (byte*)(zeroInitialize
            ? NativeMemory.AllocZeroed((nuint)byteLength)
            : NativeMemory.Alloc((nuint)byteLength));
        try
        {
            if (opaqueAlpha && bands == 4)
            {
                for (long i = 3; i < byteLength; i += 4)
                {
                    ptr[i] = 255;
                }
            }

            return new NativeRaster((IntPtr)ptr, byteLength, width, height, bands, Allocator.Native);
        }
        catch
        {
            NativeMemory.Free(ptr);
            throw;
        }
    }

    /// <summary>Zero-copy view of <paramref name="count"/> contiguous rows starting at <paramref name="top"/>.</summary>
    public ReadOnlySpan<byte> Rows(int top, int count)
    {
        if (top < 0 || count < 0 || (long)top + count > Height)
        {
            throw new ArgumentOutOfRangeException(nameof(top));
        }

        var bytes = (long)count * Stride;
        if (bytes > int.MaxValue)
        {
            throw new InvalidOperationException("The row slice is larger than one span.");
        }

        return new ReadOnlySpan<byte>((byte*)Pointer + (long)top * Stride, (int)bytes);
    }

    /// <summary>Materializes an 8-bit <see cref="VipsImage"/> directly into native memory without a managed copy.</summary>
    public static NativeRaster FromVips(VipsImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Format != Enums.BandFormat.Uchar)
        {
            throw new ArgumentException("Expected an 8-bit image.", nameof(image));
        }

        var ptr = image.WriteToMemory(out var size);
        return FromVipsMemory(ptr, size, image.Width, image.Height, image.Bands);
    }

    /// <summary>Takes ownership of a buffer returned by <c>VipsImage.WriteToMemory(out ulong)</c>.</summary>
    internal static NativeRaster FromVipsMemory(IntPtr pointer, ulong byteLength, int width, int height, int bands)
    {
        var expected = (long)width * height * bands;
        if (pointer == IntPtr.Zero || (long)byteLength != expected)
        {
            if (pointer != IntPtr.Zero)
            {
                global::NetVips.NetVips.Free(pointer);
            }

            throw new ArgumentException("Pixel count does not match the size.", nameof(byteLength));
        }

        try
        {
            return new NativeRaster(pointer, expected, width, height, bands, Allocator.Vips);
        }
        catch
        {
            global::NetVips.NetVips.Free(pointer);
            throw;
        }
    }

    /// <summary>Takes ownership of a buffer allocated with <see cref="Marshal.AllocHGlobal(nint)"/>.</summary>
    internal static NativeRaster FromHGlobal(IntPtr pointer, long byteLength, int width, int height, int bands)
    {
        var expected = (long)width * height * bands;
        if (pointer == IntPtr.Zero || byteLength != expected)
        {
            if (pointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pointer);
            }

            throw new ArgumentException("Pixel count does not match the size.", nameof(byteLength));
        }

        try
        {
            return new NativeRaster(pointer, expected, width, height, bands, Allocator.HGlobal);
        }
        catch
        {
            Marshal.FreeHGlobal(pointer);
            throw;
        }
    }

    /// <summary>Copies the pixels into a managed <see cref="Raster"/>.</summary>
    public Raster ToRaster()
    {
        var managed = GC.AllocateUninitializedArray<byte>((int)ByteLength);
        Span.CopyTo(managed);
        return Raster.Wrap(Width, Height, Bands, managed);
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
        if (ptr == IntPtr.Zero)
        {
            return;
        }

        switch (_allocator)
        {
            case Allocator.Vips:
                global::NetVips.NetVips.Free(ptr);
                break;
            case Allocator.HGlobal:
                Marshal.FreeHGlobal(ptr);
                break;
            case Allocator.Native:
                NativeMemory.Free((void*)ptr);
                break;
        }
    }
}
