using System.Buffers;
using System.Runtime.InteropServices;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

/// <summary>
/// A chapter's pages as one continuous strip: every page scaled to <see cref="Width"/> pixels wide and
/// stacked, then a square window every <see cref="Step"/> rows gets a difference hash
/// (<see cref="PerceptualHash"/>). Per-page hashes miss a source that cuts each page into slices
/// (TopManhua), pads it with a crop (MangaKakalot) or cuts a webtoon strip at other points; on the
/// strip those are the same picture again. The step is small so two strips of one chapter always
/// have windows within a row of each other, however their pages are cut.
/// </summary>
public static class StripHash
{
    public const int Width = 32;

    public const int Step = 2;

    /// <summary>An image this many times as wide as tall, and up to <see cref="SpreadMax"/>, is a two-page spread.</summary>
    private const double SpreadMin = 1.2;

    private const double SpreadMax = 1.8;

    /// <summary>A strip longer than this (a very long webtoon chapter) is not stored; its pages still are.</summary>
    public const int MaxWindows = 20_000;

    /// <summary>The strip's window hashes, or null when a page does not decode or the strip is too long.</summary>
    public static ulong[]? OfFiles(IReadOnlyList<string> files)
    {
        var pages = new List<byte[]>(files.Count);
        var rows = 0;
        foreach (var file in files)
        {
            var header = ImageCodec.IdentifyFile(file);
            if (header.Width <= 0 || header.Height <= 0)
            {
                return null;
            }

            var (across, height, spread) = StripGeometry(header.Width, header.Height);
            using var thumb = ImageCodec.ThumbnailFile(file, across, height);
            if (ExtractSlice(thumb, across, spread) is not { } slice)
            {
                return null;
            }

            pages.Add(slice.First);
            if (slice.Second is not null)
            {
                pages.Add(slice.Second);
            }

            rows += slice.Rows;
            if ((rows - Width) / Step > MaxWindows)
            {
                return null;
            }
        }

        return AssembleWindows(pages, rows);
    }

