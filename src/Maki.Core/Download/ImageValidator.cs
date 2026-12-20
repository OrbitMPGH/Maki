namespace Maki.Core.Download;

public static class ImageValidator {
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];
    private static readonly byte[] Gif = "GIF8"u8.ToArray();
    private static readonly byte[] Riff = "RIFF"u8.ToArray(); // WebP container
    private const int MinTrustedLength = 128;
    public static async Task<bool> IsValidImageAsync(string filePath, CancellationToken ct = default) =>
        (await ValidateImageAsync(filePath, ct)).IsValid;
    public static async Task<(bool IsValid, ImageHeader? Header)> ValidateImageAsync(string filePath, CancellationToken ct = default) {
        try {
            var header = new byte[12];
            long length;
            // One open gives the magic bytes and the length; a missing file throws and reads as invalid.
            await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.None)) {
                length = stream.Length;
                if (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) < 4) return (false, null);
            }
            if (!HasKnownMagic(header)) {
                // AVIF/HEIF have an ftyp box at offset 4. The length test comes first: without it a
                // 5-byte file would be read against the zero-filled tail of the header buffer.
                if (length < MinTrustedLength || !(header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p'))
                    return (false, null);
                return (true, null); // Not every AVIF the browser renders decodes here; trust the container magic.
            }
            ct.ThrowIfCancellationRequested();
            var size = ImageCodec.IdentifyFile(filePath);
            return size.Width > 0 && size.Height > 0 ? (true, size) : (false, null);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { return (false, null); }
    }

    public const int ValidationParallelism = 4;
    public static async Task<(bool IsValid, ImageHeader? Header)[]> ValidateImagesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default) {
        var results = new (bool IsValid, ImageHeader? Header)[filePaths.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, filePaths.Count),
            new ParallelOptions { MaxDegreeOfParallelism = ValidationParallelism, CancellationToken = ct },
            async (index, token) => results[index] = await ValidateImageAsync(filePaths[index], token));
        return results;
    }

    public static string? SniffMediaType(ReadOnlySpan<byte> header) {
        if (header.StartsWith(Jpeg)) return "image/jpeg";
        if (header.StartsWith(Png)) return "image/png";
        if (header.StartsWith(Gif)) return "image/gif";
        if (header.Length < 12) return null;
        if (header.StartsWith(Riff) && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (header.Slice(4, 4).SequenceEqual("ftyp"u8)) {
            var brand = header.Slice(8, 4);
            if (IsAvifBrand(brand)) return "image/avif";
            if ((brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8)) && ListsAvifBrand(header)) return "image/avif";
        }
        return null;
    }

    private static bool IsAvifBrand(ReadOnlySpan<byte> brand) => brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8);
    private static bool ListsAvifBrand(ReadOnlySpan<byte> header) {
        var boxSize = (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header), int.MaxValue);
        var end = Math.Min(boxSize, header.Length);
        for (var offset = 16; offset + 4 <= end; offset += 4)
            if (IsAvifBrand(header.Slice(offset, 4))) return true;
        return false;
    }

    private static bool HasKnownMagic(byte[] header) =>
        header.AsSpan().StartsWith(Jpeg) || header.AsSpan().StartsWith(Png) || header.AsSpan().StartsWith(Gif) ||
        header.AsSpan().StartsWith(Riff);
}
