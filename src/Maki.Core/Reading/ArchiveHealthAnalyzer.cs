using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text.Json;
using Maki.Core.Images;
using Maki.Core.Io;

namespace Maki.Core.Reading;

/// <param name="MessageKey">The catalogue key for what was found. Maki's own wording, so no raw
/// text travels with the record; the API renders it in the reader's language.</param>
/// <param name="ParamsJson">JSON object of the values filling the message's placeholders, or null
/// when it has none.</param>
public record ArchiveProblem(string Kind, string Severity, string MessageKey, string? ParamsJson = null);
/// <param name="RawHash">SHA-256 of the entry's bytes, or null when the archive was only indexed.
/// Page previews are served against it, so a preview can never hand back content the analysis did
/// not see - and an indexed file has no preview until it is verified.</param>
public record PageFingerprint(string Name, string? RawHash, int Width, int Height);
/// <param name="Verified">Whether the archive's contents were read. An indexed analysis knows what
/// the archive says it holds; a verified one has read every byte of it.</param>
public record ArchiveAnalysis(string Status, string? Hash, List<PageFingerprint> Pages,
    List<ArchiveProblem> Problems, bool Verified = false);

/// <summary>
/// Read-only, bounded archive analysis in two layers. A limit or unsupported decoder is never
/// corruption.
/// <para>
/// Index reads the zip's central directory and nothing else. That record sits at the end of the
/// file, so it costs a seek and a few KB however large the archive is: measured over a 122 GB
/// library of 4007 archives, the whole thing indexes in 1.3 seconds. It knows what the archive
/// claims to hold - whether it is a zip at all, its entry names, their declared sizes - which is
/// enough for missing, empty, corrupt, noPages and ambiguousNames.
/// </para>
/// <para>
/// Verify reads every byte: the file's SHA-256, each entry's checksum, each image's header. That
/// is what catches an archive whose bytes have rotted since it was written, and what produces the
/// content hash the duplicate check and the repair and deletion flows need. It costs a full read
/// of the library - half an hour on a 70 MB/s disk - so it runs on files as they arrive rather
/// than on everything, every night.
/// </para>
/// <para>
/// The analyzer deliberately does not look for repeated or blank pages. It did, and the answer was
/// never actionable: a volume's chapter dividers are the same picture to any comparison loose
/// enough to be useful, and blank pages are how chapter breaks and inserts legitimately look. What
/// is left is damage.
/// </para>
/// </summary>
public static class ArchiveHealthAnalyzer
{
    /// <summary>
    /// Bump when the index layer's results change. Re-indexing a library is seconds, so this is
    /// cheap to move.
    /// </summary>
    public const int IndexVersion = 5;

    /// <summary>
    /// Bump when the verify layer's results change. Kept apart from <see cref="IndexVersion"/>
    /// because re-verifying a library means reading all of it again, and a change to what the
    /// directory tells us has no business forcing that.
    /// </summary>
    public const int VerifyVersion = 2;

    public const int MaxPages = 5000;
    public const long MaxEntryBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Decompressed entry bytes allowed in flight across the parallel fan-out. Large non-container
    /// pages above <see cref="StreamingEntryThresholdBytes"/> stream in 64 KB chunks instead of
    /// entering the pool, and only their header prefix (<see cref="ImageCodec.HeaderPrefixBytes"/>)
    /// goes to the workers; WebP, AVIF, and GIF stay on the single-read pooled path.
    /// </summary>
    public const long MaxInFlightBytes = 24L * 1024 * 1024;
    internal const int StreamingEntryThresholdBytes = 2 * 1024 * 1024;
    private const int StreamingChunkBytes = 64 * 1024;
    public const long MaxExpandedBytes = 4L * 1024 * 1024 * 1024;
    public const long MaxPixels = 40_000_000;

