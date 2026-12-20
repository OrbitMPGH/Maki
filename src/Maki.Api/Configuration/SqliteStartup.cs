using Maki.Metadata;

namespace Maki.Api.Configuration;

public static class SqliteStartup {
    static readonly ConcurrentDictionary<string, bool> Swept = new(Ord);
    static readonly ConcurrentDictionary<string, bool> Unattached = new(Ord);
    public static void Prepare(AppPaths paths, ILogger logger) {
        SqliteKeeper.Logger = logger;
        SqliteKeeper.Allow(paths.DatabasePath);
        SqliteKeeper.Allow(paths.EmbeddingsDbPath);
        var first = Swept.TryAdd(Path.GetFullPath(paths.ConfigDir), true);
        Unattached[Path.GetFullPath(paths.DatabasePath)] = first && SqliteFiles.IsUnattached(paths.DatabasePath);
        if (OperatingSystem.IsLinux() && first)
            foreach (var directory in (string[])[paths.ConfigDir, paths.CacheDir])
                foreach (var shm in SqliteFiles.DeleteStaleSharedMemory(directory))
                    logger.LogDebug("Removed {File} left by the previous run", Path.GetFileName(shm));
        SqliteFiles.CreateIfMissing(paths.DatabasePath);
        KeepAttached(paths);
    }

    public static bool AloneAtStart(AppPaths paths) =>
        Unattached.TryGetValue(Path.GetFullPath(paths.DatabasePath), out var alone) && alone;
    public static void KeepAttached(AppPaths paths) => SqliteKeeper.For(paths.DatabasePath).Attach();
    public static void Release(AppPaths paths) {

        SqliteConnection.ClearAllPools();
        SqliteKeeper.Release(paths.DatabasePath);
        SqliteKeeper.Release(paths.EmbeddingsDbPath);
    }
}
