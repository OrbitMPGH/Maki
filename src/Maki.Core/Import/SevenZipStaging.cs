using Maki.Core.Storage;

namespace Maki.Core.Import;

/// <summary>
/// Picks where native extraction stages its output and keeps a process-wide count of the bytes
/// already promised to running extractions, so two of them never both count the same free space.
/// </summary>
internal static class SevenZipStaging
{
    internal const string WorkspacePrefix = ".maki-repack-";

    private const long TempSpaceHeadroomBytes = 64L * 1024 * 1024;

    private static readonly object ReservationLock = new();
    private static long _reservedBytes;

    internal static long ReservedBytes
    {
        get
        {
            lock (ReservationLock)
            {
                return _reservedBytes;
            }
        }
    }

    /// <summary>
    /// Returns a parent directory with room for <paramref name="requiredBytes"/> and reserves them,
    /// or null when neither the OS temp folder nor the library volume has room.
    /// </summary>
    internal static string? TryPickAndReserveParent(string targetPath, long requiredBytes, out long reservedBytes)
    {
        reservedBytes = 0;

        var tempNeeded = SaturatingAdd(requiredBytes, TempSpaceHeadroomBytes);
        var tempPath = Path.GetTempPath();

        // Candidate 1: OS temp directory, unless it is RAM-backed tmpfs (which would charge the whole
        // extracted archive against a container's cgroup memory limit).
        if (!IsTmpfsPath(tempPath) && TryReserveOnDirectory(tempPath, tempNeeded, requiredBytes))
        {
            reservedBytes = requiredBytes;
            return tempPath;
        }

        // Candidate 2: library volume (.maki/tmp ancestor if present so HousekeepingJob sweeps crash
        // leftovers, else the target directory), requiring room for both staged pages and final CBZ.
        var targetNeeded = SaturatingAdd(SaturatingAdd(requiredBytes, requiredBytes), TempSpaceHeadroomBytes);
        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
        {
            var makiTmp = FindMakiTmpAncestor(targetDir);
            var fallbackDir = makiTmp ?? targetDir;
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
        if (reservedBytes <= 0)
        {
            return;
        }

        lock (ReservationLock)
        {
            _reservedBytes = Math.Max(0, _reservedBytes - reservedBytes);
        }
    }

    internal static string CreateOwnerOnlyWorkspace(string parentDir)
    {
        var workspace = Path.Combine(parentDir, $"{WorkspacePrefix}{Guid.NewGuid():N}");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(
                workspace,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(workspace);
        }

        return workspace;
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string? FindMakiTmpAncestor(string dir)
    {
        try
        {
            var current = new DirectoryInfo(dir);
            while (current is not null)
            {
                var candidate = Path.Combine(current.FullName, ".maki", "tmp");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                current = current.Parent;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool TryReserveOnDirectory(string directory, long neededBytes, long reserveBytes)
    {
        lock (ReservationLock)
        {
            var available = DiskSpace.AvailableFor(directory);
            if (available is { } free)
            {
                var effectiveNeeded = SaturatingAdd(neededBytes, _reservedBytes);
                if (free < effectiveNeeded)
                {
                    return false;
                }
            }

            _reservedBytes = SaturatingAdd(_reservedBytes, reserveBytes);
            return true;
        }
    }

    internal static long SaturatingAdd(long a, long b) =>
        a > long.MaxValue - b ? long.MaxValue : a + b;

    private static bool IsTmpfsPath(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? bestMount = null;
            string? bestFs = null;

            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var parts = line.Split(' ');
                if (parts.Length < 3)
                {
                    continue;
                }

                var mountPoint = parts[1].Replace(@"\040", " ", StringComparison.Ordinal);
                var fsType = parts[2];

                var matches = mountPoint == "/"
                    || string.Equals(full, mountPoint, StringComparison.Ordinal)
                    || full.StartsWith(mountPoint + "/", StringComparison.Ordinal);

                if (matches && (bestMount is null || mountPoint.Length > bestMount.Length))
                {
                    bestMount = mountPoint;
                    bestFs = fsType;
                }
            }

            return string.Equals(bestFs, "tmpfs", StringComparison.Ordinal) ||
                   string.Equals(bestFs, "ramfs", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// An owner-only <c>.maki-repack-*</c> directory and the staging bytes reserved for it. Disposing
/// deletes the directory and frees the reservation.
/// </summary>
internal sealed class StagingWorkspace : IDisposable
{
    private long _reservedBytes;

    private StagingWorkspace(string directory, long reservedBytes)
    {
        Directory = directory;
        _reservedBytes = reservedBytes;
    }

    public string Directory { get; }

    /// <summary>Reserves <paramref name="requiredBytes"/> and creates the directory, or returns null when no volume has room.</summary>
    public static StagingWorkspace? TryCreate(string targetPath, long requiredBytes)
    {
        var parent = SevenZipStaging.TryPickAndReserveParent(targetPath, requiredBytes, out var reservedBytes);
        if (parent is null)
        {
            return null;
        }

        try
        {
            return new StagingWorkspace(SevenZipStaging.CreateOwnerOnlyWorkspace(parent), reservedBytes);
        }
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

/// <summary>A nested archive staged by <see cref="SevenZipExtractor.TryExtractSingleEntry"/>; disposing it deletes the workspace and frees its disk reservation.</summary>
internal sealed class ExtractedEntryWorkspace(StagingWorkspace workspace, string extractedFilePath) : IDisposable
{
    public string WorkspaceDir => workspace.Directory;

    public string ExtractedFilePath { get; } = extractedFilePath;

    public void Dispose() => workspace.Dispose();
}
