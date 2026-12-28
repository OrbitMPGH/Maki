using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// In the pending folder while the staged database is moved in, checked and followed by its config.json. A start
    /// that finds it with the staged database gone was cut off in between, and goes on from there. A rollback deletes it
    /// before the old database gets its name back, or that one would be taken for the restored one.
    /// </summary>
    private const string MovingInMarker = "moving-in";

    /// <summary>What the marker holds when there was no database to put aside.</summary>
    private const string NothingAside = "nothing aside";

    public static void ApplyPendingRestore(AppPaths paths, ILogger logger)
    {
        ApplyPendingRestore(paths, logger, File.SetLastWriteTimeUtc);
    }

    /// <param name="stamp">Sets a file's write time.</param>
    internal static void ApplyPendingRestore(AppPaths paths, ILogger logger, Action<string, DateTime> stamp)
    {
        // Left by a kill while config.json was being saved, with the same secrets in it.
        try
        {
            File.Delete(paths.ConfigFile + ".tmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete {Path}: {Error}", paths.ConfigFile + ".tmp", ex.Message);
        }

        var stagedDb = Path.Combine(paths.RestorePendingDir, "maki.db");
        // The folder goes only once a restore is settled, so with it still here and no live database, an earlier
        // start put the database aside and got no further. The copies beside it are that database's.
        var renamed = new List<string>();
        if (Directory.Exists(paths.RestorePendingDir) && !File.Exists(paths.DatabasePath) &&
            File.Exists(paths.DatabasePath + PreRestoreSuffix))
        {
            renamed.AddRange(Sidecars.Select(suffix => paths.DatabasePath + suffix)
                .Where(live => !File.Exists(live) && File.Exists(live + PreRestoreSuffix)));
        }

        var marker = Path.Combine(paths.RestorePendingDir, MovingInMarker);
        var movedIn = !File.Exists(stagedDb) && File.Exists(marker) && File.Exists(paths.DatabasePath);
        if (movedIn && !File.Exists(paths.DatabasePath + PreRestoreSuffix) && File.ReadAllText(marker) != NothingAside)
        {
            logger.LogWarning("The database from before a restore was put back by hand; dropped what was left of the restore");
            TryDeleteDirectory(paths.RestorePendingDir, logger);
            return;
        }

        if (!File.Exists(stagedDb) && !movedIn)
        {
            if (renamed.Count > 0)
            {
                logger.LogWarning("A restore was cut off before it finished; putting the database from before it back");
                RollBack(paths, renamed, movedIn: false, marker, logger);
                RequireDatabaseBack(paths, renamed);
                TryDeleteDirectory(paths.RestorePendingDir, logger);
            }

            return;
        }

        logger.LogInformation("Applying staged restore from {Directory}", paths.RestorePendingDir);

        if (movedIn)
        {
            logger.LogWarning("A restore was cut off right after its database was put in place; finishing it");
            renamed.AddRange(Sidecars.Select(suffix => paths.DatabasePath + suffix)
                .Where(live => File.Exists(live + PreRestoreSuffix)));
        }

        try
        {
            if (!movedIn)
            {
                PutAside(paths, renamed, stamp, logger);
                File.WriteAllText(marker, renamed.Contains(paths.DatabasePath) ? "" : NothingAside);
                File.Move(stagedDb, paths.DatabasePath, overwrite: true);
                movedIn = true;
            }

            EnsureOpens(paths.DatabasePath);
        }
        catch (Exception ex)
        {
            logger.LogError("Staged restore could not be applied, keeping the current database: {Error}", ex.Message);
            RollBack(paths, renamed, movedIn, marker, logger);
            RequireDatabaseBack(paths, renamed);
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

        // On its own first: left in a folder that cannot be deleted, it would apply config.json again on every start.
        try
        {
            File.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete {Path}: {Error}", marker, ex.Message);
        }

        TryDeleteDirectory(paths.RestorePendingDir, logger);
        logger.LogInformation("Restore complete");
    }

    /// <summary>Renames the live database and its sidecars to their pre-restore names, adding each to <paramref name="renamed"/>.</summary>
    private static void PutAside(AppPaths paths, List<string> renamed, Action<string, DateTime> stamp, ILogger logger)
    {
        if (renamed.Count == 0)
        {
            // An earlier restore's. Left here, a cut-off start could not tell them from this database's own.
            foreach (var suffix in Sidecars.Skip(1))
            {
                File.Delete(paths.DatabasePath + suffix + PreRestoreSuffix);
            }
        }

        // The database goes first, so sidecars put aside always belong to the copy beside them.
        foreach (var suffix in Sidecars)
        {
            var live = paths.DatabasePath + suffix;
            if (!File.Exists(live))
            {
                continue;
            }

            try
            {
                File.Move(live, live + PreRestoreSuffix, overwrite: true);
            }
            catch (IOException) when (!File.Exists(live) && File.Exists(live + PreRestoreSuffix))
            {
            }

            renamed.Add(live);

            // A rename keeps the old mtime, and the housekeeping purge ages the copy by it.
            try
            {
                stamp(live + PreRestoreSuffix, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not date {File}, which may be deleted early: {Error}", live + PreRestoreSuffix, ex.Message);
            }
        }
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
        File.WriteAllText(temp, restored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, live, overwrite: true);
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

    /// <summary>
    /// The database itself is the last to go and the last to come back: a start that finds it in place takes the
    /// sidecars beside it for its own, and one that does not finds the copies still aside.
    /// </summary>
    private static void RollBack(AppPaths paths, List<string> renamed, bool movedIn, string marker, ILogger logger)
    {
        if (movedIn)
        {
            foreach (var suffix in Sidecars.Reverse())
            {
                try
                {
                    File.Delete(paths.DatabasePath + suffix);
                }
                catch (Exception ex)
                {
                    logger.LogError("Could not remove rejected {Path}: {Error}", paths.DatabasePath + suffix, ex.Message);
                    // Beside the rejected database the old -wal would be read as its own.
                    return;
                }
            }
        }

        try
        {
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
        }
        catch (Exception ex)
        {
            logger.LogError("Could not delete {Path}: {Error}", marker, ex.Message);
            return;
        }

        foreach (var live in renamed.OrderByDescending(live => live.Length))
        {
            try
            {
                File.Move(live + PreRestoreSuffix, live, overwrite: true);
            }
            catch (Exception ex)
            {
                logger.LogError("Could not put {Path} back: {Error}", live, ex.Message);
                // SQLite rebuilds the -shm, but without its -wal the database would open short of its last changes.
                if (!live.EndsWith("-shm", StringComparison.Ordinal))
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Stops the start while the database put aside is still under its aside name: going on would create an empty one in
    /// its place, or open the rejected one. The pending folder stays, so the next start tries again.
    /// </summary>
    private static void RequireDatabaseBack(AppPaths paths, List<string> renamed)
    {
        var aside = paths.DatabasePath + PreRestoreSuffix;
        if (renamed.Contains(paths.DatabasePath) && File.Exists(aside))
        {
            throw new IOException($"The database could not be put back after a failed restore. It is at {aside}. " +
                                  $"If starting again does not help, take {PreRestoreSuffix} off its name and off the -wal file beside it, if there is one");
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