    /// <summary>
    /// How many entries are hashed and header-parsed at once during a verify.
    /// <para>
    /// Half the cores, floored at two and capped at eight. A quarter measured worse than it sounds,
    /// because a two-core NAS then works serially. Anyone who wants it quieter or faster sets
    /// ScanWorkers.
    /// </para>
    /// </summary>
    public static int DefaultWorkers => Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <param name="workers">Entries processed at once; null or below 1 uses <see cref="DefaultWorkers"/>.</param>
    /// <param name="knownHash">
    /// The file's SHA-256, when the caller has already computed it. A caller that checked the
    /// analysis cache has just read the whole file to do so, and hashing it again here doubles the
    /// read of every archive in the library for nothing.
    /// </param>
    /// <param name="verify">Read the archive's contents, not just its index.</param>
    public static async Task<ArchiveAnalysis> AnalyzeAsync(string path, CancellationToken ct = default,
        int? workers = null, string? knownHash = null, bool verify = false)
    {
        var budget = workers is > 0 ? Math.Min(workers.Value, 32) : DefaultWorkers;
        ct.ThrowIfCancellationRequested();
        var result = new ArchiveAnalysis("complete", null, [], [], verify);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        try
        {
            // ZipArchive only performs synchronous reads, and so does the hash; omitting
            // FileOptions.Asynchronous avoids Windows overlapped-wait overhead on each sequential read.
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.SequentialScan);
            if (verify)
                result = result with { Hash = knownHash ?? HashFile(file, token) };
            if (file.Length == 0)
                return result with { Problems = [new("empty", "error", "health.finding.empty")] };
            file.Position = 0;
            if (ComicFile.IsPdf(path)) return await AnalyzePdfAsync(path, result, verify, token);
            // Constructing this reads the central directory and nothing else, which is the whole
            // index layer. An archive that is not a zip throws here and is reported as corrupt.
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, true);
            if (archive.Entries.Count > 10000 || archive.Entries.Sum(e => (double)e.Length) > MaxExpandedBytes)
                return Partial(result, "health.finding.analysisLimits");
            var names = CbzReader.PageNames(archive);
            if (names.Count == 0) result.Problems.Add(new("noPages", "error", "health.finding.noPages"));
            if (names.Count > MaxPages) return Partial(result, "health.finding.pageLimit");
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                result.Problems.Add(new("ambiguousNames", "error", "health.finding.ambiguousNames"));

            if (!verify)
            {
                // Names and order, taken at the directory's word. Dimensions and hashes are things
                // only the bytes can answer.
                foreach (var entry in archive.Entries.Where(e => CbzReader.IsImage(e.FullName)))
                    result.Pages.Add(new(entry.FullName, null, 0, 0));
                result.Pages.Sort((a, b) => NaturalFileNameComparer.Instance.Compare(a.Name, b.Name));
                return result;
            }

            var problems = new ConcurrentBag<ArchiveProblem>();
            var incomplete = new ConcurrentBag<string>();
            var fingerprints = new ConcurrentBag<PageFingerprint>();
            var headerFallbacks = new ConcurrentBag<(ZipArchiveEntry Entry, string RawHash, bool HasJxlSignature)>();
            string? stopped = null;
            long expanded = 0;

            var largestPooledEntry = archive.Entries
                .Where(e => CbzReader.IsImage(e.FullName) && !ShouldStreamLargeEntry(e))
                .Aggregate(0L, (max, e) => Math.Max(max, e.Length));
            var affordable = largestPooledEntry > 0
                ? (int)Math.Min(budget, Math.Max(1, MaxInFlightBytes / largestPooledEntry))
                : budget;

