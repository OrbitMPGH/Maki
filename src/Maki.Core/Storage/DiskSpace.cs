using System.Runtime.Versioning;

namespace Maki.Core.Storage;

public static class DiskSpace
{
    private static readonly char[] Separators = ['/', '\\'];

    public static long? AvailableFor(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                // GetDiskFreeSpaceEx accepts any directory, handling UNC shares and mounted volumes.
                if (WindowsAvailableFor(full) is { } free) return free;
                if (IsUnc(full)) return null;
                return Path.GetPathRoot(full) is { } root ? new DriveInfo(root).AvailableFreeSpace : null;
            }

            // GetPathRoot is "/" on Unix, which under Docker is the overlay fs rather than bind mounts.
            var mount = LongestMount(full, DriveInfo.GetDrives().Select(d => d.Name), StringComparison.Ordinal);
            return mount is null ? null : new DriveInfo(mount).AvailableFreeSpace;
        }
        catch (Exception) { return null; }
    }

    public static string? LongestMount(string fullPath, IEnumerable<string> mounts, StringComparison comparison) =>
        mounts
            .Where(mount => Contains(mount, fullPath, comparison))
            .OrderByDescending(mount => mount.TrimEnd(Separators).Length)
            .FirstOrDefault();

    private static bool Contains(string mount, string fullPath, StringComparison comparison)
    {
        var trimmed = mount.TrimEnd(Separators);
        if (trimmed.Length == 0) return fullPath.StartsWith(mount, comparison);
        return fullPath.StartsWith(trimmed, comparison)
            && (fullPath.Length == trimmed.Length || Separators.Contains(fullPath[trimmed.Length]));
    }

    private static bool IsUnc(string fullPath)
    {
        try { return new Uri(fullPath).IsUnc; }
        catch (UriFormatException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static long? WindowsAvailableFor(string fullPath) =>
        GetDiskFreeSpaceEx(fullPath, out var freeForUser, out _, out _) && freeForUser <= long.MaxValue
            ? (long)freeForUser
            : null;

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}
