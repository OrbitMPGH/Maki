using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Maki.Core.Images.Upscaling;
using Maki.Core.Io;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

public enum ImageFormat
{
    Jpeg,
    Png,
    Webp,
    Gif,
    Avif,
    Bmp,
    Jxl,
}

public enum TranscodeFormat
{
    Jpeg,
    Png
}

/// <summary>What a header says, read without decoding any pixels.</summary>
public readonly record struct ImageHeader(int Width, int Height, ImageFormat? Format);

/// <summary>
/// libvips' tracked memory for the diagnostics, read without starting libvips: touching any member
/// of <see cref="ImageCodec"/> runs its static constructor, which loads and initialises the library
/// (6 MB of mapped pages) on an instance that has not opened an image.
/// </summary>
public static class ImageCodecMemory
{
    internal static volatile bool Started;

    /// <summary>Zero until something has opened an image.</summary>
    public static long TrackedBytes => Started ? ImageCodec.TrackedMemoryBytes : 0;
}

/// <summary>
/// Every libvips call in Maki goes through here or <see cref="Raster"/>, so the process-wide setup in
/// the static constructor is guaranteed to run before the first image is opened.
/// </summary>
public static class ImageCodec
{
    /// <summary>
    /// The only loaders allowed to touch input. Pages and covers come from scraped sites and user
    /// uploads, so every other libvips loader (TIFF, SVG, PDF, FITS, matrix, ...) stays blocked:
    /// a format Maki never needed is attack surface and nothing else.
    /// </summary>
    private static readonly string[] AllowedLoaders =
    [
        "VipsForeignLoadJpeg",
        "VipsForeignLoadPng",
        "VipsForeignLoadWebp",
        "VipsForeignLoadNsgif",
        "VipsForeignLoadHeif",
    ];

    static ImageCodec()
    {
        // The operation cache keeps recent inputs alive, buffers and open files alike. Maki never
        // repeats an operation on the same input, and a file handle held past dispose blocks
        // File.Move on Windows.
        Cache.Max = 0;
        Cache.MaxMem = 0;
        Cache.MaxFiles = 0;

        // libvips otherwise starts one worker per core for every pipeline, on top of the parallelism
        // ImageWorkGate already allows, and each worker keeps its own buffers. On a 16-core host
        // that is four gated decodes times sixteen threads of native heap that glibc never gives
        // back. Two rather than one because libaom splits an AVIF encode across them for about the
        // memory of one thread (a 14 MP page: 672 MB at one, 689 MB at four, 3.4x faster at four), so
        // the gate runs half as many AVIF pages at once instead. A process global: never set per call.
        global::NetVips.NetVips.Concurrency = EncoderThreads;

        global::NetVips.NetVips.BlockUntrusted = true;
        Operation.Block("VipsForeignLoad", true);
        foreach (var loader in AllowedLoaders)
        {
            Operation.Block(loader, false);
        }

        ImageCodecMemory.Started = true;
    }

    /// <summary>The libvips worker threads of one pipeline, which an AVIF encode uses in full.</summary>
    public const int EncoderThreads = 2;

    /// <summary>Bytes libvips has allocated through its own tracker: pixel buffers, not every malloc it makes.</summary>
    public static long TrackedMemoryBytes => Stats.Mem;

    /// <summary>Reads width, height and format from the header. Throws when the bytes are not an image a permitted loader accepts.</summary>
    public static ImageHeader Identify(byte[] bytes) => Identify(bytes.AsSpan());

    /// <inheritdoc cref="Identify(byte[])"/>
    public static ImageHeader Identify(ReadOnlySpan<byte> bytes)
    {
        if (TryBmp(bytes, out var bmp)) return bmp;
        if (JpegXl.HasSignature(bytes))
        {
            var (width, height, _) = JpegXlHeader(bytes);
            return new ImageHeader(width, height, ImageFormat.Jxl);
        }

        using var image = VipsImage.NewFromBuffer(bytes, access: Enums.Access.Sequential);
        return Header(image, bytes);
    }

