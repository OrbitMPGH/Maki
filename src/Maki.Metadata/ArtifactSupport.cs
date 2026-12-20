using ZstdSharp;

namespace Maki.Metadata;

public abstract record ArtifactManifestBase {
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
    [JsonPropertyName("formatVersion")] public int? FormatVersion { get; init; }
    [JsonPropertyName("bundleVersion")] public string? BundleVersion { get; init; }
    [JsonPropertyName("reserveSpec")] public string? ReserveSpec { get; init; }
    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
}

internal static class ArtifactInstallerCore {
    public const string ReleaseUrlPrefix = "https://github.com/OrbitMPGH/Maki/releases/download/";
    public static string ManifestUrlFor(string tag) => $"{ReleaseUrlPrefix}{tag}/manifest.json";
    public static bool IsFoldLimited(string? fold) => !string.IsNullOrWhiteSpace(fold) && !fold.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);
    public static bool IsFullPopulation(string? fold) => fold is { Length: > 0 } v && v.Equals("all", StringComparison.OrdinalIgnoreCase);
    public static async Task<(bool Ok, TManifest? Manifest)> FetchManifestAsync<TManifest>(
        HttpClient client, IAppSettings settings, string urlKey, string defaultUrl, string label, ILogger logger, CancellationToken ct) {
        var url = await settings.GetAsync(urlKey, ct);
        url = string.IsNullOrWhiteSpace(url) ? defaultUrl : url.Trim();
        try {
            // Deserialize from string so a UTF-8 BOM written on Windows is accepted.
            return (true, JsonSerializer.Deserialize<TManifest>(await client.GetStringAsync(url, ct)));
        } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) {
            logger.LogDebug(ex, "{Label} manifest unavailable at {Url}", label, url);
            return (false, default);
        }
    }

    public static async Task<bool> IsNewerThanLocalAsync(string dbPath, IAppSettings settings, string generatedAtKey, DateTime? published, CancellationToken ct) {
        if (!File.Exists(dbPath)) return true;
        var installedAt = await settings.GetAsync(generatedAtKey, ct);
        if (!DateTime.TryParse(installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed)) return true;
        return published is not { } p || p > installed;
    }

    public static async Task DownloadAndDecompressAsync(
        HttpClient client, string url, long sizeBytes, string? expectedSha256, string staging,
        string? logLabel, ILogger logger, CancellationToken ct, bool sizeInKb = false) {
        if (logLabel is not null)
            if (sizeInKb) logger.LogInformation("Downloading {Label} ({Size:N0} KB)...", logLabel, sizeBytes / 1000);
            else logger.LogInformation("Downloading {Label} ({Size:N0} MB)...", logLabel, sizeBytes / 1_000_000);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var network = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct)))
        await using (var hashing = new HashingReadStream(network, sha256))
        await using (var decompressor = new DecompressionStream(hashing))
        await using (var output = File.Create(staging)) await decompressor.CopyToAsync(output, ct);
        if (string.IsNullOrWhiteSpace(expectedSha256)) return;
        var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"checksum mismatch (expected {expectedSha256}, got {actual})");
    }

    public static async Task<TResult> RunGatedAsync<TResult>(
        SemaphoreSlim gate, string stagingDir, string stagingFileName,
        Func<string, Task<TResult>> install, Func<string, TResult> failResult, string label, ILogger logger) {
        Directory.CreateDirectory(stagingDir);
        var staging = Path.Combine(stagingDir, stagingFileName);
        if (!gate.Wait(0)) return failResult("install.alreadyRunning");
        try { return await install(staging); } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "{Label} install failed", label);
            return failResult($"Install failed: {ex.Message}");
        } finally {
            TryDelete(staging);
            gate.Release();
        }
    }

    public static Task StampGeneratedAtAsync(IAppSettings settings, string key, DateTime? generatedAt, CancellationToken ct) =>
        settings.SetAsync(key, (generatedAt ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture), ct);
    public sealed record StandardInstallSpec<TManifest, TResult>(
        string Label, string? DownloadLabel, string UrlKey, string DefaultUrl, string GeneratedAtKey,
        string DatabasePath, string StagingDir, string StagingFile, int MaxSchema, int MaxFormat,
        long MinCount, Func<TManifest, long> AdvertisedCount, Func<TManifest, bool> IsEvalBuild,
        Func<string, TManifest, long> Validate, Func<string, CancellationToken, Task> Commit,
        Func<string, TResult> Fail, Func<long, TResult> Ok,
        string DisabledKey, string UnavailableKey, string MalformedKey, string SchemaNewerKey,
        string TruncatedKey, string EvalKey, string CurrentKey,
        bool SizeInKb = false, bool RecheckFreshnessInGate = false, bool EvalBeforeTruncated = false);
    public static async Task<TResult> InstallStandardAsync<TManifest, TResult>(
        Func<CancellationToken, Task<bool>> isEnabled, HttpClient client, SemaphoreSlim gate,
        IAppSettings settings, ILogger logger, StandardInstallSpec<TManifest, TResult> spec,
        bool force, CancellationToken ct) where TManifest : ArtifactManifestBase {
        if (!await isEnabled(ct)) return spec.Fail(spec.DisabledKey);
        var (ok, m) = await FetchManifestAsync<TManifest>(client, settings, spec.UrlKey, spec.DefaultUrl, spec.Label, logger, ct);
        if (!ok) return spec.Fail(spec.UnavailableKey);
        if (m is null || string.IsNullOrWhiteSpace(m.Url)) return spec.Fail(spec.MalformedKey);
        if (m.SchemaVersion > spec.MaxSchema || ArtifactChecks.IsManifestFormatNewer(m.FormatVersion, spec.MaxFormat)) {
            logger.LogInformation("Ignoring published {Label}: schema {S}/format {F}, supported {OS}/{OF}",
                spec.Label, m.SchemaVersion, m.FormatVersion ?? 1, spec.MaxSchema, spec.MaxFormat);
            return spec.Fail(spec.SchemaNewerKey);
        }
        if (spec.EvalBeforeTruncated && spec.IsEvalBuild(m)) {
            logger.LogWarning("Refusing published {Label}: evaluation build (reserve '{Reserve}')", spec.Label, m.ReserveSpec ?? "none");
            return spec.Fail(spec.EvalKey);
        }
        if (spec.AdvertisedCount(m) < spec.MinCount) return spec.Fail(spec.TruncatedKey);
        if (!spec.EvalBeforeTruncated && spec.IsEvalBuild(m)) {
            logger.LogWarning("Refusing published {Label}: evaluation build (reserve '{Reserve}')", spec.Label, m.ReserveSpec ?? "none");
            return spec.Fail(spec.EvalKey);
        }
        if (!force && !await IsNewerThanLocalAsync(spec.DatabasePath, settings, spec.GeneratedAtKey, m.GeneratedAt, ct))
            return spec.Fail(spec.CurrentKey);
        return await RunGatedAsync(gate, spec.StagingDir, spec.StagingFile, async staging => {
            if (spec.RecheckFreshnessInGate && !force && !await IsNewerThanLocalAsync(spec.DatabasePath, settings, spec.GeneratedAtKey, m.GeneratedAt, ct))
                return spec.Fail(spec.CurrentKey);
            await DownloadAndDecompressAsync(client, m.Url, m.SizeBytes, m.Sha256, staging, spec.DownloadLabel, logger, ct, spec.SizeInKb);
            var count = spec.Validate(staging, m);
            await spec.Commit(staging, ct);
            await StampGeneratedAtAsync(settings, spec.GeneratedAtKey, m.GeneratedAt, ct);
            logger.LogInformation("Installed {Label} ({Count})", spec.Label, count);
            return spec.Ok(count);
        }, spec.Fail, spec.Label, logger);
    }

    public static long ValidateItemVectors(string staging, string label, int maxFormat, long minItems, bool requireFullFold, bool forbidExtraTables, int minDim = 1, int maxDim = int.MaxValue) {
        using var conn = OpenStagedReadOnly(staging);
        ArtifactChecks.RefusePerUserTables(conn, "trainer's");
        if (forbidExtraTables) {
            using var objects = conn.CreateCommand();
            objects.CommandText = "SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master WHERE name NOT LIKE 'sqlite\\_%' ESCAPE '\\' AND NOT (type = 'table' AND name IN ('item_vectors', 'meta')) AND NOT (type = 'index' AND tbl_name IN ('item_vectors', 'meta'))";
            if (objects.ExecuteScalar() is string { Length: > 0 } extra)
                throw new InvalidOperationException($"downloaded file holds more than 'item_vectors' and 'meta': {extra}");
        }
        ArtifactChecks.RequireIntegrity(conn, "file");
        ArtifactChecks.RequireCompatibleFormat(conn, maxFormat, label);
        ArtifactChecks.RefuseReservedBuild(conn, label);
        RequireTable(conn, "item_vectors");
        var fold = ReadMetaScalar(conn, "trainingFold");
        if (requireFullFold ? !IsFullPopulation(fold) : IsFoldLimited(fold))
            throw new InvalidOperationException("downloaded file is a fold-limited evaluation build, not a full model");
        var dimStr = ReadMetaScalar(conn, "dimensions");
        if (dimStr is not { Length: > 0 } || !int.TryParse(dimStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dim) || dim <= 0)
            throw new InvalidOperationException("downloaded file declares no usable dimension");
        if (dim < minDim || dim > maxDim)
            throw new InvalidOperationException($"downloaded file declares {dim} dimensions, outside {minDim} to {maxDim}");
        using var stats = conn.CreateCommand();
        stats.CommandText = $"SELECT COUNT(*), COALESCE(SUM(CASE WHEN scale IS NULL OR NOT (scale > 0) THEN 1 ELSE 0 END), 0), COALESCE(SUM(CASE WHEN vec IS NULL OR length(vec) != {dim} THEN 1 ELSE 0 END), 0) FROM item_vectors";
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (items, badScales, badWidths) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        if (items < minItems) throw new InvalidOperationException($"downloaded file holds only {items} vectors");
        if (badScales > 0) throw new InvalidOperationException($"downloaded file has {badScales} vectors with no usable scale");
        if (badWidths > 0) throw new InvalidOperationException($"downloaded file has {badWidths} vectors that are not {dim} bytes wide");
        return items;
    }

    public static SqliteConnection OpenStagedReadOnly(string staging) {
        var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return conn;
    }

    public static void RequireTable(SqliteConnection conn, string table) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", table);
        if (cmd.ExecuteScalar() is not long found || found == 0)
            throw new InvalidOperationException($"downloaded file has no '{table}' table");
    }

    public static string? ReadMetaScalar(SqliteConnection conn, string key, bool swallowSqlite = false, string? missingTableError = null) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        try { return cmd.ExecuteScalar()?.ToString(); } catch (SqliteException) when (swallowSqlite) { return null; } catch (SqliteException) when (missingTableError is not null) { throw new InvalidOperationException(missingTableError); }
    }

    public static void TryDelete(string path) {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    public static void ReplaceSqliteFile(string stagedPath, string targetPath) {
        SqliteConnection.ClearAllPools();
        foreach (var sidecar in new[] { targetPath + "-wal", targetPath + "-shm" })
            if (File.Exists(sidecar)) File.Delete(sidecar);
        File.Move(stagedPath, targetPath, overwrite: true);
    }
}

