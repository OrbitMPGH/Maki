namespace Maki.Core.Storage;

public static class DiskSpace {
    static readonly char[] Separators = ['/', '\\'];
    public static long? AvailableFor(string? path) {
        if (Blank(path)) return null;
        try {
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) {

                if (WindowsAvailableFor(full) is { } free) return free;
                if (IsUnc(full)) return null;
                return Path.GetPathRoot(full) is { } root ? new DriveInfo(root).AvailableFreeSpace : null;
            }

            var mount = LongestMount(full, DriveInfo.GetDrives().Select(d => d.Name), Ordinal);
            return mount is null ? null : new DriveInfo(mount).AvailableFreeSpace;
        } catch (Exception) { return null; }
    }

    public static string? LongestMount(string fullPath, IEnumerable<string> mounts, StringComparison comparison) =>
        mounts.Where(mount => Contains(mount, fullPath, comparison))
            .OrderByDescending(mount => mount.TrimEnd(Separators).Length)
            .FirstOrDefault();
    static bool Contains(string mount, string fullPath, StringComparison comparison) {
        var trimmed = mount.TrimEnd(Separators);
        if (trimmed.Length == 0) return fullPath.StartsWith(mount, comparison);
        return fullPath.StartsWith(trimmed, comparison)
            && (fullPath.Length == trimmed.Length || Separators.Contains(fullPath[trimmed.Length]));
    }

    static bool IsUnc(string fullPath) {
        try { return new Uri(fullPath).IsUnc; } catch (UriFormatException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    static long? WindowsAvailableFor(string fullPath) =>
        GetDiskFreeSpaceEx(fullPath, out var freeForUser, out _, out _) && freeForUser <= long.MaxValue
            ? (long)freeForUser
            : null;
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}
