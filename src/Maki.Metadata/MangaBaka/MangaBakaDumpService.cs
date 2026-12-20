using ZstdSharp;

namespace Maki.Metadata.MangaBaka;

public class MangaBakaDumpService(
    IHttpClientFactory httpClientFactory, MangaBakaDumpOptions options, IAppSettings settings, MangaBakaDumpStatus status,
    ILogger<MangaBakaDumpService> logger) {
    public const string HttpClientName = "mangabaka-dump";
    public const string SearchTableName = "maki_search";
    const string StandardDumpPath = "v1/database/series.sqlite.zst";
    internal const long RequiredFreeBytes = 6L * 1024 * 1024 * 1024;
    internal Func<string, long?> FreeSpace { get; init; } = Maki.Core.Storage.DiskSpace.AvailableFor;
    const string FullDumpPath = "v1/database/series.full.sqlite.zst";
    async Task<string> DumpPathAsync(CancellationToken ct) =>
        string.Equals(await settings.GetAsync(MangaBakaUseFullDump, ct), "true", OrdinalIgnoreCase)
            ? FullDumpPath
            : StandardDumpPath;
    public record DumpStatus(bool Present, long? SizeBytes, DateTime? RefreshedAt);
    public async Task<DumpStatus> GetStatusAsync(CancellationToken ct = default) {
        var info = new FileInfo(options.DatabasePath);
        DateTime? refreshedAt = DateTime.TryParse(
            await settings.GetAsync(MangaBakaDumpRefreshedAt, ct),
            Inv, RoundtripKind, out var parsed)
            ? parsed
            : null;
        return new DumpStatus(info.Exists, info.Exists ? info.Length : null, refreshedAt);
    }

    public MangaBakaDumpProgress Progress() => status.Snapshot();
    public bool Damaged => status.Damage is not null;
    public async Task<bool> RefreshAsync(CancellationToken ct = default) {
        status.Begin();
        try {
            var installed = await RefreshCoreAsync(ct);
            status.End(installed, null);
            return installed;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {

            status.End(false, null);
            throw;
        } catch (OperationCanceledException ex) {

            var timeout = new TimeoutException("The MangaBaka dump download timed out", ex);
            status.End(false, timeout.Message);
            throw timeout;
        } catch (Exception ex) {
            status.End(false, ex.Message);
            throw;
        }
    }

    async Task<bool> RefreshCoreAsync(CancellationToken ct) {

        var stagingPath = Path.Combine(options.StagingDirectory, "mangabaka.db.partial");
        DeleteStaging(stagingPath);
        var client = httpClientFactory.CreateClient(HttpClientName);
        var dumpPath = await DumpPathAsync(ct);

        var sha1Line = await client.GetStringAsync(dumpPath + ".sha1", ct);
        var expectedSha1 = sha1Line.Split((char[]?)null, RemoveEmptyEntries).FirstOrDefault();
        if (Empty(expectedSha1))
            throw new InvalidOperationException($"MangaBaka dump checksum response from {dumpPath}.sha1 was empty");
        var installedSha1 = await settings.GetAsync(MangaBakaDumpSha1, ct);
        if (EqI(expectedSha1, installedSha1) && File.Exists(options.DatabasePath)) {
            var problem = IntegrityProblem(options.DatabasePath);
            status.Damage = problem;
            if (problem is null) {
                logger.LogDebug("MangaBaka dump unchanged ({Sha1}); skipping download", expectedSha1);
                return false;
            }
            logger.LogWarning("The installed MangaBaka dump looks damaged ({Problem}); downloading it again", problem);
        }
        Directory.CreateDirectory(options.StagingDirectory);

        if (FreeSpace(options.StagingDirectory) is { } free && free < RequiredFreeBytes)
            throw new IOException(string.Create(Inv,
                $"Not enough free disk space for the MangaBaka dump: {free / 1048576} MB free in {options.StagingDirectory}, {RequiredFreeBytes / 1048576} MB needed"));
        try {
            var actualSha1 = await DownloadAndDecompressAsync(client, dumpPath, stagingPath, ct);
            if (!EqI(actualSha1, expectedSha1))
                throw new InvalidOperationException($"MangaBaka dump checksum mismatch: expected {expectedSha1}, got {actualSha1}");
            status.BeginIndexing();
            PrepareStagedDatabase(stagingPath, ct);
            status.SetPhase("installing");
            await SwapIntoPlaceAsync(stagingPath, ct);
        } catch {
            DeleteStaging(stagingPath);
            throw;
        }
        status.Damage = null;
        await settings.SetAsync(MangaBakaDumpSha1, expectedSha1, ct);
        await settings.SetAsync(MangaBakaDumpRefreshedAt, UtcNow.ToString("O"), ct);
        logger.LogInformation("MangaBaka local database installed at {Path} ({Sha1})", options.DatabasePath, expectedSha1);
        return true;
    }

    internal static string? IntegrityProblem(string path) {
        try {
            var length = new FileInfo(path).Length;
            var header = new byte[100];
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                    return "shorter than a SQLite header";
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8)) return "not a SQLite database";

            long pageSize = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(16));
            if (pageSize == 1) pageSize = 65536;
            var changeCounter = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));
            var pages = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28));
            var validFor = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(92));
            if (pages > 0 && validFor == changeCounter && length < pages * pageSize)
                return $"truncated: {length} bytes of {pages * pageSize}";
            using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var tables = (long)Scalar(conn, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('series', '{SearchTableName}')")!;
            if (tables < 2) return "the series or search table is missing";
            if (Scalar(conn, "SELECT (SELECT id FROM series LIMIT 1) + (SELECT MAX(rowid) FROM series)") is null or DBNull)
                return "the series table is empty";
            return null;
        } catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    async Task<string> DownloadAndDecompressAsync(HttpClient client, string dumpPath, string stagingPath, CancellationToken ct) {
        logger.LogInformation("Downloading MangaBaka database dump ({Dump})…", dumpPath);
        using var response = await client.GetAsync(dumpPath, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        status.BeginDownload(response.Content.Headers.ContentLength);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        await using var source = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct));
        await using var hashing = new HashingReadStream(source, sha1, status.ReportDownloaded);
        await using var decompressed = new DecompressionStream(hashing);
        await using (var output = File.Create(stagingPath))
            await PageCache.CopyDroppingWrittenAsync(decompressed, output, ct);
        return Convert.ToHexStringLower(sha1.GetHashAndReset());
    }

    void PrepareStagedDatabase(string stagingPath, CancellationToken ct) {
        using var conn = new SqliteConnection($"Data Source={stagingPath};Pooling=False");
        conn.Open();

        Execute(conn, "PRAGMA journal_mode = OFF");
        Execute(conn, "PRAGMA synchronous = OFF");
        Interruptible(conn, ct, () => {

            var count = (long)Scalar(conn, "SELECT COUNT(*) FROM (SELECT 1 FROM series LIMIT 1000)")!;
            if (count < 1000) throw new InvalidOperationException($"MangaBaka dump looks broken: only {count} series rows");
            logger.LogInformation("Building MangaBaka search index and browse table…");
            BuildSearchIndex(
                conn, Slice(status.ReportIndexed, 0, SearchShare), withBrowseTable: true, withFranchiseTable: true,
                dropScanned: () => PageCache.DropAfterScan(stagingPath));
            logger.LogInformation("Building MangaBaka browse indexes…");
            BuildBrowseIndexes(conn, logger, progress: Slice(status.ReportIndexed, SearchShare, 1));
        });
    }

    const double SearchShare = 0.85;
    static Action<double> Slice(Action<double> report, double from, double to) =>
        fraction => report(from + ((to - from) * fraction));
    internal static void Interruptible(SqliteConnection conn, CancellationToken ct, Action work) {
        ct.ThrowIfCancellationRequested();
        raw.sqlite3_progress_handler(conn.Handle, 10_000, _ => ct.IsCancellationRequested ? 1 : 0, null);
        try { work(); } catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && ct.IsCancellationRequested) {
            throw new OperationCanceledException("The MangaBaka index build was cancelled", ex, ct);
        } finally { raw.sqlite3_progress_handler(conn.Handle, 0, null, null); }
    }

    public const string BrowseTableName = "maki_browse";
    static readonly string[] BrowseColumns =
    [
        "id", "state", "type", "rating", "cover_raw_url", "title", "content_rating", "year", "status", "total_chapters", "genres",
        "merged_with", "popularity_global_current", "popularity_global_history_1w", "popularity_global_history_1mo",
        "popularity_global_history_3mo", "popularity_type_current", "published_start_date", "source_anilist_id",
        "source_my_anime_list_id", "source_kitsu_id", "source_manga_updates_id", "authors", "artists", "publishers"];
    public static string BrowseSource(SqliteConnection conn, string schema = "main") {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type = 'table' AND name = '{BrowseTableName}'";
        return cmd.ExecuteScalar() is null ? "series" : BrowseTableName;
    }

    static List<string> CreateBrowseTable(SqliteConnection conn, SqliteTransaction tx) {

        var types = ColumnTypes(conn, "series", tx);
        var columns = types.Keys.Where(c => BrowseColumns.Contains(c, OrdIgnoreCase)).ToList();
        Execute(conn, $"DROP TABLE IF EXISTS {BrowseTableName}", tx);
        Execute(conn, $"""
            CREATE TABLE {BrowseTableName} (
                {string.Join(",\n    ", columns.Select(c => c == "id" ? "id INTEGER PRIMARY KEY" : $"[{c}] {types[c]}"))}
            )
            """, tx);
        return columns;
    }

    static string CopyIntoBrowseTable(IReadOnlyList<string> columns, bool ranged) {
        var list = string.Join(", ", columns.Select(c => $"[{c}]"));
        return $"INSERT INTO {BrowseTableName} ({list}) SELECT {list} FROM series"
            + (ranged ? " WHERE rowid BETWEEN $lo AND $hi" : "");
    }

    static readonly string[] BrowseIndexNames =
    [
        "mb_browse_pop", "mb_browse_trend", "mb_browse_new", "mb_browse_rating", "mb_browse_type", "mb_title_nocase",
        "mb_ext_anilist", "mb_ext_mal", "mb_ext_kitsu", "mb_ext_mangaupdates"];
    static HashSet<string> BuildableIndexNames(SqliteConnection conn) {
        var present = ColumnTypes(conn, "series", null).Keys.ToHashSet(OrdIgnoreCase);
        var buildable = new HashSet<string>(OrdIgnoreCase);
        foreach (var (name, columns, _) in IndexDefinitions())
            if (GateColumns.Concat(columns).All(present.Contains)) buildable.Add(name);
        return buildable;
    }

    static OrderedDictionary<string, string> ColumnTypes(SqliteConnection conn, string table, SqliteTransaction? tx) {
        var columns = new OrderedDictionary<string, string>(OrdIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) columns[reader.GetString(1)] = reader.IsDBNull(2) ? "" : reader.GetString(2);
        return columns;
    }

    static bool TableExists(SqliteConnection conn, string table, SqliteTransaction? tx) {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    const string BrowseGate = "state = 'active' AND type != 'novel' AND rating IS NOT NULL AND cover_raw_url IS NOT NULL";
    static readonly string[] GateColumns = ["state", "type", "rating", "cover_raw_url"];
    static (string Name, string[] Columns, string Sql)[] IndexDefinitions() =>
    [

        ("mb_browse_pop", ["popularity_global_current"], $"""
            CREATE INDEX IF NOT EXISTS mb_browse_pop ON {BrowseTableName} (popularity_global_current)
            WHERE {BrowseGate} AND popularity_global_current IS NOT NULL
            """),

        ("mb_browse_trend", ["popularity_global_current", "popularity_global_history_1mo"], $"""
            CREATE INDEX IF NOT EXISTS mb_browse_trend ON {BrowseTableName} (popularity_global_current, popularity_global_history_1mo)
            WHERE {BrowseGate} AND popularity_global_current IS NOT NULL
              AND popularity_global_history_1mo IS NOT NULL
            """),
        ("mb_browse_new", ["published_start_date"], $"""
            CREATE INDEX IF NOT EXISTS mb_browse_new ON {BrowseTableName} (published_start_date DESC)
            WHERE {BrowseGate} AND published_start_date IS NOT NULL
            """),
        ("mb_browse_rating", ["rating", "popularity_global_current"], $"""
            CREATE INDEX IF NOT EXISTS mb_browse_rating ON {BrowseTableName} (rating DESC)
            WHERE {BrowseGate} AND popularity_global_current IS NOT NULL
            """),

        ("mb_browse_type", ["type", "popularity_type_current"], $"""
            CREATE INDEX IF NOT EXISTS mb_browse_type ON {BrowseTableName} (type, popularity_type_current)
            WHERE {BrowseGate} AND popularity_type_current IS NOT NULL
            """),

        ("mb_title_nocase", ["title", "state"], $"""
            CREATE INDEX IF NOT EXISTS mb_title_nocase ON {BrowseTableName} (title COLLATE NOCASE)
            WHERE state = 'active'
            """),

        ("mb_ext_anilist", ["source_anilist_id"], $"""
            CREATE INDEX IF NOT EXISTS mb_ext_anilist ON {BrowseTableName} (source_anilist_id)
            WHERE source_anilist_id IS NOT NULL
            """),
        ("mb_ext_mal", ["source_my_anime_list_id"], $"""
            CREATE INDEX IF NOT EXISTS mb_ext_mal ON {BrowseTableName} (source_my_anime_list_id)
            WHERE source_my_anime_list_id IS NOT NULL
            """),
        ("mb_ext_kitsu", ["source_kitsu_id"], $"""
            CREATE INDEX IF NOT EXISTS mb_ext_kitsu ON {BrowseTableName} (source_kitsu_id)
            WHERE source_kitsu_id IS NOT NULL
            """),

        ("mb_ext_mangaupdates", ["source_manga_updates_id"], $"""
            CREATE INDEX IF NOT EXISTS mb_ext_mangaupdates ON {BrowseTableName} (lower(source_manga_updates_id))
            WHERE source_manga_updates_id IS NOT NULL
            """),
    ];
    internal static void BuildBrowseIndexes(SqliteConnection conn, ILogger? logger = null, bool onlyMissing = false, Action<double>? progress = null) {
        using var tx = conn.BeginTransaction();

        var copied = !TableExists(conn, BrowseTableName, tx) || !BrowseTableComplete(conn, tx);
        if (copied) {
            var columns = CreateBrowseTable(conn, tx);
            Execute(conn, CopyIntoBrowseTable(columns, ranged: false), tx);
        }
        var present = ColumnTypes(conn, BrowseTableName, tx).Keys.ToHashSet(OrdIgnoreCase);
        var definitions = IndexDefinitions();
        var totalWeight = (copied ? CopyWeight : 0) + definitions.Length + AnalyzeWeight;
        var doneWeight = copied ? CopyWeight : 0.0;
        progress?.Invoke(doneWeight / totalWeight);
        var existing = onlyMissing ? IndexesOf(conn, tx) : [];
        if (!onlyMissing) foreach (var name in BrowseIndexNames) Execute(conn, $"DROP INDEX IF EXISTS {name}", tx);
        List<string> builtNames = [];
        foreach (var (name, columns, sql) in definitions) {
            doneWeight += 1;
            if (existing.Contains(name)) continue;
            var missing = GateColumns.Concat(columns).Where(c => !present.Contains(c)).ToList();
            if (missing.Count > 0) {
                logger?.LogWarning(
                    "Skipping MangaBaka browse index {Index}: the dump has no {Columns} column(s). " + "The matching Discover rail will fall back to a full scan.",
                    name, string.Join(", ", missing));
                continue;
            }
            Execute(conn, sql, tx);
            builtNames.Add(name);
            progress?.Invoke(doneWeight / totalWeight);
        }

        foreach (var name in builtNames) Execute(conn, $"ANALYZE {name}", tx);
        tx.Commit();
        progress?.Invoke(1);
    }

    const double CopyWeight = 40;
    const double AnalyzeWeight = 2;
    static bool BrowseTableComplete(SqliteConnection conn, SqliteTransaction? tx) {
        var have = ColumnTypes(conn, BrowseTableName, tx);
        return ColumnTypes(conn, "series", tx).Keys.Where(c => BrowseColumns.Contains(c, OrdIgnoreCase))
            .All(have.ContainsKey);
    }

    static HashSet<string> SeriesColumns(SqliteConnection conn, SqliteTransaction? tx) =>
        ColumnTypes(conn, "series", tx).Keys.ToHashSet(OrdIgnoreCase);
    static HashSet<string> IndexesOf(SqliteConnection conn, SqliteTransaction? tx = null) {
        var existing = new HashSet<string>(OrdIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index'";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) existing.Add(reader.GetString(0));
        return existing;
    }

    public async Task<bool> EnsureBrowseIndexesAsync(CancellationToken ct = default) {
        if (!File.Exists(options.DatabasePath)) return false;
        await using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Pooling=False");
        await conn.OpenAsync(ct);

        var expected = BuildableIndexNames(conn);
        var existing = IndexesOf(conn);
        var hasTable = TableExists(conn, BrowseTableName, null);
        var browseDone = hasTable && BrowseTableComplete(conn, null) && expected.IsSubsetOf(existing);
        var franchiseDone = !FranchiseGraph.HasEdgeColumns(SeriesColumns(conn, null))
            || TableExists(conn, FranchiseGraph.TableName, null);

        if (browseDone && franchiseDone) return false;
        var started = UtcNow;
        if (!browseDone) {
            logger.LogInformation(
                "Backfilling the MangaBaka browse table ({State}, {Existing} of {Expected} indexes present)…",
                hasTable ? "table present" : "table missing", expected.Count(existing.Contains), expected.Count);
            Interruptible(conn, ct, () => BuildBrowseIndexes(conn, logger, onlyMissing: true));
        }
        if (!franchiseDone) {
            logger.LogInformation("Backfilling the MangaBaka franchise table…");
            Interruptible(conn, ct, () => {
                var builder = new FranchiseGraph.Builder();
                using (var cmd = conn.CreateCommand()) {
                    cmd.CommandText = FranchiseGraph.EdgeQuery("series", ranged: false);
                    cmd.CommandTimeout = 600;
                    builder.Add(cmd);
                }
                using var tx = conn.BeginTransaction();
                FranchiseGraph.Write(conn, tx, builder);
                tx.Commit();
            });
        }
        logger.LogInformation("MangaBaka browse and franchise tables backfilled in {Elapsed:F1}s", (UtcNow - started).TotalSeconds);
        return true;
    }

    internal static void BuildSearchIndex(
        SqliteConnection conn, Action<double>? progress = null, bool withBrowseTable = false,
        bool withFranchiseTable = false, Action? dropScanned = null) {
        Execute(conn, $"DROP TABLE IF EXISTS {SearchTableName}");
        Execute(conn, $"CREATE VIRTUAL TABLE {SearchTableName} USING fts5(title, series_id UNINDEXED, tokenize='unicode61 remove_diacritics 2')");
        long first = 0, last = -1;
        using (var range = conn.CreateCommand()) {

            range.CommandText = "SELECT (SELECT MIN(rowid) FROM series), (SELECT MAX(rowid) FROM series)";
            using var reader = range.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0)) {
                first = reader.GetInt64(0);
                last = reader.GetInt64(1);
            }
        }
        using var tx = conn.BeginTransaction();
        var commands = new List<SqliteCommand> {
            ChunkCommand(conn, tx, $"""
                INSERT INTO {SearchTableName} (series_id, title)
                SELECT s.id, t.value
                FROM series s, json_each(json_array(
                    CAST(s.title AS TEXT), CAST(s.native_title AS TEXT), CAST(s.romanized_title AS TEXT))) t
                WHERE s.state = 'active' AND s.rowid BETWEEN $lo AND $hi AND t.value IS NOT NULL
                """),

            ChunkCommand(conn, tx, $"""
                INSERT INTO {SearchTableName} (series_id, title)
                SELECT s.id, json_extract(je.value, '$.title')
                FROM series s, json_each(s.titles) je
                WHERE s.state = 'active' AND s.titles IS NOT NULL AND s.rowid BETWEEN $lo AND $hi
                  AND json_extract(je.value, '$.title') IS NOT NULL
                """),
        };
        if (withBrowseTable) commands.Add(ChunkCommand(conn, tx, CopyIntoBrowseTable(CreateBrowseTable(conn, tx), ranged: true)));

        var franchise = withFranchiseTable && FranchiseGraph.HasEdgeColumns(SeriesColumns(conn, tx))
            ? new FranchiseGraph.Builder()
            : null;
        using var edges = franchise is null ? null : ChunkCommand(conn, tx, FranchiseGraph.EdgeQuery("series", ranged: true));

        try {
            var span = (double)(last - first + 1);
            var chunks = 0;
            for (var start = first; start <= last; start += SearchChunkRows) {
                var end = Min(last, start + SearchChunkRows - 1);
                foreach (var cmd in commands) {
                    cmd.Parameters["$lo"].Value = start;
                    cmd.Parameters["$hi"].Value = end;
                    cmd.ExecuteNonQuery();
                }
                if (edges is not null) {
                    edges.Parameters["$lo"].Value = start;
                    edges.Parameters["$hi"].Value = end;
                    franchise!.Add(edges);
                }
                if (dropScanned is not null && ++chunks % DropEveryChunks == 0) dropScanned();
                progress?.Invoke((end - first + 1) / span);
            }
            if (franchise is not null) FranchiseGraph.Write(conn, tx, franchise);
            tx.Commit();
        } finally { foreach (var cmd in commands) cmd.Dispose(); }
        progress?.Invoke(1);
    }

    static SqliteCommand ChunkCommand(SqliteConnection conn, SqliteTransaction tx, string sql) {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.CommandTimeout = 600;
        cmd.Parameters.Add("$lo", SqliteType.Integer);
        cmd.Parameters.Add("$hi", SqliteType.Integer);
        return cmd;
    }

    const long SearchChunkRows = 10_000;
    internal const int DropEveryChunks = 2;
    async Task SwapIntoPlaceAsync(string stagingPath, CancellationToken ct) {

        SqliteConnection.ClearAllPools();
        for (var attempt = 1; ; attempt++)
            try {

                foreach (var suffix in new[] { "-journal", "-wal", "-shm" }) File.Delete(options.DatabasePath + suffix);
                File.Move(stagingPath, options.DatabasePath, overwrite: true);
                return;
            } catch (IOException) when (attempt < 15) { await Task.Delay(Secs(2), ct); }
    }

    static object? Scalar(SqliteConnection conn, string sql) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;
        return cmd.ExecuteScalar();
    }

    static void Execute(SqliteConnection conn, string sql, SqliteTransaction? tx = null) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.CommandTimeout = 600;
        cmd.ExecuteNonQuery();
    }

    static void DeleteStaging(string stagingPath) {
        foreach (var path in new[] { stagingPath, stagingPath + "-journal" })
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class StallTimeoutStream(Stream inner, TimeSpan? stall = null, TimeProvider? time = null) : Stream {
    public static readonly TimeSpan DefaultStall = Secs(60);
    readonly TimeSpan _stall = stall ?? DefaultStall;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    CancellationTokenSource? _timer;
    CancellationTokenSource? _quiet;
    CancellationToken _linkedTo;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {

        if (_timer is null || _quiet is null || ct != _linkedTo || _quiet.IsCancellationRequested) {
            _quiet?.Dispose();
            _timer?.Dispose();
            _timer = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time ?? TimeProvider.System);
            _quiet = CancellationTokenSource.CreateLinkedTokenSource(ct, _timer.Token);
            _linkedTo = ct;
        }
        _timer.CancelAfter(_stall);
        try {
            var read = await inner.ReadAsync(buffer, _quiet.Token);
            _timer.CancelAfter(Timeout.InfiniteTimeSpan);
            return read;
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new TimeoutException($"Download stalled: no data for {_stall.TotalSeconds:F0} s");
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) {
        if (disposing) {
            _quiet?.Dispose();
            _timer?.Dispose();
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class HashingReadStream(Stream inner, IncrementalHash hash, Action<long>? onProgress = null) : Stream {
    long _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) {
        var read = inner.Read(buffer, offset, count);
        if (read > 0) {
            hash.AppendData(buffer, offset, read);
            _read += read;
            onProgress?.Invoke(_read);
        }
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
        var read = await inner.ReadAsync(buffer, ct);
        if (read > 0) {
            hash.AppendData(buffer.Span[..read]);
            _read += read;
            onProgress?.Invoke(_read);
        }
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
