namespace Maki.Api.Services;

public record BackupManifest(string AppVersion, DateTime CreatedUtc, string? LastMigration, string Kind);
public record BackupInfo(string Name, long SizeBytes, BackupManifest Manifest);

public sealed class BackupRestoreException(string key, object? args, string message)
    : InvalidOperationException(message) {
    public string Key { get; } = key;
    public object? Args { get; } = args;
}

public sealed class BackupCreateException(string key) : InvalidOperationException(key) {
    public string Key { get; } = key;
}

public class BackupService(AppPaths paths, MakiDbContext db, IAppSettings settings, ILocalizer localizer, ILogger<BackupService> logger) {
    const string DbEntry = "maki.db";
    const string ConfigEntry = "config.json";
    const string ManifestEntry = "manifest.json";
    const int DefaultRetention = 5;
    internal const string PartialSuffix = ".partial";
    internal static readonly string[] BackupLeftovers = [".*.db.tmp", ".upload-*.tmp", "*.zip" + PartialSuffix];
    internal static readonly string[] RestoreLeftovers = [".restore-staging-*", ".restore-previous-*"];
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;
    public async Task<BackupInfo> CreateAsync(string kind, CancellationToken ct) {
        var createdUtc = UtcNow;
        var lastMigration = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault();
        var manifest = new BackupManifest(VersionInfo.Version, createdUtc, lastMigration, kind);
        var name = string.Create(Inv, $"maki-{createdUtc:yyyyMMdd-HHmmss-fff}-{kind}.zip");
        var zipPath = Path.Combine(paths.BackupDir, name);
        var snapshotPath = Path.Combine(paths.BackupDir, $".{Guid.NewGuid():N}.db.tmp");

        var partialPath = zipPath + PartialSuffix;
        var zipCreated = false;
        var completed = false;
        try {
            SnapshotDatabase(snapshotPath);
            FileStream file;
            try {
                file = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                zipCreated = true;
            } catch (IOException ex) when (File.Exists(partialPath) || ex.HResult == unchecked((int)0x80070050)) {

                logger.LogError(ex, "Backup {Path} is already being written", zipPath);
                throw new BackupCreateException("error.system.backupInProgress");
            }
            using (file) {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true)) {
                    zip.CreateEntryFromFile(snapshotPath, DbEntry);
                    if (File.Exists(paths.ConfigFile)) zip.CreateEntryFromFile(paths.ConfigFile, ConfigEntry);
                    var manifestEntry = zip.CreateEntry(ManifestEntry);
                    await using var writer = new StreamWriter(manifestEntry.Open());
                    await writer.WriteAsync(JsonSerializer.Serialize(manifest, JsonOptions));
                }

                file.Flush(flushToDisk: true);
            }
            File.Move(partialPath, zipPath);
            DropCache(zipPath);
            completed = true;
        } catch (BackupCreateException) { throw; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) {
            logger.LogError(ex, "Failed to create {Kind} backup at {Path}", kind, zipPath);
            throw new BackupCreateException("error.system.backupFailed");
        } finally {
            if (zipCreated && !completed) TryDelete(partialPath);
            TryDelete(snapshotPath);
        }
        logger.LogInformation("Created {Kind} backup {Name}", kind, name);
        await PruneAsync(ct);
        return new BackupInfo(name, new FileInfo(zipPath).Length, manifest);
    }

    void SnapshotDatabase(string destPath) {

        using (var src = new SqliteConnection($"Data Source={paths.DatabasePath};Pooling=False"))
        using (var dst = new SqliteConnection($"Data Source={destPath};Pooling=False")) {
            src.Open();
            dst.Open();
            src.BackupDatabase(dst);
        }
    }

    public static DateTime NewestBackupUtc(AppPaths paths) =>
        Directory.EnumerateFiles(paths.BackupDir, "*.zip").Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue).Max();
    public IReadOnlyList<BackupInfo> List() {
        if (!Directory.Exists(paths.BackupDir)) return [];
        List<BackupInfo> list = [];
        foreach (var file in Directory.EnumerateFiles(paths.BackupDir, "*.zip")) {
            var info = new FileInfo(file);
            list.Add(new BackupInfo(info.Name, info.Length, ReadManifest(file) ?? FallbackManifest(info)));
        }
        return list.OrderByDescending(b => b.Manifest.CreatedUtc).ToList();
    }

    public string PathFor(string name) {
        if (Blank(name) || name != Path.GetFileName(name) || !name.EndsWith(".zip"))
            throw new ArgumentException($"Invalid backup name '{name}'");
        var path = Path.Combine(paths.BackupDir, name);
        if (!File.Exists(path)) throw new FileNotFoundException($"Backup '{name}' not found");
        return path;
    }

    public void Delete(string name) {
        File.Delete(PathFor(name));
        logger.LogInformation("Deleted backup {Name}", name);
    }

    public async Task PruneAsync(CancellationToken ct) {
        var retention = int.TryParse(await settings.GetAsync(BackupRetention, ct), out var n) && n >= 1
            ? n
            : DefaultRetention;
        if (!Directory.Exists(paths.BackupDir)) return;
        var byKind = Directory.EnumerateFiles(paths.BackupDir, "maki-*-*.zip").Select(f => new FileInfo(f))
            .GroupBy(f => KindFromName(f.Name));
        foreach (var group in byKind) {
            var stale = group.OrderByDescending(f => f.Name).Skip(retention);
            foreach (var file in stale) {
                TryDelete(file.FullName);
                logger.LogInformation("Pruned old backup {Name}", file.Name);
            }
        }
    }

    public Task StagePendingRestoreFromFileAsync(string name, CancellationToken ct) {
        using var stream = File.OpenRead(PathFor(name));
        Stage(stream);
        return Task.CompletedTask;
    }

    public async Task StagePendingRestoreFromUploadAsync(Stream zip, CancellationToken ct) {

        var temp = Path.Combine(paths.BackupDir, $".upload-{Guid.NewGuid():N}.tmp");
        try {
            await using (var fs = File.Create(temp)) await zip.CopyToAsync(fs, ct);
            await using var reread = File.OpenRead(temp);
            Stage(reread);
        } finally { TryDelete(temp); }
    }

    void Stage(Stream zipStream) {
        var parent = Path.GetDirectoryName(paths.RestorePendingDir)!;
        var tempDir = Path.Combine(parent, $".restore-staging-{Guid.NewGuid():N}");
        try {
            var createdUtc = ExtractAndValidate(zipStream, tempDir);
            CarryRevocationsForward(Path.Combine(tempDir, DbEntry), createdUtc);
            SwapIntoPending(tempDir, parent);
        } finally { TryDeleteDirectory(tempDir); }
        logger.LogWarning("Staged restore, will apply on next startup and then exit");
    }

    DateTime? ExtractAndValidate(Stream zipStream, string tempDir) {
        var known = db.Database.GetMigrations().ToList();
        var stagedDb = Path.Combine(tempDir, DbEntry);
        DateTime? createdUtc;
        try {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

            var dbEntry = archive.GetEntry(DbEntry) ?? throw Reject("error.system.backupMissingDb");

            var manifest = ReadManifestFromArchive(archive);
            if (manifest?.LastMigration is { } last && !known.Contains(last)) throw RejectUnknownMigration(known, last);
            createdUtc = manifest?.CreatedUtc;
            if (dbEntry.Length > MaxExtractedDatabaseBytes) throw Reject("error.system.backupTooLarge");
            Directory.CreateDirectory(tempDir);
            dbEntry.ExtractToFile(stagedDb, overwrite: true);
            archive.GetEntry(ConfigEntry)?.ExtractToFile(Path.Combine(tempDir, ConfigEntry), overwrite: true);
        } catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException) {
            logger.LogWarning("Rejected restore: unreadable backup archive: {Error}", ex.Message);
            throw Reject("error.system.backupUnreadable");
        }
        ValidateDatabase(stagedDb, known);
        return createdUtc;
    }

    void CarryRevocationsForward(string stagedDb, DateTime? backupCreatedUtc) {
        try {
            var revoked = new List<(string Hash, string RevokedAt)>();
            using (var live = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly;Pooling=False")) {
                live.Open();
                using var query = live.CreateCommand();
                query.CommandText = "SELECT KeyHash, RevokedAt FROM UserApiKeys WHERE RevokedAt IS NOT NULL";
                using var reader = query.ExecuteReader();
                while (reader.Read()) {
                    var at = reader.GetString(1);
                    if (backupCreatedUtc is { } created
                        && DateTime.TryParse(at, Inv,
                            AssumeUniversal | AdjustToUniversal, out var parsed)
                        && parsed <= created.ToUniversalTime())
                        continue;
                    revoked.Add((reader.GetString(0), at));
                }
            }
            if (revoked.Count == 0) return;
            using var staged = new SqliteConnection($"Data Source={stagedDb};Pooling=False");
            staged.Open();
            using (var exists = staged.CreateCommand()) {
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'UserApiKeys'";
                if (Convert.ToInt64(exists.ExecuteScalar()) == 0) return;
            }
            using var transaction = staged.BeginTransaction();
            foreach (var (hash, at) in revoked) {
                using var update = staged.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE UserApiKeys SET RevokedAt = $at WHERE KeyHash = $hash AND RevokedAt IS NULL";
                update.Parameters.AddWithValue("$at", at);
                update.Parameters.AddWithValue("$hash", hash);
                update.ExecuteNonQuery();
            }
            transaction.Commit();
        } catch (SqliteException ex) {

            logger.LogWarning("Rejected restore: could not carry API key revocations forward: {Error}", ex.Message);
            throw Reject("error.system.restoreFailed");
        }
    }

    void ValidateDatabase(string dbPath, IReadOnlyList<string> known) {
        string? lastApplied;
        try {

            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False");
            conn.Open();
            using (var check = conn.CreateCommand()) {
                check.CommandText = "PRAGMA integrity_check";
                var result = check.ExecuteScalar() as string;
                if (!EqI(result, "ok")) {
                    logger.LogWarning("Rejected restore: integrity_check reported {Result}", result);
                    throw Reject("error.system.backupInvalidDb");
                }
            }
            using (var exists = conn.CreateCommand()) {
                exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
                if (Convert.ToInt64(exists.ExecuteScalar()) == 0) {
                    logger.LogWarning("Rejected restore: no __EFMigrationsHistory table");
                    throw Reject("error.system.backupInvalidDb");
                }
            }
            using var history = conn.CreateCommand();
            history.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
            lastApplied = history.ExecuteScalar() as string;
        } catch (SqliteException ex) {
            logger.LogWarning("Rejected restore: staged database cannot be read: {Error}", ex.Message);
            throw Reject("error.system.backupInvalidDb");
        }
        if (lastApplied is null) {
            logger.LogWarning("Rejected restore: __EFMigrationsHistory is empty");
            throw Reject("error.system.backupInvalidDb");
        }
        if (known.Contains(lastApplied) || known.Count == 0) return;

        if (string.CompareOrdinal(lastApplied, known[0]) < 0 || string.CompareOrdinal(lastApplied, known[^1]) > 0)
            throw RejectUnknownMigration(known, lastApplied);
        logger.LogWarning("Rejected restore: unknown migration {Migration} in history", lastApplied);
        throw Reject("error.system.backupInvalidDb");
    }

    BackupRestoreException RejectUnknownMigration(IReadOnlyList<string> known, string migration) =>
        known.Count > 0 && string.CompareOrdinal(migration, known[0]) < 0
            ? Reject("error.system.backupTooOld", new { migration })
            : Reject("error.system.backupTooNew", new { migration });
    void SwapIntoPending(string tempDir, string parent) {
        string? previous = null;
        if (Directory.Exists(paths.RestorePendingDir)) {
            previous = Path.Combine(parent, $".restore-previous-{Guid.NewGuid():N}");
            Directory.Move(paths.RestorePendingDir, previous);
        }
        try { Directory.Move(tempDir, paths.RestorePendingDir); } catch {
            if (previous is not null) Directory.Move(previous, paths.RestorePendingDir);
            throw;
        }
        if (previous is not null) TryDeleteDirectory(previous);
    }

    const long MaxExtractedDatabaseBytes = 8L * 1024 * 1024 * 1024;
    BackupRestoreException Reject(string key, object? args = null) => new(key, args, localizer.Get(key, args));
    static string KindFromName(string name) {

        var stem = Path.GetFileNameWithoutExtension(name);
        var dash = stem.LastIndexOf('-');
        return dash >= 0 ? stem[(dash + 1)..] : "unknown";
    }

    static BackupManifest? ReadManifest(string zipPath) {
        try {
            using var archive = ZipFile.OpenRead(zipPath);
            return ReadManifestFromArchive(archive);
        } catch { return null; }
    }

    const long MaxManifestBytes = 1024 * 1024;
    static BackupManifest? ReadManifestFromArchive(ZipArchive archive) {
        var entry = archive.GetEntry(ManifestEntry);
        if (entry is null) return null;
        using var stream = entry.Open();
        var bytes = PooledStreams.ReadAllBytesCapped(stream, MaxManifestBytes, "backup-manifest", entry.Length);
        if (bytes is null) return null;
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        return JsonSerializer.Deserialize<BackupManifest>(reader.ReadToEnd());
    }

    static BackupManifest FallbackManifest(FileInfo file) =>
        new("unknown", file.LastWriteTimeUtc, null, KindFromName(file.Name));
    static void TryDeleteDirectory(string path) {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch {

        }
    }

    static void TryDelete(string path) {
        try { if (File.Exists(path)) File.Delete(path); } catch {

        }
    }
}
