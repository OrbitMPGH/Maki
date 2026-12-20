using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Reading;

public static class PdfReader {
    public const int MaxEdge = 2000;
    public const int FingerprintEdge = 800;
    const int MaxCachedDocuments = 2;
    const int MaxPooledBuffers = 1;
    const int MaxPendingEvictions = 64;
    const int MaxRetainedBufferBytes = 16 * 1024 * 1024;
    const long MaxBytesReadPerDocument = 12L * 1024 * 1024;
    const int MaxRendersPerDocument = 16;
    static readonly TimeSpan IdleTimeout = Secs(5);
    static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? OrdIgnoreCase : Ord;

    static readonly Lock PdfiumLock = new();
    static readonly Lock PoolLock = new();
    static readonly List<CachedDocument> DocumentCache = new(MaxCachedDocuments);
    static readonly List<NativeByteBuffer> BufferPool = new(MaxPooledBuffers);
    static readonly ConcurrentDictionary<string, byte> PendingEvictions = new(PathComparer);
    static readonly Timer IdleTimer = new(OnIdleTimer);
    static bool _initialized;
    static long _lastBufferReturnTick;
    static bool _idleTimerArmed;
    static long _evictAllGeneration;
    static long _observedEvictAllGeneration;
    public static int PageCount(string path) => TryPageCount(path, out var count) ? count : 0;
    internal static bool TryPageCount(string path, out int count) {
        try {
            if (Empty(path)) {
                count = 0;
                return false;
            }
            var fullPath = Path.GetFullPath(path);
            lock (PdfiumLock) {
                DrainPendingEvictionsLocked();
                using var handle = OpenReadHandle(fullPath, out var stamp);
                if (stamp.Length == 0) {
                    RemoveByPathLocked(fullPath);
                    count = 0;
                    return false;
                }
                EnsureInitialized();
                if (NeedsUnbufferedPathLoad(stamp.Length)) {
                    var doc = LoadDirectDocument(fullPath);
                    if (doc == 0) {
                        count = 0;
                        return false;
                    }
                    try {
                        count = PdfiumNative.GetPageCount(doc);
                        return count >= 0;
                    } finally { PdfiumNative.CloseDocument(doc); }
                }
                var cached = AcquireDocumentLocked(fullPath, handle, stamp);
                if (cached is null) {
                    count = 0;
                    return false;
                }
                try {
                    count = cached.PageCount;
                    return count >= 0;
                } finally {
                    cached.Detach();
                    if (cached.ShouldRecycle) RemoveCachedDocumentLocked(cached);
                }
            }
        } catch {
            count = 0;
            return false;
        }
    }

    public static MemoryStream RenderPage(string path, int index, int maxEdge = MaxEdge) =>
        RenderPageWithSize(path, index, maxEdge).Stream;
    public static async Task<MemoryStream> RenderPageAsync(string path, int index, int maxEdge = MaxEdge, CancellationToken ct = default) =>
        (await RenderPageWithSizeAsync(path, index, maxEdge, ct)).Stream;
    internal static async Task<RenderedPdfPage> RenderPageWithSizeAsync(string path, int index, int maxEdge = MaxEdge, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        await RenderGate.WaitAsync(ct);
        var held = 1;
        void Release() {
            if (Interlocked.Exchange(ref held, 0) == 1) RenderGate.Release();
        }
        try {
            return await ImageWorkGate.RunAsync(() => {
                ct.ThrowIfCancellationRequested();
                RasterizedPage raw;
                try { raw = Rasterize(path, index, maxEdge); } finally { Release(); }
                try { return Task.FromResult(Encode(raw)); } finally { ReturnBuffer(raw.Buffer); }
            }, ct);
        } finally { Release(); }
    }

    static readonly SemaphoreSlim RenderGate = new(1, 1);
    public static void Evict(string path) {
        if (Empty(path)) return;
        var fullPath = Path.GetFullPath(path);
        if (PdfiumLock.TryEnter()) {
            try {
                DrainPendingEvictionsLocked();
                RemoveByPathLocked(fullPath);
            } finally { PdfiumLock.Exit(); }
            return;
        }
        if (PendingEvictions.Count >= MaxPendingEvictions) {
            Interlocked.Increment(ref _evictAllGeneration);
            PendingEvictions.Clear();
        } else PendingEvictions[fullPath] = 0;
    }

