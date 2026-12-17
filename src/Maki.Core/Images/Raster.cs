using System.Runtime.InteropServices;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

public readonly record struct Rgba(byte R, byte G, byte B, byte A = 255);

/// <summary>
/// Decoded 8-bit sRGB pixels in a plain managed array, for work that moves pixels around rather
/// than filtering them (the page descramblers) and for tests that build or inspect images.
/// <see cref="Bands"/> is 3 (RGB) or 4 (RGBA), interleaved, rows top to bottom with no padding.
/// </summary>
public sealed class Raster
{
    public int Width { get; }
    public int Height { get; }
    public int Bands { get; }
    public byte[] Pixels { get; }

    public int Stride => Width * Bands;

    public Raster(int width, int height, int bands = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (bands is not (3 or 4)) throw new ArgumentOutOfRangeException(nameof(bands), bands, "3 or 4 bands");
        Width = width;
        Height = height;
        Bands = bands;
        Pixels = new byte[width * height * bands];
        if (bands == 4)
        {
            for (var i = 3; i < Pixels.Length; i += 4) Pixels[i] = 255;
        }
    }

    public Raster(int width, int height, Rgba fill, int bands = 4) : this(width, height, bands)
    {
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            this[x, y] = fill;
    }

    private Raster(int width, int height, int bands, byte[] pixels)
    {
        Width = width;
        Height = height;
        Bands = bands;
        Pixels = pixels;
    }

    /// <summary>Takes <paramref name="pixels"/> as they are, without a copy.</summary>
    internal static Raster Wrap(int width, int height, int bands, byte[] pixels)
    {
        if (pixels.Length != width * height * bands) throw new ArgumentException("Pixel count does not match the size", nameof(pixels));
        return new Raster(width, height, bands, pixels);
    }

    public Rgba this[int x, int y]
    {
        get
        {
            var o = Offset(x, y);
            return Bands == 1
                ? new Rgba(Pixels[o], Pixels[o], Pixels[o], 255)
                : new Rgba(Pixels[o], Pixels[o + 1], Pixels[o + 2], Bands == 4 ? Pixels[o + 3] : (byte)255);
        }
        set
        {
            var o = Offset(x, y);
            Pixels[o] = value.R;
            if (Bands == 1) return;
            Pixels[o + 1] = value.G;
            Pixels[o + 2] = value.B;
            if (Bands == 4) Pixels[o + 3] = value.A;
        }
    }

    public Span<byte> Row(int y) => Pixels.AsSpan(y * Stride, Stride);

    public Raster Clone() => new(Width, Height, Bands, (byte[])Pixels.Clone());

    /// <summary>Copies a <paramref name="width"/> x <paramref name="height"/> block of <paramref name="source"/> into this raster. Both must have the same band count.</summary>
    public void CopyFrom(Raster source, int sourceX, int sourceY, int width, int height, int x, int y)
    {
        if (source.Bands != Bands) throw new ArgumentException("Band counts differ", nameof(source));
        var bytes = width * Bands;
        for (var row = 0; row < height; row++)
        {
            source.Row(sourceY + row).Slice(sourceX * Bands, bytes).CopyTo(Row(y + row).Slice(x * Bands, bytes));
        }
    }

    /// <summary>
    /// Decodes the first frame as 8-bit sRGB. Orientation is left as stored, like the pixels a site
    /// scrambled. With 3 bands any alpha is dropped; with 4 an opaque one is added when missing.
    /// </summary>
    public static Raster Decode(byte[] bytes, int bands = 4)
    {
        if (bands is not (3 or 4)) throw new ArgumentOutOfRangeException(nameof(bands), bands, "3 or 4 bands");
        using var loaded = OpenWhole(bytes);
        using var srgb = ToSrgb(loaded);
        using var shaped = bands == 3
            ? (srgb.HasAlpha() ? srgb.ExtractBand(0, n: 3) : srgb.Copy())
            : (srgb.HasAlpha() ? srgb.Copy() : srgb.Bandjoin(255));
        return new Raster(shaped.Width, shaped.Height, bands, shaped.WriteToMemory<byte>());
    }

