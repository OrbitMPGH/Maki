namespace Maki.Core.Paths;

public static class LibraryPaths
{
    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer FolderComparer { get; } = StringComparer.OrdinalIgnoreCase;

    public static string? Resolve(string rootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(relativePath))
            return null;
        if (Path.DirectorySeparatorChar != '\\')
            relativePath = relativePath.Replace('\\', '/');

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            var full = Path.GetFullPath(Path.Combine(root, relativePath));
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            // Windows collapses names like "..." to the root itself, so reject equal-to-root.
            return full.StartsWith(prefix, PathComparison)
                && !string.Equals(Path.TrimEndingDirectorySeparator(full), root, PathComparison)
                ? full
                : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    public static string? ResolveNoLinks(string rootPath, string relativePath) =>
        Resolve(rootPath, relativePath) is { } path && !TraversesLink(rootPath, path) ? path : null;

    public static string? ResolveForDelete(string rootPath, string relativePath) =>
        Resolve(rootPath, relativePath) is { } path
        && (Path.GetDirectoryName(path) is not { } parent || !TraversesLink(rootPath, parent))
            ? path
            : null;

    public static bool ContainsLink(string directory)
    {
        Stack<string> pending = new([directory]);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (IsLink(entry)) return true;
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
        return false;
    }

    public static bool TraversesLink(string rootPath, string fullPath, bool includeRoot = false)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        for (var current = Path.GetFullPath(fullPath); current is not null; current = Path.GetDirectoryName(current))
        {
            var atRoot = string.Equals(Path.TrimEndingDirectorySeparator(current), root, PathComparison);
            if ((!atRoot || includeRoot) && IsLink(current)) return true;
            if (atRoot) break;
        }
        return false;
    }

    public static IEnumerable<string> EnumerateFilesNoLinks(string directory, Func<string, bool>? enterDirectory = null)
    {
        Stack<string> pending = new([directory]);
        while (pending.TryPop(out var current))
        {
            foreach (var file in Directory.EnumerateFiles(current))
                if (!IsLink(file)) yield return file;
            foreach (var child in Directory.EnumerateDirectories(current))
                if (!IsLink(child) && (enterDirectory?.Invoke(child) ?? true)) pending.Push(child);
        }
    }

    public static IEnumerable<string> EnumerateDirectoriesNoLinks(string directory)
    {
        Stack<string> pending = new([directory]);
        while (pending.TryPop(out var current))
        {
            foreach (var child in Directory.EnumerateDirectories(current))
            {
                if (!IsLink(child))
                {
                    yield return child;
                    pending.Push(child);
                }
            }
        }
    }

    public static bool IsLink(string path)
    {
        try
        {
            return (File.Exists(path) || Directory.Exists(path))
                && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static string ComparisonKey(string relativePath) => relativePath.Replace('\\', '/').TrimStart('/');

    public static bool IsSameDirectory(string a, string b) =>
        IsSameEntry(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            isDirectory: true);

    public static bool IsSameFile(string a, string b) =>
        IsSameEntry(Path.GetFullPath(a), Path.GetFullPath(b), isDirectory: false);

    private static bool IsSameEntry(string fullA, string fullB, bool isDirectory)
    {
        if (string.Equals(fullA, fullB, StringComparison.Ordinal))
            return true;
        if (!string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase)
            || !(isDirectory ? Directory.Exists(fullA) && Directory.Exists(fullB) : File.Exists(fullA) && File.Exists(fullB)))
            return false;

        var parent = Path.GetDirectoryName(fullB);
        if (parent is null)
            return isDirectory;
        if (!IsSameDirectory(Path.GetDirectoryName(fullA)!, parent))
            return false;

        var (nameA, nameB) = (Path.GetFileName(fullA), Path.GetFileName(fullB));
        if (string.Equals(nameA, nameB, StringComparison.Ordinal))
            return true;

        var listed = (isDirectory ? Directory.EnumerateDirectories(parent) : Directory.EnumerateFiles(parent))
            .Select(Path.GetFileName)
            .ToList();
        return !(listed.Contains(nameA, StringComparer.Ordinal) && listed.Contains(nameB, StringComparer.Ordinal));
    }

    public static bool RootListable(string rootPath)
    {
        try { return Directory.Exists(rootPath) && Directory.EnumerateFileSystemEntries(rootPath).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string? TopFolder(string relativePath)
    {
        var sep = relativePath.IndexOfAny(['/', '\\']);
        if (sep <= 0) return null;
        var segment = relativePath[..sep];
        return segment is "." or ".." ? null : segment;
    }
}
