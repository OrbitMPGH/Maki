using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Maki.Api.Configuration;

// Applies a staged backup restore at startup before config.json or the DB is opened, keeping
// *.pre-restore rollback copies if the restored DB fails to open or has unknown migrations.
public static class RestoreBootstrap
{
    public const string PreRestoreSuffix = ".pre-restore";

    private static readonly string[] Sidecars = ["", "-wal", "-shm"];
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static readonly string[] HostKeys = [nameof(ConfigFile.Port), nameof(ConfigFile.BindAddress)];

    private static readonly Lazy<HashSet<string>> KnownMigrations = new(() =>
        typeof(MakiDbContext).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Id)
            .ToHashSet());

    public static void ApplyPendingRestore(AppPaths paths, ILogger logger)
    {
        var stagedDb = Path.Combine(paths.RestorePendingDir, "maki.db");
        if (!File.Exists(stagedDb)) return;

        logger.LogInformation("Applying staged restore from {Directory}", paths.RestorePendingDir);
        var renamed = new List<string>();
        var movedIn = false;
        try
        {
            foreach (var suffix in Sidecars)
            {
                var live = paths.DatabasePath + suffix;
                if (!File.Exists(live)) continue;
                File.Move(live, live + PreRestoreSuffix, overwrite: true);
                // Rename keeps old mtime; refresh it so housekeeping ages the copy from restore time.
                File.SetLastWriteTimeUtc(live + PreRestoreSuffix, DateTime.UtcNow);
                renamed.Add(live);
            }

            File.Move(stagedDb, paths.DatabasePath, overwrite: true);
            movedIn = true;
            EnsureOpens(paths.DatabasePath);

            // Drop stale .pre-restore sidecars for missing live files only after restore is verified.
            foreach (var suffix in Sidecars)
            {
                var live = paths.DatabasePath + suffix;
                if (renamed.Contains(live)) continue;
                try { File.Delete(live + PreRestoreSuffix); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not delete stale {File}: {Error}", live + PreRestoreSuffix, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError("Staged restore could not be applied, keeping the current database: {Error}", ex.Message);
            RollBack(paths, renamed, movedIn, logger);
            TryDeleteDirectory(paths.RestorePendingDir, logger);
            return;
        }

        var stagedConfig = Path.Combine(paths.RestorePendingDir, "config.json");
        if (File.Exists(stagedConfig))
        {
            try { ApplyStagedConfig(stagedConfig, paths.ConfigFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogError("Restored database in place, but config.json could not be replaced: {Error}", ex.Message);
            }
        }

        TryDeleteDirectory(paths.RestorePendingDir, logger);
        logger.LogInformation("Restore complete");
    }

    // Preserves this host's Port/BindAddress so restoring across desktop/Docker stays reachable and safe.
    private static void ApplyStagedConfig(string staged, string live)
    {
        var restored = JsonNode.Parse(File.ReadAllText(staged)) as JsonObject
            ?? throw new JsonException("config.json in the backup is not a JSON object");
        JsonObject? current = null;
        try { if (File.Exists(live)) current = JsonNode.Parse(File.ReadAllText(live)) as JsonObject; }
        catch (JsonException) { }

        foreach (var key in HostKeys)
        {
            foreach (var name in restored.Select(p => p.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
                restored.Remove(name);
            if (current?.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } pair)
                restored[key] = pair.Value?.DeepClone();
        }

        var temp = live + ".tmp";
        File.WriteAllText(temp, restored.ToJsonString(IndentedJson));
        File.Move(temp, live, overwrite: true);
    }

    public static void PurgeStalePreRestoreCopies(AppPaths paths, TimeSpan maxAge, ILogger logger)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var main = paths.DatabasePath + PreRestoreSuffix;
        var mainExpired = File.Exists(main) && File.GetLastWriteTimeUtc(main) < cutoff;
        foreach (var suffix in Sidecars)
        {
            var copy = paths.DatabasePath + suffix + PreRestoreSuffix;
            try
            {
                if (!File.Exists(copy) || (!mainExpired && File.GetLastWriteTimeUtc(copy) >= cutoff)) continue;
                File.Delete(copy);
                logger.LogInformation("Deleted old pre-restore database copy {Path}", copy);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not delete {Path}", copy);
            }
        }
    }

    private static void EnsureOpens(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var history = conn.CreateCommand();
        history.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
        if (history.ExecuteScalar() is string lastApplied && !KnownMigrations.Value.Contains(lastApplied))
            throw new InvalidOperationException($"Staged database's last migration '{lastApplied}' is not known to this build");
    }

    private static void RollBack(AppPaths paths, List<string> renamed, bool movedIn, ILogger logger)
    {
        if (movedIn)
        {
            foreach (var suffix in Sidecars)
            {
                try { File.Delete(paths.DatabasePath + suffix); }
                catch (Exception ex)
                {
                    logger.LogError("Could not remove rejected {Path}: {Error}", paths.DatabasePath + suffix, ex.Message);
                }
            }
        }

        foreach (var live in renamed)
        {
            try { File.Move(live + PreRestoreSuffix, live, overwrite: true); }
            catch (Exception ex)
            {
                logger.LogError("Could not put {Path} back: {Error}", live, ex.Message);
            }
        }
    }

    private static void TryDeleteDirectory(string path, ILogger logger)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) { logger.LogWarning("Could not delete {Path}: {Error}", path, ex.Message); }
    }
}
