using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Maki.Core.Images;
using Maki.Core.Io;
using Microsoft.Win32.SafeHandles;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Reading;

/// <summary>
/// Renders the pages of a PDF read in place through the bundled native PDFium library. The file is
/// never converted: the reader asks for a page by the synthetic name <see cref="PageName"/> produces
/// and gets a JPEG rasterized on the spot.
/// <para>
/// PDFium is not thread-safe, so every call into it - init, document load, page count, render,
/// close - happens under one process-wide lock. The file handle is opened and closed inside that
/// lock so queued callers never hold handles open while waiting, and the SIMD BGRA-to-RGB flatten
/// and JPEG encode run outside the lock on a pooled native buffer so callers do not queue on PDFium
/// while another encodes and no full-page pixel array lands on the managed large object heap.
/// </para>
/// <para>
/// Up to two parsed <c>FPDF_DOCUMENT</c> handles are cached briefly so sequential page turns and
/// health verification do not re-parse the xref table on every page. Each document reads through a
/// custom <c>FPDF_FILEACCESS</c> callback whose <see cref="SafeFileHandle"/> is closed before the
/// lock is released, so Windows deletes, replacements and parent folder renames succeed between
/// calls. Cache entries are validated by file length, write time, filesystem identity and an edge
/// fingerprint read off the opened handle, recycled after <see cref="MaxBytesReadPerDocument"/> or
/// <see cref="MaxRendersPerDocument"/> renders or any read error, and freed after 30 seconds idle.
/// </para>
/// </summary>
public static class PdfReader
{
    /// <summary>
    /// Longest edge of a rendered reader page. Pages are rasterized to fit a square of this size
    /// with their aspect ratio kept, so a portrait page comes out 2000 px tall.
    /// </summary>
    public const int MaxEdge = 2000;

    /// <summary>
    /// Edge used by the health analyzer's verify and by the health preview that has to match it.
    /// A page's RawHash is the SHA-256 of a render at this size, so both sides must ask for the
    /// same number or every page reads as changed.
    /// </summary>
    public const int FingerprintEdge = 800;

    private const int MaxCachedDocuments = 2;
    private const int MaxPooledBuffers = 1;
    private const int MaxPendingEvictions = 64;
    private const int MaxRetainedBufferBytes = 16 * 1024 * 1024;
    private const long MaxBytesReadPerDocument = 12L * 1024 * 1024;
    private const int MaxRendersPerDocument = 16;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Always acquire PdfiumLock before PoolLock when both are needed.
    private static readonly Lock PdfiumLock = new();
    private static readonly Lock PoolLock = new();
    private static readonly List<CachedDocument> DocumentCache = new(MaxCachedDocuments);
    private static readonly List<NativeByteBuffer> BufferPool = new(MaxPooledBuffers);
    private static readonly ConcurrentDictionary<string, byte> PendingEvictions = new(PathComparer);
    private static readonly Timer IdleTimer = new(OnIdleTimer);

    private static bool _initialized;
    private static long _lastBufferReturnTick;
    private static bool _idleTimerArmed;
    private static long _evictAllGeneration;
    private static long _observedEvictAllGeneration;

    /// <summary>Pages in the document, or 0 when it cannot be opened.</summary>
    public static int PageCount(string path) => TryPageCount(path, out var count) ? count : 0;

    /// <summary>
    /// Page count, distinguishing a document that would not open (false) from one that opened and
    /// holds no pages (true, 0). The health analyzer needs the difference; readers do not.
    /// </summary>
    internal static bool TryPageCount(string path, out int count)
    {
        try
        {
            if (string.IsNullOrEmpty(path))
            {
                count = 0;
                return false;
            }

            var fullPath = Path.GetFullPath(path);
            lock (PdfiumLock)
            {
                DrainPendingEvictionsLocked();
                using var handle = OpenReadHandle(fullPath, out var stamp);
                if (stamp.Length == 0)
                {
                    RemoveByPathLocked(fullPath);
                    count = 0;
                    return false;
                }

                EnsureInitialized();
                if (NeedsUnbufferedPathLoad(stamp.Length))
                {
                    var doc = LoadDirectDocument(fullPath);
                    if (doc == 0)
                    {
                        count = 0;
                        return false;
                    }

                    try
                    {
                        count = PdfiumNative.GetPageCount(doc);
                        return count >= 0;
                    }
                    finally
                    {
                        PdfiumNative.CloseDocument(doc);
                    }
                }

                var cached = AcquireDocumentLocked(fullPath, handle, stamp);
                if (cached is null)
                {
                    count = 0;
                    return false;
                }

                try
                {
                    count = cached.PageCount;
                    return count >= 0;
                }
                finally
                {
                    cached.Detach();
                    if (cached.ShouldRecycle)
                    {
                        RemoveCachedDocumentLocked(cached);
                    }
                }
            }
        }
        catch
        {
            count = 0;
            return false;
        }
    }

