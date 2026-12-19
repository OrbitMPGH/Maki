namespace Maki.Core.Reading;

/// <summary>Reads display pages from a CBZ archive or renders PDF pages on demand; single source of page ordering.</summary>
public static class CbzReader
{
    public const long MaxEntryBytes = 64 * 1024 * 1024;

    public static readonly IReadOnlySet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".bmp", ".jxl" };

    public static bool IsImage(string entryName) =>
        ImageExtensions.Contains(Path.GetExtension(entryName)) && !IsMacMetadata(entryName);

    // Finder __MACOSX/ entries and AppleDouble/dot files are stubs, not image pages.
    public static bool IsMacMetadata(string entryName)
    {
        var segments = entryName.Split('/', '\\');
        return segments[^1].StartsWith('.') ||
               segments.Any(s => s.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase));
    }

    public static List<PageEntry> PageEntries(ZipArchive archive) =>
        archive.Entries
            .Where(e => IsImage(e.FullName))
            .Select(e => new PageEntry(e.FullName, e.Crc32, e.Length))
            .OrderBy(e => e.Name, NaturalFileNameComparer.Instance)
            .ToList();

    public static List<string> PageNames(ZipArchive archive) =>
        archive.Entries
            .Where(e => IsImage(e.FullName))
            .Select(e => e.FullName)
            .OrderBy(n => n, NaturalFileNameComparer.Instance)
            .ToList();

    public static List<string> PageNames(string cbzPath)
    {
        if (ComicFile.IsPdf(cbzPath))
        {
            var count = PdfReader.PageCount(cbzPath);
            return Enumerable.Range(0, count).Select(i => PdfReader.PageName(i, count)).ToList();
        }

        try
        {
            using var archive = ZipFile.OpenRead(cbzPath);
            return PageNames(archive);
        }
        catch { return []; }
    }

    public static Stream? OpenPage(string cbzPath, string entryName)
    {
        if (ComicFile.IsPdf(cbzPath))
        {
            if (!PdfReader.TryParsePageIndex(entryName, out var index)) return null;
            try { return PdfReader.RenderPage(cbzPath, index); }
            catch { return null; }
        }

        // ZipArchive is not thread-safe; hot reader paths use ReaderArchiveCache instead.
        ZipArchive archive;
        try { archive = ZipFile.OpenRead(cbzPath); }
        catch (InvalidDataException) { return null; }

        try
        {
            if (OpenEntry(archive, entryName) is { } stream) return new OwningStream(stream, archive);
            archive.Dispose();
            return null;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public static Stream? OpenEntry(ZipArchive archive, string entryName)
    {
        if (archive.GetEntry(entryName) is not { } entry) return null;
        try { return entry.Open(); }
        catch (InvalidDataException) { return null; }
    }

    public static MemoryStream? ReadEntry(ZipArchive archive, string entryName)
    {
        if (archive.GetEntry(entryName) is not { } entry || entry.Length > MaxEntryBytes) return null;
        var copy = PooledStreams.Get("page", entry.Length is > 0 and < MaxEntryBytes ? entry.Length : 0);
        try
        {
            using var source = entry.Open();
            // Bound actual decompressed bytes independently of untrusted declared length.
            if (CopyBounded(source, copy, MaxEntryBytes))
            {
                copy.Position = 0;
                return copy;
            }
        }
        catch (InvalidDataException) { }
        catch { copy.Dispose(); throw; }

        copy.Dispose();
        return null;
    }

    internal static bool CopyBounded(Stream source, Stream destination, long maxBytes)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes) return false;
                destination.Write(buffer, 0, read);
            }

            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static async Task<Stream?> OpenPageAsync(string cbzPath, string entryName, CancellationToken ct = default)
    {
        if (!ComicFile.IsPdf(cbzPath)) return OpenPage(cbzPath, entryName);
        if (!PdfReader.TryParsePageIndex(entryName, out var index)) return null;
        try { return await PdfReader.RenderPageAsync(cbzPath, index, PdfReader.MaxEdge, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public static string ContentType(string entryName) => Path.GetExtension(entryName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        ".jxl" => "image/jxl",
        _ => "image/jpeg"
    };

    private sealed class OwningStream(Stream inner, IDisposable owned) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); owned.Dispose(); }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            owned.Dispose();
            await base.DisposeAsync();
        }
    }
}

public readonly record struct PageEntry(string Name, uint Crc, long Length);