    /// <summary>
    /// <see cref="Decode"/> with 3 bands, keeping only the columns from <paramref name="left"/> up to
    /// <paramref name="right"/> (cut to the image), so only that strip is held in memory. Its pixels
    /// are the ones a whole decode has there. Also gives the whole image's size; no columns when none are left.
    /// </summary>
    public static (Raster? Columns, int X, int Width, int Height) DecodeColumns(byte[] bytes, int left, int right)
    {
        using var loaded = ImageCodec.Open(bytes);
        int fullWidth = loaded.Width, fullHeight = loaded.Height;
        var x0 = Math.Clamp(left, 0, fullWidth);
        var x1 = Math.Clamp(right, x0, fullWidth);
        if (x1 == x0)
        {
            return (null, x0, fullWidth, fullHeight);
        }

        using var cut = loaded.Crop(x0, 0, x1 - x0, fullHeight);
        using var srgb = ToSrgb(cut);
        if (srgb.HasAlpha())
        {
            using var rgb = srgb.ExtractBand(0, n: 3);
            return (new Raster(rgb.Width, rgb.Height, 3, rgb.WriteToMemory<byte>()), x0, fullWidth, fullHeight);
        }

        return (new Raster(srgb.Width, srgb.Height, 3, srgb.WriteToMemory<byte>()), x0, fullWidth, fullHeight);
    }

    /// <summary>
    /// As <see cref="Decode(byte[], int)"/> with 3 bands, keeping the decoded pixels in native memory
    /// rather than a managed large-object array. Caller must dispose the returned <see cref="NativeRaster"/>.
    /// </summary>
    public static NativeRaster DecodeNative(byte[] bytes) => DecodeNative(bytes, out _);

    /// <summary>
    /// Decodes the first frame as 8-bit sRGB in native memory, using 3-band RGB unless
    /// <paramref name="preserveAlpha"/> is true and the image has an alpha channel (4-band RGBA).
    /// </summary>
    public static NativeRaster DecodeNative(byte[] bytes, bool preserveAlpha)
    {
        if (!preserveAlpha)
        {
            return DecodeNative(bytes);
        }

        using var loaded = OpenWhole(bytes);
        using var srgb = ToSrgb(loaded);
        var bands = srgb.HasAlpha() ? 4 : 3;
        if (srgb.Bands != bands)
        {
            using var shaped = srgb.Bands > bands ? srgb.ExtractBand(0, n: bands) : srgb.Bandjoin(255);
            var shapedPtr = shaped.WriteToMemory(out var shapedSize);
            return NativeRaster.FromVipsMemory(shapedPtr, shapedSize, shaped.Width, shaped.Height, bands);
        }

        var ptr = srgb.WriteToMemory(out var size);
        return NativeRaster.FromVipsMemory(ptr, size, srgb.Width, srgb.Height, bands);
    }

    /// <summary>
    /// As <see cref="DecodeNative(byte[])"/>, also reporting the stored EXIF orientation tag (1 when absent)
    /// so callers that edit in stored pixel coordinates can rotate the result to upright afterwards.
    /// </summary>
    public static NativeRaster DecodeNative(byte[] bytes, out int orientation)
    {
        using var loaded = OpenWhole(bytes);
        orientation = loaded.Contains("orientation") && loaded.Get("orientation") is int o and >= 2 and <= 8 ? o : 1;
        using var srgb = ToSrgb(loaded);
        if (srgb.HasAlpha())
        {
            using var rgb = srgb.ExtractBand(0, n: 3);
            var ptr = rgb.WriteToMemory(out var size);
            return NativeRaster.FromVipsMemory(ptr, size, rgb.Width, rgb.Height, 3);
        }

        var srgbPtr = srgb.WriteToMemory(out var srgbSize);
        return NativeRaster.FromVipsMemory(srgbPtr, srgbSize, srgb.Width, srgb.Height, 3);
    }

    /// <summary>
    /// Opens an image that will be decoded whole, refusing one whose header claims more than
    /// <see cref="Reading.ArchiveHealthAnalyzer.MaxPixels"/>: a small file off the network can declare a canvas
    /// that would need gigabytes once decoded.
    /// </summary>
    private static VipsImage OpenWhole(byte[] bytes)
    {
        var loaded = ImageCodec.Open(bytes);
        if ((long)loaded.Width * loaded.Height > Reading.ArchiveHealthAnalyzer.MaxPixels)
        {
            var (width, height) = (loaded.Width, loaded.Height);
            loaded.Dispose();
            throw new VipsException($"image is {width}x{height}, over the decode pixel limit");
        }

        return loaded;
    }

