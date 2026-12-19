namespace Maki.Core.Io;

/// <summary>Guards SQLite WAL -shm files and provisional inodes on Docker Desktop virtiofs mounts.</summary>
public static class SqliteFiles
{
    // SQLite unix VFS UNIX_SHM_DMS attach-lock byte.
    private const long AttachLockOffset = 128;

    // Call only before this process opens any database in directory: closing the probe handle drops our POSIX locks.
    public static IReadOnlyList<string> DeleteStaleSharedMemory(string directory) =>
        Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*-shm").Where(TryDeleteStaleSharedMemory)]
            : [];

    public static bool TryDeleteStaleSharedMemory(string shmPath)
    {
        if (OperatingSystem.IsMacOS()) return false;
        try
        {
            using var stream = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            stream.Lock(AttachLockOffset, 1);
            File.Delete(shmPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool IsUnattached(string databasePath)
    {
        var shmPath = databasePath + "-shm";
        if (!File.Exists(shmPath)) return true;
        if (OperatingSystem.IsMacOS()) return false;
        try
        {
            using var stream = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            stream.Lock(AttachLockOffset, 1);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Sets file length up front so virtiofs assigns the final inode before SQLite opens it.
    public static void CreateIfMissing(string databasePath)
    {
        if (File.Exists(databasePath)) return;
        using var handle = File.OpenHandle(databasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        RandomAccess.SetLength(handle, RandomAccess.GetLength(handle));
    }
}
