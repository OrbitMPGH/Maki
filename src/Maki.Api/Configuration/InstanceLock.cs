using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Maki.Api.Configuration;

/// <summary>
/// Keeps a second Maki off a config folder another one is using. Two on one database each run the start's recovery,
/// which reads what the other is moving at that moment as cut off, and undoes it.
/// </summary>
public static class InstanceLock
{
    private const string FileName = "maki.lock";

    /// <summary>Longer than a Maki that is being replaced takes to stop.</summary>
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(45);

    private static readonly ConcurrentDictionary<string, FileStream> Held = new(StringComparer.Ordinal);

    /// <summary>
    /// Takes the folder for this process, waiting for one that is stopping. Throws <see cref="IOException"/> when another
    /// Maki keeps it. The system lets go of it with the process, so nothing is left behind by one that was killed.
    /// </summary>
    public static void Take(AppPaths paths, ILogger logger) => Take(paths, Wait, logger);

    internal static void Take(AppPaths paths, TimeSpan wait, ILogger logger)
    {
        var path = Path.Combine(Path.GetFullPath(paths.ConfigDir), FileName);
        // Tests start the host more than once in one process.
        if (Held.ContainsKey(path))
        {
            return;
        }

        var deadline = DateTime.UtcNow + wait;
        for (var told = false; ; Thread.Sleep(TimeSpan.FromMilliseconds(500)))
        {
            try
            {
                Held[path] = Open(path);
                return;
            }
            catch (IOException ex) when (IsTaken(ex))
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new IOException($"another Maki is using the config folder {paths.ConfigDir}. Stop it first, or give this one a folder of its own.", ex);
                }

                if (!told)
                {
                    told = true;
                    logger.LogWarning("Another Maki is using the config folder {Folder}; waiting for it to stop", paths.ConfigDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file system without locks. Refusing to start there would help nobody.
                logger.LogWarning(ex, "Could not lock the config folder {Folder}; a second Maki on it would not be noticed", paths.ConfigDir);
                return;
            }
        }
    }

    public static void Release(AppPaths paths)
    {
        if (Held.TryRemove(Path.Combine(Path.GetFullPath(paths.ConfigDir), FileName), out var stream))
        {
            stream.Dispose();
        }
    }

    /// <summary>
    /// Shared by deletes alone on Windows, so the folder can still be removed. Elsewhere any sharing would make the lock a
    /// shared one, and a delete needs none.
    /// </summary>
    internal static FileStream Open(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
        OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);

    /// <summary>A sharing or lock violation on Windows, EWOULDBLOCK on Linux and on macOS.</summary>
    private static bool IsTaken(IOException ex) =>
        OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult is 11 or 35;
}
