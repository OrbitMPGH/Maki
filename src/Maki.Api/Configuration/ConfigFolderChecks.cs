using System.Xml;
using System.Xml.Linq;
using Maki.Core.Storage;

namespace Maki.Api.Configuration;

/// <summary>What is looked at in the config folder at every start.</summary>
public static class ConfigFolderChecks
{
    /// <summary>The rights of a folder no other user on the machine looks into.</summary>
    internal const UnixFileMode OwnerAndGroup =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;

    private const UnixFileMode Others = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// Takes the rights of every other user on the machine off the files that hold passwords, keys and
    /// sessions. The owner and the group keep theirs, so a backup tool in the same group still reads them.
    /// A share that does not take file rights is left as it is.
    /// </summary>
    public static void CloseToOthers(AppPaths paths, ILogger logger)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string[] secrets =
        [
            paths.BackupDir, paths.DataProtectionKeysDir, paths.RestorePendingDir,
            .. new[] { "", "-wal", "-shm" }.SelectMany(suffix => new[]
            {
                paths.DatabasePath + suffix, paths.DatabasePath + suffix + RestoreBootstrap.PreRestoreSuffix,
            }),
        ];
        foreach (var path in secrets)
        {
            try
            {
                if (!Path.Exists(path))
                {
                    continue;
                }

                var mode = File.GetUnixFileMode(path);
                if ((mode & Others) != 0)
                {
                    File.SetUnixFileMode(path, mode & ~Others);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not take other users' access off {Path}", path);
            }
        }
    }

    /// <summary>
    /// Renames a sign-in key file that is not XML any more, which a power cut can leave behind. The key ring
    /// is read whole, so one such file fails every sign-in. Whoever signed in with that key signs in again.
    /// </summary>
    public static void SetAsideBrokenKeys(AppPaths paths, ILogger logger)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(paths.DataProtectionKeysDir, "*.xml");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not list the sign-in keys");
            return;
        }

        foreach (var file in files)
        {
            try
            {
                XElement.Load(file);
            }
            catch (XmlException broken)
            {
                try
                {
                    File.Move(file, file + ".corrupt", overwrite: true);
                    logger.LogWarning(broken,
                        "The sign-in key {File} was damaged and is now {File}.corrupt. Some people have to sign in again",
                        Path.GetFileName(file), Path.GetFileName(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "The sign-in key {File} is damaged and could not be moved. Delete it to sign in again", file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read the sign-in key {File}", file);
            }
        }
    }

    /// <summary>
    /// The file system's name when the folder is on a network share, where SQLite's shared memory and locks do
    /// not work reliably, else null. Not for FUSE, which is what Unraid's own local shares are.
    /// </summary>
    public static string? NetworkFileSystem(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows())
            {
                var device = full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
                return full.StartsWith(@"\\", StringComparison.Ordinal) && !device ||
                       new DriveInfo(full).DriveType == DriveType.Network ? "SMB" : null;
            }

            // A drive is known by its mount point, which is often a folder above this one.
            var drives = DriveInfo.GetDrives();
            var mount = DiskSpace.LongestMount(full, drives.Select(d => d.Name), StringComparison.Ordinal);
            return drives.FirstOrDefault(d => d.Name == mount) is { } drive ? NetworkName(drive.DriveFormat) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static string? NetworkName(string format) => format.ToLowerInvariant() switch
    {
        "nfs" or "nfs4" => "NFS",
        "cifs" or "smb" or "smb2" or "smb3" or "smbfs" => "SMB",
        _ => null,
    };
}