    /// <inheritdoc cref="Identify(byte[])"/>
    public static ImageHeader IdentifyFile(string path)
    {
        Span<byte> probe = stackalloc byte[BmpHeaderBytes];
        using (var stream = File.OpenRead(path))
        {
            var read = stream.ReadAtLeast(probe, probe.Length, throwOnEndOfStream: false);
            var prefix = probe[..read];
            if (TryBmp(prefix, out var bmp)) return bmp;
            if (JpegXl.HasSignature(prefix))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(HeaderPrefixBytes);
                try
                {
                    prefix.CopyTo(buffer);
                    var more = stream.ReadAtLeast(buffer.AsSpan(read, HeaderPrefixBytes - read), HeaderPrefixBytes - read, throwOnEndOfStream: false);
                    var (width, height, _) = JpegXlHeader(buffer.AsSpan(0, read + more));
                    return new ImageHeader(width, height, ImageFormat.Jxl);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        using var image = VipsImage.NewFromFile(path, access: Enums.Access.Sequential);
        return Header(image, null);
    }

    /// <summary>Width, height and bands from the header, or null when no permitted loader reads it.</summary>
    public static (int Width, int Height, int Bands)? TryShape(byte[] bytes) => TryShape(bytes.AsSpan());

    /// <summary>
    /// Enough of a page to read its header from: the size of nearly every page, and the whole JPEG XL
    /// header, which comes before any ICC profile or pixels. A page whose header is further in is read whole.
    /// </summary>
    internal const int HeaderPrefixBytes = 64 * 1024;

    /// <inheritdoc cref="TryShape(byte[])"/>
    public static (int Width, int Height, int Bands)? TryShape(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (JpegXl.HasSignature(bytes))
            {
                return JpegXlHeader(bytes);
            }

            if (TryFastHeaderShape(bytes, out var fw, out var fh, out var fb, out _))
            {
                return (fw, fh, fb);
            }

            if (bytes.Length > HeaderPrefixBytes)
            {
                try
                {
                    using var prefix = VipsImage.NewFromBuffer(bytes[..HeaderPrefixBytes], access: Enums.Access.Sequential);
                    return (prefix.Width, prefix.Height, prefix.Bands);
                }
                catch (VipsException)
                {
                }
            }

            using var image = VipsImage.NewFromBuffer(bytes, access: Enums.Access.Sequential);
            return (image.Width, image.Height, image.Bands);
        }
        catch (VipsException)
        {
            return null;
        }
    }

    /// <summary>
    /// The size a browser lays a page out at (EXIF orientation applied), read from the start of the file
    /// without libvips, so a whole chapter's pages can be sized cheaply. Null when the bytes given do not
    /// reach the size, or the format keeps its orientation past them (a WebP with EXIF).
    /// </summary>
    public static (int Width, int Height)? TryUprightSize(ReadOnlySpan<byte> prefix)
    {
        try
        {
            if (JpegXl.HasSignature(prefix))
            {
                var (jw, jh, _) = JpegXl.ReadHeader(prefix);
                return jw > 0 && jh > 0 ? (jw, jh) : null;
            }

            if (TryFastHeaderShape(prefix, out var width, out var height, out _, out var rotated))
            {
                return rotated ? (height, width) : (width, height);
            }

            if (TryBmp(prefix, out var bmp))
            {
                return (bmp.Width, bmp.Height);
            }

            if (Download.ImageValidator.SniffMediaType(prefix) == "image/avif")
            {
                return AvifGrid.TryDisplayedSize(prefix);
            }
        }
        catch (Exception e) when (e is JpegXlException or DllNotFoundException or EndOfStreamException or InvalidDataException or ArgumentException)
        {
        }

        return null;
    }

    /// <summary>
    /// Upright width, height and bands from the header, swapping width and height when EXIF orientation
    /// turns the page 90 or 270 degrees, or null when no permitted loader reads it.
    /// </summary>
    internal static (int Width, int Height, int Bands)? TryOrientedShape(byte[] bytes) => TryOrientedShape(bytes.AsSpan(), openStream: null);

    /// <inheritdoc cref="TryOrientedShape(byte[])"/>
    internal static (int Width, int Height, int Bands)? TryOrientedShape(ReadOnlySpan<byte> bytes, Func<Stream>? openStream = null)
    {
        try
        {
            if (JpegXl.HasSignature(bytes))
            {
                return JpegXlHeader(bytes);
            }

            if (TryFastHeaderShape(bytes, out var fw, out var fh, out var fb, out var fRotated))
            {
                return fRotated ? (fh, fw, fb) : (fw, fh, fb);
            }

            // WebP stores EXIF metadata after the image bitstream, so only non-WebP formats can trust a 64 KB
            // prefix to carry EXIF orientation. When openStream is available, SourceStream reads directly without copying.
            if (openStream is not null)
            {
                using var streamed = OpenFromSource(bytes, openStream, access: Enums.Access.Sequential, failOn: null);
                var img = streamed.Image;
                var streamedRotated = img.Contains("orientation") && img.Get("orientation") is int so and >= 5 and <= 8;
                return streamedRotated ? (img.Height, img.Width, img.Bands) : (img.Width, img.Height, img.Bands);
            }

            var isWebp = Download.ImageValidator.SniffMediaType(bytes) == "image/webp";
            if (!isWebp && bytes.Length > HeaderPrefixBytes)
            {
                try
                {
                    using var prefix = VipsImage.NewFromBuffer(bytes[..HeaderPrefixBytes], access: Enums.Access.Sequential);
                    var prefixRotated = prefix.Contains("orientation") && prefix.Get("orientation") is int po and >= 5 and <= 8;
                    return prefixRotated ? (prefix.Height, prefix.Width, prefix.Bands) : (prefix.Width, prefix.Height, prefix.Bands);
                }
                catch (VipsException)
                {
                }
            }

            using var image = VipsImage.NewFromBuffer(bytes, access: Enums.Access.Sequential);
            var rotated90 = image.Contains("orientation") && image.Get("orientation") is int orientation and >= 5 and <= 8;
            return rotated90 ? (image.Height, image.Width, image.Bands) : (image.Width, image.Height, image.Bands);
        }
        catch (VipsException)
        {
            return null;
        }
    }

    public static ImageHeader? TryIdentify(byte[] bytes) => TryIdentify(bytes.AsSpan());

    public static ImageHeader? TryIdentify(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Identify(bytes);
        }
        catch (VipsException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a page is in colour, or null when it does not load. One band or a B_W header is grey
    /// from the header alone. Three bands are checked in CIELAB on a 128 px wide thumbnail over
    /// mid-tone pixels (excluding white and black gutters), with uniform paper tint and sepia tone
    /// curves neutralized, requiring both mid-tone chroma share and spatial block coverage.
    /// </summary>
    public static bool? IsColour(byte[] bytes) => IsColour(bytes.AsSpan(), bytes, null);

    internal static bool? IsColour(ReadOnlySpan<byte> span, Func<Stream> openStream) => IsColour(span, null, openStream);

    private static bool? IsColour(ReadOnlySpan<byte> span, byte[]? exactArray, Func<Stream>? openStream)
    {
        try
        {
            if (JpegXl.HasSignature(span))
            {
                var (width, height, bands) = JpegXlHeader(span);
                if (bands < 3) return false;
                if ((long)width * height > Reading.ArchiveHealthAnalyzer.MaxPixels) return null;
                using var decoded = DecodeJpegXl(span);
                using var small = decoded.ThumbnailImage(ColourThumbWidth, height: ColourThumbMaxHeight, size: Enums.Size.Down);
                return Colourful(small);
            }

            if (TryFastHeaderShape(span, out var fw, out var fh, out var fb, out _))
            {
                if (fb < 3) return false;
                if ((long)fw * fh > Reading.ArchiveHealthAnalyzer.MaxPixels) return null;
            }
            else
            {
                using var headerLoad = OpenFromSource(span, openStream, access: Enums.Access.Sequential, failOn: null);
                var header = headerLoad.Image;
                if (header.Bands < 3 || header.Interpretation is Enums.Interpretation.Bw or Enums.Interpretation.Grey16)
                {
                    return false;
                }

                if ((long)header.Width * header.Height > Reading.ArchiveHealthAnalyzer.MaxPixels)
                {
                    return null;
                }
            }

            if (exactArray is not null)
            {
                using var thumb = VipsImage.ThumbnailBuffer(exactArray, ColourThumbWidth, height: ColourThumbMaxHeight, size: Enums.Size.Down);
                return thumb.Bands >= 3 && thumb.Interpretation is not (Enums.Interpretation.Bw or Enums.Interpretation.Grey16) && Colourful(thumb);
            }

            if (openStream is not null)
            {
                using var stream = openStream();
                using var source = CreateStreamSource(stream);
                using var streamedThumb = VipsImage.ThumbnailSource(source, ColourThumbWidth, height: ColourThumbMaxHeight, size: Enums.Size.Down);
                return streamedThumb.Bands >= 3 && streamedThumb.Interpretation is not (Enums.Interpretation.Bw or Enums.Interpretation.Grey16) && Colourful(streamedThumb);
            }

            using var copyThumb = VipsImage.ThumbnailBuffer(span.ToArray(), ColourThumbWidth, height: ColourThumbMaxHeight, size: Enums.Size.Down);
            return copyThumb.Bands >= 3 && copyThumb.Interpretation is not (Enums.Interpretation.Bw or Enums.Interpretation.Grey16) && Colourful(copyThumb);
        }
        catch (VipsException)
        {
            return null;
        }
    }

    private const int ColourThumbWidth = 128;

    /// <summary>
    /// The thumbnail is sized by width alone. Fitted into a square box, a webtoon strip shrank to a few
    /// pixels across and its colours averaged out to grey.
    /// </summary>
    private const int ColourThumbMaxHeight = 10_000_000;

    private const float ChromaThresholdSq = 12f * 12f;

    private static unsafe bool Colourful(VipsImage thumb)
    {
        using var rgb = thumb.HasAlpha() ? thumb.Flatten(background: [255, 255, 255]) : thumb.Copy();
        using var lab = rgb.Colourspace(Enums.Interpretation.Lab);
        int width = lab.Width, height = lab.Height, bands = lab.Bands, total = width * height;
        if (total == 0 || bands < 3) return false;

        var mem = lab.WriteToMemory(out _);
        try
        {
            var px = (float*)mem;
            Span<int> histL = stackalloc int[101];
            double s11 = 0, s12 = 0, s22 = 0, s1a = 0, s2a = 0, s1b = 0, s2b = 0;
            double mdA = 0, mdB = 0;
            var mdN = 0;

            for (var i = 0; i < total; i++)
            {
                var o = i * bands;
                float l = px[o], a = px[o + 1], b = px[o + 2];
                histL[Math.Clamp((int)l, 0, 100)]++;
                if (l <= 5f) continue;

                // Fit tint as c1*u + c2*u*(1-u): u covers paper tint, u*(1-u) covers a midtone sepia arch.
                double u = l * 0.01, f2 = u * (1.0 - u);
                s11 += u * u; s12 += u * f2; s22 += f2 * f2;
                s1a += u * a; s2a += f2 * a; s1b += u * b; s2b += f2 * b;
                if (l is >= 40f and < 70f) { mdA += a; mdB += b; mdN++; }
            }

            int l90 = 100, acc = 0, target90 = (int)(total * 0.90);
            for (var li = 0; li <= 100; li++)
                if ((acc += histL[li]) >= target90) { l90 = li; break; }

            var paperMinL = MathF.Max(l90, 75f);
            double pA = 0, pB = 0, pSq = 0;
            var pCount = 0;
            for (var i = 0; i < total; i++)
            {
                var o = i * bands;
                if (px[o] < paperMinL) continue;
                double a = px[o + 1], b = px[o + 2];
                pA += a; pB += b; pSq += a * a + b * b; pCount++;
            }

            var hasTintedPaper = false;
            if (pCount >= Math.Max(16, total / 20))
            {
                double meanA = pA / pCount, meanB = pB / pCount;
                var meanSq = meanA * meanA + meanB * meanB;
                var spread = Math.Sqrt(Math.Max(0, pSq / pCount - meanSq));
                hasTintedPaper = spread < 3.5 && Math.Sqrt(meanSq) is >= 3.0 and <= 32.0;
            }

            var det = s11 * s22 - s12 * s12;
            float c1 = 0, c2 = 0, d1 = 0, d2 = 0;
            var isSepia = false;
            if (det > 1e-6)
            {
                c1 = (float)((s22 * s1a - s12 * s2a) / det);
                c2 = (float)((-s12 * s1a + s11 * s2a) / det);
                d1 = (float)((s22 * s1b - s12 * s2b) / det);
                d2 = (float)((-s12 * s1b + s11 * s2b) / det);

                if (!hasTintedPaper && mdN >= 16)
                {
                    var mdC = Math.Sqrt(mdA * mdA + mdB * mdB) / mdN;
                    double a50 = 0.5 * c1 + 0.25 * c2, b50 = 0.5 * d1 + 0.25 * d2;
                    var hue = Math.Atan2(b50, a50) * (180.0 / Math.PI);
                    if (hue < 0) hue += 360.0;
                    isSepia = mdC >= 5.0 && a50 * a50 + b50 * b50 <= 32.0 * 32.0 && hue is >= 65.0 and <= 95.0;
                }
            }

            var subtract = (hasTintedPaper && det > 1e-6) || isSepia;
            var whiteCut = hasTintedPaper ? MathF.Min(95f, l90 - 4f) : 95f;
            var colourful = HasSpreadColour(px, width, height, bands, whiteCut, subtract, c1, c2, d1, d2, out var meanResidual);
            return isSepia && meanResidual >= 4.0
                ? HasSpreadColour(px, width, height, bands, whiteCut, false, 0, 0, 0, 0, out _)
                : colourful;
        }
        finally
        {
            global::NetVips.NetVips.Free(mem);
        }
    }

    private static unsafe bool HasSpreadColour(float* px, int width, int height, int bands, float whiteCut,
        bool subtract, float c1, float c2, float d1, float d2, out double meanResidual)
    {
        int total = width * height, blockCols = (width + 7) / 8, numBlocks = blockCols * ((height + 7) / 8);
        var blockMid = ArrayPool<byte>.Shared.Rent(numBlocks);
        var blockCol = ArrayPool<byte>.Shared.Rent(numBlocks);
        Array.Clear(blockMid, 0, numBlocks);
        Array.Clear(blockCol, 0, numBlocks);
        try
        {
            int midCount = 0, colourCount = 0;
            double residualSum = 0;
            for (var y = 0; y < height; y++)
            {
                var blockRow = (y >> 3) * blockCols;
                for (var x = 0; x < width; x++)
                {
                    var o = (y * width + x) * bands;
                    var l = px[o];
                    if (l <= 5f || l >= whiteCut) continue;

                    float a = px[o + 1], b = px[o + 2];
                    if (subtract)
                    {
                        float u = l * 0.01f, f2 = u * (1f - u);
                        float ta = c1 * u + c2 * f2, tb = d1 * u + d2 * f2;
                        var t2 = ta * ta + tb * tb;
                        if (t2 > 1e-4f)
                        {
                            // Project onto [0, tint] so neutral halftone pixels stay grey.
                            var s = Math.Clamp((a * ta + b * tb) / t2, 0f, 1f);
                            a -= s * ta; b -= s * tb;
                        }
                    }

                    midCount++;
                    var blk = blockRow + (x >> 3);
                    blockMid[blk]++;
                    var chromaSq = a * a + b * b;
                    if (subtract) residualSum += MathF.Sqrt(chromaSq);
                    if (chromaSq > ChromaThresholdSq) { colourCount++; blockCol[blk]++; }
                }
            }

            meanResidual = midCount > 0 ? residualSum / midCount : 0;
            if (midCount < Math.Min(32, Math.Max(1, total / 4))) return false;
            if ((long)colourCount * 100 < (long)midCount * 5) return false;

            int activeBlocks = 0, colourBlocks = 0;
            for (var i = 0; i < numBlocks; i++)
            {
                if (blockMid[i] >= 8) activeBlocks++;
                if (blockCol[i] >= 4) colourBlocks++;
            }

            return activeBlocks < 4 || (long)colourBlocks * 100 >= (long)activeBlocks * 6;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockMid);
            ArrayPool<byte>.Shared.Return(blockCol);
        }
    }

    /// <summary>
    /// Whether an already-decoded image is in colour, checked on a 128 px wide thumbnail so the
    /// caller does not decode the page a second time.
    /// </summary>
    internal static bool IsColour(VipsImage image)
    {
        if (image.Bands < 3 || image.Interpretation is Enums.Interpretation.Bw or Enums.Interpretation.Grey16)
        {
            return false;
        }

        using var thumb = image.ThumbnailImage(ColourThumbWidth, height: ColourThumbMaxHeight, size: Enums.Size.Down);
        return Colourful(thumb);
    }

    private const int BmpHeaderBytes = 26;

    /// <summary>
    /// libvips reads BMP only through ImageMagick, which this build leaves out. Maki still accepts
    /// .bmp pages (the reader serves their bytes as they are), so the header is read here to keep a
    /// BMP page from looking damaged to the health scan and the quality measure.
    /// </summary>
    private static bool TryBmp(ReadOnlySpan<byte> bytes, out ImageHeader header)
    {
        header = default;
        if (bytes.Length < BmpHeaderBytes || bytes[0] != 'B' || bytes[1] != 'M') return false;
        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        int width, height;
        if (dibSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]);
        }
        else if (dibSize >= 40)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]);
            // Negative means rows are stored top-down; the size is the same.
            height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]));
        }
        else return false;

        if (width <= 0 || height <= 0) return false;
        header = new ImageHeader(width, height, ImageFormat.Bmp);
        return true;
    }

    /// <summary>The format a permitted loader recognises from the signature, or null.</summary>
    public static ImageFormat? DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (TryBmp(bytes, out _)) return ImageFormat.Bmp;
        if (JpegXl.HasSignature(bytes)) return ImageFormat.Jxl;
        var loader = VipsImage.FindLoadBuffer(bytes);
        return loader is null ? null : FormatOf(loader, bytes);
    }

    /// <summary>
    /// A JPEG at most <paramref name="width"/> wide, shrunk while decoding where the format allows
    /// it (a JPEG scales in the DCT, so a 2000x3000 scan never exists as full-size pixels). Only the
    /// first frame of an animation is used, EXIF orientation is applied, colour is converted to
    /// sRGB, transparency lands on white and every metadata block is dropped.
    /// <paramref name="enlarge"/> also scales a narrower image up to the width.
    /// </summary>
    public static byte[] JpegThumbnail(byte[] source, int width, int quality, bool enlarge)
    {
        using var thumb = Thumbnail(source, width, 10_000_000, enlarge ? Enums.Size.Both : Enums.Size.Down, "srgb");
        return SaveJpeg(thumb, quality);
    }

    public static byte[] JpegThumbnail(Stream source, int width, int quality, bool enlarge)
    {
        using var thumb = ThumbnailLoaded(source, width, 10_000_000, enlarge ? Enums.Size.Both : Enums.Size.Down, "srgb");
        try
        {
            var result = SaveJpeg(thumb.Image, quality);
            thumb.ThrowIfReadFailed();
            return result;
        }
        catch
        {
            thumb.ThrowIfReadFailed();
            throw;
        }
    }

    public static byte[] WebpThumbnail(byte[] source, int width, int quality, bool enlarge, int effort = 4)
    {
        using var thumb = Thumbnail(source, width, 10_000_000, enlarge ? Enums.Size.Both : Enums.Size.Down, "srgb");
        return SaveWebp(thumb, quality, effort);
    }

    public static byte[] WebpThumbnail(Stream source, int width, int quality, bool enlarge, int effort = 4)
    {
        using var thumb = ThumbnailLoaded(source, width, 10_000_000, enlarge ? Enums.Size.Both : Enums.Size.Down, "srgb");
        try
        {
            var result = SaveWebp(thumb.Image, quality, effort);
            thumb.ThrowIfReadFailed();
            return result;
        }
        catch
        {
            thumb.ThrowIfReadFailed();
            throw;
        }
    }

    public readonly record struct PosterSet(byte[] Jpeg, byte[]? Webp, byte[]? SmallJpeg, byte[]? SmallWebp);

    /// <summary>
    /// Throws for an image that ends before its last row, which would otherwise be kept grey from there on.
    /// A pass of its own because libvips 8.18 ignores <c>fail_on</c> when it makes a thumbnail from memory.
    /// </summary>
    private static void RefuseCutOff(Stream source)
    {
        if (!source.CanSeek)
        {
            return;
        }

        var start = source.Position;
        try
        {
            RefuseHuge(TryStreamShape(source));
            source.Position = start;
            Span<byte> header = stackalloc byte[12];
            var read = source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            source.Position = start;
            if (JpegXl.HasSignature(header[..read]))
            {
                return;
            }

            using var vipsSource = CreateStreamSource(source, out _);
            using var image = VipsImage.NewFromSource(vipsSource, access: Enums.Access.Sequential, failOn: Enums.FailOn.Truncated);
            image.Avg();
        }
        finally
        {
            source.Position = start;
        }
    }

    public static PosterSet RenderPosters(
        Stream source,
        int width, int jpegQuality, int webpQuality,
        int smallWidth, int smallJpegQuality, int smallWebpQuality,
        Action<Exception>? onDerivedError = null)
    {
        VipsImage posterImage;
        RefuseCutOff(source);
        using (var thumb = ThumbnailLoaded(source, width, 10_000_000, Enums.Size.Down, "srgb"))
        {
            try
            {
                using var flat = thumb.Image.HasAlpha()
                    ? thumb.Image.Flatten(background: [255, 255, 255])
                    : thumb.Image.Copy();
                posterImage = flat.CopyMemory();
                thumb.ThrowIfReadFailed();
            }
            catch
            {
                thumb.ThrowIfReadFailed();
                throw;
            }
        }

        using (posterImage)
        {
            var jpeg = posterImage.JpegsaveBuffer(
                q: jpegQuality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
            byte[]? webp = null;
            byte[]? smallJpeg = null;
            byte[]? smallWebp = null;
            VipsImage? smallImage = null;
            try
            {
                if (posterImage.Width > smallWidth)
                {
                    using var shrunk = posterImage.ThumbnailImage(
                        smallWidth, height: 10_000_000, size: Enums.Size.Down, noRotate: true);
                    smallImage = shrunk.CopyMemory();
                }

                var smallSource = smallImage ?? posterImage;
                smallJpeg = smallSource.JpegsaveBuffer(
                    q: smallJpegQuality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);

                try
                {
                    webp = posterImage.WebpsaveBuffer(q: webpQuality, effort: 4, keep: Enums.ForeignKeep.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    onDerivedError?.Invoke(ex);
                }

                try
                {
                    smallWebp = smallSource.WebpsaveBuffer(q: smallWebpQuality, effort: 4, keep: Enums.ForeignKeep.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    onDerivedError?.Invoke(ex);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                onDerivedError?.Invoke(ex);
            }
            finally
            {
                smallImage?.Dispose();
            }

            return new PosterSet(jpeg, webp, smallJpeg, smallWebp);
        }
    }

    private static byte[] SaveWebp(VipsImage image, int quality, int effort)
    {
        if (image.HasAlpha())
        {
            using var flat = image.Flatten(background: [255, 255, 255]);
            return flat.WebpsaveBuffer(q: quality, effort: effort, keep: Enums.ForeignKeep.None);
        }

        return image.WebpsaveBuffer(q: quality, effort: effort, keep: Enums.ForeignKeep.None);
    }

    /// <summary>
    /// The top <paramref name="share"/> of the image, or the bottom one when <paramref name="bottom"/>, as a JPEG
    /// at most <paramref name="width"/> wide (never enlarged). Shrunk before the crop, as
    /// <see cref="JpegThumbnail"/> does.
    /// </summary>
    public static byte[] JpegRegion(byte[] source, double share, bool bottom, int width, int quality)
    {
        using var thumb = VipsImage.ThumbnailBuffer(source, width, height: 10_000_000, size: Enums.Size.Down, outputProfile: "srgb");
        var height = Math.Clamp((int)Math.Round(thumb.Height * Math.Clamp(share, 0, 1)), 1, thumb.Height);
        if (height == thumb.Height)
        {
            return SaveJpeg(thumb, quality);
        }

        using var region = thumb.Crop(0, bottom ? thumb.Height - height : 0, thumb.Width, height);
        return SaveJpeg(region, quality);
    }

    /// <summary>
    /// The whole image re-encoded for a client that cannot decode its format: same size, first frame
    /// of an animation, orientation applied, sRGB. A PNG keeps transparency; a JPEG puts it on white.
    /// Throws <see cref="VipsException"/> when no permitted loader reads the bytes.
    /// </summary>
    public static byte[] Transcode(byte[] source, TranscodeFormat format)
    {
        using var image = Thumbnail(source, MaxTranscodeEdge, MaxTranscodeEdge, Enums.Size.Down, "srgb");
        return format == TranscodeFormat.Png
            ? image.PngsaveBuffer(keep: Enums.ForeignKeep.None)
            : SaveJpeg(image, 90);
    }

    public static byte[] Transcode(Stream source, TranscodeFormat format)
    {
        using var image = ThumbnailLoaded(source, MaxTranscodeEdge, MaxTranscodeEdge, Enums.Size.Down, "srgb");
        try
        {
            var result = format == TranscodeFormat.Png
                ? image.Image.PngsaveBuffer(keep: Enums.ForeignKeep.None)
                : SaveJpeg(image.Image, 90);
            image.ThrowIfReadFailed();
            return result;
        }
        catch
        {
            image.ThrowIfReadFailed();
            throw;
        }
    }

    /// <summary>
    /// A page re-encoded for a browser that cannot decode it, at the settings of an upscaled page: WebP, or
    /// JPEG past <see cref="MaxWebpEdge"/>. Throws <see cref="VipsException"/> when the bytes do not decode.
    /// </summary>
    public static (byte[] Bytes, string ContentType) TranscodeForBrowser(byte[] source)
    {
        using var image = Thumbnail(source, MaxTranscodeEdge, MaxTranscodeEdge, Enums.Size.Down, "srgb");
        return Math.Max(image.Width, image.Height) > MaxWebpEdge
            ? (SaveJpeg(image, 90), "image/jpeg")
            : (image.WebpsaveBuffer(q: UpscaledColourQuality, effort: UpscaledWebpEffort, smartSubsample: false,
                keep: Enums.ForeignKeep.None), "image/webp");
    }

    public static (byte[] Bytes, string ContentType) TranscodeForBrowser(Stream source)
    {
        using var image = ThumbnailLoaded(source, MaxTranscodeEdge, MaxTranscodeEdge, Enums.Size.Down, "srgb");
        try
        {
            var img = image.Image;
            var result = Math.Max(img.Width, img.Height) > MaxWebpEdge
                ? (SaveJpeg(img, 90), "image/jpeg")
                : (img.WebpsaveBuffer(q: UpscaledColourQuality, effort: UpscaledWebpEffort, smartSubsample: false,
                    keep: Enums.ForeignKeep.None), "image/webp");
            image.ThrowIfReadFailed();
            return result;
        }
        catch
        {
            image.ThrowIfReadFailed();
            throw;
        }
    }

    /// <summary>Whether an AVIF file's primary image is a grid of tiles, which Firefox cannot decode.</summary>
    public static bool IsAvifGrid(ReadOnlySpan<byte> bytes) => AvifGrid.IsGrid(bytes);

    /// <inheritdoc cref="IsAvifGrid(ReadOnlySpan{byte})"/>
    public static bool IsAvifGrid(Stream stream) => AvifGrid.IsGrid(stream);

    public static (bool IsGrid, int Width, int Height, bool Unknown) InspectAvif(Stream stream)
    {
        var info = AvifGrid.Inspect(stream);
        return (info.IsGrid, info.Width, info.Height, info.Unknown);
    }

    /// <summary>Large enough that <see cref="Transcode"/> never shrinks a page, even a long strip.</summary>
    private const int MaxTranscodeEdge = 1 << 20;

    /// <summary>
    /// Saves 4:2:0 regardless of quality. libvips' own default drops chroma subsampling at 90 and
    /// above, which makes a cover about a third larger than Maki ever wrote it.
    /// </summary>
    internal static byte[] SaveJpeg(VipsImage image, int quality)
    {
        if (image.HasAlpha())
        {
            using var flat = image.Flatten(background: [255, 255, 255]);
            return flat.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
        }

        return image.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
    }

    /// <summary>
    /// About four times faster than libvips' default of 4 for pages roughly 3% larger at the same
    /// quality, measured on JPEG and PNG chapters. AV1 at 4 put a library pass at hundreds of hours.
    /// </summary>
    public const int AvifEffort = 3;

    /// <summary>
    /// Decodes a JPEG or PNG page and encodes it as <paramref name="target"/>, or returns null with
    /// the reason it was left as it is. Orientation is applied, CMYK is converted to sRGB and an ICC
    /// profile is carried over; everything else in the metadata is dropped. Throws
    /// <see cref="VipsException"/> when the bytes do not decode cleanly: libvips would otherwise fill
    /// a truncated JPEG with grey and the damage would be baked into a page that looks whole.
    /// </summary>
    public static byte[]? EncodePage(byte[] source, PageEncoding target, int quality, out PageSkip? skipped, float distance = 0) =>
        EncodePage(source.AsSpan(), openStream: null, target, quality, out skipped, distance, jxlThreads: 1);

    internal static byte[]? EncodePage(ReadOnlySpan<byte> source, Func<Stream>? openStream, PageEncoding target, int quality,
        out PageSkip? skipped, float distance = 0, int jxlThreads = 1)
    {
        skipped = null;
        // Stream top-to-bottom from the loader for WebP, AVIF, and single-column JPEG XL (width <= 2048);
        // wider JPEG XL pages pull multi-column DC groups out of vertical order, and rotated pages need random access.
        var maxSeqWidth = target == PageEncoding.Jxl ? JpegXlSequentialMaxWidth : 0;
        using var load = LoadForEncode(source, openStream, maxSeqWidth, out var isSequential);
        var loaded = load.Image;
        if (loaded.Format != Enums.BandFormat.Uchar)
        {
            skipped = PageSkip.HighBitDepth;
            return null;
        }

        if (Math.Max(loaded.Width, loaded.Height) > PageConversion.MaxEdge ||
            (long)loaded.Width * loaded.Height > Reading.ArchiveHealthAnalyzer.MaxPixels)
        {
            skipped = PageSkip.TooLarge;
            return null;
        }

        using var rotated = loaded.Autorot();
        using var srgb = rotated.Interpretation == Enums.Interpretation.Cmyk
            ? rotated.Colourspace(Enums.Interpretation.Srgb)
            : null;
        var image = srgb ?? rotated;
        return target switch
        {
            PageEncoding.LosslessWebp => image.WebpsaveBuffer(lossless: true, effort: 4, keep: Enums.ForeignKeep.Icc),
            PageEncoding.Webp => image.WebpsaveBuffer(q: quality, effort: 4, smartSubsample: false, keep: Enums.ForeignKeep.Icc),
            PageEncoding.Avif => EncodeAvif(source, openStream, image, quality),
            PageEncoding.Jxl => isSequential
                ? EncodeJpegXlSequential(source, openStream, image, distance, jxlThreads)
                : EncodeJpegXl(image, distance, jxlThreads),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
        };
    }

    private const int JpegXlSequentialMaxWidth = 2048;

    private static byte[] EncodeAvif(ReadOnlySpan<byte> source, Func<Stream>? openStream, VipsImage image, int quality)
    {
        if (image.HasAlpha() || AvifGrid.Plan(image.Width, image.Height) is null)
        {
            return image.HeifsaveBuffer(q: quality, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
                effort: AvifEffort, keep: Enums.ForeignKeep.Icc);
        }

        if (AvifGrid.TryEncode(image, quality, AvifEffort) is { } grid)
        {
            return grid;
        }

        // Sequential source was already consumed while probing tiles; reload for single-frame fallback.
        using var reloaded = OpenFromSource(source, openStream, access: null, failOn: Enums.FailOn.Error);
        using var rotated = reloaded.Image.Autorot();
        using var fallback = rotated.Interpretation == Enums.Interpretation.Cmyk
            ? rotated.Colourspace(Enums.Interpretation.Srgb)
            : rotated.Copy();
        return fallback.HeifsaveBuffer(q: quality, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
            effort: AvifEffort, keep: Enums.ForeignKeep.Icc);
    }

    internal sealed class StreamReadError
    {
        public Exception? Error;
    }

    internal readonly struct LoadedImage(VipsImage image, Source? source, IDisposable? owner, StreamReadError? readError = null) : IDisposable
    {
        public VipsImage Image { get; } = image;

        public void ThrowIfReadFailed()
        {
            if (readError?.Error is { } error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            }
        }

        public void Dispose()
        {
            Image.Dispose();
            source?.Dispose();
            owner?.Dispose();
        }
    }

    private static SourceCustom CreateStreamSource(Stream stream) => CreateStreamSource(stream, out _);

    private static SourceCustom CreateStreamSource(Stream stream, out StreamReadError readError)
    {
        var start = stream.CanSeek ? stream.Position : 0;
        var errorState = new StreamReadError();
        readError = errorState;
        var source = new SourceCustom();
        source.OnRead += (buffer, length) =>
        {
            try
            {
                return stream.Read(buffer, 0, length);
            }
            catch (Exception ex)
            {
                errorState.Error ??= ex;
                return -1;
            }
        };
        if (stream.CanSeek)
        {
            source.OnSeek += start == 0
                ? (offset, origin) =>
                {
                    try
                    {
                        return stream.Seek(offset, origin);
                    }
                    catch (Exception ex)
                    {
                        errorState.Error ??= ex;
                        return -1;
                    }
                }
                : (offset, origin) =>
                {
                    try
                    {
                        var target = origin switch
                        {
                            SeekOrigin.Begin => start + offset,
                            SeekOrigin.Current => stream.Position + offset,
                            SeekOrigin.End => stream.Length + offset,
                            _ => start + offset
                        };
                        return target < start ? -1 : stream.Seek(target, SeekOrigin.Begin) - start;
                    }
                    catch (Exception ex)
                    {
                        errorState.Error ??= ex;
                        return -1;
                    }
                };
        }

        return source;
    }

    /// <summary>Width, height and bands read from a seekable stream header without flattening it. Restores position.</summary>
    internal static (int Width, int Height, int Bands)? TryStreamShape(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return null;
        }

        var startPos = stream.Position;
        try
        {
            Span<byte> probe = stackalloc byte[64];
            var read = stream.ReadAtLeast(probe, probe.Length, throwOnEndOfStream: false);
            var prefix = probe[..read];
            if (TryFastHeaderDimensions(prefix, out var w, out var h))
            {
                return (w, h, 3);
            }

            if (TryBmp(prefix, out var bmp))
            {
                return (bmp.Width, bmp.Height, 3);
            }

            if (JpegXl.HasSignature(prefix))
            {
                var rented = ArrayPool<byte>.Shared.Rent(HeaderPrefixBytes);
                try
                {
                    prefix.CopyTo(rented);
                    var more = stream.ReadAtLeast(
                        rented.AsSpan(read, HeaderPrefixBytes - read), HeaderPrefixBytes - read, throwOnEndOfStream: false);
                    return JpegXlHeader(rented.AsSpan(0, read + more));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            if (Download.ImageValidator.SniffMediaType(prefix) == "image/avif")
            {
                stream.Position = startPos;
                var info = AvifGrid.Inspect(stream);
                if (info.Width > 0 && info.Height > 0)
                {
                    return (info.Width, info.Height, 3);
                }
            }

            stream.Position = startPos;
            using var source = CreateStreamSource(stream);
            using var image = VipsImage.NewFromSource(source, access: Enums.Access.Sequential);
            return (image.Width, image.Height, image.Bands);
        }
        catch (VipsException)
        {
            return null;
        }
        finally
        {
            stream.Position = startPos;
        }
    }

    /// <summary>Whether a PNG has a tRNS chunk ahead of its first IDAT; null when the bytes end before either.</summary>
    private static bool? PngTransparency(ReadOnlySpan<byte> bytes)
    {
        var offset = 8;
        while (offset + 8 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            var type = bytes.Slice(offset + 4, 4);
            if (type.SequenceEqual("tRNS"u8)) return true;
            if (type.SequenceEqual("IDAT"u8)) return false;
            // Checked before the subtraction below, which would wrap with fewer than 12 bytes left and let a
            // crafted length move the offset back.
            if (offset + 12 > bytes.Length || length > (uint)(bytes.Length - offset - 12)) return null;
            offset += 12 + (int)length;
        }

        return null;
    }

    /// <summary>Parses PNG, JPEG (SOF + EXIF orientation), WebP, and GIF dimensions and bands without invoking libvips.</summary>
    private static bool TryFastHeaderShape(ReadOnlySpan<byte> bytes, out int width, out int height, out int bands, out bool rotated90)
    {
        width = 0;
        height = 0;
        bands = 3;
        rotated90 = false;
        if (bytes.Length >= 26 &&
            bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G' &&
            bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            if (w is > 0 and <= int.MaxValue && h is > 0 and <= int.MaxValue)
            {
                width = (int)w;
                height = (int)h;
                bands = bytes[25] switch
                {
                    0 => 1,
                    4 => 2,
                    6 => 4,
                    _ => 3
                };

                // A tRNS chunk gives grey, RGB and palette pages an alpha band once loaded, which decides how
                // their AVIF encode is weighed. Past the bytes given, libvips reads the header instead.
                if (bytes[25] is 0 or 2 or 3)
                {
                    switch (PngTransparency(bytes))
                    {
                        case true:
                            bands += 1;
                            break;
                        case null:
                            return false;
                    }
                }

                return true;
            }
        }
        else if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            return TryJpegHeaderShape(bytes, out width, out height, out bands, out rotated90);
        }
        else if (bytes.Length >= 30 &&
                 bytes.Slice(0, 4).SequenceEqual("RIFF"u8) &&
                 bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            var chunk = bytes.Slice(12, 4);
            if (chunk.SequenceEqual("VP8X"u8))
            {
                // VP8X byte 20 bit 3 (0x08) is the EXIF flag; if set, let libvips read trailing EXIF orientation.
                if ((bytes[20] & 0x08) != 0)
                {
                    return false;
                }

                width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
                bands = (bytes[20] & 0x10) != 0 ? 4 : 3;
                return width > 0 && height > 0;
            }

            if (chunk.SequenceEqual("VP8L"u8) && bytes[20] == 0x2F)
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                bands = (bits & (1u << 28)) != 0 ? 4 : 3;
                return width > 0 && height > 0;
            }

            if (chunk.SequenceEqual("VP8 "u8) && bytes[23] == 0x9D && bytes[24] == 0x01 && bytes[25] == 0x2A)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
        }
        else if (bytes.Length >= 10 &&
                 (bytes.Slice(0, 6).SequenceEqual("GIF87a"u8) || bytes.Slice(0, 6).SequenceEqual("GIF89a"u8)))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8, 2));
            return width > 0 && height > 0;
        }

        return false;
    }

    private static bool TryJpegHeaderShape(ReadOnlySpan<byte> bytes, out int width, out int height, out int bands, out bool rotated90)
    {
        width = 0;
        height = 0;
        bands = 3;
        rotated90 = false;
        var pos = 2;
        while (pos + 4 <= bytes.Length)
        {
            if (bytes[pos] != 0xFF)
            {
                return false;
            }

            while (pos < bytes.Length && bytes[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= bytes.Length)
            {
                return false;
            }

            var marker = bytes[pos++];
            if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                if (marker == 0xD9) return false;
                continue;
            }

            if (marker == 0xDA || pos + 2 > bytes.Length)
            {
                return false;
            }

            var segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > bytes.Length)
            {
                return false;
            }

            var seg = bytes.Slice(pos + 2, segLen - 2);
            if (marker == 0xE1 && seg.Length >= 14 && seg.Slice(0, 6).SequenceEqual("Exif\0\0"u8))
            {
                if (TryReadExifOrientation(seg[6..]) is int o and >= 5 and <= 8)
                {
                    rotated90 = true;
                }
            }
            else if (marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF))
            {
                if (seg.Length < 6)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
                bands = seg[5];
                return width > 0 && height > 0 && bands > 0;
            }

            pos += segLen;
        }

        return false;
    }

    private static int TryReadExifOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return 1;
        bool little;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I') little = true;
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M') little = false;
        else return 1;

        static ushort U16(ReadOnlySpan<byte> t, bool l, int off) => l
            ? BinaryPrimitives.ReadUInt16LittleEndian(t.Slice(off, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(t.Slice(off, 2));
        static uint U32(ReadOnlySpan<byte> t, bool l, int off) => l
            ? BinaryPrimitives.ReadUInt32LittleEndian(t.Slice(off, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(t.Slice(off, 4));

        if (U16(tiff, little, 2) != 42) return 1;
        var ifdOffset = (int)Math.Min(U32(tiff, little, 4), int.MaxValue);
        if (ifdOffset < 8 || ifdOffset + 2 > tiff.Length) return 1;
        var count = U16(tiff, little, ifdOffset);
        var entryPos = ifdOffset + 2;
        for (var i = 0; i < count && entryPos + 12 <= tiff.Length; i++, entryPos += 12)
        {
            if (U16(tiff, little, entryPos) == 0x0112)
            {
                return U16(tiff, little, entryPos + 8);
            }
        }

        return 1;
    }

    private static bool TryFastHeaderDimensions(ReadOnlySpan<byte> bytes, out int width, out int height) =>
        TryFastHeaderShape(bytes, out width, out height, out _, out _);

    /// <summary>
    /// Opens an image from <paramref name="openStream"/> via an explicitly owned <see cref="SourceCustom"/> so a
    /// failed open disposes both the native source (and its GCHandle-rooted delegates) and the stream.
    /// </summary>
    private static LoadedImage OpenFromSource(ReadOnlySpan<byte> source, Func<Stream>? openStream,
        Enums.Access? access, Enums.FailOn? failOn)
    {
        if (openStream is not null && !JpegXl.HasSignature(source))
        {
            var stream = openStream();
            SourceCustom? vipsSource = null;
            try
            {
                vipsSource = CreateStreamSource(stream);
                var image = VipsImage.NewFromSource(vipsSource, access: access, failOn: failOn);
                return new LoadedImage(image, vipsSource, stream);
            }
            catch
            {
                vipsSource?.Dispose();
                stream.Dispose();
                throw;
            }
        }

        return new LoadedImage(Load(source, access: access, failOn: failOn), null, null);
    }

    private static LoadedImage LoadForEncode(ReadOnlySpan<byte> source, Func<Stream>? openStream,
        int maxSequentialWidth, out bool isSequential)
    {
        var loaded = OpenFromSource(source, openStream, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        try
        {
            var img = loaded.Image;
            var needsRandom =
                (img.Contains("orientation") && img.Get("orientation") is int orientation and >= 2 and <= 8) ||
                (maxSequentialWidth > 0 && img.Width > maxSequentialWidth);
            if (needsRandom)
            {
                loaded.Dispose();
                isSequential = false;
                return OpenFromSource(source, openStream, access: null, failOn: Enums.FailOn.Error);
            }

            isSequential = true;
            return loaded;
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Effort 3, as for upscaled pages: 5 and 7 were slower and did not close the gap to AVIF
    /// (research/image-formats/2026-11-14-avif10). At 3 a page encodes in about a quarter of WebP's time.
    /// </summary>
    public const int PageJpegXlEffort = 3;

    /// <summary>
    /// A page or piece as JPEG XL at <paramref name="distance"/>. libjxl is handed sRGB or
    /// grey, so an embedded profile is converted to sRGB first (a grey page keeps one band), and
    /// transparency lands on white. Throws <see cref="JpegXlException"/> when libjxl is missing or fails.
    /// </summary>
    internal static byte[] EncodeJpegXl(VipsImage image, float distance, int threads = 1)
    {
        using var bytes = PrepareJpegXlInput(image, out var bands);
        return JpegXl.EncodeRows(new VipsJpegXlRows(bytes, bands), bytes.Width, bytes.Height, bands, distance, PageJpegXlEffort, threads);
    }

    private static byte[] EncodeJpegXlSequential(ReadOnlySpan<byte> source, Func<Stream>? openStream,
        VipsImage image, float distance, int threads)
    {
        try
        {
            using var bytes = PrepareJpegXlInput(image, out var bands);
            using var rows = new SequentialVipsJpegXlRows(bytes, bands);
            return JpegXl.EncodeRows(rows, bytes.Width, bytes.Height, bands, distance, PageJpegXlEffort, threads);
        }
        catch (SequentialOrderException)
        {
            using var reloaded = OpenFromSource(source, openStream, access: null, failOn: Enums.FailOn.Error);
            using var rotated = reloaded.Image.Autorot();
            using var fallback = rotated.Interpretation == Enums.Interpretation.Cmyk
                ? rotated.Colourspace(Enums.Interpretation.Srgb)
                : rotated.Copy();
            return EncodeJpegXl(fallback, distance, threads);
        }
    }

    private static VipsImage PrepareJpegXlInput(VipsImage image, out int bands)
    {
        var grey = image.Bands < 3;
        using var flat = image.HasAlpha()
            ? image.Flatten(background: Enumerable.Repeat(255.0, image.Bands - 1).ToArray())
            : image.Copy();
        using var srgb = Raster.ToSrgb(flat);
        bands = grey ? 1 : 3;
        using var shaped = srgb.Bands == bands ? srgb.Copy()
            : grey ? srgb.ExtractBand(1)
            : srgb.ExtractBand(0, n: 3);
        return shaped.Format == Enums.BandFormat.Uchar ? shaped.Copy() : shaped.Cast(Enums.BandFormat.Uchar);
    }

    private sealed class VipsJpegXlRows(VipsImage image, int bands) : IJpegXlRows
    {
        private readonly int _stride = image.Width * bands;

        public IntPtr Acquire(int top, int count, out int stride)
        {
            stride = _stride;
            using var strip = image.Crop(0, top, image.Width, count);
            return strip.WriteToMemory(out _);
        }

        public void Release(IntPtr rows) => global::NetVips.NetVips.Free(rows);
    }

    private sealed class SequentialOrderException : Exception;

    /// <summary>
    /// Serves libjxl's 2048 px DC-group strips (with 8 px vertical overlap) from a sequential libvips pipeline
    /// by caching the last 64 decoded rows, so libvips only ever advances monotonically downward.
    /// </summary>
    private sealed unsafe class SequentialVipsJpegXlRows(VipsImage image, int bands) : IJpegXlRows, IDisposable
    {
        private const int OverlapCacheRows = 64;
        private readonly int _width = image.Width;
        private readonly int _stride = image.Width * bands;
        private readonly Lock _sync = new();
        private readonly HashSet<IntPtr> _hglobals = [];
        private byte[]? _tail;
        private int _tailTop;
        private int _tailCount;
        private int _nextY;

        public IntPtr Acquire(int top, int count, out int stride)
        {
            stride = _stride;
            if (count <= 0)
            {
                throw new SequentialOrderException();
            }

            lock (_sync)
            {
                if (top >= _nextY)
                {
                    using var strip = image.Crop(0, top, _width, count);
                    var ptr = strip.WriteToMemory(out _);
                    try
                    {
                        SaveTail(ptr, top, count);
                        _nextY = top + count;
                        return ptr;
                    }
                    catch
                    {
                        global::NetVips.NetVips.Free(ptr);
                        throw;
                    }
                }

                var overlap = Math.Min(count, _nextY - top);
                if (_tail is null || top < _tailTop || top + overlap > _tailTop + _tailCount)
                {
                    throw new SequentialOrderException();
                }

                var totalBytes = (long)count * _stride;
                var buf = Marshal.AllocHGlobal((nint)totalBytes);
                try
                {
                    var overlapBytes = (long)overlap * _stride;
                    Marshal.Copy(_tail, (top - _tailTop) * _stride, buf, (int)overlapBytes);
                    var remaining = count - overlap;
                    if (remaining > 0)
                    {
                        using var strip = image.Crop(0, _nextY, _width, remaining);
                        var fresh = strip.WriteToMemory(out var freshSize);
                        try
                        {
                            Buffer.MemoryCopy((void*)fresh, (byte*)buf + overlapBytes, totalBytes - overlapBytes, (long)freshSize);
                        }
                        finally
                        {
                            global::NetVips.NetVips.Free(fresh);
                        }
                    }

                    if (top + count >= _nextY)
                    {
                        SaveTail(buf, top, count);
                        _nextY = top + count;
                    }

                    _hglobals.Add(buf);
                    return buf;
                }
                catch
                {
                    Marshal.FreeHGlobal(buf);
                    throw;
                }
            }
        }

        private void SaveTail(IntPtr ptr, int top, int count)
        {
            var keep = Math.Min(OverlapCacheRows, count);
            var keepBytes = keep * _stride;
            if (_tail is null || _tail.Length < keepBytes)
            {
                if (_tail is not null)
                {
                    ArrayPool<byte>.Shared.Return(_tail);
                }

                _tail = ArrayPool<byte>.Shared.Rent(keepBytes);
            }

            Marshal.Copy(ptr + (nint)((long)(count - keep) * _stride), _tail, 0, keepBytes);
            _tailTop = top + count - keep;
            _tailCount = keep;
        }

        public void Release(IntPtr rows)
        {
            bool isHGlobal;
            lock (_sync)
            {
                isHGlobal = _hglobals.Remove(rows);
            }

            if (isHGlobal)
            {
                Marshal.FreeHGlobal(rows);
            }
            else
            {
                global::NetVips.NetVips.Free(rows);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_tail is not null)
                {
                    ArrayPool<byte>.Shared.Return(_tail);
                    _tail = null;
                }

                foreach (var ptr in _hglobals)
                {
                    Marshal.FreeHGlobal(ptr);
                }

                _hglobals.Clear();
            }
        }
    }

    /// <summary>
    /// The largest source page the server upscaler takes. Its memory grows with the page, to about
    /// 2 GB at the encode stage for a 40 MP source. Bigger pages are skipped and the reader's browser
    /// fallback covers them.
    /// </summary>
    public const long MaxUpscalePixels = 16_000_000;

    /// <summary>
    /// <see cref="DecodeForUpscaleNative"/> copied into a managed raster, for the sample page, the engine check
    /// and tests. The server's pages go through the native one.
    /// </summary>
    public static (Raster? Raster, string? SkipReason) DecodeForUpscale(byte[] source, bool preserveGrey = false)
    {
        var (native, skip) = DecodeForUpscaleNative(source, preserveGrey);
        if (native is null)
        {
            return (null, skip);
        }

        using (native)
        {
            return (Raster.Wrap(native.Width, native.Height, native.Bands, native.Span.ToArray()), null);
        }
    }

    /// <summary>
    /// Decodes a page for an upscale model, or returns a reason it cannot be: the bytes do not decode
    /// cleanly (<see cref="UpscaleReasons.Unreadable"/>), it moves, more than 8 bits per channel, or over
    /// <see cref="PageConversion.MaxEdge"/> or <see cref="MaxUpscalePixels"/>.
    /// Orientation is applied, transparency lands on white, an embedded profile, CMYK and greyscale
    /// become sRGB, and the result has 3 bands (or 1 when <paramref name="preserveGrey"/> is set and
    /// the page is greyscale). The output is untagged sRGB, so a page in another profile (Adobe RGB
    /// colour pages) has to be converted here or it shows washed out. The pixels stay in native memory,
    /// freed on dispose rather than at a gen2 collection.
    /// </summary>
    public static (NativeRaster? Raster, string? SkipReason) DecodeForUpscaleNative(byte[] source, bool preserveGrey = false)
    {
        try
        {
            if (JpegXl.HasSignature(source))
            {
                var (width, height, _) = JpegXlHeader(source);
                if (Math.Max(width, height) > PageConversion.MaxEdge || (long)width * height > MaxUpscalePixels)
                {
                    return (null, UpscaleReasons.TooLarge);
                }

                return (JpegXlForUpscaleNative(source, preserveGrey), null);
            }

            using var u8 = OpenForUpscale(source, preserveGrey, out var skip);
            if (u8 is null)
            {
                return (null, skip);
            }

            var ptr = u8.WriteToMemory(out var size);
            return (NativeRaster.FromVipsMemory(ptr, size, u8.Width, u8.Height, u8.Bands), null);
        }
        catch (VipsException)
        {
            return (null, UpscaleReasons.Unreadable);
        }
    }

    /// <summary>
    /// Opens a non-JXL page sequentially for upscaling so JPEG and PNG loaders stream scanlines without
    /// buffering a whole extra raster; pages carrying an EXIF orientation tag reload with random access
    /// since rotation reads rows out of order.
    /// </summary>
    private static VipsImage? OpenForUpscale(byte[] source, bool preserveGrey, out string? skipReason)
    {
        skipReason = null;
        var loaded = VipsImage.NewFromBuffer(source, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        try
        {
            // A model sees one picture, so the page would stand still.
            if ((loaded.Contains("n-pages") && loaded.Get("n-pages") is int frames and > 1) || PageConversion.IsAnimatedPng(source))
            {
                skipReason = UpscaleReasons.Animated;
                return null;
            }

            if (loaded.Format != Enums.BandFormat.Uchar)
            {
                skipReason = UpscaleReasons.HighBitDepth;
                return null;
            }

            if (Math.Max(loaded.Width, loaded.Height) > PageConversion.MaxEdge ||
                (long)loaded.Width * loaded.Height > MaxUpscalePixels)
            {
                skipReason = UpscaleReasons.TooLarge;
                return null;
            }

            if (loaded.Contains("orientation") && loaded.Get("orientation") is int orientation and >= 2 and <= 8)
            {
                loaded.Dispose();
                loaded = VipsImage.NewFromBuffer(source, failOn: Enums.FailOn.Error);
            }

            using var rotated = loaded.Autorot();
            using var flat = rotated.HasAlpha() ? rotated.Flatten(background: [255, 255, 255]) : rotated.Copy();
            using var converted = Raster.ToSrgb(flat);
            // A grey profile converts to three bands a level apart, which would lose the one-band path.
            using var srgb = flat.Bands == 1 && converted.Bands > 1 ? converted.ExtractBand(1) : converted.Copy();
            if (preserveGrey && srgb.Bands == 1)
            {
                return srgb.Format == Enums.BandFormat.Uchar ? srgb.Copy() : srgb.Cast(Enums.BandFormat.Uchar);
            }

            using var rgb = srgb.Bands switch
            {
                1 => srgb.Bandjoin(srgb, srgb),
                3 => srgb.Copy(),
                _ => srgb.ExtractBand(0, n: 3)
            };
            return rgb.Format == Enums.BandFormat.Uchar ? rgb.Copy() : rgb.Cast(Enums.BandFormat.Uchar);
        }
        finally
        {
            loaded.Dispose();
        }
    }

    /// <summary>
    /// A JPEG XL page straight from libjxl's buffer. libjxl hands back untagged 8-bit sRGB or grey with
    /// orientation applied and no alpha, for which the libvips pipeline is the identity, so going through
    /// libvips only made a second copy of the raster.
    /// </summary>
    private static unsafe NativeRaster JpegXlForUpscaleNative(byte[] source, bool preserveGrey)
    {
        IntPtr pixels;
        long length;
        int width, height, bands;
        try
        {
            (pixels, length, width, height, bands) = JpegXl.DecodeNative(source, Reading.ArchiveHealthAnalyzer.MaxPixels);
        }
        catch (JpegXlException ex)
        {
            throw new VipsException($"JPEG XL: {ex.Message}");
        }

        if (bands == 3 || preserveGrey)
        {
            return NativeRaster.FromHGlobal(pixels, length, width, height, bands);
        }

        var rgbLength = length * 3;
        var rgb = IntPtr.Zero;
        try
        {
            rgb = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)rgbLength);
            var src = (byte*)pixels;
            var dst = (byte*)rgb;
            for (long i = 0, o = 0; i < length; i++, o += 3)
            {
                var v = src[i];
                dst[o] = v;
                dst[o + 1] = v;
                dst[o + 2] = v;
            }

            var result = rgb;
            rgb = IntPtr.Zero;
            return NativeRaster.FromHGlobal(result, rgbLength, width, height, 3);
        }
        finally
        {
            if (rgb != IntPtr.Zero)
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(rgb);
            }

            System.Runtime.InteropServices.Marshal.FreeHGlobal(pixels);
        }
    }

    /// <summary>
    /// libvips's Lanczos3 resize of interleaved 8-bit RGB: the reference <see cref="Upscaling.Lanczos3"/> is tested
    /// against. Tests only.
    /// </summary>
    internal static (byte[] Rgb, int Width, int Height) ResizeRgb(byte[] rgb, int width, int height, double scale)
    {
        using var image = FromMemory(rgb, width, height, 3);
        using var resized = image.Resize(scale, kernel: Enums.Kernel.Lanczos3);
        return (resized.WriteToMemory<byte>(), resized.Width, resized.Height);
    }

    /// <summary>WebP's hard limit on either edge; an upscaled page past it is saved as JPEG.</summary>
    public const int MaxWebpEdge = 16383;

    /// <summary>
    /// Effort 2 encodes 2.3 to 2.9x faster than 4. Colour pages take q88 there, which beats effort 4's
    /// q85 on PSNR and dark-area error for files 12 to 26% larger. Grey pages stay at q85: q88 is the
    /// usual step, about 1.3 dB for 10% more bytes, on most of a library.
    /// </summary>
    internal const int UpscaledWebpEffort = 2;

    internal const int UpscaledColourQuality = 88;

    internal const int UpscaledGreyQuality = 85;

    /// <summary>
    /// JPEG XL for upscaled colour pages: at the same SSIMULACRA2 as WebP q88 effort 2 it is 14% smaller
    /// and 12% faster on Infinite Mage pages, and it keeps dark gradients smooth where WebP turns them
    /// into 4 to 8 px blocks. Grey pages stay WebP, which was 20% smaller there at the same score.
    /// </summary>
    internal const float UpscaledJpegXlDistance = 1.5f;

    internal const int UpscaledJpegXlEffort = 3;

    /// <summary>
    /// Bigger outputs (a 16 MP source upscales to 64 MP) stay WebP or JPEG. 12 MP covers a 1880 x 4000 colour
    /// page and a 1440 x 8000 webtoon slice. Streamed (<see cref="EncodeUpscaledJpegXl"/>) the encoder holds
    /// about the same at any size; the cap also bounds the full decode that converts a page for a browser
    /// without JPEG XL.
    /// </summary>
    public const long MaxJpegXlPixels = 12_000_000;

    /// <summary>
    /// Encodes an upscaled page from interleaved 8-bit RGB: JPEG XL for a colour page when
    /// <paramref name="jpegXl"/> is set, libjxl is present and the page is at most
    /// <see cref="MaxJpegXlPixels"/>; otherwise WebP, or JPEG q90 when either edge is over
    /// <see cref="MaxWebpEdge"/>. A failed JPEG XL encode falls back to WebP. A <paramref name="grey"/>
    /// page is saved with one band. The caller decides that from the source page: models tint flat
    /// screentone, so the output can fail the test. Sharp YUV stays off: the chroma comes from the
    /// smoothed, upsampled source, and it doubled the encode time and native peak for no smaller file.
    /// </summary>
    /// <param name="threads">libjxl threads for a JPEG XL encode (<see cref="JpegXl.Encode(byte[], int, int, int, float, int, int)"/>).</param>
    public static UpscaledImage EncodeUpscaled(byte[] rgb, int width, int height, bool grey, bool jpegXl = false, int threads = 1)
    {
        if (grey)
        {
            return EncodeUpscaledGrey(UpscalePixels.ToSingleBand(rgb), width, height);
        }

        if (jpegXl && FitsJpegXl(width, height))
        {
            try
            {
                return new UpscaledImage(JpegXl.Encode(rgb, width, height, 3, UpscaledJpegXlDistance, UpscaledJpegXlEffort, threads),
                    "jxl", width, height, 3);
            }
            catch (JpegXlException)
            {
            }
        }

        return EncodeBands(rgb, width, height, 3);
    }

    /// <summary>Whether <see cref="EncodeUpscaled"/> would write a colour page of this size as JPEG XL when asked to.</summary>
    public static bool FitsJpegXl(int width, int height) => (long)width * height <= MaxJpegXlPixels && JpegXl.IsAvailable;

    /// <summary>
    /// A colour page as <see cref="EncodeUpscaled"/> writes it as JPEG XL, the same bytes, with the rows read from
    /// <paramref name="rows"/> as the encoder gets to them. Throws <see cref="JpegXlException"/> when libjxl fails.
    /// </summary>
    public static UpscaledImage EncodeUpscaledJpegXl(IJpegXlRows rows, int width, int height, int threads = 1) =>
        new(JpegXl.EncodeRows(rows, width, height, 3, UpscaledJpegXlDistance, UpscaledJpegXlEffort, threads), "jxl", width, height, 3);

    /// <summary>
    /// Encodes an upscaled page directly from streamed rows through libvips (<see cref="VipsStream"/>):
    /// JPEG q90 when either edge exceeds <see cref="MaxWebpEdge"/>, otherwise WebP at the upscaler's quality
    /// and effort. Output bytes match <see cref="EncodeUpscaled"/>.
    /// </summary>
    public static UpscaledImage EncodeUpscaledStream(IVipsRows rows, int width, int height, int bands)
    {
        var grey = bands == 1;
        return Math.Max(width, height) > MaxWebpEdge
            ? new UpscaledImage(VipsStream.EncodeJpeg(rows, width, height, bands, 90), "jpg", width, height, bands)
            : new UpscaledImage(VipsStream.EncodeWebp(rows, width, height, bands,
                grey ? UpscaledGreyQuality : UpscaledColourQuality, UpscaledWebpEffort), "webp", width, height, bands);
    }

    /// <summary>
    /// A cached JPEG XL page as the WebP or JPEG <see cref="EncodeUpscaled"/> would have written, for a
    /// browser that cannot decode JPEG XL. Throws <see cref="JpegXlException"/> when it does not decode.
    /// </summary>
    public static UpscaledImage TranscodeUpscaledJpegXl(byte[] jxl) => TranscodeJpegXl(jxl.AsSpan(), MaxJpegXlPixels);

    /// <inheritdoc cref="TranscodeUpscaledJpegXl(byte[])"/>
    public static UpscaledImage TranscodeUpscaledJpegXl(ReadOnlySpan<byte> jxl) => TranscodeJpegXl(jxl, MaxJpegXlPixels);

    /// <summary>
    /// A JPEG XL image as WebP (JPEG past <see cref="MaxWebpEdge"/>) at the upscaler's settings, for a
    /// client that cannot decode JPEG XL. Throws <see cref="JpegXlException"/> when it does not decode or
    /// is over <paramref name="maxPixels"/>.
    /// </summary>
    public static UpscaledImage TranscodeJpegXl(byte[] jxl, long maxPixels) => TranscodeJpegXl(jxl.AsSpan(), maxPixels);

    /// <inheritdoc cref="TranscodeJpegXl(byte[], long)"/>
    public static UpscaledImage TranscodeJpegXl(ReadOnlySpan<byte> jxl, long maxPixels)
    {
        var (pixels, byteLength, width, height, bands) = JpegXl.DecodeNative(jxl, maxPixels);
        try
        {
            return EncodeBands(pixels, (ulong)byteLength, width, height, bands);
        }
        finally
        {
            Marshal.FreeHGlobal(pixels);
        }
    }

    public static UpscaledImage EncodeUpscaled(IntPtr rgb, long byteLength, int width, int height, bool grey, bool jpegXl = false, int threads = 1)
    {
        if (grey)
        {
            var pixels = (long)width * height;
            UpscalePixels.FoldToSingleBandInPlace(rgb, pixels);
            return EncodeBands(rgb, (ulong)pixels, width, height, 1);
        }

        if (jpegXl && FitsJpegXl(width, height))
        {
            try
            {
                return new UpscaledImage(JpegXl.Encode(rgb, byteLength, width, height, 3, UpscaledJpegXlDistance, UpscaledJpegXlEffort, threads),
                    "jxl", width, height, 3);
            }
            catch (JpegXlException)
            {
            }
        }

        return EncodeBands(rgb, (ulong)byteLength, width, height, 3);
    }

    public static UpscaledImage EncodeUpscaledGrey(IntPtr band, long byteLength, int width, int height) =>
        EncodeBands(band, (ulong)byteLength, width, height, 1);

    /// <summary>Encodes an upscaled grey page from one 8-bit band per pixel, as <see cref="EncodeUpscaled(byte[], int, int, bool, bool, int)"/>.</summary>
    public static UpscaledImage EncodeUpscaledGrey(byte[] band, int width, int height) =>
        EncodeBands(band, width, height, 1);

    private static UpscaledImage EncodeBands(IntPtr pixels, ulong byteLength, int width, int height, int bands)
    {
        var grey = bands == 1;
        using var raw = VipsImage.NewFromMemory(pixels, byteLength, width, height, bands, Enums.BandFormat.Uchar);
        using var image = raw.Copy(interpretation: grey ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        return Math.Max(width, height) > MaxWebpEdge
            ? new UpscaledImage(image.JpegsaveBuffer(q: 90, subsampleMode: Enums.ForeignSubsample.On,
                keep: Enums.ForeignKeep.None), "jpg", width, height, bands)
            : new UpscaledImage(image.WebpsaveBuffer(q: grey ? UpscaledGreyQuality : UpscaledColourQuality,
                effort: UpscaledWebpEffort, smartSubsample: false, keep: Enums.ForeignKeep.None), "webp", width, height, bands);
    }

    private static UpscaledImage EncodeBands(byte[] pixels, int width, int height, int bands)
    {
        var grey = bands == 1;
        using var raw = FromMemory(pixels, width, height, bands);
        using var image = raw.Copy(interpretation: grey ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        return Math.Max(width, height) > MaxWebpEdge
            ? new UpscaledImage(image.JpegsaveBuffer(q: 90, subsampleMode: Enums.ForeignSubsample.On,
                keep: Enums.ForeignKeep.None), "jpg", width, height, bands)
            : new UpscaledImage(image.WebpsaveBuffer(q: grey ? UpscaledGreyQuality : UpscaledColourQuality,
                effort: UpscaledWebpEffort, smartSubsample: false, keep: Enums.ForeignKeep.None), "webp", width, height, bands);
    }

    /// <summary>
    /// A page decoded whole into memory for <see cref="TallPageSplitter"/>, orientation applied and CMYK
    /// in sRGB, or null when it is kept whole: more than 8 bits a band, over the health scan's pixel
    /// limit, or animated. Throws <see cref="VipsException"/> when it does not decode cleanly.
    /// The page streams out of its loader into the copy (sequential access), so libvips never holds a
    /// whole decoded raster beside it; a page with an orientation tag is loaded again for random access,
    /// since turning it reads the rows out of order.
    /// </summary>
    internal static VipsImage? LoadForSplit(byte[] source) => LoadForSplit(source.AsSpan(), openStream: null);

    internal static VipsImage? LoadForSplit(ReadOnlySpan<byte> source, Func<Stream>? openStream)
    {
        if (JpegXl.HasSignature(source))
        {
            VipsImage? jxl = DecodeJpegXl(source);
            try
            {
                if (jxl.Format != Enums.BandFormat.Uchar ||
                    (long)jxl.Width * jxl.Height > Reading.ArchiveHealthAnalyzer.MaxPixels)
                {
                    return null;
                }

                // Already decoded whole into memory, upright and never CMYK: copying it would be a second raster.
                var decoded = jxl;
                jxl = null;
                return decoded;
            }
            finally
            {
                jxl?.Dispose();
            }
        }

        using var load = OpenFromSource(source, openStream, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        var loaded = load.Image;
        if (loaded.Format != Enums.BandFormat.Uchar ||
            (long)loaded.Width * loaded.Height > Reading.ArchiveHealthAnalyzer.MaxPixels ||
            (loaded.Contains("n-pages") && loaded.Get("n-pages") is int frames && frames > 1))
        {
            return null;
        }

        if (loaded.Contains("orientation") && loaded.Get("orientation") is int orientation and >= 2 and <= 8)
        {
            using var random = OpenFromSource(source, openStream, access: null, failOn: Enums.FailOn.Error);
            return RotatedInMemory(random.Image);
        }

        return RotatedInMemory(loaded);
    }

    private static VipsImage RotatedInMemory(VipsImage loaded)
    {
        using var rotated = loaded.Autorot();
        using var srgb = rotated.Interpretation == Enums.Interpretation.Cmyk
            ? rotated.Colourspace(Enums.Interpretation.Srgb)
            : null;
        var image = srgb ?? rotated;
        var copy = image.CopyMemory();
        if (!copy.Contains("vips-sequential"))
        {
            return copy;
        }

        // The copy is in memory now; the loader's sequential hint would only change how later
        // operations cache it, so the splitter gets the same image a random-access load gave.
        using (copy)
        {
            return copy.Mutate(m => m.Remove("vips-sequential"));
        }
    }

    /// <summary>The standard deviation of each row's luma, alpha laid on white.</summary>
    internal static double[] RowDeviation(VipsImage image)
    {
        using var flat = image.HasAlpha()
            ? image.Flatten(background: Enumerable.Repeat(255.0, image.Bands - 1).ToArray())
            : image.Copy();
        using var grey = flat.Bands >= 3 ? flat.Colourspace(Enums.Interpretation.Bw) : flat.ExtractBand(0);
        using var luma = grey.Bands > 1 ? grey.ExtractBand(0) : grey.Copy();
        // Doubles hold every sum exactly (under 2^53), where a uint's squares wrap past about 66,000 px a row.
        using var wide = luma.Cast(Enums.BandFormat.Double);
        using var squares = wide.Multiply(wide);
        using var both = wide.Bandjoin(squares);
        // Row sums of luma and luma squared in one libvips pass, so the page never exists as managed pixels.
        var projections = both.Project();
        using var columns = (VipsImage)projections[0];
        using var sums = (VipsImage)projections[1];
        var totals = sums.WriteToMemory<double>();
        var width = grey.Width;
        var rows = new double[grey.Height];
        for (var y = 0; y < rows.Length; y++)
        {
            var mean = totals[y * 2] / width;
            rows[y] = Math.Sqrt(Math.Max(0, totals[y * 2 + 1] / width - mean * mean));
        }

        return rows;
    }

    /// <summary>
    /// One piece of a split page. ICC is kept, everything else in the metadata dropped; a JPEG XL piece
    /// (at <paramref name="distance"/>) is converted to sRGB instead.
    /// </summary>
    internal static byte[] EncodePiece(VipsImage piece, SplitEncoding encoding, int quality, float distance = 0, int jxlThreads = 1)
    {
        switch (encoding)
        {
            case SplitEncoding.Jpeg:
                using (var flat = piece.HasAlpha() ? piece.Flatten(background: [255, 255, 255]) : piece.Copy())
                {
                    return flat.JpegsaveBuffer(q: quality, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.Icc);
                }
            case SplitEncoding.Png:
                return piece.PngsaveBuffer(keep: Enums.ForeignKeep.Icc);
            case SplitEncoding.LosslessWebp:
                return piece.WebpsaveBuffer(lossless: true, effort: 4, keep: Enums.ForeignKeep.Icc);
            case SplitEncoding.Webp:
                return piece.WebpsaveBuffer(q: quality, effort: 4, smartSubsample: false, keep: Enums.ForeignKeep.Icc);
            case SplitEncoding.Avif:
                return AvifGrid.TryEncode(piece, quality, AvifEffort)
                    ?? piece.HeifsaveBuffer(q: quality, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
                        effort: AvifEffort, keep: Enums.ForeignKeep.Icc);
            case SplitEncoding.Jxl:
                return EncodeJpegXl(piece, distance, jxlThreads);
            default:
                throw new ArgumentOutOfRangeException(nameof(encoding), encoding, null);
        }
    }

    internal static VipsImage Open(byte[] bytes) => Load(bytes, access: Enums.Access.Sequential);

    internal static VipsImage ThumbnailFile(string path, int width, int height)
    {
        Span<byte> start = stackalloc byte[12];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        }

        if (!JpegXl.HasSignature(start[..read]))
        {
            return VipsImage.Thumbnail(path, width, height: height, size: Enums.Size.Force, noRotate: true);
        }

        using var raw = NativeByteBuffer.ReadFile(path);
        using var decoded = DecodeJpegXl(raw.Span);
        return decoded.ThumbnailImage(width, height: height, size: Enums.Size.Force, noRotate: true);
    }

    /// <summary>
    /// Opens a page from memory: libvips for every permitted format, libjxl for JPEG XL, which the
    /// bundled libvips has no loader for. A JPEG XL page is decoded whole, so access does not apply.
    /// </summary>
    public static VipsImage Load(byte[] bytes, Enums.Access? access = null, Enums.FailOn? failOn = null) =>
        Load(bytes.AsSpan(), access, failOn);

    /// <inheritdoc cref="Load(byte[], Enums.Access?, Enums.FailOn?)"/>
    public static VipsImage Load(ReadOnlySpan<byte> bytes, Enums.Access? access = null, Enums.FailOn? failOn = null) =>
        JpegXl.HasSignature(bytes)
            ? DecodeJpegXl(bytes)
            : VipsImage.NewFromBuffer(bytes, access: access, failOn: failOn);

    /// <summary>
    /// The most pixels a page may declare and still be decoded for a thumbnail or another format. Above
    /// <see cref="Reading.ArchiveHealthAnalyzer.MaxPixels"/>, which is where the enhancers stop, because the
    /// longest real webtoon strips pass that; a small file declaring hundreds of megapixels is what this stops.
    /// </summary>
    internal const long MaxDecodedPixels = 100_000_000;

    private static void RefuseHuge((int Width, int Height, int Bands)? shape)
    {
        if (shape is var (width, height, _) && (long)width * height > MaxDecodedPixels)
        {
            throw new VipsException($"A {width} x {height} image is too large to decode");
        }
    }

    /// <summary><see cref="VipsImage.ThumbnailBuffer"/>, or the decoded JPEG XL page shrunk the same way.</summary>
    internal static VipsImage Thumbnail(byte[] bytes, int width, int height, Enums.Size size, string? outputProfile = null)
    {
        if (!JpegXl.HasSignature(bytes))
        {
            RefuseHuge(TryShape(bytes));
            return VipsImage.ThumbnailBuffer(bytes, width, height: height, size: size, outputProfile: outputProfile);
        }

        using var decoded = DecodeJpegXl(bytes);
        return decoded.ThumbnailImage(width, height: height, size: size, outputProfile: outputProfile);
    }

    /// <summary>
    /// Streams a thumbnail directly from <paramref name="stream"/> via <see cref="VipsImage.ThumbnailSource"/>
    /// (keeping the native source alive until disposed), or decodes JPEG XL natively without LOH arrays or
    /// an extra pixel copy.
    /// </summary>
    internal static LoadedImage ThumbnailLoaded(Stream stream, int width, int height, Enums.Size size, string? outputProfile = null)
    {
        var input = PooledStreams.EnsureSeekable(stream, "thumb-stream", leaveOpen: true);
        var ownedCopy = ReferenceEquals(input, stream) ? null : input;

        try
        {
            var startPos = input.Position;
            Span<byte> header = stackalloc byte[12];
            var read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            input.Position = startPos;

            if (JpegXl.HasSignature(header[..read]))
            {
                using var raw = NativeByteBuffer.ReadStream(input);
                ownedCopy?.Dispose();
                ownedCopy = null;
                return ThumbnailJpegXlZeroCopy(raw.Span, width, height, size, outputProfile);
            }

            RefuseHuge(TryStreamShape(input));
            input.Position = startPos;

            if (input is FileStream fs && startPos == 0
                && !string.IsNullOrEmpty(fs.Name)
                && !fs.Name.Contains('[', StringComparison.Ordinal))
            {
                try
                {
                    var thumb = VipsImage.Thumbnail(fs.Name, width, height: height, size: size, outputProfile: outputProfile);
                    return new LoadedImage(thumb, null, null);
                }
                catch (VipsException)
                {
                    input.Position = startPos;
                }
            }

            if (input is MemoryStream ms && startPos == 0 && ms.TryGetBuffer(out var seg) &&
                seg.Offset == 0 && seg.Array is { } exact && seg.Count == exact.Length)
            {
                var thumb = VipsImage.ThumbnailBuffer(exact, width, height: height, size: size, outputProfile: outputProfile);
                return new LoadedImage(thumb, null, null);
            }

            var vipsSource = CreateStreamSource(input, out var readError);
            try
            {
                var thumb = VipsImage.ThumbnailSource(vipsSource, width, height: height, size: size, outputProfile: outputProfile);
                if (readError.Error is { } error)
                {
                    thumb.Dispose();
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                }

                var result = new LoadedImage(thumb, vipsSource, ownedCopy, readError);
                ownedCopy = null;
                return result;
            }
            catch
            {
                vipsSource.Dispose();
                if (readError.Error is { } error)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                }

                throw;
            }
        }
        catch
        {
            ownedCopy?.Dispose();
            throw;
        }
    }

    private static LoadedImage ThumbnailJpegXlZeroCopy(
        ReadOnlySpan<byte> bytes, int width, int height, Enums.Size size, string? outputProfile)
    {
        var pixels = IntPtr.Zero;
        try
        {
            long byteLength;
            int w, h, bands;
            (pixels, byteLength, w, h, bands) = JpegXl.DecodeNative(bytes, Reading.ArchiveHealthAnalyzer.MaxPixels);
            using var raw = VipsImage.NewFromMemory(pixels, (ulong)byteLength, w, h, bands, Enums.BandFormat.Uchar);
            using var decoded = raw.Copy(interpretation: bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
            var thumb = decoded.ThumbnailImage(width, height: height, size: size, outputProfile: outputProfile);
            var owner = NativeByteBuffer.Adopt(pixels, checked((int)byteLength));
            pixels = IntPtr.Zero;
            return new LoadedImage(thumb, null, owner);
        }
        catch (JpegXlException ex)
        {
            throw new VipsException($"JPEG XL: {ex.Message}");
        }
        finally
        {
            if (pixels != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pixels);
            }
        }
    }


    /// <summary>
    /// A JPEG XL image decoded into libvips memory, at most the health scan's pixel limit. A libjxl failure
    /// is rethrown as <see cref="VipsException"/>, so every caller that reads that as "does not decode"
    /// (the health scan, conversion, the colour check) treats a broken or unreadable JPEG XL page alike.
    /// </summary>
    internal static VipsImage DecodeJpegXl(byte[] bytes) => DecodeJpegXl(bytes.AsSpan());

    internal static VipsImage DecodeJpegXl(ReadOnlySpan<byte> bytes)
    {
        var pixels = IntPtr.Zero;
        try
        {
            long byteLength;
            int width, height, bands;
            (pixels, byteLength, width, height, bands) = JpegXl.DecodeNative(bytes, Reading.ArchiveHealthAnalyzer.MaxPixels);
            using var raw = VipsImage.NewFromMemoryCopy(pixels, (ulong)byteLength, width, height, bands, Enums.BandFormat.Uchar);
            return raw.Copy(interpretation: bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        }
        catch (JpegXlException ex)
        {
            throw new VipsException($"JPEG XL: {ex.Message}");
        }
        finally
        {
            if (pixels != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pixels);
            }
        }
    }

    /// <inheritdoc cref="DecodeJpegXl(byte[])"/>
    private static (int Width, int Height, int Bands) JpegXlHeader(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JpegXl.ReadHeader(bytes);
        }
        catch (JpegXlException ex)
        {
            throw new VipsException($"JPEG XL: {ex.Message}");
        }
    }

    internal static VipsImage FromMemory(byte[] pixels, int width, int height, int bands) =>
        VipsImage.NewFromMemory(pixels, width, height, bands, Enums.BandFormat.Uchar);

    /// <summary>Whether a GIF, WebP or PNG moves. JPEG XL pages are read as stills.</summary>
    public static bool IsAnimated(byte[] bytes)
    {
        if (JpegXl.HasSignature(bytes))
        {
            return false;
        }

        if (PageConversion.IsAnimatedPng(bytes))
        {
            return true;
        }

        try
        {
            using var image = Load(bytes, access: Enums.Access.Sequential);
            return image.Contains("n-pages") && image.Get("n-pages") is int frames && frames > 1;
        }
        catch (VipsException)
        {
            return false;
        }
    }

    private static ImageHeader Header(VipsImage image, ReadOnlySpan<byte> bytes)
    {
        var loader = image.Contains("vips-loader") ? image.Get("vips-loader") as string : null;
        return new ImageHeader(image.Width, image.Height, loader is null ? null : FormatOf(loader, bytes));
    }

    /// <summary>
    /// A loaded image names its loader by nickname (<c>webpload_buffer</c>), the loader search by
    /// class (<c>VipsForeignLoadWebpBuffer</c>), so both spellings are matched.
    /// </summary>
    private static ImageFormat? FormatOf(string loader, ReadOnlySpan<byte> bytes)
    {
        var name = loader.ToLowerInvariant();
        if (name.Contains("jpeg")) return ImageFormat.Jpeg;
        if (name.Contains("png")) return ImageFormat.Png;
        if (name.Contains("webp")) return ImageFormat.Webp;
        if (name.Contains("gif")) return ImageFormat.Gif;
        // The HEIF loader also opens HEIC, which is not a format Maki serves; the brand tells them
        // apart. From a file there are no bytes to check, and Maki writes no HEIF files of its own.
        if (name.Contains("heif") &&
            (bytes.IsEmpty || Download.ImageValidator.SniffMediaType(bytes) == "image/avif"))
            return ImageFormat.Avif;
        return null;
    }
}