            if (affordable > 1 && archive.Entries.Count >= 8)
            {
                var limitCount = 0;
                foreach (var e in archive.Entries)
                {
                    if (e.Length > MaxEntryBytes)
                    {
                        stopped = "health.finding.entryTooLarge";
                        break;
                    }

                    expanded += e.Length;
                    if (expanded > MaxExpandedBytes)
                    {
                        stopped = "health.finding.expandedTooLarge";
                        break;
                    }

                    limitCount++;
                }

                var workerCount = Math.Min(affordable, limitCount);
                if (workerCount > 1)
                {
                    await Parallel.ForEachAsync(Enumerable.Range(0, workerCount),
                        new ParallelOptions { MaxDegreeOfParallelism = workerCount, CancellationToken = token },
                        (workerId, cancel) =>
                        {
                            using var workerFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                65536, FileOptions.SequentialScan);
                            using var workerArchive = new ZipArchive(workerFile, ZipArchiveMode.Read);
                            using var workerPool = new NativeEntryPool(Math.Max(1, largestPooledEntry));
                            using var workerHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            var workerScratch = ArrayPool<byte>.Shared.Rent(StreamingChunkBytes);
                            var workerFallbacks = new ConcurrentBag<(ZipArchiveEntry Entry, string RawHash, bool HasJxlSignature)>();
                            try
                            {
                                var entries = workerArchive.Entries;
                                for (var i = workerId; i < limitCount; i += workerCount)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    var entry = entries[i];
                                    if (!CbzReader.IsImage(entry.FullName))
                                    {
                                        VerifyNonImageEntry(entry, workerScratch, problems);
                                        continue;
                                    }

                                    if (ShouldStreamLargeEntry(entry))
                                    {
                                        if (StreamLargeImageEntry(entry, workerScratch, workerHasher, problems,
                                                workerFallbacks, cancel, out var queued))
                                        {
                                            ProcessPrefixEntry(queued, problems, incomplete, fingerprints,
                                                workerFallbacks.Add, cancel);
                                        }

                                        continue;
                                    }

                                    var length = (int)entry.Length;
                                    var buffer = workerPool.Rent(length);
                                    try
                                    {
                                        var span = buffer.WritableSpan[..length];
                                        int filled;
                                        bool overrun;
                                        using (var stream = entry.Open())
                                        {
                                            filled = stream.ReadAtLeast(span, length, throwOnEndOfStream: false);
                                            overrun = stream.ReadByte() != -1;
                                        }

                                        if (filled != length || overrun)
                                        {
                                            problems.Add(new("corrupt", "error", "health.finding.entrySizeMismatch",
                                                Params(new { entry = entry.FullName })));
                                            continue;
                                        }

                                        var bytes = buffer.Span[..length];
                                        if (~UpdateCrc32(uint.MaxValue, bytes) != entry.Crc32)
                                        {
                                            problems.Add(new("corrupt", "error", "health.finding.entryChecksumFailed",
                                                Params(new { entry = entry.FullName })));
                                        }

                                        var rawHash = Convert.ToHexString(SHA256.HashData(bytes));
                                        IdentifyEntryBytes(entry.FullName, bytes, rawHash, problems, incomplete,
                                            fingerprints, cancel);
                                    }
                                    finally
                                    {
                                        workerPool.Return(buffer);
                                    }
                                }

                                foreach (var (fbEntry, fbHash, fbJxl) in workerFallbacks)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    IdentifyFallbackEntry(fbEntry, fbHash, fbJxl, problems, incomplete, fingerprints);
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(workerScratch);
                            }

                            return ValueTask.CompletedTask;
                        });

