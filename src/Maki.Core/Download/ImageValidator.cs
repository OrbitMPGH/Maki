using Maki.Core.Images;

namespace Maki.Core.Download;

public static class ImageValidator
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];
    private static readonly byte[] Gif = "GIF8"u8.ToArray();
    private static readonly byte[] Riff = "RIFF"u8.ToArray(); // WebP container
    private static readonly byte[] Bmp = "BM"u8.ToArray();

    /// <summary>
    /// Floor for the AVIF/HEIF branch only, which trusts the container magic without decoding and so
    /// has nothing else to catch a truncated file with. Every other format is judged by whether
    /// libvips can actually read a header out of it, never by byte count: some sources pad a
    /// chapter with separator pages that are genuinely a few dozen bytes, and failing the whole
    /// download over an image that decodes fine is the wrong answer.
    /// </summary>
    private const int MinTrustedLength = 128;

    /// <summary>Cheap validity check: known magic bytes plus a decodable image header.</summary>
    public static async Task<bool> IsValidImageAsync(string filePath, CancellationToken ct = default) =>
        (await ValidateImageAsync(filePath, ct)).IsValid;

    /// <summary>
    /// Validates the file as <see cref="IsValidImageAsync"/> and returns the parsed header when one
    /// was read (null for AVIF, which trusts container magic without decoding), so callers can reuse
    /// width and height without opening the file a second time.
    /// </summary>
    public static async Task<(bool IsValid, ImageHeader? Header)> ValidateImageAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            var header = new byte[12];
            long length;
            // One open gives the magic bytes and the length; a missing file throws and reads as invalid.
            await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             bufferSize: 1, FileOptions.None))
            {
                length = stream.Length;
                if (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) < 4)
                {
                    return (false, null);
                }
            }

            // Without libjxl the header cannot be read, and a page that cannot be drawn here still can elsewhere.
            if (JpegXl.HasSignature(header) && !JpegXl.IsAvailable)
            {
                return (length >= MinTrustedLength, null);
            }

            if (!HasKnownMagic(header))
            {
                // AVIF/HEIF have an ftyp box at offset 4. The length test comes first: without it a
                // 5-byte file would be read against the zero-filled tail of the header buffer.
                if (length < MinTrustedLength ||
                    !(header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p'))
                {
                    return (false, null);
                }

                return (true, null); // Not every AVIF the browser renders decodes here; trust the container magic.
            }

            ct.ThrowIfCancellationRequested();
            var size = ImageCodec.IdentifyFile(filePath);
            return size.Width > 0 && size.Height > 0 ? (true, size) : (false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>Pages validated at once by <see cref="ValidateImagesAsync"/>. Header reads only, so memory stays flat.</summary>
    public const int ValidationParallelism = 4;

    /// <summary>
    /// <see cref="ValidateImageAsync"/> over every file, <see cref="ValidationParallelism"/> at a time,
    /// with the results in the order of <paramref name="filePaths"/>.
    /// </summary>
    public static async Task<(bool IsValid, ImageHeader? Header)[]> ValidateImagesAsync(
        IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        var results = new (bool IsValid, ImageHeader? Header)[filePaths.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, filePaths.Count),
            new ParallelOptions { MaxDegreeOfParallelism = ValidationParallelism, CancellationToken = ct },
            async (index, token) => results[index] = await ValidateImageAsync(filePaths[index], token));
        return results;
    }

    /// <summary>
    /// The media type an image header announces, or null when the bytes are not one of the raster
    /// formats Maki serves. Judges the bytes only, never a declared Content-Type: the cover proxy
    /// serves its result from Maki's own origin, so an upstream answering HTML or SVG under an image
    /// label would otherwise render there as same-origin content.
    /// </summary>
    public static string? SniffMediaType(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(Jpeg)) return "image/jpeg";
        if (header.StartsWith(Png)) return "image/png";
        if (header.StartsWith(Gif)) return "image/gif";
        if (header.Length < 12) return null;
        if (header.StartsWith(Riff) && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = header.Slice(8, 4);
            if (IsAvifBrand(brand)) return "image/avif";
            if ((brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8)) && ListsAvifBrand(header)) return "image/avif";
        }

        return null;
    }

    /// <summary>
    /// The extension a page's own bytes call for, or null when they name none. A site that serves WebP under a
    /// ".jpg" address would otherwise leave pages that reading apps are told are JPEG.
    /// </summary>
    public static string? ExtensionOf(string path)
    {
        Span<byte> header = stackalloc byte[64];
        using (var stream = File.OpenRead(path))
        {
            header = header[..stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)];
        }

        return SniffMediaType(header) switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/avif" => ".avif",
            _ => JpegXl.HasSignature(header) ? ".jxl" : header.StartsWith(Bmp) ? ".bmp" : null,
        };
    }

    private static bool IsAvifBrand(ReadOnlySpan<byte> brand) => brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8);

    /// <summary>
    /// Whether the ftyp box names avif or avis among its compatible brands, which follow the major
    /// brand and minor version. Encoders that pick the generic HEIF brand (mif1/msf1) as major put
    /// avif there instead; a plain HEIC carries heic and stays out.
    /// </summary>
    private static bool ListsAvifBrand(ReadOnlySpan<byte> header)
    {
        var boxSize = (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header), int.MaxValue);
        var end = Math.Min(boxSize, header.Length);
        for (var offset = 16; offset + 4 <= end; offset += 4)
        {
            if (IsAvifBrand(header.Slice(offset, 4))) return true;
        }

        return false;
    }

    private static bool HasKnownMagic(byte[] header) =>
        header.AsSpan().StartsWith(Jpeg) ||
        header.AsSpan().StartsWith(Png) ||
        header.AsSpan().StartsWith(Gif) ||
        header.AsSpan().StartsWith(Riff) ||
        header.AsSpan().StartsWith(Bmp) ||
        JpegXl.HasSignature(header);
}
