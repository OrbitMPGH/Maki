using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// A model file's SHA-256, so a stored probe or calibration only holds for the file it ran. Computed once per path,
/// length and last write time; a replaced file gets a new one.
/// </summary>
internal static class ModelFingerprint
{
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, string Hash)> Known = new();

    /// <summary>The file's fingerprint, or null when it is not there or cannot be read.</summary>
    public static string? Of(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                return null;
            }

            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (Known.TryGetValue(path, out var known) && known.Length == length && known.Written == written)
            {
                return known.Hash;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            Known[path] = (length, written, hash);
            return hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
