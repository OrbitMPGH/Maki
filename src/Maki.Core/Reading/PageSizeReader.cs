using System.IO.Compression;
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
            if (stream is null) return null;
            var length = stream.ReadAtLeast(buffer.AsSpan(0, FirstBytes), FirstBytes, throwOnEndOfStream: false);
            if (ImageCodec.TryUprightSize(buffer.AsSpan(0, length)) is { } size) return size;
            if (length < FirstBytes) return null;
            length += stream.ReadAtLeast(buffer.AsSpan(length, MaxBytes - length), MaxBytes - length, throwOnEndOfStream: false);
            return ImageCodec.TryUprightSize(buffer.AsSpan(0, length));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