    /// <summary>
    /// Returns an upright copy of a native raster for EXIF <paramref name="orientation"/> (2..8),
    /// or <paramref name="raster"/> itself when already upright. Caller remains responsible for disposing
    /// <paramref name="raster"/> if a new instance is returned.
    /// </summary>
    public static NativeRaster ApplyOrientation(NativeRaster raster, int orientation)
    {
        if (orientation is < 2 or > 8)
        {
            return raster;
        }

        using var raw = VipsImage.NewFromMemory(
            raster.Pointer, (ulong)raster.ByteLength, raster.Width, raster.Height, raster.Bands, Enums.BandFormat.Uchar);
        using var typed = raw.Copy(interpretation: raster.Bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        using var tagged = typed.Mutate(m => m.Set(GValue.GIntType, "orientation", orientation));
        using var upright = tagged.Autorot();
        return NativeRaster.FromVips(upright);
    }

    /// <summary>
    /// Whether <paramref name="bytes"/> starts with a non-JXL format Maki serves (JPEG, PNG, GIF, WebP, or AVIF).
    /// Excludes JPEG XL, HEIC, and BMP via signature sniffing without opening libvips.
    /// </summary>
    public static bool IsSupportedRasterFormat(ReadOnlySpan<byte> bytes) =>
        Download.ImageValidator.SniffMediaType(bytes) is not null;

    /// <summary>
    /// Width, height and band count from the header for non-JXL images in a served format
    /// (JPEG, PNG, GIF, WebP, or AVIF), or null for JPEG XL, HEIC, BMP, or unreadable bytes.
    /// </summary>
    public static (int Width, int Height, int Bands)? TryNonJxlShape(ReadOnlySpan<byte> bytes) =>
        IsSupportedRasterFormat(bytes) ? ImageCodec.TryShape(bytes) : null;

    /// <summary>
    /// As <see cref="DecodeColumns(byte[], int, int)"/>, keeping the column strip in native memory
    /// rather than a managed large-object array. Caller must dispose the returned <see cref="NativeRaster"/>.
    /// </summary>
    public static (NativeRaster? Columns, int X, int Width, int Height) DecodeColumnsNative(byte[] bytes, int left, int right)
    {
        using var loaded = ImageCodec.Open(bytes);
        int fullWidth = loaded.Width, fullHeight = loaded.Height;
        var x0 = Math.Clamp(left, 0, fullWidth);
        var x1 = Math.Clamp(right, x0, fullWidth);
        if (x1 == x0)
        {
            return (null, x0, fullWidth, fullHeight);
        }

        using var cut = loaded.Crop(x0, 0, x1 - x0, fullHeight);
        using var srgb = ToSrgb(cut);
        if (srgb.HasAlpha())
        {
            using var rgb = srgb.ExtractBand(0, n: 3);
            var ptr = rgb.WriteToMemory(out var size);
            return (NativeRaster.FromVipsMemory(ptr, size, rgb.Width, rgb.Height, 3), x0, fullWidth, fullHeight);
        }

        var srgbPtr = srgb.WriteToMemory(out var srgbSize);
        return (NativeRaster.FromVipsMemory(srgbPtr, srgbSize, srgb.Width, srgb.Height, 3), x0, fullWidth, fullHeight);
    }

    /// <summary>Callback receiving one decoded 3-band RGB horizontal band of a page.</summary>
    public delegate void BandAction(ReadOnlySpan<byte> rgb, int width, int height, int bandTop, int bandHeight);

    /// <summary>
    /// Streams a 3-band 8-bit sRGB image in overlapping horizontal bands of up to <paramref name="bandHeight"/>
    /// rows (with <paramref name="overlap"/> shared rows between adjacent bands) in native memory, decoding
    /// each source scanline once sequentially. Returns false without decoding pixels when the image is smaller
    /// than <paramref name="minWidth"/> x <paramref name="minHeight"/>. When <paramref name="acquireGate"/> is
    /// given, it is held only during libvips decode work and released before <paramref name="onBand"/> runs.
    /// </summary>
    public static unsafe bool DecodeBandsNative(
        byte[] bytes, int bandHeight, int overlap, BandAction onBand, out int width, out int height,
        int minWidth = 1, int minHeight = 1, Func<IDisposable>? acquireGate = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bandHeight, overlap);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);

        using var loaded = ImageCodec.Open(bytes);
        width = loaded.Width;
        height = loaded.Height;
        if (width < minWidth || height < minHeight)
        {
            return false;
        }

        using var srgb = ToSrgb(loaded);
        using var shaped = srgb.HasAlpha() ? srgb.ExtractBand(0, n: 3) : srgb.Copy();
        width = shaped.Width;
        height = shaped.Height;
        if (width < minWidth || height < minHeight)
        {
            return false;
        }

