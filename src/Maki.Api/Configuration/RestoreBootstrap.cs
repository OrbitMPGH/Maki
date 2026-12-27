using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;

namespace Maki.Api.Configuration;

/// <summary>
/// Applies a staged restore at process start, before anything reads <c>config.json</c> or opens the
/// database. A restore is staged into <see cref="AppPaths.RestorePendingDir"/> by
/// <c>BackupService</c>; the app then exits, and on the next boot this swaps the staged files into
/// place. Must run before <c>ConfigFileProvider</c> (which reads config.json immediately), so the
/// logger it is handed is the bootstrap one, running on defaults rather than on configured levels.
/// <para>
/// The live database and its WAL sidecars are renamed to <c>*.pre-restore</c> rather than deleted,
/// and put back if the restored file cannot be opened, so a bad staged file never costs the live DB.
/// </para>
/// </summary>
public static class RestoreBootstrap
{
    public const string PreRestoreSuffix = ".pre-restore";

    private static readonly string[] Sidecars = ["", "-wal", "-shm"];

    public static void ApplyPendingRestore(AppPaths paths, ILogger logger)
    {
        var stagedDb = Path.Combine(paths.RestorePendingDir, "maki.db");
        if (!File.Exists(stagedDb))
            return;

        logger.LogInformation("Applying staged restore from {Directory}", paths.RestorePendingDir);

        var renamed = new List<string>();
        var movedIn = false;
        try
        {
            foreach (var suffix in Sidecars)
            {
                var live = paths.DatabasePath + suffix;
                if (!File.Exists(live))
                {
                    continue;
                }
                FaultPoints.Step("fs:restore-boot-move-live:before");
                File.Move(live, live + PreRestoreSuffix, overwrite: true);
                FaultPoints.Step("fs:restore-boot-move-live:after");
                // A rename keeps the old mtime, and the housekeeping purge ages the copy by it.
                File.SetLastWriteTimeUtc(live + PreRestoreSuffix, DateTime.UtcNow);
                renamed.Add(live);
            }

            FaultPoints.Step("fs:restore-boot-move-staged:before");
            File.Move(stagedDb, paths.DatabasePath, overwrite: true);
            FaultPoints.Step("fs:restore-boot-move-staged:after");
            movedIn = true;
            FaultPoints.Step("db:restore-boot-verify:before");
            EnsureOpens(paths.DatabasePath);
            FaultPoints.Step("db:restore-boot-verify:after");

            // Only drop stale .pre-restore sidecars for missing live files once the new restore is verified.
            foreach (var suffix in Sidecars)
            {
                var live = paths.DatabasePath + suffix;
                if (renamed.Contains(live))
                {
                    continue;
                }

                // The restore has landed: failing to tidy a leftover must not roll it back.
                try
                {
                    FaultPoints.Step("fs:restore-boot-delete-stale-prerestore:before");
                    File.Delete(live + PreRestoreSuffix);
                }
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
            FaultPoints.Step("fs:restore-boot-delete-pending:before");
        TryDeleteDirectory(paths.RestorePendingDir, logger);
            return;
        }

        var stagedConfig = Path.Combine(paths.RestorePendingDir, "config.json");
        if (File.Exists(stagedConfig))
        {
            try
            {
                ApplyStagedConfig(stagedConfig, paths.ConfigFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogError("Restored database in place, but config.json could not be replaced: {Error}", ex.Message);
            }
        }

        FaultPoints.Step("fs:restore-boot-delete-pending:before");
        TryDeleteDirectory(paths.RestorePendingDir, logger);
        logger.LogInformation("Restore complete");
    }

    /// <summary>
    /// Keys that describe this host rather than the instance. A restore usually moves an instance to
    /// another machine (a desktop backup into Docker, or back), where the backup's <c>localhost</c>
    /// left the container unreachable and its <c>*</c> opened a laptop to every network.
    /// </summary>
    internal static readonly string[] HostKeys = [nameof(ConfigFile.Port), nameof(ConfigFile.BindAddress)];

    /// <summary>
    /// Writes the backup's config.json over the live one, keeping the live file's <see cref="HostKeys"/>.
    /// A key the live file lacks is dropped so this host's default applies.
    /// </summary>
    private static void ApplyStagedConfig(string staged, string live)
    {
        var restored = JsonNode.Parse(File.ReadAllText(staged)) as JsonObject
            ?? throw new JsonException("config.json in the backup is not a JSON object");
        JsonObject? current = null;
        try
        {
            if (File.Exists(live)) current = JsonNode.Parse(File.ReadAllText(live)) as JsonObject;
        }
        catch (JsonException) { }
        foreach (var key in HostKeys)
        {
            foreach (var name in restored.Select(p => p.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
                restored.Remove(name);
            var kept = current?.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (kept is { Key: not null } pair) restored[key] = pair.Value?.DeepClone();
        }
        var temp = live + ".tmp";
        FaultPoints.Step("fs:restore-boot-config-write:before");
        File.WriteAllText(temp, restored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        FaultPoints.Step("fs:restore-boot-config-move:before");
        File.Move(temp, live, overwrite: true);
        FaultPoints.Step("fs:restore-boot-config-move:after");
    }

    /// <summary>
    /// Deletes the rollback copies a restore leaves behind once they are older than
    /// <paramref name="maxAge"/>. They hold the old database in full, secrets included, outside
    /// backup retention, so they cannot stay forever.
    /// </summary>
    public static void PurgeStalePreRestoreCopies(AppPaths paths, TimeSpan maxAge, ILogger logger)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var main = paths.DatabasePath + PreRestoreSuffix;
        // The -wal and -shm copies go with the database copy, aged by it.
        var mainExpired = File.Exists(main) && File.GetLastWriteTimeUtc(main) < cutoff;
        foreach (var suffix in Sidecars)
        {
            var copy = paths.DatabasePath + suffix + PreRestoreSuffix;
            try
            {
                if (File.Exists(copy) && (mainExpired || File.GetLastWriteTimeUtc(copy) < cutoff))
                {
                    FaultPoints.Step("fs:restore-boot-purge-prerestore:before");
                    File.Delete(copy);
                    logger.LogInformation("Deleted old pre-restore database copy {Path}", copy);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not delete {Path}", copy);
            }
        }
    }

    /// <summary>Migration ids known to this build, read off the <see cref="MigrationAttribute"/> on
    /// every migration class in <c>Maki.Data</c>. This runs before the host is built (BackupService,
    /// which owns the real check via <c>db.Database.GetMigrations()</c>, is not available this
    /// early), so reflection over the assembly is the cheap alternative rather than standing up a
    /// <c>DbContext</c> just to ask it.</summary>
    private static readonly Lazy<HashSet<string>> KnownMigrations = new(() =>
        typeof(MakiDbContext).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Id)
            .ToHashSet());

    private static void EnsureOpens(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();

        using var history = conn.CreateCommand();
        history.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
        var lastApplied = history.ExecuteScalar() as string;

        if (lastApplied is not null && !KnownMigrations.Value.Contains(lastApplied))
        {
            throw new InvalidOperationException(
                $"Staged database's last migration '{lastApplied}' is not known to this build");
        }
    }

    private static void RollBack(AppPaths paths, List<string> renamed, bool movedIn, ILogger logger)
    {
        if (movedIn)
        {
            foreach (var suffix in Sidecars)
            {
                try
                {
                    File.Delete(paths.DatabasePath + suffix);
                }
                catch (Exception ex)
                {
                    logger.LogError("Could not remove rejected {Path}: {Error}", paths.DatabasePath + suffix, ex.Message);
                }
            }
        }

        foreach (var live in renamed)
        {
            try
            {
                File.Move(live + PreRestoreSuffix, live, overwrite: true);
            }
            catch (Exception ex)
            {
                logger.LogError("Could not put {Path} back: {Error}", live, ex.Message);
            }
        }
    }

    private static void TryDeleteDirectory(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not delete {Path}: {Error}", path, ex.Message);
        }
    }
}
