using System.IO.Compression;
using Maki.Core.Download;
using Maki.Core.Images;

namespace Maki.Core.Reading;

/// <summary>
/// The size each page of an archive is laid out at, from the first bytes of each entry, so the reader
/// can hold every page's box before its image arrives. Nothing is decoded and libvips is never loaded.
/// </summary>
public static class PageSizeReader
{
    /// <summary>What is read of a page first: every format's size sits here unless a JPEG carries large metadata ahead of its frame.</summary>
    public const int FirstBytes = 16 * 1024;

    /// <summary>How far a JPEG's frame header is followed past large EXIF, ICC or Photoshop blocks before the page is left unsized.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>
    /// The upright size of one entry of an archive the caller holds, or null when it is missing, corrupt or
    /// its size is not in its first <see cref="MaxBytes"/>. <paramref name="buffer"/> must hold
    /// <see cref="MaxBytes"/>; one buffer serves every page.
    /// </summary>
    public static (int Width, int Height)? Read(ZipArchive archive, string entryName, byte[] buffer)
    {
        try
        {
            using var stream = CbzReader.OpenEntry(archive, entryName);
            return stream is null ? null : Read(stream, buffer);
        }
        catch (InvalidDataException)
        {
            return null;
        }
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

    /// <summary>
    /// Only formats whose dimensions can sit past <see cref="FirstBytes"/> (a JPEG with large metadata ahead
    /// of its SOF, an AVIF with a large <c>meta</c> box, or a container JPEG XL) can succeed on a second read.
    /// WebP with trailing EXIF, PNG, GIF, BMP and non-images would only waste I/O reading to <see cref="MaxBytes"/>.
    /// </summary>
    private static bool MayNeedMoreBytes(ReadOnlySpan<byte> prefix) =>
        (prefix.Length >= 2 && prefix[0] == 0xFF && prefix[1] == 0xD8) ||
        ImageValidator.SniffMediaType(prefix) == "image/avif" ||
        JpegXl.HasSignature(prefix);
}