    /// <summary>Whether a document that would not open is protected with a password rather than damaged.</summary>
    internal static bool NeedsPassword(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            lock (PdfiumLock)
            {
                using var handle = OpenReadHandle(fullPath, out var stamp);
                if (stamp.Length == 0)
                {
                    return false;
                }

                EnsureInitialized();
                if (NeedsUnbufferedPathLoad(stamp.Length))
                {
                    var direct = LoadDirectDocument(fullPath);
                    if (direct == 0) return PdfiumNative.GetLastError() == PdfiumNative.PasswordError;
                    PdfiumNative.CloseDocument(direct);
                    return false;
                }

                using var opened = CachedDocument.TryLoad(fullPath, handle, stamp, Environment.TickCount64);
                return opened is null && PdfiumNative.GetLastError() == PdfiumNative.PasswordError;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Renders one zero-based page to a JPEG stream positioned at 0, fitted to a
    /// <paramref name="maxEdge"/> square with its aspect ratio kept. Throws when the index is out
    /// of range or the document cannot be read.
    /// </summary>
    public static MemoryStream RenderPage(string path, int index, int maxEdge = MaxEdge) =>
        RenderPageWithSize(path, index, maxEdge).Stream;

    /// <inheritdoc cref="RenderPage"/>
    public static async Task<MemoryStream> RenderPageAsync(string path, int index, int maxEdge = MaxEdge,
        CancellationToken ct = default) =>
        (await RenderPageWithSizeAsync(path, index, maxEdge, ct)).Stream;

    /// <summary>
    /// Renders a page and returns its pixel dimensions alongside the JPEG stream so callers such as
    /// health verification do not re-parse the JPEG header through libvips just to read its size.
    /// </summary>
    /// <remarks>
    /// Async callers queue on <see cref="RenderGate"/> before they take an <see cref="ImageWorkGate"/>
    /// permit. Taking the permit first parked one thread and one permit per queued PDF request on
    /// <see cref="PdfiumLock"/>, so a burst of PDF pages held every permit and the thumbnails and pages
    /// of every other chapter waited behind them. The gate is let go once the page is rasterized, so
    /// one page's JPEG encode still overlaps the next page's render.
    /// </remarks>
    internal static async Task<RenderedPdfPage> RenderPageWithSizeAsync(string path, int index,
        int maxEdge = MaxEdge, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await RenderGate.WaitAsync(ct);
        var held = 1;
        void Release()
        {
            if (Interlocked.Exchange(ref held, 0) == 1)
            {
                RenderGate.Release();
            }
        }

        try
        {
            return await ImageWorkGate.RunAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                RasterizedPage raw;
                try
                {
                    raw = Rasterize(path, index, maxEdge);
                }
                finally
                {
                    Release();
                }

                try
                {
                    return Task.FromResult(Encode(raw));
                }
                finally
                {
                    ReturnBuffer(raw.Buffer);
                }
            }, ct);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>One async render rasterizing at a time, ahead of <see cref="ImageWorkGate"/>; see <see cref="RenderPageWithSizeAsync"/>.</summary>
    private static readonly SemaphoreSlim RenderGate = new(1, 1);

    /// <summary>
    /// Drops any cached parsed handle for <paramref name="path"/> without blocking on an in-flight
    /// PDFium render: when the PDFium lock is busy, the path is queued for immediate eviction on the
    /// next cache lookup.
    /// </summary>
    public static void Evict(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        var fullPath = Path.GetFullPath(path);
        if (PdfiumLock.TryEnter())
        {
            try
            {
                DrainPendingEvictionsLocked();
                RemoveByPathLocked(fullPath);
            }
            finally
            {
                PdfiumLock.Exit();
            }

            return;
        }

        if (PendingEvictions.Count >= MaxPendingEvictions)
        {
            Interlocked.Increment(ref _evictAllGeneration);
            PendingEvictions.Clear();
        }
        else
        {
            PendingEvictions[fullPath] = 0;
        }
    }

    /// <summary>Closes all cached parsed handles and frees all pooled native render buffers.</summary>
    internal static void ClearCache()
    {
        var released = false;
        lock (PdfiumLock)
        {
            PendingEvictions.Clear();
            _observedEvictAllGeneration = Volatile.Read(ref _evictAllGeneration);
            if (DocumentCache.Count > 0)
            {
                foreach (var doc in DocumentCache)
                {
                    doc.Dispose();
                }

                DocumentCache.Clear();
                released = true;
            }

            lock (PoolLock)
            {
                if (BufferPool.Count > 0)
                {
                    foreach (var buf in BufferPool)
                    {
                        buf.Dispose();
                    }

                    BufferPool.Clear();
                    released = true;
                }

                _idleTimerArmed = false;
                IdleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        if (released)
        {
            NativeHeap.Trim();
        }
    }

    internal static int CachedDocumentCount
    {
        get
        {
            lock (PdfiumLock)
            {
                return DocumentCache.Count;
            }
        }
    }

    internal static int PooledBufferCount
    {
        get
        {
            lock (PoolLock)
            {
                return BufferPool.Count;
            }
        }
    }

    internal readonly record struct RenderedPdfPage(MemoryStream Stream, int Width, int Height);

    private readonly record struct RasterizedPage(NativeByteBuffer Buffer, int Width, int Height);

    private readonly record struct FileStamp(
        long Length, DateTime LastWriteTimeUtc, long ChangeTimeTicks, (ulong Device, ulong Index)? Identity, ulong EdgeHash);

    private static RenderedPdfPage RenderPageWithSize(string path, int index, int maxEdge)
    {
        var raw = Rasterize(path, index, maxEdge);
        try
        {
            return Encode(raw);
        }
        finally
        {
            ReturnBuffer(raw.Buffer);
        }
    }

    private static RasterizedPage Rasterize(string path, int index, int maxEdge)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var edge = Math.Max(1, maxEdge);
        var fullPath = Path.GetFullPath(path);

        lock (PdfiumLock)
        {
            DrainPendingEvictionsLocked();
            using var handle = OpenReadHandle(fullPath, out var stamp);
            if (stamp.Length == 0)
            {
                RemoveByPathLocked(fullPath);
                throw new InvalidDataException($"Unable to open PDF '{path}'.");
            }

            EnsureInitialized();
            if (NeedsUnbufferedPathLoad(stamp.Length))
            {
                var directDoc = LoadDirectDocument(fullPath);
                if (directDoc == 0)
                {
                    throw new InvalidDataException($"Unable to open PDF '{path}'.");
                }

                try
                {
                    var pageCount = PdfiumNative.GetPageCount(directDoc);
                    if (index < 0 || index >= pageCount)
                    {
                        throw new ArgumentOutOfRangeException(nameof(index));
                    }

                    return RasterizePageLocked(directDoc, index, edge);
                }
                finally
                {
                    PdfiumNative.CloseDocument(directDoc);
                }
            }

            var cached = AcquireDocumentLocked(fullPath, handle, stamp)
                ?? throw new InvalidDataException($"Unable to open PDF '{path}'.");
            var failed = false;
            try
            {
                if (index < 0 || index >= cached.PageCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                var result = RasterizePageLocked(cached.Document, index, edge);
                cached.RecordRender();
                return result;
            }
            catch (Exception ex) when (ex is not ArgumentOutOfRangeException)
            {
                failed = true;
                throw;
            }
            finally
            {
                cached.Detach();
                if (failed || cached.ShouldRecycle)
                {
                    RemoveCachedDocumentLocked(cached);
                }
            }
        }
    }

    private static unsafe RasterizedPage RasterizePageLocked(nint doc, int index, int edge)
    {
        var page = PdfiumNative.LoadPage(doc, index);
        if (page == 0)
        {
            throw new InvalidDataException($"Failed to load PDF page {index}.");
        }

        try
        {
            var pageWidth = PdfiumNative.GetPageWidth(page);
            var pageHeight = PdfiumNative.GetPageHeight(page);
            if (pageWidth <= 0 || pageHeight <= 0 || double.IsNaN(pageWidth) || double.IsNaN(pageHeight))
            {
                throw new InvalidDataException($"Invalid PDF page dimensions ({pageWidth}x{pageHeight}).");
            }

            var minRatio = edge / Math.Min(pageWidth, pageHeight);
            var maxRatio = edge / Math.Max(pageWidth, pageHeight);
            var scaling = Math.Min(minRatio, maxRatio);
            var width = (int)(pageWidth * scaling);
            var height = (int)(pageHeight * scaling);
            if (width <= 0 || height <= 0)
            {
                throw new InvalidDataException($"Scaled PDF page dimensions are empty ({width}x{height}).");
            }

            // Keep the full BGRA raster within Int32 byte indexing so SIMD/scalar flatten offsets cannot overflow.
            var totalBytes = (long)width * height * 4L;
            if (totalBytes <= 0 || totalBytes > int.MaxValue)
            {
                throw new InvalidDataException($"Scaled PDF page raster is too large ({width}x{height}).");
            }

            var stride = width * 4;
            var byteCount = (nuint)totalBytes;
            var buffer = RentBuffer((int)totalBytes);
            nint bitmap = 0;
            try
            {
                bitmap = PdfiumNative.BitmapCreateEx(width, height, PdfiumNative.FormatBgra, buffer.Pointer, stride);
                if (bitmap == 0)
                {
                    throw new InvalidOperationException("Failed to create PDFium bitmap.");
                }

                // FPDFBitmap_FillRect alpha-blends with the fill color, so 0x00000000 is a no-op;
                // zero the reused native buffer directly before rendering.
                NativeMemory.Clear(buffer.Pointer, byteCount);

                var matrix = new PdfiumNative.FsMatrix
                {
                    A = (float)scaling,
                    B = 0f,
                    C = 0f,
                    D = (float)scaling,
                    E = 0f,
                    F = 0f,
                };
                var clipping = new PdfiumNative.FsRectF
                {
                    Left = 0f,
                    Top = 0f,
                    Right = width,
                    Bottom = height,
                };

                PdfiumNative.RenderPageBitmapWithMatrix(bitmap, page, &matrix, &clipping, PdfiumNative.RenderLimitImageCacheSize);
                return new RasterizedPage(buffer, width, height);
            }
            catch
            {
                ReturnBuffer(buffer);
                throw;
            }
            finally
            {
                if (bitmap != 0)
                {
                    PdfiumNative.BitmapDestroy(bitmap);
                }
            }
        }
        finally
        {
            PdfiumNative.ClosePage(page);
        }
    }

    private static unsafe RenderedPdfPage Encode(RasterizedPage raw)
    {
        // Flattened in place onto white, BGRA to RGB, directly inside the pooled native buffer.
        // PDFium leaves unpainted areas transparent, and JPEG has no alpha, so unflattened pixels
        // would encode as black; matching exact alpha compositing preserves health RawHash parity.
        FlattenBgraToRgbInPlace(raw.Buffer.Pointer, raw.Width, raw.Height);

        var rgbBytes = checked((ulong)((long)raw.Width * raw.Height * 3));
        using var image = VipsImage.NewFromMemory((IntPtr)raw.Buffer.Pointer, rgbBytes, raw.Width, raw.Height, 3, Enums.BandFormat.Uchar);
        byte[] jpeg;
        if (image.Interpretation == Enums.Interpretation.Srgb)
        {
            jpeg = ImageCodec.SaveJpeg(image, 90);
        }
        else
        {
            using var rgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
            jpeg = ImageCodec.SaveJpeg(rgb, 90);
        }

        // Publicly visible: the health analyzer hashes the page straight out of GetBuffer().
        var stream = new MemoryStream(jpeg, 0, jpeg.Length, writable: true, publiclyVisible: true);
        return new RenderedPdfPage(stream, raw.Width, raw.Height);
    }

    internal static unsafe void FlattenBgraToRgbInPlace(Span<byte> bgra, int width, int height)
    {
        if (width < 0 || height < 0 || (long)width * height * 4L > bgra.Length || (long)width * height * 4L > int.MaxValue)
        {
            throw new ArgumentException("Buffer is smaller than the BGRA raster.", nameof(bgra));
        }

        fixed (byte* ptr = bgra)
        {
            FlattenBgraToRgbInPlace(ptr, width, height);
        }
    }

    internal static unsafe void FlattenBgraToRgbInPlace(byte* bgra, int width, int height)
    {
        var pixels = checked(width * height);
        var i = 0;
        var o = 0;

        if (Avx2.IsSupported && pixels >= 8)
        {
            var alphaMask = Vector256.Create(
                (byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF,
                0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector256.Create(
                (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

            var limit = pixels - 8;
            for (; i <= limit; i += 8, o += 24)
            {
                var v = Avx.LoadVector256(bgra + i * 4);
                var alphas = Avx2.And(v, alphaMask);
                if (Avx2.MoveMask(Avx2.CompareEqual(alphas, alphaMask)) == -1)
                {
                    var rgb = Avx2.Shuffle(v, bgraToRgb);
                    var lo = rgb.GetLower();
                    var hi = rgb.GetUpper();
                    Unsafe.WriteUnaligned(bgra + o, lo.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, lo.AsUInt32().GetElement(2));
                    Unsafe.WriteUnaligned(bgra + o + 12, hi.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 20, hi.AsUInt32().GetElement(2));
                }
                else if (Avx2.MoveMask(Avx2.CompareEqual(alphas, Vector256<byte>.Zero)) == -1)
                {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 16, ulong.MaxValue);
                }
                else
                {
                    FlattenScalar(bgra, i, i + 8, o);
                }
            }
        }
        else if (Ssse3.IsSupported && pixels >= 4)
        {
            var alphaMask = Vector128.Create((byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

            var limit = pixels - 4;
            for (; i <= limit; i += 4, o += 12)
            {
                var v = Sse2.LoadVector128(bgra + i * 4);
                var alphas = Sse2.And(v, alphaMask);
                if (Sse2.MoveMask(Sse2.CompareEqual(alphas, alphaMask)) == 0xFFFF)
                {
                    var rgb = Ssse3.Shuffle(v, bgraToRgb);
                    Unsafe.WriteUnaligned(bgra + o, rgb.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, rgb.AsUInt32().GetElement(2));
                }
                else if (Sse2.MoveMask(Sse2.CompareEqual(alphas, Vector128<byte>.Zero)) == 0xFFFF)
                {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, uint.MaxValue);
                }
                else
                {
                    FlattenScalar(bgra, i, i + 4, o);
                }
            }
        }
        else if (AdvSimd.Arm64.IsSupported && pixels >= 4)
        {
            var alphaMask = Vector128.Create((byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0xFF, 0xFF, 0xFF, 0xFF);

            var limit = pixels - 4;
            for (; i <= limit; i += 4, o += 12)
            {
                var v = AdvSimd.LoadVector128(bgra + i * 4);
                var alphas = AdvSimd.And(v, alphaMask);
                if (AdvSimd.Arm64.MinAcross(AdvSimd.CompareEqual(alphas, alphaMask)).ToScalar() == 0xFF)
                {
                    var rgb = AdvSimd.Arm64.VectorTableLookup(v, bgraToRgb);
                    Unsafe.WriteUnaligned(bgra + o, rgb.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, rgb.AsUInt32().GetElement(2));
                }
                else if (AdvSimd.Arm64.MaxAcross(alphas).ToScalar() == 0)
                {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, uint.MaxValue);
                }
                else
                {
                    FlattenScalar(bgra, i, i + 4, o);
                }
            }
        }

        if (i < pixels)
        {
            FlattenScalar(bgra, i, pixels, o);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void FlattenScalar(byte* bgra, int from, int to, int o)
    {
        for (var i = from; i < to; i++, o += 3)
        {
            var s = i * 4;
            var alpha = bgra[s + 3];
            if (alpha == 255)
            {
                var b = bgra[s];
                var g = bgra[s + 1];
                var r = bgra[s + 2];
                bgra[o] = r;
                bgra[o + 1] = g;
                bgra[o + 2] = b;
            }
            else if (alpha == 0)
            {
                bgra[o] = 255;
                bgra[o + 1] = 255;
                bgra[o + 2] = 255;
            }
            else
            {
                var white = 255 - alpha;
                var b = bgra[s];
                var g = bgra[s + 1];
                var r = bgra[s + 2];
                bgra[o] = (byte)((r * alpha + 255 * white + 127) / 255);
                bgra[o + 1] = (byte)((g * alpha + 255 * white + 127) / 255);
                bgra[o + 2] = (byte)((b * alpha + 255 * white + 127) / 255);
            }
        }
    }

    /// <remarks>Call under <see cref="PdfiumLock"/>: it reads <see cref="DocumentCache"/>.</remarks>
    private static SafeFileHandle OpenReadHandle(string fullPath, out FileStamp stamp)
    {
        var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var length = RandomAccess.GetLength(handle);
            var written = File.GetLastWriteTimeUtc(handle);
            var changeTicks = FileIdentity.ChangeTimeTicks(handle);
            var identity = FileIdentity.OfHandle(handle);
            var edgeHash = KnownEdgeHash(fullPath, length, written, changeTicks, identity) ??
                           ComputeEdgeFingerprint(handle, length);
            stamp = new FileStamp(length, written, changeTicks, identity, edgeHash);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The edge fingerprint of the cached document for this path when the file still has the same
    /// length, write time, change time and file id, so a page turn skips the three reads. Only where the
    /// filesystem reports a change time and a file id: those change on any rewrite, which is what the
    /// fingerprint stands in for elsewhere. Null means read it.
    /// </summary>
    private static ulong? KnownEdgeHash(string fullPath, long length, DateTime written, long changeTicks,
        (ulong Device, ulong Index)? identity)
    {
        if (changeTicks == 0 || identity is null)
        {
            return null;
        }

        foreach (var entry in DocumentCache)
        {
            if (PathComparer.Equals(entry.Path, fullPath) && entry.Stamp is var known &&
                known.Length == length && known.LastWriteTimeUtc == written &&
                known.ChangeTimeTicks == changeTicks && known.Identity == identity)
            {
                return known.EdgeHash;
            }
        }

        return null;
    }

    /// <summary>
    /// Fast FNV-1a/64 fingerprint of up to three 64-byte windows (start, middle, end) read off the
    /// opened handle, catching overwrites even on filesystems that lack change timestamps or inodes.
    /// </summary>
    private static ulong ComputeEdgeFingerprint(SafeFileHandle handle, long length)
    {
        if (length <= 0) return 0;
        Span<byte> sample = stackalloc byte[192];
        var headLen = (int)Math.Min(64L, length);
        var total = ReadFully(handle, sample[..headLen], 0);
        if (length > 128)
        {
            var midStart = (length - 64) / 2;
            total += ReadFully(handle, sample.Slice(total, 64), midStart);
        }

        if (length > headLen)
        {
            var tailStart = Math.Max(headLen, length - 64);
            var tailLen = (int)(length - tailStart);
            total += ReadFully(handle, sample.Slice(total, tailLen), tailStart);
        }

        ulong hash = 14695981039346656037UL;
        for (var i = 0; i < total; i++)
        {
            hash ^= sample[i];
            hash *= 1099511628211UL;
        }

        return hash;
    }

    private static int ReadFully(SafeFileHandle handle, Span<byte> destination, long fileOffset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination.Slice(total), fileOffset + total);
            if (read <= 0) break;
            total += read;
        }

        return total;
    }

    // FPDF_FILEACCESS.m_FileLen is C `unsigned long` (32-bit on Windows, 64-bit on 64-bit Unix).
    // Files above 4 GiB on Windows fall back to FPDF_LoadDocument (UTF-8 path, uncached).
    private static bool NeedsUnbufferedPathLoad(long length) =>
        OperatingSystem.IsWindows() && length > uint.MaxValue;

    private static unsafe nint LoadDirectDocument(string fullPath)
    {
        var utf8 = Encoding.UTF8.GetBytes(fullPath + '\0');
        fixed (byte* p = utf8)
        {
            return PdfiumNative.LoadDocument(p, null);
        }
    }

    private static void EnsureInitialized()
    {
        if (!_initialized)
        {
            PdfiumNative.InitLibrary();
            _initialized = true;
        }
    }

    private static void DrainPendingEvictionsLocked()
    {
        var generation = Volatile.Read(ref _evictAllGeneration);
        if (generation != _observedEvictAllGeneration)
        {
            _observedEvictAllGeneration = generation;
            PendingEvictions.Clear();
            foreach (var doc in DocumentCache)
            {
                doc.Dispose();
            }

            DocumentCache.Clear();
            return;
        }

        if (PendingEvictions.IsEmpty)
        {
            return;
        }

        foreach (var path in PendingEvictions.Keys)
        {
            if (PendingEvictions.TryRemove(path, out _))
            {
                RemoveByPathLocked(path);
            }
        }
    }

    private static CachedDocument? AcquireDocumentLocked(string fullPath, SafeFileHandle handle, FileStamp stamp)
    {
        var now = Environment.TickCount64;
        for (var i = 0; i < DocumentCache.Count; i++)
        {
            var entry = DocumentCache[i];
            if (!PathComparer.Equals(entry.Path, fullPath))
            {
                continue;
            }

            if (entry.Matches(stamp))
            {
                entry.LastUsedTick = now;
                entry.Attach(handle);
                ArmIdleTimer();
                return entry;
            }

            DocumentCache.RemoveAt(i);
            entry.Dispose();
            break;
        }

        var loaded = CachedDocument.TryLoad(fullPath, handle, stamp, now);
        if (loaded is null)
        {
            return null;
        }

        if (DocumentCache.Count >= MaxCachedDocuments)
        {
            var oldest = 0;
            for (var i = 1; i < DocumentCache.Count; i++)
            {
                if (DocumentCache[i].LastUsedTick < DocumentCache[oldest].LastUsedTick)
                {
                    oldest = i;
                }
            }

            var evicted = DocumentCache[oldest];
            DocumentCache.RemoveAt(oldest);
            evicted.Dispose();
        }

        DocumentCache.Add(loaded);
        ArmIdleTimer();
        return loaded;
    }

    private static void RemoveCachedDocumentLocked(CachedDocument entry)
    {
        DocumentCache.Remove(entry);
        entry.Dispose();
    }

    private static void RemoveByPathLocked(string fullPath)
    {
        for (var i = DocumentCache.Count - 1; i >= 0; i--)
        {
            if (PathComparer.Equals(DocumentCache[i].Path, fullPath))
            {
                var entry = DocumentCache[i];
                DocumentCache.RemoveAt(i);
                entry.Dispose();
            }
        }
    }

    /// <summary>
    /// A pooled raster buffer of at least <paramref name="requiredBytes"/>: the smallest that fits, else the
    /// last one freed and replaced by one of exactly that size.
    /// </summary>
    private static NativeByteBuffer RentBuffer(int requiredBytes)
    {
        NativeByteBuffer? candidate = null;
        lock (PoolLock)
        {
            if (BufferPool.Count > 0)
            {
                var bestIndex = -1;
                for (var i = 0; i < BufferPool.Count; i++)
                {
                    if (BufferPool[i].Length >= requiredBytes &&
                        (bestIndex < 0 || BufferPool[i].Length < BufferPool[bestIndex].Length))
                    {
                        bestIndex = i;
                    }
                }

                if (bestIndex < 0)
                {
                    bestIndex = BufferPool.Count - 1;
                }

                candidate = BufferPool[bestIndex];
                BufferPool.RemoveAt(bestIndex);
            }
        }

        if (candidate is { } fits && fits.Length >= requiredBytes)
        {
            return fits;
        }

        candidate?.Dispose();
        return NativeByteBuffer.Allocate(requiredBytes);
    }

    private static void ReturnBuffer(NativeByteBuffer buffer)
    {
        if (buffer.Length > MaxRetainedBufferBytes)
        {
            buffer.Dispose();
            return;
        }

        var pooled = false;
        lock (PoolLock)
        {
            if (BufferPool.Count < MaxPooledBuffers)
            {
                BufferPool.Add(buffer);
                _lastBufferReturnTick = Environment.TickCount64;
                pooled = true;
            }
        }

        if (pooled)
        {
            ArmIdleTimer();
        }
        else
        {
            buffer.Dispose();
        }
    }

    private static void ArmIdleTimer()
    {
        lock (PoolLock)
        {
            if (!_idleTimerArmed)
            {
                _idleTimerArmed = true;
                IdleTimer.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private static void OnIdleTimer(object? _)
    {
        try
        {
            var now = Environment.TickCount64;
            var idleMs = (long)IdleTimeout.TotalMilliseconds;
            var released = false;

            // Acquire PdfiumLock before PoolLock so document expiry, buffer expiry, and timer
            // re-arm/disarm decisions are atomic with AcquireDocumentLocked and ReturnBuffer.
            lock (PdfiumLock)
            {
                DrainPendingEvictionsLocked();
                var nextDueMs = long.MaxValue;
                for (var i = DocumentCache.Count - 1; i >= 0; i--)
                {
                    var elapsed = now - DocumentCache[i].LastUsedTick;
                    if (elapsed >= idleMs)
                    {
                        var doc = DocumentCache[i];
                        DocumentCache.RemoveAt(i);
                        doc.Dispose();
                        released = true;
                    }
                    else
                    {
                        nextDueMs = Math.Min(nextDueMs, idleMs - elapsed);
                    }
                }

                lock (PoolLock)
                {
                    if (BufferPool.Count > 0)
                    {
                        var bufElapsed = now - _lastBufferReturnTick;
                        if (bufElapsed >= idleMs)
                        {
                            foreach (var buf in BufferPool)
                            {
                                buf.Dispose();
                            }

                            BufferPool.Clear();
                            released = true;
                        }
                        else
                        {
                            nextDueMs = Math.Min(nextDueMs, idleMs - bufElapsed);
                        }
                    }

                    if (nextDueMs < long.MaxValue)
                    {
                        _idleTimerArmed = true;
                        IdleTimer.Change(TimeSpan.FromMilliseconds(Math.Max(1000, nextDueMs)), Timeout.InfiniteTimeSpan);
                    }
                    else
                    {
                        _idleTimerArmed = false;
                    }
                }
            }

            if (released)
            {
                NativeHeap.Trim();
            }
        }
        catch
        {
            // Never let an unhandled exception escape a ThreadPool timer callback.
        }
    }

    /// <summary>Synthetic page name for a zero-based index, padded to the digits of <paramref name="count"/>.</summary>
    public static string PageName(int index, int count)
    {
        var digits = Math.Max(4, Math.Max(count, 1).ToString().Length);
        return (index + 1).ToString(new string('0', digits)) + ".jpg";
    }

    /// <summary>Reverses <see cref="PageName"/>.</summary>
    public static bool TryParsePageIndex(string pageName, out int index)
    {
        index = -1;
        if (!Path.GetExtension(pageName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = Path.GetFileNameWithoutExtension(pageName);
        if (stem.Length == 0 || !stem.All(char.IsAsciiDigit)) return false;
        if (!int.TryParse(stem, out var number) || number < 1) return false;
        index = number - 1;
        return true;
    }

    private sealed class FileHandleSlot(long length)
    {
        public SafeFileHandle? Handle;
        public long Length { get; } = length;
        public long BytesRead;
        public bool Failed;
    }

    private sealed unsafe class CachedDocument : IDisposable
    {
        private readonly GCHandle _slotHandle;
        private readonly FileHandleSlot _slot;
        private readonly FileStamp _stamp;
        private PdfiumNative.PdfFileAccess* _fileAccess;
        private nint _document;
        private int _renders;

        private CachedDocument(string path, FileStamp stamp, long now,
            FileHandleSlot slot, GCHandle slotHandle, PdfiumNative.PdfFileAccess* fileAccess, nint document, int pageCount)
        {
            Path = path;
            _stamp = stamp;
            LastUsedTick = now;
            _slot = slot;
            _slotHandle = slotHandle;
            _fileAccess = fileAccess;
            _document = document;
            PageCount = pageCount;
        }

        public string Path { get; }
        public FileStamp Stamp => _stamp;
        public long LastUsedTick { get; set; }
        public nint Document => _document;
        public int PageCount { get; }

        public bool ShouldRecycle =>
            _slot.Failed || _renders >= MaxRendersPerDocument || _slot.BytesRead >= MaxBytesReadPerDocument;

        public bool Matches(FileStamp other) => _stamp == other;

        public void RecordRender() => _renders++;

        public void Attach(SafeFileHandle handle) => _slot.Handle = handle;

        public void Detach() => _slot.Handle = null;

        public static CachedDocument? TryLoad(string fullPath, SafeFileHandle handle, FileStamp stamp, long now)
        {
            var slot = new FileHandleSlot(stamp.Length) { Handle = handle };
            GCHandle slotHandle = default;
            PdfiumNative.PdfFileAccess* fileAccess = null;
            nint doc = 0;
            try
            {
                slotHandle = GCHandle.Alloc(slot);
                fileAccess = (PdfiumNative.PdfFileAccess*)NativeMemory.AllocZeroed((nuint)sizeof(PdfiumNative.PdfFileAccess));
                fileAccess->FileLen = (nuint)stamp.Length;
                fileAccess->GetBlock = PdfiumNative.GetBlockCallback;
                fileAccess->Param = GCHandle.ToIntPtr(slotHandle);

                doc = PdfiumNative.LoadCustomDocument(fileAccess, null);
                if (doc == 0)
                {
                    slot.Handle = null;
                    NativeMemory.Free(fileAccess);
                    slotHandle.Free();
                    return null;
                }

                var pageCount = PdfiumNative.GetPageCount(doc);
                return new CachedDocument(fullPath, stamp, now, slot, slotHandle, fileAccess, doc, pageCount);
            }
            catch
            {
                slot.Handle = null;
                if (doc != 0) PdfiumNative.CloseDocument(doc);
                if (fileAccess != null) NativeMemory.Free(fileAccess);
                if (slotHandle.IsAllocated) slotHandle.Free();
                throw;
            }
        }

        public void Dispose()
        {
            _slot.Handle = null;
            if (_document != 0)
            {
                PdfiumNative.CloseDocument(_document);
                _document = 0;
            }

            if (_fileAccess != null)
            {
                NativeMemory.Free(_fileAccess);
                _fileAccess = null;
            }

            if (_slotHandle.IsAllocated)
            {
                _slotHandle.Free();
            }
        }
    }

    private static unsafe class PdfiumNative
    {
        private const string Library = "pdfium";

        public const int FormatBgra = 4;
        public const int RenderLimitImageCacheSize = 0x200;

        public static readonly nint GetBlockCallback = OperatingSystem.IsWindows()
            ? (nint)(delegate* unmanaged[Cdecl]<nint, uint, byte*, uint, int>)&GetBlockWindows
            : (nint)(delegate* unmanaged[Cdecl]<nint, nuint, byte*, nuint, int>)&GetBlockUnix;

        [StructLayout(LayoutKind.Sequential)]
        public struct PdfFileAccess
        {
            // C `unsigned long` is 4 bytes (padded to 8) on Windows x64 and 8 bytes on 64-bit Unix.
            public nuint FileLen;
            public nint GetBlock;
            public nint Param;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FsMatrix
        {
            public float A;
            public float B;
            public float C;
            public float D;
            public float E;
            public float F;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FsRectF
        {
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetBlockWindows(nint param, uint position, byte* pBuf, uint size) =>
            ReadBlock(param, position, pBuf, size);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int GetBlockUnix(nint param, nuint position, byte* pBuf, nuint size)
        {
            if (position > long.MaxValue || size > int.MaxValue)
            {
                MarkFailed(param);
                return 0;
            }

            return ReadBlock(param, (long)position, pBuf, (int)size);
        }

        private static void MarkFailed(nint param)
        {
            try
            {
                if (param != 0 && GCHandle.FromIntPtr(param).Target is FileHandleSlot slot)
                {
                    slot.Failed = true;
                }
            }
            catch
            {
            }
        }

        private static int ReadBlock(nint param, long position, byte* pBuf, long size)
        {
            if (param == 0 || pBuf == null || size <= 0 || size > int.MaxValue || position < 0)
            {
                MarkFailed(param);
                return 0;
            }

            FileHandleSlot? slot = null;
            try
            {
                slot = GCHandle.FromIntPtr(param).Target as FileHandleSlot;
                var handle = slot?.Handle;
                if (slot is null || handle is null || handle.IsClosed || position + size > slot.Length)
                {
                    if (slot is not null) slot.Failed = true;
                    return 0;
                }

                var destination = new Span<byte>(pBuf, (int)size);
                var offset = 0;
                while (offset < destination.Length)
                {
                    var read = RandomAccess.Read(handle, destination.Slice(offset), position + offset);
                    if (read <= 0)
                    {
                        slot.Failed = true;
                        return 0;
                    }

                    offset += read;
                }

                slot.BytesRead += size;
                return 1;
            }
            catch
            {
                if (slot is not null) slot.Failed = true;
                return 0;
            }
        }

        [DllImport(Library, EntryPoint = "FPDF_InitLibrary", CallingConvention = CallingConvention.Cdecl)]
        public static extern void InitLibrary();

        [DllImport(Library, EntryPoint = "FPDF_LoadDocument", CallingConvention = CallingConvention.Cdecl)]
        public static extern nint LoadDocument(byte* filePath, byte* password);

        [DllImport(Library, EntryPoint = "FPDF_LoadCustomDocument", CallingConvention = CallingConvention.Cdecl)]
        public static extern nint LoadCustomDocument(PdfFileAccess* fileAccess, byte* password);

        public const uint PasswordError = 4;

        /// <summary>Why the last load failed. C `unsigned long`, whose low 32 bits are enough on every platform.</summary>
        [DllImport(Library, EntryPoint = "FPDF_GetLastError", CallingConvention = CallingConvention.Cdecl)]
        public static extern uint GetLastError();

        [DllImport(Library, EntryPoint = "FPDF_CloseDocument", CallingConvention = CallingConvention.Cdecl)]
        public static extern void CloseDocument(nint document);

        [DllImport(Library, EntryPoint = "FPDF_GetPageCount", CallingConvention = CallingConvention.Cdecl)]
        public static extern int GetPageCount(nint document);

        [DllImport(Library, EntryPoint = "FPDF_LoadPage", CallingConvention = CallingConvention.Cdecl)]
        public static extern nint LoadPage(nint document, int pageIndex);

        [DllImport(Library, EntryPoint = "FPDF_ClosePage", CallingConvention = CallingConvention.Cdecl)]
        public static extern void ClosePage(nint page);

        [DllImport(Library, EntryPoint = "FPDF_GetPageWidth", CallingConvention = CallingConvention.Cdecl)]
        public static extern double GetPageWidth(nint page);

        [DllImport(Library, EntryPoint = "FPDF_GetPageHeight", CallingConvention = CallingConvention.Cdecl)]
        public static extern double GetPageHeight(nint page);

        [DllImport(Library, EntryPoint = "FPDFBitmap_CreateEx", CallingConvention = CallingConvention.Cdecl)]
        public static extern nint BitmapCreateEx(int width, int height, int format, void* firstScan, int stride);

        [DllImport(Library, EntryPoint = "FPDFBitmap_Destroy", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BitmapDestroy(nint bitmap);

        [DllImport(Library, EntryPoint = "FPDF_RenderPageBitmapWithMatrix", CallingConvention = CallingConvention.Cdecl)]
        public static extern void RenderPageBitmapWithMatrix(nint bitmap, nint page, FsMatrix* matrix, FsRectF* clipping, int flags);
    }
}
