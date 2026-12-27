using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Maki.Core.Io;
using Maki.Core.Reading;
using Maki.Core.Images;

namespace Maki.Core.Quality;

/// <summary>
/// Measures page count, typical dimensions and image format for a chapter file, used to compare
/// two candidate copies of the same chapter. Never throws on a corrupt page or archive: a page
/// that cannot be decoded is skipped and the rest of the chapter is still measured. An
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> opening or reading the
/// file does propagate, since a locked file or an unreachable share says nothing about the bytes.
/// Every stream and archive handle is closed before returning, since a handle left open on
/// Windows blocks a later <c>File.Move</c> over the same path.
/// </summary>
public static class ChapterFileMeasurer
{
    private static readonly HashSet<string> ArchiveExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".zip" };

    /// <summary>
    /// How much of each page is read. Every format's dimensions sit in its first few KB; the rest
    /// is headroom for EXIF and ICC blocks ahead of a JPEG frame header.
    /// </summary>
    public const int HeaderBytes = 256 * 1024;

    private static readonly ChapterFileMeasurement Unreadable = new(0, null, null, "unknown");

    /// <summary>Measures pages already read into memory, e.g. by a probe.</summary>
    public static ChapterFileMeasurement Measure(IReadOnlyList<(string Name, byte[] Bytes)> pages)
    {
        var tally = new Tally();
        foreach (var (name, bytes) in pages)
        {
            tally.Add(name, bytes, bytes.Length);
        }

        return tally.Result(pages.Count);
    }

    /// <summary>
    /// <see cref="UpscaleDetector"/>'s verdict on pages already in memory, from the same
    /// <see cref="UpscaleSample"/> an archive check reads. Null for a narrow copy, before anything decodes.
    /// </summary>
    public static Task<double?> UpscaleFactorOfPagesAsync(IReadOnlyList<(string Name, byte[] Bytes)> pages,
        int? medianWidth, CancellationToken ct) =>
        UpscaleDetector.FactorOfAsync(UpscaleSample(pages.Count).Select(i => pages[i].Bytes), medianWidth, ct);

    /// <summary>
    /// Which pages <see cref="UpscaleDetector"/> decodes: spread over the middle of the chapter, away
    /// from covers and credit pages, which are often made at another size than the story pages.
    /// </summary>
    public static IReadOnlyList<int> UpscaleSample(int pageCount)
    {
        if (pageCount <= UpscaleDetector.SamplePages)
        {
            return [.. Enumerable.Range(0, pageCount)];
        }

        var indexes = new List<int>(UpscaleDetector.SamplePages);
        for (var i = 0; i < UpscaleDetector.SamplePages; i++)
        {
            var index = (int)(pageCount * (0.3 + 0.4 * i / (UpscaleDetector.SamplePages - 1)));
            if (!indexes.Contains(index)) indexes.Add(index);
        }

        return indexes;
    }

    private sealed class Tally
    {
        private readonly List<int> _widths = [];
        private readonly List<int> _heights = [];
        private readonly List<string> _formats = [];

        public void Add(string name, byte[] buffer, int length, string? fullPath = null)
        {
            var bytes = buffer.AsSpan(0, length);
            if (IsAvif(bytes))
            {
                if (fullPath is null)
                {
                    // A page from an archive is cut at HeaderBytes, which the HEIF loader cannot read, but
                    // the meta box (ftyp, meta, then mdat as libavif writes them) is near the start and
                    // carries the image's extent. Without it a volume of AVIF pages measured no width,
                    // and every unattended upgrade of one parked as unmeasurable.
                    using var header = new MemoryStream(buffer, 0, length, writable: false);
                    if (AvifGrid.Inspect(header) is { Width: > 0, Height: > 0 } extent)
                    {
                        _widths.Add(extent.Width);
                        _heights.Add(extent.Height);
                    }
                }
                else
                {
                    try
                    {
                        var info = ImageCodec.IdentifyFile(fullPath);
                        if (info.Width > 0 && info.Height > 0)
                        {
                            _widths.Add(info.Width);
                            _heights.Add(info.Height);
                        }
                    }
                    catch
                    {
                    }
                }

                // The signature alone says what format the page is in.
                _formats.Add("avif");
                return;
            }

            if (JpegXl.HasSignature(bytes))
            {
                // The header is at the start, so a page cut short at HeaderBytes still gives its size,
                // but only with libjxl; the signature names the format either way.
                _formats.Add("jxl");
                try
                {
                    var (width, height) = JpegXl.ReadSize(bytes);
                    _widths.Add(width);
                    _heights.Add(height);
                }
                catch (JpegXlException)
                {
                }

                return;
            }

            ImageFormat? format = null;
            try
            {
                format = ImageCodec.DetectFormat(bytes);
            }
            catch
            {
                // Sniffing failed; FormatFromExtension below is the fallback.
            }

            try
            {
                var info = ImageCodec.Identify(bytes);
                _widths.Add(info.Width);
                _heights.Add(info.Height);
                _formats.Add(FormatName(format) ?? FormatFromExtension(name));
            }
            catch when (TryPngSize(bytes, out var width, out var height))
            {
                // A PNG whose chunks run past the end of the buffer, which is every PNG larger than
                // HeaderBytes, may be refused. IHDR is always first, so read it directly.
                _widths.Add(width);
                _heights.Add(height);
                _formats.Add("png");
            }
            catch when (TryWebpSize(bytes, out var width, out var height))
            {
                // Same for a WebP cut short at HeaderBytes: libvips wants the whole file before it
                // reports a size, and the frame header that holds it is near the start.
                _widths.Add(width);
                _heights.Add(height);
                _formats.Add("webp");
            }
            catch
            {
                if (fullPath is not null && length >= HeaderBytes)
                {
                    try
                    {
                        var info = ImageCodec.IdentifyFile(fullPath);
                        if (info.Width > 0 && info.Height > 0)
                        {
                            _widths.Add(info.Width);
                            _heights.Add(info.Height);
                            _formats.Add(FormatName(format) ?? FormatName(info.Format) ?? FormatFromExtension(name));
                            return;
                        }
                    }
                    catch
                    {
                    }
                }

                // Undecodable, or a header cut short by HeaderBytes. The signature still names the
                // format when it sniffed; otherwise the page is skipped entirely.
                if (FormatName(format) is { } sniffed) _formats.Add(sniffed);
            }
        }

        public ChapterFileMeasurement Result(int pageCount) =>
            new(pageCount, Median(_widths), Median(_heights), ResolveFormat(_formats));
    }

    /// <summary>A page still on local disk, under the name it gets in the archive.</summary>
    public readonly record struct PageFile(string Name, string Path);

    /// <summary>
    /// <see cref="MeasureArchive"/> over pages that are about to be packaged, read from where they lie
    /// rather than from the archive. <paramref name="pages"/> are the archive's image entries in its page
    /// order. Each sampled page has its first <see cref="HeaderBytes"/> read, exactly as from the archive, so
    /// both answer the same (a page whose frame header lies past that budget has no size in either). IO
    /// errors propagate.
    /// </summary>
    public static ChapterFileMeasurement MeasurePageFiles(IReadOnlyList<PageFile> pages, int sampleSize, CancellationToken ct)
    {
        var tally = new Tally();
        byte[]? buffer = null;
        try
        {
            foreach (var index in SampleIndexes(pages.Count, sampleSize))
            {
                ct.ThrowIfCancellationRequested();
                var page = pages[index];
                buffer ??= ArrayPool<byte>.Shared.Rent(HeaderBytes);
                int length;
                using (var stream = new FileStream(page.Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1))
                {
                    length = stream.ReadAtLeast(buffer.AsSpan(0, HeaderBytes), HeaderBytes, throwOnEndOfStream: false);
                }

                tally.Add(page.Name, buffer, length, page.Path);
            }

            return tally.Result(pages.Count);
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// <see cref="UpscaleFactorOfArchiveAsync"/> over pages still on local disk, in the archive's page order:
    /// the same <see cref="UpscaleSample"/>, the same size limit, one page read and dropped at a time.
    /// </summary>
    public static async Task<double?> UpscaleFactorOfPageFilesAsync(IReadOnlyList<string> pagePaths, int? medianWidth, CancellationToken ct)
    {
        if (!UpscaleDetector.Judges(medianWidth))
        {
            return null;
        }

        var falloffs = new List<double>();
        foreach (var index in UpscaleSample(pagePaths.Count))
        {
            ct.ThrowIfCancellationRequested();
            if (await UpscaleDetector.AnalyseFileAsync(pagePaths[index], ct) is { } falloff)
            {
                falloffs.Add(falloff);
            }
        }

        return UpscaleDetector.Combine(falloffs, medianWidth);
    }

    /// <summary>
    /// Measures a chapter file on disk. A .cbz/.zip samples <paramref name="sampleSize"/> pages
    /// spread evenly across the archive's own page order (<see cref="CbzReader.PageNames"/>)
    /// rather than reading every page of a large archive; <paramref name="sampleSize"/> &lt;= 0
    /// reads them all. <see cref="ChapterFileMeasurement.PageCount"/> is always the archive's full
    /// count, sampled or not. A .pdf reports its page count only; dimensions are never rendered
    /// here, that is what the reader is for. Any other extension reports an empty, unknown
    /// measurement rather than throwing. Only the first <see cref="HeaderBytes"/> of each page are
    /// read, so measuring every page of a large archive stays cheap. A caller measuring many files
    /// passes one <paramref name="headerBuffer"/> of at least <see cref="HeaderBytes"/> for all of them.
    /// </summary>
    public static ChapterFileMeasurement MeasureArchive(string path, int sampleSize, CancellationToken ct,
        byte[]? headerBuffer = null)
    {
        if (ComicFile.IsPdf(path))
        {
            if (PdfReader.TryPageCount(path, out var count))
            {
                return new ChapterFileMeasurement(count, null, null, "pdf");
            }

            // pdfium reports a locked file the same as a corrupt one. Opening it here surfaces the
            // IO error instead, so only a file that opens fine is recorded as unreadable.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
            return new ChapterFileMeasurement(0, null, null, "pdf");
        }

        if (!ArchiveExtensions.Contains(Path.GetExtension(path)))
        {
            return Unreadable;
        }

        ZipArchive archive;
        try
        {
            archive = LegacyText.OpenZip(path);
        }
        catch (InvalidDataException)
        {
            return Unreadable;
        }

        var rented = headerBuffer is { Length: >= HeaderBytes } ? null : ArrayPool<byte>.Shared.Rent(HeaderBytes);
        try
        {
            var pageNames = CbzReader.PageNames(archive);
            var tally = new Tally();
            // One buffer for every page, so a full pass over a large chapter holds 256 KB, not the chapter.
            var buffer = rented ?? headerBuffer!;
            foreach (var name in Sample(pageNames, sampleSize))
            {
                ct.ThrowIfCancellationRequested();
                int length;
                try
                {
                    using var entry = CbzReader.OpenEntry(archive, name);
                    if (entry is null) continue;
                    length = entry.ReadAtLeast(buffer.AsSpan(0, HeaderBytes), HeaderBytes, throwOnEndOfStream: false);
                }
                catch (InvalidDataException)
                {
                    // A damaged entry is a corrupt page, skipped like one that will not decode.
                    continue;
                }

                tally.Add(name, buffer, length);
            }

            return tally.Result(pageNames.Count);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            archive.Dispose();
        }
    }

    /// <summary>
    /// <see cref="UpscaleDetector"/>'s verdict on an archive whose median page width is
    /// <paramref name="medianWidth"/>. Null, without opening the file, for a copy narrower than
    /// <see cref="UpscaleDetector.MinWidth"/> or one that is not a zip (a PDF); null too when no sampled
    /// page could be read. Pages are read one at a time and dropped once analysed, and an entry over
    /// <see cref="UpscaleDetector.MaxPageBytes"/> is skipped unread. The same IO exceptions as
    /// <see cref="MeasureArchive"/> propagate.
    /// </summary>
    public static async Task<double?> UpscaleFactorOfArchiveAsync(string path, int? medianWidth, CancellationToken ct)
    {
        if (!UpscaleDetector.Judges(medianWidth) || !ArchiveExtensions.Contains(Path.GetExtension(path)))
        {
            return null;
        }

        ZipArchive archive;
        try
        {
            archive = LegacyText.OpenZip(path);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        using (archive)
        {
            var pageNames = CbzReader.PageNames(archive);
            var falloffs = new List<double>();
            using var nativeBuffer = new NativePageBuffer();
            foreach (var index in UpscaleSample(pageNames.Count))
            {
                ct.ThrowIfCancellationRequested();
                if (archive.GetEntry(pageNames[index]) is not { } entry || entry.Length > UpscaleDetector.MaxPageBytes)
                {
                    continue;
                }

                if (TryReadPageIntoNative(entry, nativeBuffer, out var length))
                {
                    if (await UpscaleDetector.AnalyseAsync(nativeBuffer.AsMemory(length), ct) is { } falloff)
                    {
                        falloffs.Add(falloff);
                    }
                }
                else
                {
                    using var bounded = CbzReader.ReadEntry(archive, pageNames[index]);
                    if (bounded is not null &&
                        await UpscaleDetector.AnalyseAsync(bounded.ToArray(), ct) is { } falloff)
                    {
                        falloffs.Add(falloff);
                    }
                }
            }

            return UpscaleDetector.Combine(falloffs, medianWidth);
        }
    }

    private static bool TryReadPageIntoNative(ZipArchiveEntry entry, NativePageBuffer buffer, out int length)
    {
        length = 0;
        if (entry.Length is <= 0 or > UpscaleDetector.MaxPageBytes)
        {
            return false;
        }

        var declared = (int)entry.Length;
        buffer.EnsureCapacity(declared);
        try
        {
            using var stream = entry.Open();
            var span = buffer.WritableSpan(declared);
            if (stream.ReadAtLeast(span, declared, throwOnEndOfStream: false) == declared &&
                stream.ReadByte() < 0)
            {
                length = declared;
                return true;
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        return false;
    }

    private sealed unsafe class NativePageBuffer : MemoryManager<byte>
    {
        private byte* _ptr;
        private int _capacity;

        public void EnsureCapacity(int required)
        {
            if (required <= _capacity)
            {
                return;
            }

            if (_ptr != null)
            {
                NativeMemory.Free(_ptr);
                _ptr = null;
                _capacity = 0;
            }

            _ptr = (byte*)NativeMemory.Alloc((nuint)required);
            _capacity = required;
        }

        public Span<byte> WritableSpan(int length) => new(_ptr, length);

        public ReadOnlyMemory<byte> AsMemory(int length) => Memory.Slice(0, length);

        public override Span<byte> GetSpan() => _ptr == null ? Span<byte>.Empty : new(_ptr, _capacity);

        public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);

        public override void Unpin() { }

        protected override void Dispose(bool disposing)
        {
            if (_ptr != null)
            {
                NativeMemory.Free(_ptr);
                _ptr = null;
                _capacity = 0;
            }
        }
    }

    /// <summary>
    /// The entry in one array of its declared length, read straight from the inflater. The declared
    /// length is untrusted, so an entry that inflates to more or less than it says is read again the
    /// bounded way (<see cref="CbzReader.ReadEntry"/>), which gives what the check always read.
    /// Null for a corrupt entry.
    /// </summary>
    internal static byte[]? ReadPage(ZipArchive archive, ZipArchiveEntry entry, string name)
    {
        if (entry.Length is > 0 and <= UpscaleDetector.MaxPageBytes)
        {
            var exact = new byte[entry.Length];
            try
            {
                using var stream = entry.Open();
                if (stream.ReadAtLeast(exact, exact.Length, throwOnEndOfStream: false) == exact.Length &&
                    stream.ReadByte() < 0)
                {
                    return exact;
                }
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        using var bounded = CbzReader.ReadEntry(archive, name);
        return bounded?.ToArray();
    }

    /// <summary>Every page name when there are fewer than <paramref name="sampleSize"/> or it is not positive.</summary>
    private static List<string> Sample(List<string> pageNames, int sampleSize) =>
        sampleSize <= 0 || pageNames.Count <= sampleSize
            ? pageNames
            : [.. SampleIndexes(pageNames.Count, sampleSize).Select(i => pageNames[i])];

    private static IEnumerable<int> SampleIndexes(int count, int sampleSize)
    {
        if (sampleSize <= 0 || count <= sampleSize)
        {
            for (var i = 0; i < count; i++) yield return i;
            yield break;
        }

        for (var i = 0; i < sampleSize; i++)
        {
            yield return (int)((long)i * count / sampleSize);
        }
    }

    /// <summary>
    /// Sniffs an AVIF file by its ISO base media "ftyp" box (size, then "ftyp", then a 4-byte
    /// brand) in the first 16 bytes.
    /// </summary>
    private static bool IsAvif(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) return false;
        if (bytes[4] != (byte)'f' || bytes[5] != (byte)'t' || bytes[6] != (byte)'y' || bytes[7] != (byte)'p')
            return false;
        var brand = Encoding.ASCII.GetString(bytes.Slice(8, 4));
        return brand is "avif" or "avis";
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The 8-byte signature, then IHDR's length and type, then width and height big-endian.</summary>
    private static bool TryPngSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 24 || !bytes.StartsWith(PngSignature) || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return false;
        width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
        return width > 0 && height > 0;
    }

    /// <summary>
    /// The canvas size from VP8X, or the frame size from a lone VP8 (lossy) or VP8L (lossless)
    /// chunk, whichever comes first after the RIFF header.
    /// </summary>
    private static bool TryWebpSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 30 || !bytes.StartsWith("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return false;
        var chunk = bytes.Slice(12, 4);
        var data = bytes[20..];
        if (chunk.SequenceEqual("VP8X"u8))
        {
            width = 1 + (data[4] | data[5] << 8 | data[6] << 16);
            height = 1 + (data[7] | data[8] << 8 | data[9] << 16);
        }
        else if (chunk.SequenceEqual("VP8L"u8) && data[0] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
            width = 1 + (int)(bits & 0x3FFF);
            height = 1 + (int)((bits >> 14) & 0x3FFF);
        }
        else if (chunk.SequenceEqual("VP8 "u8) && data[3] == 0x9D && data[4] == 0x01 && data[5] == 0x2A)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF;
        }

        return width > 0 && height > 0;
    }

    public static string? FormatName(ImageFormat? format) => format switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Png => "png",
        ImageFormat.Webp => "webp",
        ImageFormat.Gif => "gif",
        ImageFormat.Avif => "avif",
        ImageFormat.Bmp => "bmp",
        ImageFormat.Jxl => "jxl",
        _ => null
    };

    private static string FormatFromExtension(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "jpg",
        ".png" => "png",
        ".webp" => "webp",
        ".gif" => "gif",
        ".avif" => "avif",
        ".jxl" => "jxl",
        ".pdf" => "pdf",
        _ => "unknown"
    };

    private static string ResolveFormat(List<string> formats)
    {
        if (formats.Count == 0) return "unknown";
        var distinct = formats.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count == 1 ? distinct[0] : "mixed";
    }

    public static int? Median(List<int> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
