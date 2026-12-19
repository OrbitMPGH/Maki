using Maki.Core.Storage;

namespace Maki.Core.Import;

// Picks native staging parent directories and tracks process-wide reserved staging bytes.
internal static class SevenZipStaging
{
    internal const string WorkspacePrefix = ".maki-repack-";
    private const long TempSpaceHeadroomBytes = 64L * 1024 * 1024;
    private static readonly object ReservationLock = new();
    private static long _reservedBytes;

    internal static long ReservedBytes
    {
        get { lock (ReservationLock) return _reservedBytes; }
    }

    internal static string? TryPickAndReserveParent(string targetPath, long requiredBytes, out long reservedBytes)
    {
        reservedBytes = 0;
        var tempNeeded = SaturatingAdd(requiredBytes, TempSpaceHeadroomBytes);
        var tempPath = Path.GetTempPath();

        // Candidate 1: OS temp unless RAM-backed tmpfs (which counts against container cgroup memory).
        if (!IsTmpfsPath(tempPath) && TryReserveOnDirectory(tempPath, tempNeeded, requiredBytes))
        {
            reservedBytes = requiredBytes;
            return tempPath;
        }

        // Candidate 2: library volume (.maki/tmp ancestor or targetDir), requiring room for staged pages + final CBZ.
        var targetNeeded = SaturatingAdd(SaturatingAdd(requiredBytes, requiredBytes), TempSpaceHeadroomBytes);
        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
        {
            var fallbackDir = FindMakiTmpAncestor(targetDir) ?? targetDir;
            if (Directory.Exists(fallbackDir) && !IsTmpfsPath(fallbackDir) &&
                TryReserveOnDirectory(fallbackDir, targetNeeded, requiredBytes))
            {
                reservedBytes = requiredBytes;
                return fallbackDir;
            }
        }

        return null;
    }

    internal static void ReleaseReservation(long reservedBytes)
    {
        if (reservedBytes <= 0) return;
        lock (ReservationLock) _reservedBytes = Math.Max(0, _reservedBytes - reservedBytes);
    }

    internal static string CreateOwnerOnlyWorkspace(string parentDir)
    {
        var workspace = Path.Combine(parentDir, $"{WorkspacePrefix}{Guid.NewGuid():N}");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Directory.CreateDirectory(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else
            Directory.CreateDirectory(workspace);
        return workspace;
    }

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static string? FindMakiTmpAncestor(string dir)
    {
        try
        {
            for (var current = new DirectoryInfo(dir); current is not null; current = current.Parent)
            {
                var candidate = Path.Combine(current.FullName, ".maki", "tmp");
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        catch { }

        return null;
    }

    private static bool TryReserveOnDirectory(string directory, long neededBytes, long reserveBytes)
    {
        lock (ReservationLock)
        {
            if (DiskSpace.AvailableFor(directory) is { } free && free < SaturatingAdd(neededBytes, _reservedBytes))
                return false;

            _reservedBytes = SaturatingAdd(_reservedBytes, reserveBytes);
            return true;
        }
    }

    internal static long SaturatingAdd(long a, long b) =>
        a > long.MaxValue - b ? long.MaxValue : a + b;

    private static bool IsTmpfsPath(string directory)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? bestMount = null, bestFs = null;

            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var parts = line.Split(' ');
                if (parts.Length < 3) continue;

                var mountPoint = parts[1].Replace(@"\040", " ", StringComparison.Ordinal);
                var matches = mountPoint == "/"
                    || string.Equals(full, mountPoint, StringComparison.Ordinal)
                    || full.StartsWith(mountPoint + "/", StringComparison.Ordinal);
                if (matches && (bestMount is null || mountPoint.Length > bestMount.Length))
                    (bestMount, bestFs) = (mountPoint, parts[2]);
            }

            return bestFs is "tmpfs" or "ramfs";
        }
        catch { return false; }
    }
}

internal sealed class StagingWorkspace : IDisposable
{
    private long _reservedBytes;

    private StagingWorkspace(string directory, long reservedBytes) =>
        (Directory, _reservedBytes) = (directory, reservedBytes);

    public string Directory { get; }

    public static StagingWorkspace? TryCreate(string targetPath, long requiredBytes)
    {
        var parent = SevenZipStaging.TryPickAndReserveParent(targetPath, requiredBytes, out var reservedBytes);
        if (parent is null) return null;

        try { return new StagingWorkspace(SevenZipStaging.CreateOwnerOnlyWorkspace(parent), reservedBytes); }
        catch
        {
            SevenZipStaging.ReleaseReservation(reservedBytes);
            throw;
        }
    }

    public void Dispose()
    {
        SevenZipStaging.TryDeleteDirectory(Directory);
        SevenZipStaging.ReleaseReservation(Interlocked.Exchange(ref _reservedBytes, 0));
    }
}

internal sealed class ExtractedEntryWorkspace(StagingWorkspace workspace, string extractedFilePath) : IDisposable
{
    public string WorkspaceDir => workspace.Directory;
    public string ExtractedFilePath { get; } = extractedFilePath;
    public void Dispose() => workspace.Dispose();
}
