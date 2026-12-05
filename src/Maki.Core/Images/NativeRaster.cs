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
    private IntPtr _pointer;
    private readonly bool _vipsMemory;

    private NativeRaster(IntPtr pointer, long byteLength, int width, int height, int bands, bool vipsMemory)
    {
        _pointer = pointer;
        ByteLength = byteLength;
        Width = width;
        Height = height;
        Bands = bands;
        _vipsMemory = vipsMemory;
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
            return new NativeRaster(pointer, expected, width, height, bands, vipsMemory: true);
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
            return new NativeRaster(pointer, expected, width, height, bands, vipsMemory: false);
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

        if (_vipsMemory)
        {
            global::NetVips.NetVips.Free(ptr);
        }
        else
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
