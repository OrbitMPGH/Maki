using ArchiveEntry = Maki.Core.Import.SevenZipExtractor.ArchiveEntry;

namespace Maki.Core.Import;

// Validates archive entry names before native 7-Zip extraction and verifies staged files stay inside stagingDir.
internal static class SevenZipPathValidator
{
    internal const char Backslash = '\\';
    private const int MaxWindowsPathLength = 240;
    private const int MaxSegmentUtf8Bytes = 255;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool IsCaseInsensitiveOs => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    // Reject native extraction if ANY entry is a link/special file or uses traversal; fall back to SharpCompress.
    internal static bool AreAllArchiveEntriesSafeForNativeExtract(IReadOnlyList<ArchiveEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsLinkOrSpecial) return false;
            if (entry.NormalizedPath.Length > 0 && !IsRelativePathSafe(entry.NormalizedPath)) return false;
        }

        return true;
    }

    internal static bool IsRelativePathSafe(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath) || normalizedPath.IndexOf('\0') >= 0 ||
            normalizedPath[0] is '/' or Backslash || (normalizedPath.Length >= 2 && normalizedPath[1] == ':'))
            return false;

        foreach (var segment in normalizedPath.Split('/'))
            if (segment.Length == 0 || segment is "." or "..") return false;

        return true;
    }

    // Ensures every selected entry round-trips cleanly through 7-Zip's listfile parser and host filesystem.
    internal static bool TryValidateSelectedPaths(
        IReadOnlyList<ArchiveEntry> selected,
        string stagingDir,
        out string[] relativeOsPaths,
        bool? isWindowsOverride = null,
        bool? isCaseInsensitiveOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var caseInsensitive = isCaseInsensitiveOverride ?? IsCaseInsensitiveOs;
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        relativeOsPaths = new string[selected.Count];
        var seen = new HashSet<string>(caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var stagingFull = EnsureTrailingSeparator(Path.GetFullPath(stagingDir));

        for (var i = 0; i < selected.Count; i++)
        {
            var entry = selected[i];
            var raw = entry.RawPath;
            var normalized = entry.NormalizedPath;

            if (!IsRelativePathSafe(normalized)) return false;

            // 7-Zip's listfile parser trims edge whitespace and interprets double quotes.
            if (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]) || raw.Contains('"')) return false;

            foreach (var ch in raw)
                if (ch < 0x20 || ch == 0x7F || ch == '\uFFFD') return false;

            var segments = normalized.Split('/');
            foreach (var segment in segments)
                if (Encoding.UTF8.GetByteCount(segment) > MaxSegmentUtf8Bytes || (isWindows && !IsSafeWindowsSegment(segment)))
                    return false;

            var relOs = string.Join(Path.DirectorySeparatorChar, segments);
            if (!seen.Add(relOs)) return false;

            var combined = Path.GetFullPath(Path.Combine(stagingDir, relOs));
            if ((isWindows && combined.Length >= MaxWindowsPathLength) || !combined.StartsWith(stagingFull, comparison))
                return false;

            relativeOsPaths[i] = relOs;
        }

        return true;
    }

    private static bool IsSafeWindowsSegment(string segment)
    {
        if (segment.Length == 0 || segment[^1] is '.' or ' ') return false;

        foreach (var ch in segment)
            if (ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/' || ch < 0x20) return false;

        var dot = segment.IndexOf('.');
        return !WindowsReservedNames.Contains(dot >= 0 ? segment[..dot] : segment);
    }

    internal static string ResolveSafeExtractedFile(string stagingDir, string stagingRootWithSep, string relativeOsPath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(stagingDir, relativeOsPath));
        var comparison = IsCaseInsensitiveOs ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(stagingRootWithSep, comparison))
            throw new InvalidDataException("Extracted path escaped staging directory");

        var current = stagingDir;
        var parts = relativeOsPath.Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo info = i == parts.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
            if (info.Exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null))
                throw new InvalidDataException("Refusing to read symlink created during archive extraction");
        }

        return fullPath;
    }

    internal static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
