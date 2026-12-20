using Microsoft.EntityFrameworkCore.Migrations;

namespace Maki.Api.Configuration;

public static class RestoreBootstrap {
    public const string PreRestoreSuffix = ".pre-restore";
    static readonly string[] Sidecars = ["", "-wal", "-shm"];
    static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    internal static readonly string[] HostKeys = [nameof(ConfigFile.Port), nameof(ConfigFile.BindAddress)];
    static readonly Lazy<HashSet<string>> KnownMigrations = new(() => {
        Type?[] types;
        try { types = typeof(MakiDbContext).Assembly.GetTypes(); } catch (ReflectionTypeLoadException ex) { types = ex.Types; }
        return types.Where(t => t is not null).Select(t => t!.GetCustomAttribute<MigrationAttribute>()).Where(a => a is not null).Select(a => a!.Id).ToHashSet();
    });
    public static void ApplyPendingRestore(AppPaths paths, ILogger logger) {
        var stagedDb = Path.Combine(paths.RestorePendingDir, "maki.db");
        if (!File.Exists(stagedDb)) return;
        logger.LogInformation("Applying staged restore from {Directory}", paths.RestorePendingDir);
        List<string> renamed = [];
        var movedIn = false;
        try {
            foreach (var suffix in Sidecars) {
                var live = paths.DatabasePath + suffix;
                if (!File.Exists(live)) continue;
                File.Move(live, live + PreRestoreSuffix, overwrite: true);
                // Stamp mtime on the pre-restore copy because PurgeStalePreRestoreCopies ages it by LastWriteTimeUtc.
                File.SetLastWriteTimeUtc(live + PreRestoreSuffix, UtcNow);
                renamed.Add(live);
            }
            File.Move(stagedDb, paths.DatabasePath, overwrite: true);
            movedIn = true;
            EnsureOpens(paths.DatabasePath);

            foreach (var suffix in Sidecars) {
                var live = paths.DatabasePath + suffix;
                if (renamed.Contains(live)) continue;
                try { File.Delete(live + PreRestoreSuffix); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    logger.LogWarning("Could not delete stale {File}: {Error}", live + PreRestoreSuffix, ex.Message);
                }
            }
        } catch (Exception ex) {
            logger.LogError("Staged restore could not be applied, keeping the current database: {Error}", ex.Message);
            RollBack(paths, renamed, movedIn, logger);
            TryDeleteDirectory(paths.RestorePendingDir, logger);
            return;
        }
        var stagedConfig = Path.Combine(paths.RestorePendingDir, "config.json");
        if (File.Exists(stagedConfig))
            try { ApplyStagedConfig(stagedConfig, paths.ConfigFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
                logger.LogError("Restored database in place, but config.json could not be replaced: {Error}", ex.Message);
            }
        TryDeleteDirectory(paths.RestorePendingDir, logger);
        logger.LogInformation("Restore complete");
    }

    static void ApplyStagedConfig(string staged, string live) {
        var restored = JsonNode.Parse(File.ReadAllText(staged)) as JsonObject
            ?? throw new JsonException("config.json in the backup is not a JSON object");
        JsonObject? current = null;
        try { if (File.Exists(live)) current = JsonNode.Parse(File.ReadAllText(live)) as JsonObject; } catch (JsonException) { }
        foreach (var key in HostKeys) {
            foreach (var name in restored.Select(p => p.Key).Where(k => k.Equals(key, OrdinalIgnoreCase)).ToList())
                restored.Remove(name);
            if (current?.FirstOrDefault(p => p.Key.Equals(key, OrdinalIgnoreCase)) is { Key: not null } pair)
                restored[key] = pair.Value?.DeepClone();
        }
        var temp = live + ".tmp";
        File.WriteAllText(temp, restored.ToJsonString(IndentedJson));
        File.Move(temp, live, overwrite: true);
    }

    public static void PurgeStalePreRestoreCopies(AppPaths paths, TimeSpan maxAge, ILogger logger) {
        var cutoff = UtcNow - maxAge;
        var main = paths.DatabasePath + PreRestoreSuffix;
        var mainExpired = File.Exists(main) && File.GetLastWriteTimeUtc(main) < cutoff;
        foreach (var suffix in Sidecars) {
            var copy = paths.DatabasePath + suffix + PreRestoreSuffix;
            try {
                if (!File.Exists(copy) || (!mainExpired && File.GetLastWriteTimeUtc(copy) >= cutoff)) continue;
                File.Delete(copy);
                logger.LogInformation("Deleted old pre-restore database copy {Path}", copy);
            } catch (Exception ex) { logger.LogDebug(ex, "Could not delete {Path}", copy); }
        }
    }

    static void EnsureOpens(string dbPath) {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var history = conn.CreateCommand();
        history.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
        if (history.ExecuteScalar() is string lastApplied && !KnownMigrations.Value.Contains(lastApplied))
            throw new InvalidOperationException($"Staged database's last migration '{lastApplied}' is not known to this build");
    }

    static void RollBack(AppPaths paths, List<string> renamed, bool movedIn, ILogger logger) {
        if (movedIn)
            foreach (var suffix in Sidecars)
                try { File.Delete(paths.DatabasePath + suffix); } catch (Exception ex) {
                    logger.LogError("Could not remove rejected {Path}: {Error}", paths.DatabasePath + suffix, ex.Message);
                }
        foreach (var live in renamed)
            try { File.Move(live + PreRestoreSuffix, live, overwrite: true); } catch (Exception ex) { logger.LogError("Could not put {Path} back: {Error}", live, ex.Message); }
    }

    static void TryDeleteDirectory(string path, ILogger logger) {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (Exception ex) { logger.LogWarning("Could not delete {Path}: {Error}", path, ex.Message); }
    }
}
