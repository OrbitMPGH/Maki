using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

// Chapter pages scaled to Width wide and stacked into one strip, with a square dHash every Step rows.
public static class StripHash
{
    public const int Width = 32;
    public const int Step = 2;
    private const double SpreadMin = 1.2;
    private const double SpreadMax = 1.8;
    public const int MaxWindows = 20_000;

    public static ulong[]? OfFiles(IReadOnlyList<string> files)
    {
        var pages = new List<byte[]>(files.Count);
        var rows = 0;
        foreach (var file in files)
        {
            var header = ImageCodec.IdentifyFile(file);
            if (header.Width <= 0 || header.Height <= 0) return null;

            var (across, height, spread) = StripGeometry(header.Width, header.Height);
            using var thumb = ImageCodec.ThumbnailFile(file, across, height);
            if (ExtractSlice(thumb, across, spread) is not { } slice) return null;

            pages.Add(slice.First);
            if (slice.Second is not null) pages.Add(slice.Second);
            rows += slice.Rows;
            if ((rows - Width) / Step > MaxWindows) return null;
        }

        return AssembleWindows(pages, rows);
    }

    public static async Task<(ulong[] Pages, ulong[]? Strip)?> HashFilesAsync(
        IReadOnlyList<string> files,
        CancellationToken ct = default,
        Action<string, Exception>? onPageError = null,
        Action<Exception>? onStripError = null)
    {
        if (files.Count == 0) return null;

        var pageHashes = new ulong[files.Count];
        var slices = new PageSlice?[files.Count];
        int pageFailed = 0, stripFailed = 0, stripErrorReported = 0, totalRows = 0;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var parallelism = Math.Min(files.Count, Math.Max(1, ImageWorkGate.Parallelism / 2));

        void ReportStripError(Exception ex)
        {
            Volatile.Write(ref stripFailed, 1);
            if (Interlocked.Exchange(ref stripErrorReported, 1) == 0) onStripError?.Invoke(ex);
        }

        void FailPage(string file, Exception ex)
        {
            if (Interlocked.Exchange(ref pageFailed, 1) == 0)
            {
                onPageError?.Invoke(file, ex);
                linked.Cancel();
            }
        }

        async ValueTask ProcessIndexAsync(int index, CancellationToken token)
        {
            if (Volatile.Read(ref pageFailed) != 0) return;

            var file = files[index];
            ImageHeader? header = null;
            var bmp = false;
            try
            {
                var identified = ImageCodec.IdentifyFile(file);
                bmp = identified.Format == ImageFormat.Bmp;
                if (!bmp) header = identified;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Still try PerceptualHash.OfFile so page hash evidence is preserved when the strip fails.
                ReportStripError(ex);
            }

            if (bmp)
            {
                FailPage(file, new VipsException("Unsupported image format: bmp"));
                return;
            }

            var weight = header is { } h
                ? h.Format is ImageFormat.Avif or ImageFormat.Jxl
                    ? ImageWorkGate.Weigh(h.Width, h.Height)
                    : h.Format == ImageFormat.Jpeg && Volatile.Read(ref stripFailed) == 0 && h.Width > 0 && h.Height > 0
                        ? SharedJpegWeight(h.Width, h.Height)
                        : 1
                : 1;

            try
            {
                using (await ImageWorkGate.HoldAsync(weight, token))
                {
                    var needStrip = header is not null && Volatile.Read(ref stripFailed) == 0;
                    var (pageHash, slice, stripEx) = header is { } validHeader
                        ? HashOnePage(file, validHeader, needStrip)
                        : (PerceptualHash.OfFile(file), null, null);
                    pageHashes[index] = pageHash;

                    if (needStrip)
                    {
                        if (stripEx is not null) ReportStripError(stripEx);
                        else if (slice is not { } validSlice) Volatile.Write(ref stripFailed, 1);
                        else
                        {
                            slices[index] = validSlice;
                            if ((Interlocked.Add(ref totalRows, validSlice.Rows) - Width) / Step > MaxWindows)
                                Volatile.Write(ref stripFailed, 1);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref pageFailed) != 0) { }
            catch (Exception ex) when (ex is not OperationCanceledException) { FailPage(file, ex); }
        }

        try
        {
            if (parallelism <= 1)
            {
                for (var i = 0; i < files.Count && Volatile.Read(ref pageFailed) == 0; i++)
                    await ProcessIndexAsync(i, linked.Token);
            }
            else
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, files.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = linked.Token },
                    ProcessIndexAsync);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref pageFailed) != 0) { }