public abstract class SnapshotArtifactCacheBase<TIndex>(string databasePath, string snapshotExtension, ulong snapshotMagic, string label, ILogger logger)
    where TIndex : class {
    private sealed record Loaded(TIndex Index, int Generation);
    private readonly SemaphoreSlim _lock = new(1, 1);
    protected readonly object PublishLock = new();
    private TIndex? _index;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();
    private readonly SharedBuild<Loaded> _loads = new();
    private volatile TaskCompletionSource? _published;
    private int _generation;
    protected string DbPath => databasePath;
    protected ILogger Log => logger;
    protected ulong Magic => snapshotMagic;
    public bool IsLoaded => Volatile.Read(ref _index) is not null;
    public TimeSpan IdleFor => _idle.Idle;
    public int Generation => Volatile.Read(ref _generation);
    internal string SnapshotPath => Path.ChangeExtension(databasePath, snapshotExtension);
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;
    protected abstract TIndex? ReadSnapshot(BinaryReader reader);
    protected abstract void WriteSnapshot(TIndex index, BinaryWriter writer);
    protected abstract bool IsMappedIndex(TIndex index);
    protected abstract void LogSnapshotLoaded(TIndex index, double elapsedMs);
    protected abstract (bool Handled, TIndex? Index) LoadStreamedSnapshot(DateTime started, string key, int generation, CancellationToken ct);
    protected abstract TIndex? LoadFromDatabase(CancellationToken ct, DateTime started);
    protected virtual bool CatchInvalidDataOnStream => false;
    public void Invalidate() {
        lock (PublishLock) {
            Volatile.Write(ref _index, null);
            Interlocked.Increment(ref _generation);
            _failed.Clear();
            SnapshotFile.TryDelete(SnapshotPath);
        }
        logger.LogDebug("{Label} invalidated", label);
    }

    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default) {
        await _lock.WaitAsync(ct);
        try {
            await _loads.DrainAsync();
            lock (PublishLock) {
                Volatile.Write(ref _index, null);
                Interlocked.Increment(ref _generation);
                SnapshotFile.TryDelete(SnapshotPath);
            }
            ArtifactInstallerCore.ReplaceSqliteFile(stagedPath, databasePath);
            _failed.Clear();
            logger.LogInformation("Swapped in a new {Label} at {Path}", label, databasePath);
        } finally { _lock.Release(); }
    }

    public bool ReleaseIfIdle(TimeSpan idleFor) {
        var idle = _idle.Idle;
        if (Volatile.Read(ref _index) is null || idle < idleFor) return false;
        Interlocked.Exchange(ref _index, null);
        logger.LogInformation("Unloaded {Label} after {Minutes:F0} idle minute(s); it reloads on next use", label, idle.TotalMinutes);
        return true;
    }

    public async Task<TIndex?> GetAsync(CancellationToken ct = default) {
        if (Volatile.Read(ref _index) is { } cached) { _idle.Touch(); return cached; }
        while (true) {
            var callerGen = Volatile.Read(ref _generation);
            Task<Loaded?> load;
            await _lock.WaitAsync(ct);
            try {
                if (Volatile.Read(ref _index) is { } raced) { _idle.Touch(); return raced; }
                if (!File.Exists(databasePath) || _failed.ShouldSkip(databasePath)) return null;
                load = _loads.Join(() => {
                    var observed = _failed.Observe(databasePath);
                    int generation;
                    lock (PublishLock) generation = Volatile.Read(ref _generation);
                    try {
                        var loaded = Load(generation, CancellationToken.None);
                        lock (PublishLock)
                            if (generation == Volatile.Read(ref _generation)) Volatile.Write(ref _index, loaded);
                        _published?.TrySetResult();
                        _idle.Touch();
                        if (loaded is null) _failed.Record(observed); else _failed.Clear();
                        return loaded is null ? null : new Loaded(loaded, generation);
                    } catch (Exception ex) {
                        _failed.Record(observed);
                        logger.LogWarning(ex, "Loading {Label} failed", label);
                        throw;
                    }
                });
            } finally { _lock.Release(); }
            var result = await load.WaitAsync(ct);
            if (result is null || result.Generation >= callerGen) return result?.Index;
        }
    }

    private TIndex? Load(int generation, CancellationToken ct) {
        var started = DateTime.UtcNow;
        var file = new FileInfo(databasePath);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        try {
            if (SnapshotFile.Load(SnapshotPath, snapshotMagic, key, ReadSnapshot) is { } saved) {
                LogSnapshotLoaded(saved, (DateTime.UtcNow - started).TotalMilliseconds);
                return saved;
            }
        } catch (Exception ex) { logger.LogInformation(ex, "Ignoring an unreadable {Label} snapshot; reloading", label); }
        if (SnapshotFile.IsMappingEnabled)
            try {
                var (handled, streamed) = LoadStreamedSnapshot(started, key, generation, ct);
                if (handled) return streamed;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException || (CatchInvalidDataOnStream && ex is InvalidDataException)) {
                logger.LogInformation(ex, "Could not stream {Label} snapshot; falling back to an in-memory build", label);
            }
        var loaded = LoadFromDatabase(ct, started);
        if (loaded is not null) {
            var published = _published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SnapshotSavedForTest = Task.Run(async () => {
                try {
                    using var temp = SnapshotFile.BeginSave(SnapshotPath, snapshotMagic, key);
                    WriteSnapshot(loaded, temp.Writer);
                    temp.Finish();
                    await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    lock (PublishLock) {
                        if (generation != Volatile.Read(ref _generation)) return;
                        temp.Commit(SnapshotPath);
                        if (ReferenceEquals(Volatile.Read(ref _index), loaded)
                            && SnapshotFile.Load(SnapshotPath, snapshotMagic, key, ReadSnapshot) is { } mapped
                            && IsMappedIndex(mapped))
                            Interlocked.CompareExchange(ref _index, mapped, loaded);
                    }
                } catch (Exception ex) { logger.LogInformation(ex, "Could not save {Label} snapshot", label); }
            });
        }
        return loaded;
    }

    private protected TIndex? PublishStreamed(SnapshotFile.TempSnapshotWriter temp, string key, int generation, string shortLabel) =>
        SnapshotFile.PublishAndLoad(
            temp, SnapshotPath, PublishLock, () => generation == Volatile.Read(ref _generation),
            path => SnapshotFile.Load(path, snapshotMagic, key, ReadSnapshot), logger, shortLabel);
    protected static DateTime? ReadGeneratedAt(SqliteConnection conn, bool toUtc = false) {
        try {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'generatedAt'";
            return DateTime.TryParse(cmd.ExecuteScalar() as string, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? (toUtc ? dt.ToUniversalTime() : dt) : null;
        } catch (SqliteException) { return null; }
    }

    protected static (DateTime? GeneratedAt, int First, int Second) ReadMetaCounts(SqliteConnection conn, string firstKey, string secondKey, bool toUtc = false) {
        DateTime? generatedAt = null;
        int first = 0, second = 0;
        try {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT key, value FROM meta WHERE key IN ('generatedAt', '{firstKey}', '{secondKey}')";
            using var r = cmd.ExecuteReader();
            while (r.Read()) {
                var k = r.GetString(0);
                var v = r.GetString(1);
                if (k == "generatedAt" && DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                    generatedAt = toUtc ? dt.ToUniversalTime() : dt;
                else if (k == firstKey && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) && a > 0) first = a;
                else if (k == secondKey && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) && b > 0) second = b;
            }
        } catch (SqliteException) { }
        return (generatedAt, first, second);
    }
}