        if (height <= bandHeight)
        {
            NativeRaster single;
            using (acquireGate?.Invoke())
            {
                var ptr = shaped.WriteToMemory(out var size);
                single = NativeRaster.FromVipsMemory(ptr, size, width, height, 3);
            }

            using (single)
            {
                onBand(single.Span, width, height, 0, height);
            }

            return true;
        }

        var stride = checked((long)width * 3);
        var bandBytes = checked(stride * bandHeight);
        if (bandBytes > int.MaxValue)
        {
            throw new InvalidOperationException("Band buffer exceeds span limit.");
        }

        var step = bandHeight - overlap;
        var bandBuf = (byte*)NativeMemory.Alloc((nuint)bandBytes);
        try
        {
            var firstRows = Math.Min(bandHeight, height);
            using (acquireGate?.Invoke())
            {
                CopyStrip(shaped, 0, firstRows, width, bandBuf);
            }

            onBand(new ReadOnlySpan<byte>(bandBuf, (int)(firstRows * stride)), width, height, 0, firstRows);

            var bandTop = 0;
            var bandRows = firstRows;
            while (bandTop + bandRows < height)
            {
                var fetchTop = bandTop + bandRows;
                var fetchRows = Math.Min(step, height - fetchTop);
                var nextTop = bandTop + step;
                var keepRows = fetchTop - nextTop;
                if (keepRows > 0)
                {
                    var keepBytes = (int)(keepRows * stride);
                    new ReadOnlySpan<byte>(bandBuf + (long)(bandRows - keepRows) * stride, keepBytes)
                        .CopyTo(new Span<byte>(bandBuf, keepBytes));
                }

                using (acquireGate?.Invoke())
                {
                    CopyStrip(shaped, fetchTop, fetchRows, width, bandBuf + keepRows * stride);
                }

                bandTop = nextTop;
                bandRows = keepRows + fetchRows;
                onBand(new ReadOnlySpan<byte>(bandBuf, (int)(bandRows * stride)), width, height, bandTop, bandRows);
            }
        }
        finally
        {
            NativeMemory.Free(bandBuf);
        }

        return true;

