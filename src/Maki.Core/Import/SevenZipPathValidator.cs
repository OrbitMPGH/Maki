using System.Text;
using ArchiveEntry = Maki.Core.Import.SevenZipExtractor.ArchiveEntry;

namespace Maki.Core.Import;

/// <summary>
/// Decides whether archive entry names are safe to hand to native 7-Zip and to write under a staging
/// directory, and checks extracted files did not escape it or turn into links.
/// </summary>
internal static class SevenZipPathValidator
{
    internal const char Backslash = (char)92;

    private const int MaxWindowsPathLength = 240;
    private const int MaxSegmentUtf8Bytes = 255;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Rejects native filesystem extraction if ANY entry in the archive (even a directory or
    /// non-image file) is a symlink/hardlink/special file or uses path traversal. Those archives
    /// fall back to SharpCompress, which streams bytes in memory and never creates files on disk.
    /// </summary>
    internal static bool AreAllArchiveEntriesSafeForNativeExtract(IReadOnlyList<ArchiveEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsLinkOrSpecial)
            {
                return false;
            }

            if (entry.NormalizedPath.Length == 0)
            {
                continue;
            }

            if (!IsRelativePathSafe(entry.NormalizedPath))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsRelativePathSafe(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        if (normalizedPath.IndexOf('\0') >= 0)
        {
            return false;
        }

        if (normalizedPath[0] == '/' || normalizedPath[0] == Backslash)
        {
            return false;
        }

        if (normalizedPath.Length >= 2 && normalizedPath[1] == ':')
        {
            return false;
        }

        var segments = normalizedPath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates that every selected entry can round-trip through 7-Zip's listfile parser and the
    /// host filesystem under <paramref name="stagingDir"/> without trimming, mangling, or collisions.
    /// </summary>
    internal static bool TryValidateSelectedPaths(
        IReadOnlyList<ArchiveEntry> selected,
        string stagingDir,
        out string[] relativeOsPaths,
        bool? isWindowsOverride = null,
        bool? isCaseInsensitiveOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var caseInsensitive = isCaseInsensitiveOverride ?? (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

        relativeOsPaths = new string[selected.Count];
        var seen = new HashSet<string>(caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var stagingFull = EnsureTrailingSeparator(Path.GetFullPath(stagingDir));

        for (var i = 0; i < selected.Count; i++)
        {
            var entry = selected[i];
            var raw = entry.RawPath;
            var normalized = entry.NormalizedPath;

            if (!IsRelativePathSafe(normalized))
            {
                return false;
            }

            // 7-Zip's listfile parser trims leading/trailing whitespace and interprets double quotes.
            if (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]) || raw.Contains('"'))
            {
                return false;
            }

            // Control characters (including \r, \n, DEL) and Unicode replacement chars cannot safely
            // round-trip through 7-Zip's technical listing and line-delimited listfile.
            foreach (var ch in raw)
            {
                if (ch < 0x20 || ch == 0x7F || ch == '�')
                {
                    return false;
                }
            }

            var segments = normalized.Split('/');
            foreach (var segment in segments)
            {
                if (Encoding.UTF8.GetByteCount(segment) > MaxSegmentUtf8Bytes)
                {
                    return false;
                }

                if (isWindows && !IsSafeWindowsSegment(segment))
                {
                    return false;
                }
            }

            var relOs = string.Join(Path.DirectorySeparatorChar, segments);
            if (!seen.Add(relOs))
            {
                return false;
            }

            var combined = Path.GetFullPath(Path.Combine(stagingDir, relOs));
            if (isWindows && combined.Length >= MaxWindowsPathLength)
            {
                return false;
            }

            var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!combined.StartsWith(stagingFull, comparison))
            {
                return false;
            }

            relativeOsPaths[i] = relOs;
        }

        return true;
    }

    private static bool IsSafeWindowsSegment(string segment)
    {
        if (segment.Length == 0 || segment[^1] is '.' or ' ')
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/' || ch < 0x20)
            {
                return false;
            }
        }

        var dot = segment.IndexOf('.');
        var stem = dot >= 0 ? segment[..dot] : segment;
        return !WindowsReservedNames.Contains(stem);
    }

    internal static string ResolveSafeExtractedFile(string stagingDir, string stagingRootWithSep, string relativeOsPath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(stagingDir, relativeOsPath));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(stagingRootWithSep, comparison))
        {
            throw new InvalidDataException("Extracted path escaped staging directory");
        }

        var current = stagingDir;
        var parts = relativeOsPath.Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var isLast = i == parts.Length - 1;
            FileSystemInfo info = isLast ? new FileInfo(current) : new DirectoryInfo(current);
            if (info.Exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null))
            {
                throw new InvalidDataException("Refusing to read symlink created during archive extraction");
            }
        }

        return fullPath;
    }

    internal static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