    internal static void ClearCache() {
        var released = false;
        lock (PdfiumLock) {
            PendingEvictions.Clear();
            _observedEvictAllGeneration = Volatile.Read(ref _evictAllGeneration);
            if (DocumentCache.Count > 0) {
                foreach (var doc in DocumentCache) doc.Dispose();
                DocumentCache.Clear();
                released = true;
            }
            lock (PoolLock) {
                if (BufferPool.Count > 0) {
                    foreach (var buf in BufferPool) buf.Dispose();
                    BufferPool.Clear();
                    released = true;
                }
                _idleTimerArmed = false;
                IdleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
        if (released) NativeHeap.Trim();
    }

    internal static int CachedDocumentCount {
        get {
            lock (PdfiumLock) return DocumentCache.Count;
        }
    }

    internal static int PooledBufferCount {
        get {
            lock (PoolLock) return BufferPool.Count;
        }
    }

    internal readonly record struct RenderedPdfPage(MemoryStream Stream, int Width, int Height);
    readonly record struct RasterizedPage(NativeByteBuffer Buffer, int Width, int Height);
    readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc, long ChangeTimeTicks, (ulong Device, ulong Index)? Identity, ulong EdgeHash);
    static RenderedPdfPage RenderPageWithSize(string path, int index, int maxEdge) {
        var raw = Rasterize(path, index, maxEdge);
        try { return Encode(raw); } finally { ReturnBuffer(raw.Buffer); }
    }

    static RasterizedPage Rasterize(string path, int index, int maxEdge) {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var edge = Max(1, maxEdge);
        var fullPath = Path.GetFullPath(path);
        lock (PdfiumLock) {
            DrainPendingEvictionsLocked();
            using var handle = OpenReadHandle(fullPath, out var stamp);
            if (stamp.Length == 0) {
                RemoveByPathLocked(fullPath);
                throw new InvalidDataException($"Unable to open PDF '{path}'.");
            }
            EnsureInitialized();
            if (NeedsUnbufferedPathLoad(stamp.Length)) {
                var directDoc = LoadDirectDocument(fullPath);
                if (directDoc == 0) throw new InvalidDataException($"Unable to open PDF '{path}'.");
                try {
                    var pageCount = PdfiumNative.GetPageCount(directDoc);
                    if (index < 0 || index >= pageCount) throw new ArgumentOutOfRangeException(nameof(index));
                    return RasterizePageLocked(directDoc, index, edge);
                } finally { PdfiumNative.CloseDocument(directDoc); }
            }
            var cached = AcquireDocumentLocked(fullPath, handle, stamp)
                ?? throw new InvalidDataException($"Unable to open PDF '{path}'.");
            var failed = false;
            try {
                if (index < 0 || index >= cached.PageCount) throw new ArgumentOutOfRangeException(nameof(index));
                var result = RasterizePageLocked(cached.Document, index, edge);
                cached.RecordRender();
                return result;
            } catch (Exception ex) when (ex is not ArgumentOutOfRangeException) {
                failed = true;
                throw;
            } finally {
                cached.Detach();
                if (failed || cached.ShouldRecycle) RemoveCachedDocumentLocked(cached);
            }
        }
    }

    static unsafe RasterizedPage RasterizePageLocked(nint doc, int index, int edge) {
        var page = PdfiumNative.LoadPage(doc, index);
        if (page == 0) throw new InvalidDataException($"Failed to load PDF page {index}.");
        try {
            var pageWidth = PdfiumNative.GetPageWidth(page);
            var pageHeight = PdfiumNative.GetPageHeight(page);
            if (pageWidth <= 0 || pageHeight <= 0 || double.IsNaN(pageWidth) || double.IsNaN(pageHeight))
                throw new InvalidDataException($"Invalid PDF page dimensions ({pageWidth}x{pageHeight}).");
            var minRatio = edge / Min(pageWidth, pageHeight);
            var maxRatio = edge / Max(pageWidth, pageHeight);
            var scaling = Min(minRatio, maxRatio);
            var width = (int)(pageWidth * scaling);
            var height = (int)(pageHeight * scaling);
            if (width <= 0 || height <= 0)
                throw new InvalidDataException($"Scaled PDF page dimensions are empty ({width}x{height}).");

            var totalBytes = (long)width * height * 4L;
            if (totalBytes <= 0 || totalBytes > int.MaxValue)
                throw new InvalidDataException($"Scaled PDF page raster is too large ({width}x{height}).");
            var stride = width * 4;
            var byteCount = (nuint)totalBytes;
            var buffer = RentBuffer((int)totalBytes);
            nint bitmap = 0;
            try {
                bitmap = PdfiumNative.BitmapCreateEx(width, height, PdfiumNative.FormatBgra, buffer.Pointer, stride);
                if (bitmap == 0) throw new InvalidOperationException("Failed to create PDFium bitmap.");

                NativeMemory.Clear(buffer.Pointer, byteCount);
                var matrix = new PdfiumNative.FsMatrix { A = (float)scaling, B = 0f, C = 0f, D = (float)scaling, E = 0f, F = 0f, };
                var clipping = new PdfiumNative.FsRectF { Left = 0f, Top = 0f, Right = width, Bottom = height, };
                PdfiumNative.RenderPageBitmapWithMatrix(bitmap, page, &matrix, &clipping, PdfiumNative.RenderLimitImageCacheSize);
                return new RasterizedPage(buffer, width, height);
            } catch {
                ReturnBuffer(buffer);
                throw;
            } finally { if (bitmap != 0) PdfiumNative.BitmapDestroy(bitmap); }
        } finally { PdfiumNative.ClosePage(page); }
    }

    static unsafe RenderedPdfPage Encode(RasterizedPage raw) {

        FlattenBgraToRgbInPlace(raw.Buffer.Pointer, raw.Width, raw.Height);
        var rgbBytes = checked((ulong)((long)raw.Width * raw.Height * 3));
        using var image = VipsImage.NewFromMemory((IntPtr)raw.Buffer.Pointer, rgbBytes, raw.Width, raw.Height, 3, Enums.BandFormat.Uchar);
        byte[] jpeg;
        if (image.Interpretation == Enums.Interpretation.Srgb) jpeg = ImageCodec.SaveJpeg(image, 90);
        else {
            using var rgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
            jpeg = ImageCodec.SaveJpeg(rgb, 90);
        }

        var stream = new MemoryStream(jpeg, 0, jpeg.Length, writable: true, publiclyVisible: true);
        return new RenderedPdfPage(stream, raw.Width, raw.Height);
    }

    internal static unsafe void FlattenBgraToRgbInPlace(Span<byte> bgra, int width, int height) {
        if (width < 0 || height < 0 || (long)width * height * 4L > bgra.Length || (long)width * height * 4L > int.MaxValue)
            throw new ArgumentException("Buffer is smaller than the BGRA raster.", nameof(bgra));
        fixed (byte* ptr = bgra)
            FlattenBgraToRgbInPlace(ptr, width, height);
    }

    internal static unsafe void FlattenBgraToRgbInPlace(byte* bgra, int width, int height) {
        var pixels = checked(width * height);
        var i = 0;
        var o = 0;
        if (Avx2.IsSupported && pixels >= 8) {
            var alphaMask = Vector256.Create(
                (byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF,
                0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector256.Create(
                (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);
            var limit = pixels - 8;
            for (; i <= limit; i += 8, o += 24) {
                var v = Avx.LoadVector256(bgra + i * 4);
                var alphas = Avx2.And(v, alphaMask);
                if (Avx2.MoveMask(Avx2.CompareEqual(alphas, alphaMask)) == -1) {
                    var rgb = Avx2.Shuffle(v, bgraToRgb);
                    var lo = rgb.GetLower();
                    var hi = rgb.GetUpper();
                    Unsafe.WriteUnaligned(bgra + o, lo.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, lo.AsUInt32().GetElement(2));
                    Unsafe.WriteUnaligned(bgra + o + 12, hi.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 20, hi.AsUInt32().GetElement(2));
                } else if (Avx2.MoveMask(Avx2.CompareEqual(alphas, Vector256<byte>.Zero)) == -1) {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 16, ulong.MaxValue);
                } else FlattenScalar(bgra, i, i + 8, o);
            }
        } else if (Ssse3.IsSupported && pixels >= 4) {
            var alphaMask = Vector128.Create((byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);
            var limit = pixels - 4;
            for (; i <= limit; i += 4, o += 12) {
                var v = Sse2.LoadVector128(bgra + i * 4);
                var alphas = Sse2.And(v, alphaMask);
                if (Sse2.MoveMask(Sse2.CompareEqual(alphas, alphaMask)) == 0xFFFF) {
                    var rgb = Ssse3.Shuffle(v, bgraToRgb);
                    Unsafe.WriteUnaligned(bgra + o, rgb.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, rgb.AsUInt32().GetElement(2));
                } else if (Sse2.MoveMask(Sse2.CompareEqual(alphas, Vector128<byte>.Zero)) == 0xFFFF) {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, uint.MaxValue);
                } else FlattenScalar(bgra, i, i + 4, o);
            }
        } else if (AdvSimd.Arm64.IsSupported && pixels >= 4) {
            var alphaMask = Vector128.Create((byte)0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF);
            var bgraToRgb = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0xFF, 0xFF, 0xFF, 0xFF);
            var limit = pixels - 4;
            for (; i <= limit; i += 4, o += 12) {
                var v = AdvSimd.LoadVector128(bgra + i * 4);
                var alphas = AdvSimd.And(v, alphaMask);
                if (AdvSimd.Arm64.MinAcross(AdvSimd.CompareEqual(alphas, alphaMask)).ToScalar() == 0xFF) {
                    var rgb = AdvSimd.Arm64.VectorTableLookup(v, bgraToRgb);
                    Unsafe.WriteUnaligned(bgra + o, rgb.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(bgra + o + 8, rgb.AsUInt32().GetElement(2));
                } else if (AdvSimd.Arm64.MaxAcross(alphas).ToScalar() == 0) {
                    Unsafe.WriteUnaligned(bgra + o, ulong.MaxValue);
                    Unsafe.WriteUnaligned(bgra + o + 8, uint.MaxValue);
                } else FlattenScalar(bgra, i, i + 4, o);
            }
        }
        if (i < pixels) FlattenScalar(bgra, i, pixels, o);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe void FlattenScalar(byte* bgra, int from, int to, int o) {
        for (var i = from; i < to; i++, o += 3) {
            var s = i * 4;
            var alpha = bgra[s + 3];
            if (alpha == 255) {
                var b = bgra[s];
                var g = bgra[s + 1];
                var r = bgra[s + 2];
                bgra[o] = r;
                bgra[o + 1] = g;
                bgra[o + 2] = b;
            } else if (alpha == 0) {
                bgra[o] = 255;
                bgra[o + 1] = 255;
                bgra[o + 2] = 255;
            } else {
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

    static SafeFileHandle OpenReadHandle(string fullPath, out FileStamp stamp) {
        var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try {
            var length = RandomAccess.GetLength(handle);
            var written = File.GetLastWriteTimeUtc(handle);
            var changeTicks = FileIdentity.ChangeTimeTicks(handle);
            var identity = FileIdentity.OfHandle(handle);
            var edgeHash = KnownEdgeHash(fullPath, length, written, changeTicks, identity) ?? ComputeEdgeFingerprint(handle, length);
            stamp = new FileStamp(length, written, changeTicks, identity, edgeHash);
            return handle;
        } catch {
            handle.Dispose();
            throw;
        }
    }

    static ulong? KnownEdgeHash(string fullPath, long length, DateTime written, long changeTicks, (ulong Device, ulong Index)? identity) {
        if (changeTicks == 0 || identity is null) return null;
        foreach (var entry in DocumentCache)
            if (PathComparer.Equals(entry.Path, fullPath) && entry.Stamp is var known && known.Length == length && known.LastWriteTimeUtc == written &&
                known.ChangeTimeTicks == changeTicks && known.Identity == identity)
                return known.EdgeHash;
        return null;
    }

    static ulong ComputeEdgeFingerprint(SafeFileHandle handle, long length) {
        if (length <= 0) return 0;
        Span<byte> sample = stackalloc byte[192];
        var headLen = (int)Min(64L, length);
        var total = ReadFully(handle, sample[..headLen], 0);
        if (length > 128) {
            var midStart = (length - 64) / 2;
            total += ReadFully(handle, sample.Slice(total, 64), midStart);
        }
        if (length > headLen) {
            var tailStart = Max(headLen, length - 64);
            var tailLen = (int)(length - tailStart);
            total += ReadFully(handle, sample.Slice(total, tailLen), tailStart);
        }
        ulong hash = 14695981039346656037UL;
        for (var i = 0; i < total; i++) {
            hash ^= sample[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    static int ReadFully(SafeFileHandle handle, Span<byte> destination, long fileOffset) {
        var total = 0;
        while (total < destination.Length) {
            var read = RandomAccess.Read(handle, destination.Slice(total), fileOffset + total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    static bool NeedsUnbufferedPathLoad(long length) => OperatingSystem.IsWindows() && length > uint.MaxValue;
    static unsafe nint LoadDirectDocument(string fullPath) {
        var utf8 = Encoding.UTF8.GetBytes(fullPath + '\0');
        fixed (byte* p = utf8)
            return PdfiumNative.LoadDocument(p, null);
    }

    static void EnsureInitialized() {
        if (!_initialized) {
            PdfiumNative.InitLibrary();
            _initialized = true;
        }
    }

    static void DrainPendingEvictionsLocked() {
        var generation = Volatile.Read(ref _evictAllGeneration);
        if (generation != _observedEvictAllGeneration) {
            _observedEvictAllGeneration = generation;
            PendingEvictions.Clear();
            foreach (var doc in DocumentCache) doc.Dispose();
            DocumentCache.Clear();
            return;
        }
        if (PendingEvictions.IsEmpty) return;
        foreach (var path in PendingEvictions.Keys)
            if (PendingEvictions.TryRemove(path, out _)) RemoveByPathLocked(path);
    }

    static CachedDocument? AcquireDocumentLocked(string fullPath, SafeFileHandle handle, FileStamp stamp) {
        var now = Environment.TickCount64;
        for (var i = 0; i < DocumentCache.Count; i++) {
            var entry = DocumentCache[i];
            if (!PathComparer.Equals(entry.Path, fullPath)) continue;
            if (entry.Matches(stamp)) {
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
        if (loaded is null) return null;
        if (DocumentCache.Count >= MaxCachedDocuments) {
            var oldest = 0;
            for (var i = 1; i < DocumentCache.Count; i++)
                if (DocumentCache[i].LastUsedTick < DocumentCache[oldest].LastUsedTick) oldest = i;
            var evicted = DocumentCache[oldest];
            DocumentCache.RemoveAt(oldest);
            evicted.Dispose();
        }
        DocumentCache.Add(loaded);
        ArmIdleTimer();
        return loaded;
    }

    static void RemoveCachedDocumentLocked(CachedDocument entry) {
        DocumentCache.Remove(entry);
        entry.Dispose();
    }

    static void RemoveByPathLocked(string fullPath) {
        for (var i = DocumentCache.Count - 1; i >= 0; i--)
            if (PathComparer.Equals(DocumentCache[i].Path, fullPath)) {
                var entry = DocumentCache[i];
                DocumentCache.RemoveAt(i);
                entry.Dispose();
            }
    }

    static NativeByteBuffer RentBuffer(int requiredBytes) {
        NativeByteBuffer? candidate = null;
        lock (PoolLock)
            if (BufferPool.Count > 0) {
                var bestIndex = -1;
                for (var i = 0; i < BufferPool.Count; i++)
                    if (BufferPool[i].Length >= requiredBytes &&
                        (bestIndex < 0 || BufferPool[i].Length < BufferPool[bestIndex].Length))
                        bestIndex = i;
                if (bestIndex < 0) bestIndex = BufferPool.Count - 1;
                candidate = BufferPool[bestIndex];
                BufferPool.RemoveAt(bestIndex);
            }
        if (candidate is { } fits && fits.Length >= requiredBytes) return fits;
        candidate?.Dispose();
        return NativeByteBuffer.Allocate(requiredBytes);
    }

    static void ReturnBuffer(NativeByteBuffer buffer) {
        if (buffer.Length > MaxRetainedBufferBytes) {
            buffer.Dispose();
            return;
        }
        var pooled = false;
        lock (PoolLock)
            if (BufferPool.Count < MaxPooledBuffers) {
                BufferPool.Add(buffer);
                _lastBufferReturnTick = Environment.TickCount64;
                pooled = true;
            }
        if (pooled) ArmIdleTimer();
        else buffer.Dispose();
    }

    static void ArmIdleTimer() {
        lock (PoolLock)
            if (!_idleTimerArmed) {
                _idleTimerArmed = true;
                IdleTimer.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
            }
    }

    static void OnIdleTimer(object? _) {
        try {
            var now = Environment.TickCount64;
            var idleMs = (long)IdleTimeout.TotalMilliseconds;
            var released = false;

            lock (PdfiumLock) {
                DrainPendingEvictionsLocked();
                var nextDueMs = long.MaxValue;
                for (var i = DocumentCache.Count - 1; i >= 0; i--) {
                    var elapsed = now - DocumentCache[i].LastUsedTick;
                    if (elapsed >= idleMs) {
                        var doc = DocumentCache[i];
                        DocumentCache.RemoveAt(i);
                        doc.Dispose();
                        released = true;
                    } else nextDueMs = Min(nextDueMs, idleMs - elapsed);
                }
                lock (PoolLock) {
                    if (BufferPool.Count > 0) {
                        var bufElapsed = now - _lastBufferReturnTick;
                        if (bufElapsed >= idleMs) {
                            foreach (var buf in BufferPool) buf.Dispose();
                            BufferPool.Clear();
                            released = true;
                        } else nextDueMs = Min(nextDueMs, idleMs - bufElapsed);
                    }
                    if (nextDueMs < long.MaxValue) {
                        _idleTimerArmed = true;
                        IdleTimer.Change(Ms(Max(1000, nextDueMs)), Timeout.InfiniteTimeSpan);
                    } else _idleTimerArmed = false;
                }
            }
            if (released) NativeHeap.Trim();
        } catch {

        }
    }

    public static string PageName(int index, int count) {
        var digits = Max(4, Max(count, 1).ToString().Length);
        return (index + 1).ToString(new string('0', digits)) + ".jpg";
    }

    public static bool TryParsePageIndex(string pageName, out int index) {
        index = -1;
        if (!Path.GetExtension(pageName).Equals(".jpg", OrdinalIgnoreCase)) return false;
        var stem = Path.GetFileNameWithoutExtension(pageName);
        if (stem.Length == 0 || !stem.All(char.IsAsciiDigit)) return false;
        if (!int.TryParse(stem, out var number) || number < 1) return false;
        index = number - 1;
        return true;
    }

    class FileHandleSlot(long length) {
        public SafeFileHandle? Handle;
        public long Length { get; } = length;
        public long BytesRead;
        public bool Failed;
    }

    sealed unsafe class CachedDocument : IDisposable {
        readonly GCHandle _slotHandle;
        readonly FileHandleSlot _slot;
        readonly FileStamp _stamp;
        PdfiumNative.PdfFileAccess* _fileAccess;
        nint _document;
        int _renders;
        CachedDocument(string path, FileStamp stamp, long now,
            FileHandleSlot slot, GCHandle slotHandle, PdfiumNative.PdfFileAccess* fileAccess, nint document, int pageCount) {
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
        public static CachedDocument? TryLoad(string fullPath, SafeFileHandle handle, FileStamp stamp, long now) {
            var slot = new FileHandleSlot(stamp.Length) { Handle = handle };
            GCHandle slotHandle = default;
            PdfiumNative.PdfFileAccess* fileAccess = null;
            nint doc = 0;
            try {
                slotHandle = GCHandle.Alloc(slot);
                fileAccess = (PdfiumNative.PdfFileAccess*)NativeMemory.AllocZeroed((nuint)sizeof(PdfiumNative.PdfFileAccess));
                fileAccess->FileLen = (nuint)stamp.Length;
                fileAccess->GetBlock = PdfiumNative.GetBlockCallback;
                fileAccess->Param = GCHandle.ToIntPtr(slotHandle);
                doc = PdfiumNative.LoadCustomDocument(fileAccess, null);
                if (doc == 0) {
                    slot.Handle = null;
                    NativeMemory.Free(fileAccess);
                    slotHandle.Free();
                    return null;
                }
                var pageCount = PdfiumNative.GetPageCount(doc);
                return new CachedDocument(fullPath, stamp, now, slot, slotHandle, fileAccess, doc, pageCount);
            } catch {
                slot.Handle = null;
                if (doc != 0) PdfiumNative.CloseDocument(doc);
                if (fileAccess != null) NativeMemory.Free(fileAccess);
                if (slotHandle.IsAllocated) slotHandle.Free();
                throw;
            }
        }
        public void Dispose() {
            _slot.Handle = null;
            if (_document != 0) {
                PdfiumNative.CloseDocument(_document);
                _document = 0;
            }
            if (_fileAccess != null) {
                NativeMemory.Free(_fileAccess);
                _fileAccess = null;
            }
            if (_slotHandle.IsAllocated) _slotHandle.Free();
        }
    }

    static unsafe class PdfiumNative {
        const string Library = "pdfium";
        public const int FormatBgra = 4;
        public const int RenderLimitImageCacheSize = 0x200;
        public static readonly nint GetBlockCallback = OperatingSystem.IsWindows()
            ? (nint)(delegate* unmanaged[Cdecl]<nint, uint, byte*, uint, int>)&GetBlockWindows
            : (nint)(delegate* unmanaged[Cdecl]<nint, nuint, byte*, nuint, int>)&GetBlockUnix;
        [StructLayout(LayoutKind.Sequential)]
        public struct PdfFileAccess {

            public nuint FileLen;
            public nint GetBlock;
            public nint Param;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct FsMatrix {
            public float A;
            public float B;
            public float C;
            public float D;
            public float E;
            public float F;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct FsRectF {
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int GetBlockWindows(nint param, uint position, byte* pBuf, uint size) =>
            ReadBlock(param, position, pBuf, size);
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int GetBlockUnix(nint param, nuint position, byte* pBuf, nuint size) {
            if (position > long.MaxValue || size > int.MaxValue) {
                MarkFailed(param);
                return 0;
            }
            return ReadBlock(param, (long)position, pBuf, (int)size);
        }
        static void MarkFailed(nint param) {
            try { if (param != 0 && GCHandle.FromIntPtr(param).Target is FileHandleSlot slot) slot.Failed = true; } catch { }
        }
        static int ReadBlock(nint param, long position, byte* pBuf, long size) {
            if (param == 0 || pBuf == null || size <= 0 || size > int.MaxValue || position < 0) {
                MarkFailed(param);
                return 0;
            }
            FileHandleSlot? slot = null;
            try {
                slot = GCHandle.FromIntPtr(param).Target as FileHandleSlot;
                var handle = slot?.Handle;
                if (slot is null || handle is null || handle.IsClosed || position + size > slot.Length) {
                    if (slot is not null) slot.Failed = true;
                    return 0;
                }
                var destination = new Span<byte>(pBuf, (int)size);
                var offset = 0;
                while (offset < destination.Length) {
                    var read = RandomAccess.Read(handle, destination.Slice(offset), position + offset);
                    if (read <= 0) {
                        slot.Failed = true;
                        return 0;
                    }
                    offset += read;
                }
                slot.BytesRead += size;
                return 1;
            } catch {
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