        if (Volatile.Read(ref pageFailed) != 0) return null;
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref stripFailed) != 0 || (totalRows - Width) / Step > MaxWindows)
            return (pageHashes, null);

        var parts = new List<byte[]>(files.Count * 2);
        var assembledRows = 0;
        for (var i = 0; i < slices.Length; i++)
        {
            if (slices[i] is not { } slice) return (pageHashes, null);
            parts.Add(slice.First);
            if (slice.Second is not null) parts.Add(slice.Second);
            assembledRows += slice.Rows;
        }

        return (pageHashes, AssembleWindows(parts, assembledRows));
    }

    private static int SharedJpegWeight(int width, int height)
    {
        var (across, stripHeight, _) = StripGeometry(width, height);
        var sp = JpegShrinkFor(width, height, PerceptualHash.ThumbWidth, PerceptualHash.ThumbHeight);
        return sp == JpegShrinkFor(width, height, across, stripHeight)
            ? ImageWorkGate.Weigh(Math.Max(1, (width + sp - 1) / sp), Math.Max(1, (height + sp - 1) / sp))
            : 1;
    }

    private static (ulong PageHash, PageSlice? Slice, Exception? StripError) HashOnePage(
        string file, ImageHeader header, bool needStrip)
    {
        var canStrip = needStrip && header.Width > 0 && header.Height > 0;
        var (across, stripHeight, spread) = canStrip ? StripGeometry(header.Width, header.Height) : (0, 0, false);

        VipsImage? shared = null;
        try
        {
            if (header.Format == ImageFormat.Jxl)
            {
                shared = DecodeJxlFileNative(file);
            }
            else if (canStrip && header.Format == ImageFormat.Jpeg)
            {
                var sp = JpegShrinkFor(header.Width, header.Height, PerceptualHash.ThumbWidth, PerceptualHash.ThumbHeight);
                if (sp == JpegShrinkFor(header.Width, header.Height, across, stripHeight))
                {
                    using var loaded = VipsImage.Jpegload(file, shrink: sp, access: Enums.Access.Sequential);
                    shared = loaded.CopyMemory();
                }
            }

            using var tPage = shared is not null
                ? shared.ThumbnailImage(PerceptualHash.ThumbWidth, height: PerceptualHash.ThumbHeight, size: Enums.Size.Force, noRotate: true)
                : VipsImage.Thumbnail(file, PerceptualHash.ThumbWidth, height: PerceptualHash.ThumbHeight, size: Enums.Size.Force, noRotate: true);
            var pageHash = PerceptualHash.OfThumbnail(tPage);

            if (!canStrip) return (pageHash, null, null);

            try
            {
                using var tStrip = shared is not null
                    ? shared.ThumbnailImage(across, height: stripHeight, size: Enums.Size.Force, noRotate: true)
                    : VipsImage.Thumbnail(file, across, height: stripHeight, size: Enums.Size.Force, noRotate: true);
                return (pageHash, ExtractSlice(tStrip, across, spread), null);
            }
            catch (Exception ex) { return (pageHash, null, ex); }
        }
        finally { shared?.Dispose(); }
    }

    private static unsafe VipsImage DecodeJxlFileNative(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        if (stream.Length <= 0 || stream.Length > int.MaxValue)
            throw new VipsException("JPEG XL file length is out of range.");

        var length = (int)stream.Length;
        var ptr = (byte*)NativeMemory.Alloc((nuint)length);
        try
        {
            var span = new Span<byte>(ptr, length);
            var read = stream.ReadAtLeast(span, length, throwOnEndOfStream: false);
            return ImageCodec.DecodeJpegXl(span[..read]);
        }
        finally { NativeMemory.Free(ptr); }
    }

    // Matches libvips vips_thumbnail's JPEG DCT shrink-on-load selection.
    private static int JpegShrinkFor(int origWidth, int origHeight, int targetWidth, int targetHeight)
    {
        var factor = Math.Min((double)origWidth / targetWidth, (double)origHeight / targetHeight);
        return factor >= 16 ? 8 : factor >= 8 ? 4 : factor >= 4 ? 2 : 1;
    }

    private static (int Across, int Height, bool Spread) StripGeometry(int width, int height)
    {
        // Two-page spreads sit between SpreadMin and SpreadMax; wider images are single-page horizontal slices.
        var spread = width > height * SpreadMin && width < height * SpreadMax;
        var across = spread ? 2 * Width : Width;
        return (across, Math.Max(1, (int)Math.Round((double)height * across / width)), spread);
    }

    private static unsafe PageSlice? ExtractSlice(VipsImage thumb, int across, bool spread)
    {
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var grey = srgb.Colourspace(Enums.Interpretation.Bw);
        using var flat = grey.HasAlpha() ? grey.Flatten(background: [255]) : grey.Copy();
        if (flat.Width != across || flat.Bands != 1) return null;

        var ptr = flat.WriteToMemory(out var size);
        try
        {
            var pixels = new ReadOnlySpan<byte>((void*)ptr, (int)size);
            if (spread)
            {
                // Read once and halved here: libvips reads the page sequentially, two crops would not.
                var right = new byte[Width * flat.Height];
                var left = new byte[Width * flat.Height];
                for (var y = 0; y < flat.Height; y++)
                {
                    pixels.Slice(y * across, Width).CopyTo(left.AsSpan(y * Width));
                    pixels.Slice(y * across + Width, Width).CopyTo(right.AsSpan(y * Width));
                }

                return new PageSlice(right, left, 2 * flat.Height);
            }

            var copy = GC.AllocateUninitializedArray<byte>(pixels.Length);
            pixels.CopyTo(copy);
            return new PageSlice(copy, null, flat.Height);
        }
        finally
        {
            if (ptr != IntPtr.Zero) global::NetVips.NetVips.Free(ptr);
        }
    }

    private static ulong[] AssembleWindows(List<byte[]> pages, int rows)
    {
        if (rows < Width) return [];

        var totalBytes = rows * Width;
        var strip = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var at = 0;
            foreach (var page in pages)
            {
                page.CopyTo(strip, at);
                at += page.Length;
            }

            return Windows(strip.AsSpan(0, totalBytes), rows);
        }
        finally { ArrayPool<byte>.Shared.Return(strip); }
    }

    private readonly record struct PageSlice(byte[] First, byte[]? Second, int Rows);

    public static ulong[] Windows(byte[] strip, int rows) => Windows(strip.AsSpan(), rows);

    internal static ulong[] Windows(ReadOnlySpan<byte> strip, int rows)
    {
        if (rows < Width) return [];

        var hashes = new ulong[(rows - Width) / Step + 1];
        for (var i = 0; i < hashes.Length; i++)
            hashes[i] = PerceptualHash.Of(strip.Slice(i * Step * Width, Width * Width), Width, Width);

        return hashes;
    }
}
