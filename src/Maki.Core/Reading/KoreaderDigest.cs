namespace Maki.Core.Reading;

/// <summary>Computes document digests matching KOReader's progress sync plugin.</summary>
public static class KoreaderDigest
{
    private const int Step = 1024;
    private const int SampleSize = 1024;

    // Matches KOReader util.partialMD5: 1 KiB windows at offsets 0, 1 KiB, 4 KiB, 16 KiB, ... up to 1 GiB.
    public static string PartialMd5(Stream stream)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        Span<byte> buffer = stackalloc byte[SampleSize];
        var length = stream.Length;
        for (var i = -1; i <= 10; i++)
        {
            long offset = i < 0 ? 0 : (long)Step << (2 * i);
            if (offset >= length) break;
            stream.Seek(offset, SeekOrigin.Begin);
            var read = stream.ReadAtLeast(buffer, SampleSize, throwOnEndOfStream: false);
            md5.AppendData(buffer[..read]);
        }

        return Convert.ToHexStringLower(md5.GetHashAndReset());
    }

    public static string PartialMd5(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.RandomAccess);
        return PartialMd5(stream);
    }

    public static string FileName(string fileName) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(fileName)));

    // Includes FAT/Android-sanitized variant matching KOReader's util.replaceAllInvalidChars.
    public static IReadOnlyList<string> FileNameVariants(IEnumerable<string> names)
    {
        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            variants.Add(name);
            var extension = Path.GetExtension(name);
            var stem = name[..^extension.Length];
            var safeStem = string.Concat(stem.Select(c => "\\/:*?\"<>|".Contains(c) ? '_' : c)).TrimEnd('.', ' ', '\t');
            variants.Add(safeStem + extension);
        }

        return [.. variants];
    }
}
