namespace Maki.Core.Import;

// Reads the container from leading bytes because ".cbz" on a 7z or RAR is common in releases.
public static class ArchiveSignature
{
    public enum Container { Unknown, Zip, Other }

    public enum Format { Unknown, Zip, SevenZip, Rar, Tar }

    private static ReadOnlySpan<byte> ZipLocalHeader => [0x50, 0x4B, 0x03, 0x04];
    private static ReadOnlySpan<byte> ZipEmpty => [0x50, 0x4B, 0x05, 0x06];
    private static ReadOnlySpan<byte> ZipSpanned => [0x50, 0x4B, 0x07, 0x08];
    private static ReadOnlySpan<byte> SevenZip => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static ReadOnlySpan<byte> Rar => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07];
    private static ReadOnlySpan<byte> Ustar => [0x75, 0x73, 0x74, 0x61, 0x72];
    private const int UstarOffset = 257;

    public static Container Sniff(string path) => ToContainer(Detect(path));

    public static Container Sniff(ReadOnlySpan<byte> head) => ToContainer(Detect(head));

    public static Format Detect(string path)
    {
        Span<byte> head = stackalloc byte[UstarOffset + 5];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Detect(head[..stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Format.Unknown;
        }
    }

    public static Format Detect(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(ZipLocalHeader) || head.StartsWith(ZipEmpty) || head.StartsWith(ZipSpanned)) return Format.Zip;
        if (head.StartsWith(SevenZip)) return Format.SevenZip;
        if (head.StartsWith(Rar)) return Format.Rar;
        if (head.Length >= UstarOffset + Ustar.Length && head[UstarOffset..].StartsWith(Ustar)) return Format.Tar;
        return Format.Unknown;
    }

    public static string? ComicExtension(Format format) => format switch
    {
        Format.SevenZip => ".cb7",
        Format.Rar => ".cbr",
        Format.Tar => ".cbt",
        _ => null
    };

    private static Container ToContainer(Format format) => format switch
    {
        Format.Zip => Container.Zip,
        Format.Unknown => Container.Unknown,
        _ => Container.Other
    };
}
