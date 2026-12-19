using Maki.Core.Download;
using Maki.Core.Images;

namespace Maki.Core.Reading;

/// <summary>Reads upright page dimensions from entry header bytes without decoding images or loading libvips.</summary>
public static class PageSizeReader
{
    public const int FirstBytes = 16 * 1024;
    public const int MaxBytes = 256 * 1024;

    public static (int Width, int Height)? Read(ZipArchive archive, string entryName, byte[] buffer)
    {
        try
        {
            using var stream = CbzReader.OpenEntry(archive, entryName);
            return stream is null ? null : Read(stream, buffer);
        }
        catch (InvalidDataException) { return null; }
    }

    internal static (int Width, int Height)? Read(Stream stream, byte[] buffer)
    {
        var length = stream.ReadAtLeast(buffer.AsSpan(0, FirstBytes), FirstBytes, throwOnEndOfStream: false);
        var prefix = buffer.AsSpan(0, length);
        if (ImageCodec.TryUprightSize(prefix) is { } size) return size;
        if (length < FirstBytes || !MayNeedMoreBytes(prefix)) return null;
        length += stream.ReadAtLeast(buffer.AsSpan(length, MaxBytes - length), MaxBytes - length, throwOnEndOfStream: false);
        return ImageCodec.TryUprightSize(buffer.AsSpan(0, length));
    }

    // Only JPEG (large EXIF/ICC), AVIF (large meta box), and container JXL can place dimensions past FirstBytes.
    private static bool MayNeedMoreBytes(ReadOnlySpan<byte> prefix) =>
        (prefix.Length >= 2 && prefix[0] == 0xFF && prefix[1] == 0xD8) ||
        ImageValidator.SniffMediaType(prefix) == "image/avif" ||
        JpegXl.HasSignature(prefix);
}
