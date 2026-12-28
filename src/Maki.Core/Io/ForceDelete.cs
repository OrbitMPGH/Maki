namespace Maki.Core.Io;

/// <summary>
/// Deletes that also take a read-only file or folder. Windows refuses to delete one, where a folder's rights decide
/// elsewhere, so a move that copies and then deletes would stop part way.
/// </summary>
public static class ForceDelete
{
    /// <summary><see cref="System.IO.File.Delete"/>, also of a read-only file.</summary>
    public static void File(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && MakeWritable(new FileInfo(path)))
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary><see cref="Directory.Delete(string, bool)"/> with everything in it, read-only or not. Never through a link.</summary>
    public static void Folder(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && MakeTreeWritable(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static bool MakeTreeWritable(string path)
    {
        var folder = new DirectoryInfo(path);
        var changed = MakeWritable(folder);
        var everything = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        foreach (var entry in folder.EnumerateFileSystemInfos("*", everything))
        {
            changed |= MakeWritable(entry);
        }

        return changed;
    }

    /// <summary>False when it was not read-only, so another try would end the same.</summary>
    private static bool MakeWritable(FileSystemInfo entry)
    {
        try
        {
            if (!entry.Exists || !entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                return false;
            }

            entry.Attributes &= ~FileAttributes.ReadOnly;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