    /// <summary>
    /// Computes both per-page <see cref="PerceptualHash"/> values and the chapter's <see cref="StripHash"/>
    /// windows in one <see cref="ImageWorkGate"/>-gated pass, decoding each page once wherever exact parity
    /// with <see cref="PerceptualHash.OfFile"/> and <see cref="OfFiles"/> holds. Returns null when
    /// <paramref name="files"/> is empty or any page fails its per-page hash; a strip that fails or exceeds
    /// <see cref="MaxWindows"/> is returned as null while keeping the per-page hashes.
    /// </summary>
    public static async Task<(ulong[] Pages, ulong[]? Strip)?> HashFilesAsync(
        IReadOnlyList<string> files,
        CancellationToken ct = default,
        Action<string, Exception>? onPageError = null,
        Action<Exception>? onStripError = null)
    {
        if (files.Count == 0)
        {
            return null;
        }

        var pageHashes = new ulong[files.Count];
        var slices = new PageSlice?[files.Count];
        var pageFailed = 0;
        var stripFailed = 0;
        var stripErrorReported = 0;
        var totalRows = 0;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var maxWorkers = Math.Max(1, ImageWorkGate.Parallelism / 2);
        var parallelism = Math.Min(files.Count, maxWorkers);

        async ValueTask ProcessIndexAsync(int index, CancellationToken token)
        {
            if (Volatile.Read(ref pageFailed) != 0)
            {
                return;
            }

            var file = files[index];
            ImageHeader? header = null;
            try
            {
                var identified = ImageCodec.IdentifyFile(file);
                if (identified.Format == ImageFormat.Bmp)
                {
                    throw new VipsException("Unsupported image format: bmp");
                }

                header = identified;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // If header identification fails (for example, a valid JXL whose container box pushes
                // the codestream past the header probe), still try PerceptualHash.OfFile so page hash
                // evidence is preserved even when the strip cannot be built.
                if (ex is VipsException && ex.Message.Contains("Unsupported image format: bmp", StringComparison.Ordinal))
                {
                    if (Interlocked.Exchange(ref pageFailed, 1) == 0)
                    {
                        onPageError?.Invoke(file, ex);
                        linked.Cancel();
                    }

                    return;
                }

                Volatile.Write(ref stripFailed, 1);
                if (Interlocked.Exchange(ref stripErrorReported, 1) == 0)
                {
                    onStripError?.Invoke(ex);
                }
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
                        if (stripEx is not null)
                        {
                            Volatile.Write(ref stripFailed, 1);
                            if (Interlocked.Exchange(ref stripErrorReported, 1) == 0)
                            {
                                onStripError?.Invoke(stripEx);
                            }
                        }
                        else if (slice is not { } validSlice)
                        {
                            Volatile.Write(ref stripFailed, 1);
                        }
                        else
                        {
                            slices[index] = validSlice;
                            var rowsNow = Interlocked.Add(ref totalRows, validSlice.Rows);
                            if ((rowsNow - Width) / Step > MaxWindows)
                            {
                                Volatile.Write(ref stripFailed, 1);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref pageFailed) != 0)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (Interlocked.Exchange(ref pageFailed, 1) == 0)
                {
                    onPageError?.Invoke(file, ex);
                    linked.Cancel();
                }
            }
        }

        try
        {
            if (parallelism <= 1)
            {
                for (var i = 0; i < files.Count; i++)
                {
                    await ProcessIndexAsync(i, linked.Token);
                    if (Volatile.Read(ref pageFailed) != 0)
                    {
                        break;
                    }
                }
            }
            else
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, files.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = linked.Token },
                    ProcessIndexAsync);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref pageFailed) != 0)
        {
        }

        if (Volatile.Read(ref pageFailed) != 0)
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref stripFailed) != 0 || (totalRows - Width) / Step > MaxWindows)
        {
            return (pageHashes, null);
        }

        var parts = new List<byte[]>(files.Count * 2);
        var assembledRows = 0;
        for (var i = 0; i < slices.Length; i++)
        {
            if (slices[i] is not { } slice)
            {
                return (pageHashes, null);
            }

            parts.Add(slice.First);
            if (slice.Second is not null)
            {
                parts.Add(slice.Second);
            }

            assembledRows += slice.Rows;
        }

        return (pageHashes, AssembleWindows(parts, assembledRows));
    }

    private static int SharedJpegWeight(int width, int height)
    {
        var (across, stripHeight, _) = StripGeometry(width, height);
        var sp = JpegShrinkFor(width, height, PerceptualHash.ThumbWidth, PerceptualHash.ThumbHeight);
        var ss = JpegShrinkFor(width, height, across, stripHeight);
        return sp == ss
            ? ImageWorkGate.Weigh(Math.Max(1, (width + sp - 1) / sp), Math.Max(1, (height + sp - 1) / sp))
            : 1;
    }

    private static (ulong PageHash, PageSlice? Slice, Exception? StripError) HashOnePage(
        string file, ImageHeader header, bool needStrip)
    {
        var canStrip = needStrip && header.Width > 0 && header.Height > 0;
        var (across, stripHeight, spread) = canStrip ? StripGeometry(header.Width, header.Height) : (0, 0, false);

        if (header.Format == ImageFormat.Jxl)
        {
            using var decoded = DecodeJxlFileNative(file);
            using var tPage = decoded.ThumbnailImage(
                PerceptualHash.ThumbWidth, height: PerceptualHash.ThumbHeight, size: Enums.Size.Force, noRotate: true);
            var pageHash = PerceptualHash.OfThumbnail(tPage);
            if (!canStrip)
            {
                return (pageHash, null, null);
            }

            try
            {
                using var tStrip = decoded.ThumbnailImage(across, height: stripHeight, size: Enums.Size.Force, noRotate: true);
                return (pageHash, ExtractSlice(tStrip, across, spread), null);
            }
            catch (Exception ex)
            {
                return (pageHash, null, ex);
            }
        }

        VipsImage? shared = null;
        try
        {
            if (canStrip && header.Format == ImageFormat.Jpeg)
            {
                var sp = JpegShrinkFor(header.Width, header.Height, PerceptualHash.ThumbWidth, PerceptualHash.ThumbHeight);
                var ss = JpegShrinkFor(header.Width, header.Height, across, stripHeight);
                if (sp == ss)
                {
                    using var loaded = VipsImage.Jpegload(file, shrink: sp, access: Enums.Access.Sequential);
                    shared = loaded.CopyMemory();
                }
            }

            ulong pageHash;
            if (shared is not null)
            {
                using var tPage = shared.ThumbnailImage(
                    PerceptualHash.ThumbWidth, height: PerceptualHash.ThumbHeight, size: Enums.Size.Force, noRotate: true);
                pageHash = PerceptualHash.OfThumbnail(tPage);
            }
            else
            {
                using var tPage = VipsImage.Thumbnail(
                    file, PerceptualHash.ThumbWidth, height: PerceptualHash.ThumbHeight, size: Enums.Size.Force, noRotate: true);
                pageHash = PerceptualHash.OfThumbnail(tPage);
            }

            if (!canStrip)
            {
                return (pageHash, null, null);
            }

            try
            {
                using var tStrip = shared is not null
                    ? shared.ThumbnailImage(across, height: stripHeight, size: Enums.Size.Force, noRotate: true)
                    : VipsImage.Thumbnail(file, across, height: stripHeight, size: Enums.Size.Force, noRotate: true);
                return (pageHash, ExtractSlice(tStrip, across, spread), null);
            }
            catch (Exception ex)
            {
                return (pageHash, null, ex);
            }
        }
        finally
        {
            shared?.Dispose();
        }
    }

    private static unsafe VipsImage DecodeJxlFileNative(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        if (stream.Length <= 0 || stream.Length > int.MaxValue)
        {
            throw new VipsException("JPEG XL file length is out of range.");
        }

        var length = (int)stream.Length;
        var ptr = (byte*)NativeMemory.Alloc((nuint)length);
        try
        {
            var span = new Span<byte>(ptr, length);
            var read = stream.ReadAtLeast(span, length, throwOnEndOfStream: false);
            return ImageCodec.DecodeJpegXl(span[..read]);
        }
        finally
        {
            NativeMemory.Free(ptr);
        }
    }

    /// <summary>Matches libvips <c>vips_thumbnail</c>'s JPEG DCT shrink-on-load selection.</summary>
    private static int JpegShrinkFor(int origWidth, int origHeight, int targetWidth, int targetHeight)
    {
        var factor = Math.Min((double)origWidth / targetWidth, (double)origHeight / targetHeight);
        return factor >= 16 ? 8
            : factor >= 8 ? 4
            : factor >= 4 ? 2
            : 1;
    }

    private static (int Across, int Height, bool Spread) StripGeometry(int width, int height)
    {
        // A two-page spread is the two pages another source lists one by one: right page first, as
        // manga reads. Wider than that is a strip of one page (TopManhua's bottom slices), left whole.
        var spread = width > height * SpreadMin && width < height * SpreadMax;
        var across = spread ? 2 * Width : Width;
        var stripHeight = Math.Max(1, (int)Math.Round((double)height * across / width));
        return (across, stripHeight, spread);
    }

    private static unsafe PageSlice? ExtractSlice(VipsImage thumb, int across, bool spread)
    {
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var grey = srgb.Colourspace(Enums.Interpretation.Bw);
        using var flat = grey.HasAlpha() ? grey.Flatten(background: [255]) : grey.Copy();
        if (flat.Width != across || flat.Bands != 1)
        {
            return null;
        }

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
            if (ptr != IntPtr.Zero)
            {
                global::NetVips.NetVips.Free(ptr);
            }
        }
    }

    private static ulong[] AssembleWindows(List<byte[]> pages, int rows)
    {
        if (rows < Width)
        {
            return [];
        }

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
        finally
        {
            ArrayPool<byte>.Shared.Return(strip);
        }
    }

    private readonly record struct PageSlice(byte[] First, byte[]? Second, int Rows);

    /// <summary>The window hashes of a strip of <paramref name="rows"/> rows, <see cref="Width"/> bytes each.</summary>
    public static ulong[] Windows(byte[] strip, int rows) => Windows(strip.AsSpan(), rows);

    /// <inheritdoc cref="Windows(byte[], int)"/>
    internal static ulong[] Windows(ReadOnlySpan<byte> strip, int rows)
    {
        if (rows < Width)
        {
            return [];
        }

        var hashes = new ulong[(rows - Width) / Step + 1];
        for (var i = 0; i < hashes.Length; i++)
        {
            hashes[i] = PerceptualHash.Of(strip.Slice(i * Step * Width, Width * Width), Width, Width);
        }

        return hashes;
    }
}
