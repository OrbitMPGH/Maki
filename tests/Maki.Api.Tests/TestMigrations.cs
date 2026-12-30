using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

/// <summary>
/// Caches in-memory SQLite snapshots and the exact EF Core SQL commands executed for every
/// migration so migration tests and host-booting tests do not rebuild 90-entity designer
/// <c>TargetModel</c>s repeatedly. A single <see cref="IMigrator.Migrate"/> pass from empty to HEAD
/// records every executed command per migration; tests clone a checkpoint snapshot and replay the
/// exact recorded commands against their own isolated, seeded database.
/// </summary>
internal static class TestMigrations
{
    private const string HeadKey = "__HEAD__";

    // Pre-migration checkpoints pre-warmed as snapshots during the single replay pass.
    private static readonly string[] KnownCheckpoints =
    [
        "20260726190323_AddChapterFileDateAddedIndex",
        "20260902182132_AddChapterFileReleaseName",
        "20260903013512_RenameChapterMonitoredToWanted",
        "20260915094925_AddSeriesAltTitleLanguages",
        "20260922234412_DiscoverSavedFilters",
        "20260926191801_DownloadQueueClaimIndex",
        "20260927214918_DownloadQueueActiveChapter",
        "20260927221054_SeriesRequestPendingUnique",
        "20261008231827_ChapterProgressBulkMarked",
        "20261009135021_ChapterProgressCountedAt",
        "20261025092942_HealthOperationDismissedAt",
        "20261026170000_PageConversionStops",
        "20261103221138_ChapterNotes",
        "20261104230631_MergeRatingCorrections",
        "20261112050435_EarlyAccessWaiting",
        "20261114051403_ChapterFileNamedByMaki",
        "20261118153056_ResetChapterStripHashes",
        "20261202001900_UpscaleFactor",
        "20261228080358_RereadStartedAt",
    ];

    private static readonly object BuildLock = new();
    private static readonly ConcurrentDictionary<string, Snapshot> Snapshots = new(StringComparer.Ordinal);
    private static readonly Lazy<RecordedHistory> History = new(BuildHistory);
    private static readonly Lazy<byte[]> HeadDatabaseBytes = new(BuildHeadDatabaseBytes);

    private sealed class Snapshot(SqliteConnection connection)
    {
        public object Lock { get; } = new();
        public SqliteConnection Connection { get; } = connection;
    }

    private sealed record RecordedCommand(string Sql, bool InTransaction);

    private sealed record RecordedHistory(
        string[] MigrationIds,
        Dictionary<string, int> IndexById,
        RecordedCommand[][] CommandsByIndex);

    private sealed class RecordingInterceptor(HashSet<string> validMigrations) : DbCommandInterceptor
    {
        private readonly List<RecordedCommand> _pending = [];
        private readonly Dictionary<string, List<RecordedCommand>> _byMigration = new(StringComparer.Ordinal);
        private string? _lastFinished;

        public IReadOnlyDictionary<string, List<RecordedCommand>> ByMigration => _byMigration;

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            var sql = command.CommandText;
            var entry = new RecordedCommand(sql, command.Transaction is not null);

            // SQLite table rebuilds restore foreign_keys = 1 right after the migration transaction commits.
            if (_pending.Count == 0 && _lastFinished is not null &&
                sql.TrimStart().StartsWith("PRAGMA foreign_keys = 1", StringComparison.OrdinalIgnoreCase))
            {
                _byMigration[_lastFinished].Add(entry);
                return result;
            }

            _pending.Add(entry);

            if (TryExtractMigrationId(sql, validMigrations) is { } migrationId)
            {
                _byMigration[migrationId] = [.. _pending];
                _pending.Clear();
                _lastFinished = migrationId;
            }

            return result;
        }

