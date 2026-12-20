using Maki.Core.Storage;

namespace Maki.Core.Import;

internal static class SevenZipStaging {
    internal const string WorkspacePrefix = ".maki-repack-";
    const long TempSpaceHeadroomBytes = 64L * 1024 * 1024;
    static readonly object ReservationLock = new();
    static long _reservedBytes;
    internal static long ReservedBytes {
        get { lock (ReservationLock) return _reservedBytes; }
    }

    internal static string? TryPickAndReserveParent(string targetPath, long requiredBytes, out long reservedBytes) {
        reservedBytes = 0;
        var tempNeeded = SaturatingAdd(requiredBytes, TempSpaceHeadroomBytes);
        var tempPath = Path.GetTempPath();

        if (!IsTmpfsPath(tempPath) && TryReserveOnDirectory(tempPath, tempNeeded, requiredBytes)) {
            reservedBytes = requiredBytes;
            return tempPath;
        }

        var targetNeeded = SaturatingAdd(SaturatingAdd(requiredBytes, requiredBytes), TempSpaceHeadroomBytes);
        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!Empty(targetDir)) {
            var fallbackDir = FindMakiTmpAncestor(targetDir) ?? targetDir;
            if (Directory.Exists(fallbackDir) && !IsTmpfsPath(fallbackDir) &&
                TryReserveOnDirectory(fallbackDir, targetNeeded, requiredBytes)) {
                reservedBytes = requiredBytes;
                return fallbackDir;
            }
        }
        return null;
    }

    internal static void ReleaseReservation(long reservedBytes) {
        if (reservedBytes <= 0) return;
        lock (ReservationLock) _reservedBytes = Max(0, _reservedBytes - reservedBytes);
    }

    internal static string CreateOwnerOnlyWorkspace(string parentDir) {
        var workspace = Path.Combine(parentDir, $"{WorkspacePrefix}{Guid.NewGuid():N}");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Directory.CreateDirectory(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(workspace);
        return workspace;
    }

    internal static void TryDeleteDirectory(string path) {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    static string? FindMakiTmpAncestor(string dir) {
        try {
            for (var current = new DirectoryInfo(dir); current is not null; current = current.Parent) {
                var candidate = Path.Combine(current.FullName, ".maki", "tmp");
                if (Directory.Exists(candidate)) return candidate;
            }
        } catch { }
        return null;
    }

    static bool TryReserveOnDirectory(string directory, long neededBytes, long reserveBytes) {
        lock (ReservationLock) {
            if (DiskSpace.AvailableFor(directory) is { } free && free < SaturatingAdd(neededBytes, _reservedBytes)) return false;
            _reservedBytes = SaturatingAdd(_reservedBytes, reserveBytes);
            return true;
        }
    }

    internal static long SaturatingAdd(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
    static bool IsTmpfsPath(string directory) {
        if (!OperatingSystem.IsLinux()) return false;
        try {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? bestMount = null, bestFs = null;
            foreach (var line in File.ReadLines("/proc/mounts")) {
                var parts = line.Split(' ');
                if (parts.Length < 3) continue;
                var mountPoint = parts[1].Replace(@"\040", " ", Ordinal);
                var matches = mountPoint == "/" || Eq(full, mountPoint)
                    || full.StartsWith(mountPoint + "/", Ordinal);
                if (matches && (bestMount is null || mountPoint.Length > bestMount.Length))
                    (bestMount, bestFs) = (mountPoint, parts[2]);
            }
            return bestFs is "tmpfs" or "ramfs";
        } catch { return false; }
    }
}

internal sealed class StagingWorkspace : IDisposable {
    long _reservedBytes;
    StagingWorkspace(string directory, long reservedBytes) => (Directory, _reservedBytes) = (directory, reservedBytes);
    public string Directory { get; }
    public static StagingWorkspace? TryCreate(string targetPath, long requiredBytes) {
        var parent = SevenZipStaging.TryPickAndReserveParent(targetPath, requiredBytes, out var reservedBytes);
        if (parent is null) return null;
        try { return new StagingWorkspace(SevenZipStaging.CreateOwnerOnlyWorkspace(parent), reservedBytes); } catch {
            SevenZipStaging.ReleaseReservation(reservedBytes);
            throw;
        }
    }

    public void Dispose() {
        SevenZipStaging.TryDeleteDirectory(Directory);
        SevenZipStaging.ReleaseReservation(Interlocked.Exchange(ref _reservedBytes, 0));
    }
}

internal sealed class ExtractedEntryWorkspace(StagingWorkspace workspace, string extractedFilePath) : IDisposable {
    public string WorkspaceDir => workspace.Directory;
    public string ExtractedFilePath { get; } = extractedFilePath;
    public void Dispose() => workspace.Dispose();
}