                    result.Problems.AddRange(problems);
                    result.Pages.AddRange(fingerprints);
                    result.Pages.Sort((a, b) => NaturalFileNameComparer.Instance.Compare(a.Name, b.Name));
                    foreach (var key in incomplete.Distinct()) result = Partial(result, key);
                    if (stopped != null) return Partial(result, stopped);
                    return result;
                }

                expanded = 0;
                stopped = null;
            }

            using var bufferPool = new NativeEntryPool(MaxInFlightBytes);
            using var streamedHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var streamScratch = ArrayPool<byte>.Shared.Rent(StreamingChunkBytes);

            // ZipArchive is not thread-safe, so reads stay sequential inside this iterator while
            // workers hash and parse headers in parallel; large non-container entries stream in 64 KB
            // chunks and fall back sequentially only when their header exceeds 64 KB.
            IEnumerable<QueuedEntry> Entries()
            {
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Length > MaxEntryBytes)
                    {
                        stopped = "health.finding.entryTooLarge";
                        yield break;
                    }
                    expanded += entry.Length;
                    if (expanded > MaxExpandedBytes)
                    {
                        stopped = "health.finding.expandedTooLarge";
                        yield break;
                    }

                    if (!CbzReader.IsImage(entry.FullName))
                    {
                        VerifyNonImageEntry(entry, streamScratch, problems);
                        continue;
                    }

                    if (ShouldStreamLargeEntry(entry))
                    {
                        if (StreamLargeImageEntry(entry, streamScratch, streamedHasher, problems, headerFallbacks,
                                token, out var queued))
                        {
                            yield return queued;
                        }

                        continue;
                    }

                    var length = (int)entry.Length;
                    var buffer = bufferPool.Rent(length);
                    var handedOff = false;
                    try
                    {
                        var span = buffer.WritableSpan[..length];
                        int filled;
                        bool overrun;
                        using (var stream = entry.Open())
                        {
                            filled = stream.ReadAtLeast(span, length, throwOnEndOfStream: false);
                            overrun = stream.ReadByte() != -1;
                        }
                        // Sizing the buffer from the index means trusting it, so check the trust rather
                        // than assume it: an entry that does not hold what the directory claims is a
                        // damaged archive, and saying so beats failing the read.
                        if (filled != length || overrun)
                        {
                            problems.Add(new("corrupt", "error", "health.finding.entrySizeMismatch", Params(new { entry = entry.FullName })));
                            continue;
                        }
                        handedOff = true;
                        yield return new(entry, buffer, null, length, null);
                    }
                    finally
                    {
                        if (!handedOff)
                        {
                            bufferPool.Return(buffer);
                        }
                    }
                }
            }

            try
            {
                await Parallel.ForEachAsync(Entries(),
                    new ParallelOptions { MaxDegreeOfParallelism = affordable, CancellationToken = token },
                    (item, cancel) =>
                    {
                        var name = item.Entry.FullName;
                        if (item.Prefix is not null)
                        {
                            ProcessPrefixEntry(item, problems, incomplete, fingerprints, headerFallbacks.Add, cancel);
                            return ValueTask.CompletedTask;
                        }

                        var buffer = item.Buffer!;
                        var length = item.Length;
                        try
                        {
                            var bytes = buffer.Span[..length];
                            if (~UpdateCrc32(uint.MaxValue, bytes) != item.Entry.Crc32)
                                problems.Add(new("corrupt", "error", "health.finding.entryChecksumFailed", Params(new { entry = name })));
                            var rawHash = Convert.ToHexString(SHA256.HashData(bytes));
                            IdentifyEntryBytes(name, bytes, rawHash, problems, incomplete, fingerprints, cancel);
                        }
                        finally
                        {
                            bufferPool.Return(buffer);
                        }

                        return ValueTask.CompletedTask;
                    });

                foreach (var (entry, rawHash, hasJxlSignature) in headerFallbacks)
                {
                    token.ThrowIfCancellationRequested();
                    IdentifyFallbackEntry(entry, rawHash, hasJxlSignature, problems, incomplete, fingerprints);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(streamScratch);
            }

            result.Problems.AddRange(problems);
            result.Pages.AddRange(fingerprints);
            result.Pages.Sort((a, b) => NaturalFileNameComparer.Instance.Compare(a.Name, b.Name));
            foreach (var key in incomplete.Distinct()) result = Partial(result, key);
            if (stopped != null) return Partial(result, stopped);
        }
        catch (FileNotFoundException) { result.Problems.Add(new("missing", "error", "health.finding.missing")); }
        catch (DirectoryNotFoundException) { result.Problems.Add(new("missing", "error", "health.finding.missing")); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Partial(result, "health.finding.timeLimit"); }
        catch (InvalidDataException) { result.Problems.Add(new("corrupt", "error", "health.finding.corrupt")); }
        catch (IOException) { return Partial(result, "health.finding.unreadable"); }
        catch (UnauthorizedAccessException) { return Partial(result, "health.finding.accessDenied"); }
        finally
        {
            // A verify reads the whole archive - SHA256 over the file, then every entry - and a
            // scan walks the entire library doing it. Leaving all of that in the page cache is what
            // makes a verify look like a memory leak from outside the container. Only for a verify:
            // a plain analysis reads the central directory and nothing else, and those pages are
            // small and worth keeping.
            if (verify)
            {
                PageCache.DropAfterScan(path);
            }
        }

        return result;
    }

    private static void ProcessPrefixEntry(
        QueuedEntry item,
        ConcurrentBag<ArchiveProblem> problems,
        ConcurrentBag<string> incomplete,
        ConcurrentBag<PageFingerprint> fingerprints,
        Action<(ZipArchiveEntry Entry, string RawHash, bool HasJxlSignature)> addFallback,
        CancellationToken cancel)
    {
        var name = item.Entry.FullName;
        try
        {
            cancel.ThrowIfCancellationRequested();
            var prefix = item.Prefix.AsSpan(0, item.Length);
            try
            {
                var info = ImageCodec.Identify(prefix);
                if ((long)info.Width * info.Height > MaxPixels)
                    incomplete.Add("health.finding.pixelLimit");
                fingerprints.Add(new(name, item.PrecomputedHash!, info.Width, info.Height));
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                if (!JpegXl.IsAvailable && JpegXl.HasSignature(prefix))
                {
                    incomplete.Add("health.finding.unsupportedDecoder");
                    fingerprints.Add(new(name, item.PrecomputedHash!, 0, 0));
                }
                else
                {
                    addFallback((item.Entry, item.PrecomputedHash!, JpegXl.HasSignature(prefix)));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(item.Prefix!);
        }
    }

    private static void IdentifyEntryBytes(
        string name,
        ReadOnlySpan<byte> bytes,
        string rawHash,
        ConcurrentBag<ArchiveProblem> problems,
        ConcurrentBag<string> incomplete,
        ConcurrentBag<PageFingerprint> fingerprints,
        CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            var info = ImageCodec.Identify(bytes);
            if ((long)info.Width * info.Height > MaxPixels)
                incomplete.Add("health.finding.pixelLimit");
            fingerprints.Add(new(name, rawHash, info.Width, info.Height));
        }
        // A malformed header surfaces as more than the two documented types (BMP throws
        // NotSupportedException, JPEG and PNG can throw NullReference or range errors),
        // and none of them should abort the whole archive's analysis.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // libheif does not cover every AVIF a browser shows, so an unreadable one
            // says more about the decoder than about the file; so does a JPEG XL page on
            // an install without libjxl.
            if (Path.GetExtension(name).Equals(".avif", StringComparison.OrdinalIgnoreCase) ||
                (!JpegXl.IsAvailable && JpegXl.HasSignature(bytes)))
                incomplete.Add("health.finding.unsupportedDecoder");
            else problems.Add(new("damagedImage", "error", "health.finding.cannotRead", Params(new { name })));
            fingerprints.Add(new(name, rawHash, 0, 0));
        }
    }

    /// <summary>
    /// The same two layers for a PDF read in place. Index asks PDFium for the page count and
    /// nothing else; verify renders every page, which is what the zip path's per-entry decode
    /// corresponds to. Zip-only checks - per-entry CRC, ambiguous names - have no counterpart:
    /// a PDF has no entry table to disagree with itself.
    /// </summary>
    private static async Task<ArchiveAnalysis> AnalyzePdfAsync(string path, ArchiveAnalysis result,
        bool verify, CancellationToken token)
    {
        if (!PdfReader.TryPageCount(path, out var count))
        {
            result.Problems.Add(new("corrupt", "error", "health.finding.pdfCorrupt"));
            return result;
        }

        if (count == 0)
        {
            result.Problems.Add(new("noPages", "error", "health.finding.noPages"));
            return result;
        }

        if (count > MaxPages) return Partial(result, "health.finding.pageLimit");

        if (!verify)
        {
            for (var i = 0; i < count; i++) result.Pages.Add(new(PdfReader.PageName(i, count), null, 0, 0));
            return result;
        }

        // Serial on purpose: PDFium is single-threaded behind one lock, so fanning out would only
        // queue the same work while holding more decoded pages at once.
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var name = PdfReader.PageName(i, count);
            try
            {
                // FingerprintEdge, not MaxEdge: the hash only has to be stable and comparable, and
                // the health preview renders at the same edge so the two agree. A reader-sized
                // render would cost four times the pixels on every page of the library.
                var page = await PdfReader.RenderPageWithSizeAsync(path, i, PdfReader.FingerprintEdge, token);
                using var rendered = page.Stream;
                var bytes = rendered.GetBuffer().AsSpan(0, (int)rendered.Length);
                var rawHash = Convert.ToHexString(SHA256.HashData(bytes));
                result.Pages.Add(new(name, rawHash, page.Width, page.Height));
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                result.Problems.Add(new("damagedImage", "error", "health.finding.cannotRead", Params(new { name })));
                result.Pages.Add(new(name, null, 0, 0));
            }
        }

            return result;
    }

    private static ArchiveAnalysis Partial(ArchiveAnalysis result, string key)
    {
        if (!result.Problems.Any(x => x.MessageKey == key)) result.Problems.Add(new("incomplete", "info", key));
        return result with { Status = "partial" };
    }

    private static string Params(object args) => JsonSerializer.Serialize(args);

    private readonly record struct QueuedEntry(
        ZipArchiveEntry Entry,
        NativeByteBuffer? Buffer,
        byte[]? Prefix,
        int Length,
        string? PrecomputedHash);

    private static bool StreamLargeImageEntry(
        ZipArchiveEntry entry,
        byte[] scratch,
        IncrementalHash hasher,
        ConcurrentBag<ArchiveProblem> problems,
        ConcurrentBag<(ZipArchiveEntry Entry, string RawHash, bool HasJxlSignature)> headerFallbacks,
        CancellationToken token,
        out QueuedEntry queued)
    {
        queued = default;
        var expected = entry.Length;
        long total = 0;
        var prefixLength = 0;
        var crc = uint.MaxValue;
        var overrun = false;
        Span<byte> hashBytes = stackalloc byte[32];
        var prefixBuffer = ArrayPool<byte>.Shared.Rent(ImageCodec.HeaderPrefixBytes);
        var handedOff = false;

        try
        {
            try
            {
                using var stream = entry.Open();
                while (total < expected)
                {
                    token.ThrowIfCancellationRequested();
                    var toRead = (int)Math.Min(scratch.Length, expected - total);
                    var read = stream.Read(scratch, 0, toRead);
                    if (read <= 0) break;
                    var chunk = scratch.AsSpan(0, read);
                    if (prefixLength < ImageCodec.HeaderPrefixBytes)
                    {
                        var copy = Math.Min(read, ImageCodec.HeaderPrefixBytes - prefixLength);
                        chunk[..copy].CopyTo(prefixBuffer.AsSpan(prefixLength));
                        prefixLength += copy;
                    }

                    crc = UpdateCrc32(crc, chunk);
                    hasher.AppendData(chunk);
                    total += read;
                }

                if (total == expected)
                {
                    overrun = stream.ReadByte() != -1;
                }
            }
            finally
            {
                hasher.TryGetHashAndReset(hashBytes, out _);
            }

            if (total != expected || overrun)
            {
                problems.Add(new("corrupt", "error", "health.finding.entrySizeMismatch", Params(new { entry = entry.FullName })));
                return false;
            }

            if (~crc != entry.Crc32)
            {
                problems.Add(new("corrupt", "error", "health.finding.entryChecksumFailed", Params(new { entry = entry.FullName })));
            }

            var rawHash = Convert.ToHexString(hashBytes);
            var prefix = prefixBuffer.AsSpan(0, prefixLength);
            var mediaType = Download.ImageValidator.SniffMediaType(prefix);
            if (mediaType is "image/webp" or "image/avif" or "image/gif")
            {
                headerFallbacks.Add((entry, rawHash, false));
                return false;
            }

            queued = new(entry, null, prefixBuffer, prefixLength, rawHash);
            handedOff = true;
            return true;
        }
        finally
        {
            if (!handedOff)
            {
                ArrayPool<byte>.Shared.Return(prefixBuffer);
            }
        }
    }

    /// <summary>The SHA-256 of the rest of <paramref name="file"/>, read synchronously and stopping when <paramref name="token"/> fires.</summary>
    private static string HashFile(Stream file, CancellationToken token)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var chunk = ArrayPool<byte>.Shared.Rent(StreamingChunkBytes);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = file.Read(chunk, 0, StreamingChunkBytes);
                if (read <= 0)
                {
                    break;
                }

                hasher.AppendData(chunk, 0, read);
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static bool ShouldStreamLargeEntry(ZipArchiveEntry entry)
    {
        if (entry.Length <= StreamingEntryThresholdBytes)
        {
            return false;
        }

        var ext = Path.GetExtension(entry.FullName);
        return !ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".avif", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads a streamed entry whole to read its header. <paramref name="rawHash"/> is the SHA-256 the stream
    /// took of these same bytes, already checked against the entry's size and CRC, so it is not taken again.
    /// </summary>
    private static void IdentifyFallbackEntry(
        ZipArchiveEntry entry,
        string rawHash,
        bool hasJxlSignature,
        ConcurrentBag<ArchiveProblem> problems,
        ConcurrentBag<string> incomplete,
        ConcurrentBag<PageFingerprint> fingerprints)
    {
        var name = entry.FullName;
        var expectedLength = (int)entry.Length;
        using var full = NativeByteBuffer.Allocate(expectedLength);
        var span = full.WritableSpan;
        int filled;
        bool overrun;
        using (var stream = entry.Open())
        {
            filled = stream.ReadAtLeast(span, expectedLength, throwOnEndOfStream: false);
            overrun = stream.ReadByte() != -1;
        }

        if (filled != expectedLength || overrun)
        {
            problems.Add(new("corrupt", "error", "health.finding.entrySizeMismatch", Params(new { entry = name })));
            return;
        }

        try
        {
            var info = ImageCodec.Identify(span);
            if ((long)info.Width * info.Height > MaxPixels)
                incomplete.Add("health.finding.pixelLimit");
            fingerprints.Add(new(name, rawHash, info.Width, info.Height));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            if (Path.GetExtension(name).Equals(".avif", StringComparison.OrdinalIgnoreCase) ||
                (!JpegXl.IsAvailable && (hasJxlSignature || JpegXl.HasSignature(span))))
                incomplete.Add("health.finding.unsupportedDecoder");
            else problems.Add(new("damagedImage", "error", "health.finding.cannotRead", Params(new { name })));
            fingerprints.Add(new(name, rawHash, 0, 0));
        }
    }

    private static void VerifyNonImageEntry(ZipArchiveEntry entry, byte[] scratch, ConcurrentBag<ArchiveProblem> problems)
    {
        var expected = entry.Length;
        long total = 0;
        var crc = uint.MaxValue;
        var overrun = false;
        using (var stream = entry.Open())
        {
            while (total < expected)
            {
                var toRead = (int)Math.Min(scratch.Length, expected - total);
                var read = stream.Read(scratch, 0, toRead);
                if (read <= 0) break;
                crc = UpdateCrc32(crc, scratch.AsSpan(0, read));
                total += read;
            }

            if (total == expected)
            {
                overrun = stream.ReadByte() != -1;
            }
        }

        if (total != expected || overrun)
        {
            problems.Add(new("corrupt", "error", "health.finding.entrySizeMismatch", Params(new { entry = entry.FullName })));
            return;
        }

        if (~crc != entry.Crc32)
        {
            problems.Add(new("corrupt", "error", "health.finding.entryChecksumFailed", Params(new { entry = entry.FullName })));
        }
    }

    internal static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        if (Pclmulqdq.IsSupported && data.Length >= 64)
        {
            return UpdateCrc32Pclmul(crc, data);
        }

        if (Crc32.IsSupported && data.Length >= 16)
        {
            return UpdateCrc32Arm(crc, data);
        }

        return UpdateCrc32Software(crc, data);
    }

    private static unsafe uint UpdateCrc32Pclmul(uint crc, ReadOnlySpan<byte> data)
    {
        // Reflected IEEE 802.3 (0xEDB88320) folding constants:
        // Fold4: low64 -> x^(512+64), high64 -> x^512
        // Fold1: low64 -> x^(128+64), high64 -> x^128
        var fold4 = Vector128.Create(0x0000_0001_5444_2BD4UL, 0x0000_0001_C6E4_1596UL);
        var fold1 = Vector128.Create(0x0000_0001_7519_97D0UL, 0x0000_0000_CCAA_009EUL);

        fixed (byte* start = data)
        {
            var ptr = start;
            var remaining = data.Length;

            var x0 = Sse2.LoadVector128(ptr).AsUInt64() ^ Vector128.CreateScalar((ulong)crc);
            var x1 = Sse2.LoadVector128(ptr + 16).AsUInt64();
            var x2 = Sse2.LoadVector128(ptr + 32).AsUInt64();
            var x3 = Sse2.LoadVector128(ptr + 48).AsUInt64();
            ptr += 64;
            remaining -= 64;

            while (remaining >= 64)
            {
                var y0 = Pclmulqdq.CarrylessMultiply(x0, fold4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x0, fold4, 0x11);
                var y1 = Pclmulqdq.CarrylessMultiply(x1, fold4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x1, fold4, 0x11);
                var y2 = Pclmulqdq.CarrylessMultiply(x2, fold4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x2, fold4, 0x11);
                var y3 = Pclmulqdq.CarrylessMultiply(x3, fold4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x3, fold4, 0x11);

                x0 = y0 ^ Sse2.LoadVector128(ptr).AsUInt64();
                x1 = y1 ^ Sse2.LoadVector128(ptr + 16).AsUInt64();
                x2 = y2 ^ Sse2.LoadVector128(ptr + 32).AsUInt64();
                x3 = y3 ^ Sse2.LoadVector128(ptr + 48).AsUInt64();
                ptr += 64;
                remaining -= 64;
            }

            x1 ^= Pclmulqdq.CarrylessMultiply(x0, fold1, 0x00) ^ Pclmulqdq.CarrylessMultiply(x0, fold1, 0x11);
            x2 ^= Pclmulqdq.CarrylessMultiply(x1, fold1, 0x00) ^ Pclmulqdq.CarrylessMultiply(x1, fold1, 0x11);
            x3 ^= Pclmulqdq.CarrylessMultiply(x2, fold1, 0x00) ^ Pclmulqdq.CarrylessMultiply(x2, fold1, 0x11);

            while (remaining >= 16)
            {
                var folded = Pclmulqdq.CarrylessMultiply(x3, fold1, 0x00) ^ Pclmulqdq.CarrylessMultiply(x3, fold1, 0x11);
                x3 = folded ^ Sse2.LoadVector128(ptr).AsUInt64();
                ptr += 16;
                remaining -= 16;
            }

            Span<byte> reduced = stackalloc byte[16];
            x3.AsByte().CopyTo(reduced);
            crc = UpdateCrc32Software(0u, reduced);
            return remaining > 0 ? UpdateCrc32Software(crc, new ReadOnlySpan<byte>(ptr, remaining)) : crc;
        }
    }

    private static uint UpdateCrc32Arm(uint crc, ReadOnlySpan<byte> data)
    {
        var i = 0;
        if (Crc32.Arm64.IsSupported)
        {
            var limit64 = data.Length - 8;
            for (; i <= limit64; i += 8)
            {
                crc = Crc32.Arm64.ComputeCrc32(crc, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8)));
            }
        }

        var limit32 = data.Length - 4;
        for (; i <= limit32; i += 4)
        {
            crc = Crc32.ComputeCrc32(crc, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)));
        }

        for (; i < data.Length; i++)
        {
            crc = Crc32.ComputeCrc32(crc, data[i]);
        }

        return crc;
    }

    internal static uint UpdateCrc32Software(uint crc, ReadOnlySpan<byte> data)
    {
        var tables = CrcTables;
        var i = 0;
        var limit = data.Length - 8;
        for (; i <= limit; i += 8)
        {
            var lo = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            var hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
            crc = tables[7 * 256 + (lo & 0xFF)]
                ^ tables[6 * 256 + ((lo >> 8) & 0xFF)]
                ^ tables[5 * 256 + ((lo >> 16) & 0xFF)]
                ^ tables[4 * 256 + (lo >> 24)]
                ^ tables[3 * 256 + (hi & 0xFF)]
                ^ tables[2 * 256 + ((hi >> 8) & 0xFF)]
                ^ tables[1 * 256 + ((hi >> 16) & 0xFF)]
                ^ tables[hi >> 24];
        }

        for (; i < data.Length; i++)
        {
            crc = tables[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static readonly uint[] CrcTables = BuildCrcTables();

    private static uint[] BuildCrcTables()
    {
        var tables = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            tables[i] = crc;
        }

        for (var t = 1; t < 8; t++)
        {
            var prev = (t - 1) * 256;
            var curr = t * 256;
            for (var i = 0; i < 256; i++)
            {
                var c = tables[prev + i];
                tables[curr + i] = (c >> 8) ^ tables[c & 0xFF];
            }
        }

        return tables;
    }

    /// <summary>
    /// Entry buffers handed back and reused across entries. A buffer is at least as long as the entry it
    /// holds; one too short for the next entry is freed and replaced by one of exactly that size.
    /// </summary>
    private sealed class NativeEntryPool(long maxRetainedBytes) : IDisposable
    {
        private static readonly NativeByteBuffer Empty = NativeByteBuffer.Allocate(0);

        private readonly Lock _gate = new();
        private readonly List<NativeByteBuffer> _free = [];
        private readonly HashSet<NativeByteBuffer> _all = [];
        private long _retainedBytes;

        public NativeByteBuffer Rent(int required)
        {
            if (required <= 0)
            {
                return Empty;
            }

            NativeByteBuffer? buffer = null;
            lock (_gate)
            {
                if (_free.Count > 0)
                {
                    var last = _free.Count - 1;
                    buffer = _free[last];
                    _free.RemoveAt(last);
                    _retainedBytes -= buffer.Length;
                }
            }

            if (buffer is { } reused && reused.Length >= required)
            {
                return reused;
            }

            if (buffer is not null)
            {
                lock (_gate)
                {
                    _all.Remove(buffer);
                }

                buffer.Dispose();
            }

            buffer = NativeByteBuffer.Allocate(required);
            lock (_gate)
            {
                _all.Add(buffer);
            }

            return buffer;
        }

        public void Return(NativeByteBuffer buffer)
        {
            if (ReferenceEquals(buffer, Empty))
            {
                return;
            }

            var dispose = false;
            lock (_gate)
            {
                if (_retainedBytes + buffer.Length <= maxRetainedBytes)
                {
                    _free.Add(buffer);
                    _retainedBytes += buffer.Length;
                }
                else
                {
                    _all.Remove(buffer);
                    dispose = true;
                }
            }

            if (dispose)
            {
                buffer.Dispose();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var buffer in _all)
                {
                    buffer.Dispose();
                }

                _all.Clear();
                _free.Clear();
                _retainedBytes = 0;
            }
        }
    }
}