        private static string? TryExtractMigrationId(string sql, HashSet<string> validMigrations)
        {
            if (!sql.Contains("__EFMigrationsHistory", StringComparison.Ordinal) ||
                !sql.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // EF Core writes: VALUES ('20260726190323_AddChapterFileDateAddedIndex', '10.0.x')
            var valuesIdx = sql.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase);
            if (valuesIdx < 0)
            {
                return null;
            }

            var firstQuote = sql.IndexOf('\'', valuesIdx);
            if (firstQuote < 0)
            {
                return null;
            }

            var secondQuote = sql.IndexOf('\'', firstQuote + 1);
            if (secondQuote < 0)
            {
                return null;
            }

            var id = sql[(firstQuote + 1)..secondQuote];
            return validMigrations.Contains(id) ? id : null;
        }
    }

    internal static string DataAssemblyFingerprint { get; } = ComputeDataAssemblyFingerprint();

    private static string ComputeDataAssemblyFingerprint()
    {
        var location = typeof(MakiDbContext).Assembly.Location;
        if (!string.IsNullOrEmpty(location) && File.Exists(location))
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var stream = File.OpenRead(location))
            {
                Span<byte> buf = stackalloc byte[8192];
                int read;
                while ((read = stream.Read(buf)) > 0)
                {
                    hasher.AppendData(buf[..read]);
                }
            }

            hasher.AppendData(typeof(TestMigrations).Assembly.ManifestModule.ModuleVersionId.ToByteArray());
            hasher.AppendData(typeof(SqliteDbContextOptionsBuilderExtensions).Assembly.ManifestModule.ModuleVersionId.ToByteArray());
            return Convert.ToHexString(hasher.GetHashAndReset())[..16];
        }

        return typeof(MakiDbContext).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..16];
    }

    private sealed record CachedHistoryPayload(string[] MigrationIds, RecordedCommand[][] CommandsByIndex);

    private static RecordedHistory BuildHistory()
    {
        lock (BuildLock)
        {
            var cachePath = Path.Combine(Path.GetTempPath(), $"maki-test-migrations-v1-{DataAssemblyFingerprint}.json");
            string[] ordered;
            RecordedCommand[][] commandsByIndex;

            if (TryLoadCachedHistory(cachePath) is { } cached)
            {
                ordered = cached.MigrationIds;
                commandsByIndex = cached.CommandsByIndex;
            }
            else
            {
                using var working = new SqliteConnection("DataSource=:memory:");
                working.Open();

                using (var probe = new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(working).Options))
                {
                    ordered = probe.Database.GetInfrastructure()
                        .GetRequiredService<IMigrationsAssembly>()
                        .Migrations.Keys
                        .OrderBy(id => id, StringComparer.Ordinal)
                        .ToArray();
                }

                var valid = new HashSet<string>(ordered, StringComparer.Ordinal);
                var recorder = new RecordingInterceptor(valid);
                var options = new DbContextOptionsBuilder<MakiDbContext>()
                    .UseSqlite(working)
                    .AddInterceptors(recorder)
                    .Options;

                // Single EF Core Migrate() pass from empty DB to HEAD.
                using (var db = new MakiDbContext(options))
                {
                    db.Database.Migrate();
                }

                commandsByIndex = new RecordedCommand[ordered.Length][];
                for (var i = 0; i < ordered.Length; i++)
                {
                    commandsByIndex[i] = recorder.ByMigration.TryGetValue(ordered[i], out var list)
                        ? [.. list]
                        : [];
                }

                TrySaveCachedHistory(cachePath, new CachedHistoryPayload(ordered, commandsByIndex));
            }

            var indexById = new Dictionary<string, int>(ordered.Length, StringComparer.Ordinal);
            for (var i = 0; i < ordered.Length; i++)
            {
                indexById[ordered[i]] = i;
            }

            // Pre-build snapshots for all known checkpoints + HEAD in one fast in-memory SQL replay (~15ms).
            var checkpointSet = new HashSet<string>(KnownCheckpoints, StringComparer.Ordinal);
            using var replay = new SqliteConnection("DataSource=:memory:");
            replay.Open();
            for (var i = 0; i < ordered.Length; i++)
            {
                ExecuteCommands(replay, commandsByIndex[i]);
                if (checkpointSet.Contains(ordered[i]))
                {
                    Snapshots[ordered[i]] = CloneFrom(replay);
                }
            }

            Snapshots[HeadKey] = CloneFrom(replay);

            return new RecordedHistory(ordered, indexById, commandsByIndex);
        }
    }

    private static CachedHistoryPayload? TryLoadCachedHistory(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var payload = JsonSerializer.Deserialize<CachedHistoryPayload>(File.ReadAllBytes(path));
            if (payload is null || payload.MigrationIds.Length == 0 ||
                payload.MigrationIds.Length != payload.CommandsByIndex.Length)
            {
                return null;
            }

            return payload;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveCachedHistory(string path, CachedHistoryPayload payload)
    {
        string? tmp = null;
        try
        {
            tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(payload));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Best-effort cross-run cache; another test process may have written it concurrently.
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    private static Snapshot CloneFrom(SqliteConnection source)
    {
        var copy = new SqliteConnection("DataSource=:memory:");
        copy.Open();
        source.BackupDatabase(copy);
        return new Snapshot(copy);
    }

    /// <summary>
    /// Copies the cached database state at <paramref name="targetMigration"/> (or HEAD when null)
    /// into <paramref name="destination"/>.
    /// </summary>
    public static void CloneAt(SqliteConnection destination, string? targetMigration = null)
    {
        var history = History.Value;
        var key = targetMigration ?? HeadKey;
        var snapshot = GetOrBuildSnapshot(history, key, targetMigration);
        lock (snapshot.Lock)
        {
            snapshot.Connection.BackupDatabase(destination);
        }
    }

    /// <summary>
    /// Applies the real EF Core migration SQL from <paramref name="connection"/>'s current
    /// <c>__EFMigrationsHistory</c> position to <paramref name="targetMigration"/> (or HEAD when null),
    /// replaying the exact commands captured during the single ascending sweep for any upgrade.
    /// </summary>
    public static void Migrate(SqliteConnection connection, string? targetMigration = null)
    {
        var history = History.Value;
        var from = CurrentMigration(connection);
        var fromIdx = from is null ? -1 : history.IndexById.GetValueOrDefault(from, -2);
        var toIdx = targetMigration is null
            ? history.MigrationIds.Length - 1
            : history.IndexById.GetValueOrDefault(targetMigration, -2);

        if (fromIdx == toIdx)
        {
            return;
        }

        // Fast path: any ascending migration range replays the exact recorded commands.
        if (fromIdx >= -1 && toIdx > fromIdx)
        {
            for (var i = fromIdx + 1; i <= toIdx; i++)
            {
                ExecuteCommands(connection, history.CommandsByIndex[i]);
            }

            return;
        }

        // Downgrade path: replay cached downgrade SQL when available, otherwise record once via EF Core.
        if (from is not null && targetMigration is not null && fromIdx > toIdx)
        {
            var commands = GetOrRecordDowngrade(from, targetMigration, connection);
            if (commands is not null)
            {
                ExecuteCommands(connection, commands);
            }

            return;
        }

        // Fallback: run EF Core directly.
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(connection).Options;
        using var db = new MakiDbContext(options);
        if (targetMigration is null)
        {
            db.Database.Migrate();
        }
        else
        {
            db.Database.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(targetMigration);
        }
    }

    private sealed class FlatRecordingInterceptor : DbCommandInterceptor
    {
        public List<RecordedCommand> Commands { get; } = [];

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Commands.Add(new RecordedCommand(command.CommandText, command.Transaction is not null));
            return result;
        }
    }

    private static readonly ConcurrentDictionary<string, RecordedCommand[]> DowngradeCache = new(StringComparer.Ordinal);

    private static RecordedCommand[]? GetOrRecordDowngrade(string from, string to, SqliteConnection target)
    {
        var key = $"{from}->{to}";
        if (DowngradeCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var cachePath = Path.Combine(
            Path.GetTempPath(),
            $"maki-test-downgrade-v1-{DataAssemblyFingerprint}-{from}-{to}.json");
        try
        {
            if (File.Exists(cachePath))
            {
                var loaded = JsonSerializer.Deserialize<RecordedCommand[]>(File.ReadAllBytes(cachePath));
                if (loaded is { Length: > 0 })
                {
                    DowngradeCache[key] = loaded;
                    return loaded;
                }
            }
        }
        catch
        {
        }

        var recorder = new FlatRecordingInterceptor();
        var options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite(target)
            .AddInterceptors(recorder)
            .Options;
        using var db = new MakiDbContext(options);
        db.Database.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(to);

        var recorded = recorder.Commands.ToArray();
        DowngradeCache[key] = recorded;
        string? tmp = null;
        try
        {
            tmp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(recorded));
            File.Move(tmp, cachePath, overwrite: true);
        }
        catch
        {
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        // Already applied directly to target while recording.
        return null;
    }

    /// <summary>
    /// Writes a pre-migrated SQLite database at HEAD to <paramref name="path"/> so hosts that are
    /// not specifically testing fresh-install migrations do not replay every migration on disk.
    /// </summary>
    public static void WriteHeadDatabaseFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, HeadDatabaseBytes.Value);
    }

    private static void ExecuteCommands(SqliteConnection connection, RecordedCommand[] commands)
    {
        if (commands.Length == 0)
        {
            return;
        }

        SqliteTransaction? tx = null;
        try
        {
            foreach (var entry in commands)
            {
                if (entry.InTransaction)
                {
                    tx ??= connection.BeginTransaction();
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = entry.Sql;
                    cmd.ExecuteNonQuery();
                }
                else
                {
                    if (tx is not null)
                    {
                        tx.Commit();
                        tx.Dispose();
                        tx = null;
                    }

                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = entry.Sql;
                    cmd.ExecuteNonQuery();
                }
            }

            if (tx is not null)
            {
                tx.Commit();
                tx.Dispose();
                tx = null;
            }
        }
        finally
        {
            tx?.Dispose();
        }
    }

    private static string? CurrentMigration(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
        if (check.ExecuteScalar() is null)
        {
            return null;
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\" DESC LIMIT 1";
        return cmd.ExecuteScalar() as string;
    }

    private static Snapshot GetOrBuildSnapshot(RecordedHistory history, string key, string? targetMigration)
    {
        if (Snapshots.TryGetValue(key, out var existing))
        {
            return existing;
        }

        lock (BuildLock)
        {
            if (Snapshots.TryGetValue(key, out existing))
            {
                return existing;
            }

            var targetIdx = targetMigration is null
                ? history.MigrationIds.Length - 1
                : history.IndexById[targetMigration];

            var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            for (var i = 0; i <= targetIdx; i++)
            {
                ExecuteCommands(conn, history.CommandsByIndex[i]);
            }

            var created = new Snapshot(conn);
            Snapshots[key] = created;
            return created;
        }
    }

    private static byte[] BuildHeadDatabaseBytes()
    {
        var cachePath = Path.Combine(Path.GetTempPath(), $"maki-test-head-v1-{DataAssemblyFingerprint}.db");
        try
        {
            if (File.Exists(cachePath))
            {
                var cached = File.ReadAllBytes(cachePath);
                if (cached.Length > 4096)
                {
                    return cached;
                }
            }
        }
        catch
        {
        }

        var temp = Path.Combine(Path.GetTempPath(), $"maki-migrated-head-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                pragma.ExecuteNonQuery();
                CloneAt(conn, null);
            }

            var bytes = File.ReadAllBytes(temp);
            string? tmp = null;
            try
            {
                tmp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch
            {
                if (tmp is not null)
                {
                    try { File.Delete(tmp); } catch { }
                }
            }

            return bytes;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }
}