        static void CopyStrip(VipsImage image, int top, int rows, int w, byte* dst)
        {
            using var strip = image.Crop(0, top, w, rows);
            var ptr = strip.WriteToMemory(out var size);
            try
            {
                var expected = (ulong)w * (ulong)rows * 3UL;
                if (ptr == IntPtr.Zero || size != expected)
                {
                    throw new InvalidOperationException("Decoded band size mismatch.");
                }

                Buffer.MemoryCopy((void*)ptr, dst, (long)expected, (long)expected);
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    global::NetVips.NetVips.Free(ptr);
                }
            }
        }
    }

    /// <summary>Encodes a 3- or 4-band native raster as JPEG (4:2:0, alpha ignored, metadata stripped) without a managed pixel copy.</summary>
    public static byte[] EncodeJpeg(NativeRaster raster, int quality)
    {
        using var image = ToVips(raster, dropAlpha: true);
        return image.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
    }

    /// <summary>
    /// Encodes a 3- or 4-band native raster as WebP (metadata stripped) without a managed pixel copy.
    /// Defaults to <paramref name="effort"/> 2 for live ephemeral cleaned page serving.
    /// </summary>
    public static byte[] EncodeWebp(NativeRaster raster, int quality, int effort = 2)
    {
        using var image = ToVips(raster, dropAlpha: false);
        return image.WebpsaveBuffer(q: quality, effort: effort, smartSubsample: false, keep: Enums.ForeignKeep.None);
    }

    /// <summary>Encodes a 3- or 4-band native raster as lossless WebP (metadata stripped) without a managed pixel copy.</summary>
    public static byte[] EncodeWebpLossless(NativeRaster raster)
    {
        using var image = ToVips(raster, dropAlpha: false);
        return image.WebpsaveBuffer(lossless: true, exact: true, keep: Enums.ForeignKeep.None);
    }

    /// <summary>Encodes a 3- or 4-band native raster as PNG (metadata stripped) without a managed pixel copy.</summary>
    public static byte[] EncodePng(NativeRaster raster, int compression = 6)
    {
        using var image = ToVips(raster, dropAlpha: false);
        return image.PngsaveBuffer(compression: compression, keep: Enums.ForeignKeep.None);
    }

    /// <summary>Encodes a 3- or 4-band native raster as GIF (metadata stripped) without a managed pixel copy.</summary>
    public static byte[] EncodeGif(NativeRaster raster)
    {
        using var image = ToVips(raster, dropAlpha: false);
        return image.GifsaveBuffer(keep: Enums.ForeignKeep.None);
    }

    private static VipsImage ToVips(NativeRaster raster, bool dropAlpha)
    {
        if (raster.Bands is not (3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(raster), raster.Bands, "3 or 4 bands");
        }

        using var raw = VipsImage.NewFromMemory(
            raster.Pointer, (ulong)raster.ByteLength, raster.Width, raster.Height, raster.Bands, Enums.BandFormat.Uchar);
        if (dropAlpha && raster.Bands == 4)
        {
            using var rgb = raw.ExtractBand(0, n: 3);
            return rgb.Copy(interpretation: Enums.Interpretation.Srgb);
        }

        return raw.Copy(interpretation: Enums.Interpretation.Srgb);
    }

    /// <summary>JPEG ignores alpha, the way Maki's pages always have: the colour values are kept as they are.</summary>
    public byte[] EncodeJpeg(int quality)
    {
        using var image = ToVips(dropAlpha: true);
        return image.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
    }

    public byte[] EncodeWebp(int quality) =>
        Save(image => image.WebpsaveBuffer(q: quality, keep: Enums.ForeignKeep.None));

    public byte[] EncodeWebpLossless() =>
        Save(image => image.WebpsaveBuffer(lossless: true, exact: true, keep: Enums.ForeignKeep.None));

    /// <param name="compression">zlib level, 0 (none) to 9.</param>
    public byte[] EncodePng(int compression = 6) =>
        Save(image => image.PngsaveBuffer(compression: compression, keep: Enums.ForeignKeep.None));

    public byte[] EncodeGif() => Save(image => image.GifsaveBuffer(keep: Enums.ForeignKeep.None));

    private byte[] Save(Func<VipsImage, byte[]> save)
    {
        using var image = ToVips(dropAlpha: false);
        return save(image);
    }

    private VipsImage ToVips(bool dropAlpha)
    {
        using var raw = ImageCodec.FromMemory(Pixels, Width, Height, Bands);
        if (dropAlpha && Bands == 4)
        {
            using var rgb = raw.ExtractBand(0, n: 3);
            return rgb.Copy(interpretation: Enums.Interpretation.Srgb);
        }

        return raw.Copy(interpretation: Enums.Interpretation.Srgb);
    }

    /// <summary>
    /// Converts whatever was stored (greyscale, CMYK, 16-bit, an embedded profile) to plain 8-bit
    /// sRGB, so the pixel values are the ones a browser would show.
    /// </summary>
    internal static VipsImage ToSrgb(VipsImage image)
    {
        if (image.Contains("icc-profile-data"))
        {
            try
            {
                return image.IccTransform("srgb", embedded: true, depth: 8);
            }
            catch (VipsException)
            {
                // A broken profile is ignored, the way a browser does.
            }
        }

        if (image.Interpretation == Enums.Interpretation.Srgb && image.Format == Enums.BandFormat.Uchar)
        {
            return image.Copy();
        }

        using var converted = image.Colourspace(Enums.Interpretation.Srgb);
        return converted.Format == Enums.BandFormat.Uchar ? converted.Copy() : converted.Cast(Enums.BandFormat.Uchar);
    }

    /// <summary>
    /// Removes <paramref name="hits"/> from <paramref name="page"/> by materializing only the horizontal
    /// bands covering the matched stamps and splicing them back into the libvips stream for encoding,
    /// avoiding a full-page native raster allocation on tall strips.
    /// </summary>
    public static (byte[] Bytes, string ContentType)? CleanWatermarksEncoded(
        byte[] page,
        IReadOnlyList<(Watermarks.WatermarkTemplate Template, int X, int Y)> hits,
        int quality,
        int webpEffort = 2)
    {
        if (ImageCodec.TryShape(page) is { } shape && Math.Max(shape.Width, shape.Height) <= ImageCodec.MaxWebpEdge)
        {
            using var raster = DecodeNative(page, out _);
            var changed = false;
            foreach (var (t, hx, hy) in hits)
            {
                if (raster.Width == t.PageWidth)
                {
                    changed |= Watermarks.WatermarkRemover.Remove(raster.WritableSpan, raster.Width, raster.Height, t, hx, hy);
                }
            }

            return changed ? (EncodeWebp(raster, quality, webpEffort), "image/webp") : null;
        }

        // Random access allows materializing stamp bands first before Join streams untouched regions for >16k JPEG.
        using var loaded = ImageCodec.Load(page, access: Enums.Access.Random);
        using var srgb = ToSrgb(loaded);
        using var rgb = srgb.HasAlpha() ? srgb.ExtractBand(0, n: 3) : srgb.Copy();
        int width = rgb.Width, height = rgb.Height;

        var applicable = new List<(Watermarks.WatermarkTemplate Template, int X, int Y, int Y0, int Y1)>();
        foreach (var (t, hx, hy) in hits)
        {
            if (width != t.PageWidth)
            {
                continue;
            }

            int cx = Math.Max(0, -hx), cy = Math.Max(0, -hy);
            var cw = Math.Min(t.Width, width - hx) - cx;
            var ch = Math.Min(t.Height, height - hy) - cy;
            if (cw < 8 || ch < 8)
            {
                continue;
            }

            // Align band bounds to even rows so WatermarkRemover's 2x2 chroma grid parity and Shifted(+1) stay in-bounds.
            var y0 = Math.Max(0, hy + cy) & ~1;
            var y1 = Math.Min(height, hy + cy + ch + 1);
            if (y1 > y0)
            {
                applicable.Add((t, hx, hy, y0, y1));
            }
        }

        if (applicable.Count == 0)
        {
            return null;
        }

        applicable.Sort((a, b) => a.Y0.CompareTo(b.Y0));
        var bands = new List<(int Y0, int Y1, List<(Watermarks.WatermarkTemplate Template, int X, int Y)> Hits)>();
        foreach (var item in applicable)
        {
            if (bands.Count > 0 && item.Y0 <= bands[^1].Y1)
            {
                var last = bands[^1];
                last.Hits.Add((item.Template, item.X, item.Y));
                bands[^1] = (last.Y0, Math.Max(last.Y1, item.Y1), last.Hits);
            }
            else
            {
                bands.Add((item.Y0, item.Y1, [(item.Template, item.X, item.Y)]));
            }
        }

        var rasters = new List<NativeRaster>(bands.Count);
        var parts = new List<VipsImage>(bands.Count * 2 + 1);
        try
        {
            var anyChanged = false;
            var cursor = 0;
            foreach (var (y0, y1, bandHits) in bands)
            {
                if (y0 > cursor)
                {
                    parts.Add(rgb.Crop(0, cursor, width, y0 - cursor));
                }

                using var bandCrop = rgb.Crop(0, y0, width, y1 - y0);
                var ptr = bandCrop.WriteToMemory(out var size);
                var bandRaster = NativeRaster.FromVipsMemory(ptr, size, width, y1 - y0, 3);
                rasters.Add(bandRaster);

                var changed = false;
                foreach (var (t, hx, hy) in bandHits)
                {
                    changed |= Watermarks.WatermarkRemover.Remove(bandRaster.WritableSpan, width, bandRaster.Height, t, hx, hy - y0);
                }

                anyChanged |= changed;
                if (!changed)
                {
                    parts.Add(rgb.Crop(0, y0, width, y1 - y0));
                }
                else
                {
                    using var rawBand = VipsImage.NewFromMemory(bandRaster.Pointer, (ulong)bandRaster.ByteLength, width, bandRaster.Height, 3, Enums.BandFormat.Uchar);
                    parts.Add(rawBand.Copy(interpretation: Enums.Interpretation.Srgb));
                }

                cursor = y1;
            }

            if (!anyChanged)
            {
                return null;
            }

            if (cursor < height)
            {
                parts.Add(rgb.Crop(0, cursor, width, height - cursor));
            }

            var joined = parts[0].Copy();
            try
            {
                for (var i = 1; i < parts.Count; i++)
                {
                    var next = joined.Join(parts[i], Enums.Direction.Vertical);
                    joined.Dispose();
                    joined = next;
                }

                return Math.Max(width, height) > ImageCodec.MaxWebpEdge
                    ? (joined.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None), "image/jpeg")
                    : (joined.WebpsaveBuffer(q: quality, effort: webpEffort, smartSubsample: false, keep: Enums.ForeignKeep.None), "image/webp");
            }
            finally
            {
                joined.Dispose();
            }
        }
        finally
        {
            foreach (var part in parts)
            {
                part.Dispose();
            }

            foreach (var r in rasters)
            {
                r.Dispose();
            }
        }
    }

    private int Offset(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(x), $"({x}, {y}) outside {Width}x{Height}");
        return (y * Width + x) * Bands;
    }
}
