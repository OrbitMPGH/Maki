namespace Maki.Metadata.Tests;
public class FeelVectorInstallerTests : IDisposable {
    private readonly TempDir _dir = new();
    private readonly string _dbPath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();
    public FeelVectorInstallerTests() { _dbPath = Combine(_dir, "feel-vectors.db"); }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();GC.SuppressFinalize(this);
    }
    [Theory] [InlineData("user_entry")]
    [InlineData("user_state")]
    [InlineData("pending_user")]
    public void RefusesPerUserReadingTables(string table) {
        var path = Build(extraTable: $"CREATE TABLE {table} (user_id INTEGER)");
        var ex = Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path));
        Contains("per-user", ex.Message);
    }
    [Theory] [InlineData("1,2,3")]
    [InlineData("")]
    public void RefusesFoldLimitedOrUnlabeledEvaluationBuild(string fold) { var path = Build(trainingFold: fold); var ex = Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path)); Contains("fold-limited", ex.Message); }
    [Fact] public void RefusesMissingDimensionBadWidthBadScaleAndTruncatedFiles() {
        Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(dimensions: null)));
        Contains("bytes wide", Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(vectorBytes: 7))).Message);
        Contains("bytes wide", Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(nullVectorRows: 2))).Message);
        Contains("no usable scale", Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(nullScaleRows: 3))).Message);
        Contains("no usable scale", Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(zeroScaleRows: 2))).Message);
        Contains("only 10 vectors", Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(rows: 10))).Message);
    }
    [Theory] [InlineData("CREATE TABLE reader_stats (reader INTEGER, series INTEGER)")]
    [InlineData("CREATE VIEW extra AS SELECT id FROM item_vectors")]
    public void RefusesAnythingPastItsTwoTables(string extra) { var path = Build(extraTable: extra); var ex = Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path)); Contains("more than 'item_vectors' and 'meta'", ex.Message); }
    [Fact] public void AcceptsAnIndexOnItsOwnTable() { var path = Build(extraTable: "CREATE INDEX ix_scale ON item_vectors (scale)"); Equal(1200, FeelVectorInstaller.ValidateStaged(path)); }
    [Theory] [InlineData(4)]
    [InlineData(100000)]
    public void RefusesAnImplausibleWidth(int dimensions) { var path = Build(dimensions: dimensions, vectorBytes: Math.Min(dimensions, 64)); var ex = Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path)); Contains("dimensions, outside", ex.Message); }
    [Fact] public void AcceptsTheBuiltWidth() { Equal(1200, FeelVectorInstaller.ValidateStaged(Build(dimensions: 256))); }
    [Fact] public async Task InstallsValidArtifactAndRecordsTimestamp() {
        Publish(Build());
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(1200, result.ItemCount);
        True(File.Exists(_dbPath));
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsFeelVectorsGeneratedAt));
        var second = await Installer().InstallAsync(ct: CancellationToken.None);
        False(second.Installed);
        Equal("install.feelVectors.current", second.Reason);
    }
    [Fact] public async Task KillSwitchStopsDownloadBeforeAnyRequest() {
        Publish(Build());
        await _settings.SetAsync(SettingKeys.RecommendationsFeelVectors, "false");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.feelVectors.disabled", result.Reason);
        Equal(0, _handler.Requests);
        False(File.Exists(_dbPath));
    }
    [Fact] public async Task ManifestFoldLimitedBuildIsRefusedBeforeDownload() {
        Publish(Build(), manifestFold: "1,2,3");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.feelVectors.evaluationBuild", result.Reason);
        Equal(1, _handler.Requests);
        False(File.Exists(_dbPath));
    }
    [Fact] public async Task ChecksumMismatchRefusesInstallAndLeavesNoFile() { Publish(Build(), overrideSha: new string('0', 64)); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("checksum mismatch", result.Reason); False(File.Exists(_dbPath)); }
    private FeelVectorInstaller Installer() {
        var embOptions = new EmbeddingOptions(Combine(_dir, "embeddings.db"), Combine(_dir, "models"), Combine(_dir, "cache"), EmbeddingModelProfile.Base);
        var dumpOptions = new MangaBakaDumpOptions(Combine(_dir, "mangabaka.db"), Combine(_dir, "cache"));
        var feelOptions = new FeelVectorOptions(_dbPath, Combine(_dir, "staging"));
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: feelOptions);
        return new FeelVectorInstaller(new StubFactory(_handler), feelOptions, cache, _settings, NullLogger<FeelVectorInstaller>.Instance);
    }
    private void Publish(string dbPath, string manifestFold = "all", string? overrideSha = null) {
        var archivePath = Combine(_dir, "feel-vectors.db.zst");
        using (var src = File.OpenRead(dbPath))
        using (var dst = File.Create(archivePath))
        using (var comp = new CompressionStream(dst, level: 3)) { src.CopyTo(comp); }
        var archiveBytes = File.ReadAllBytes(archivePath);
        var sha = overrideSha ?? Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var archiveUrl = "https://example.test/feel-vectors.db.zst";
        var manifest = new { schemaVersion = 1, itemCount = 1200, dimensions = 16, trainedReaders = 50000, trainingFold = manifestFold, generatedAt = Utc(2026, 11, 29, 12, 0, 0), sizeBytes = archiveBytes.Length, sha256 = sha, url = archiveUrl, };
        var manifestUrl = $"https://github.com/OrbitMPGH/Maki/releases/download/{FeelVectorInstaller.ReleaseTag}/manifest.json";
        _handler.Responses[manifestUrl] = UTF8.GetBytes(JsonSerializer.Serialize(manifest));
        _handler.Responses[archiveUrl] = archiveBytes;
    }
    private string Build(int rows = 1200, int? dimensions = 16, string trainingFold = "all", string? extraTable = null, int? vectorBytes = null, int nullScaleRows = 0, int zeroScaleRows = 0, int nullVectorRows = 0) {
        var path = Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        Execute(conn, "CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL, vec BLOB)");
        Execute(conn, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        if (extraTable is not null) { Execute(conn, extraTable); }
        using (var tx = conn.BeginTransaction()) {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO item_vectors (id, scale, vec) VALUES ($i, $s, $v)";
            var pi = cmd.Parameters.Add("$i", SqliteType.Integer);
            var ps = cmd.Parameters.Add("$s", SqliteType.Real);
            var pv = cmd.Parameters.Add("$v", SqliteType.Blob);
            for (var i = 0; i < rows; i++) { pi.Value = i + 1; ps.Value = i < nullScaleRows ? DBNull.Value : i < nullScaleRows + zeroScaleRows ? 0.0 : 0.01; pv.Value = i < nullVectorRows ? DBNull.Value : new byte[vectorBytes ?? dimensions ?? 16]; cmd.ExecuteNonQuery(); }
            tx.Commit();
        }
        using (var meta = conn.CreateCommand()) { meta.CommandText = "INSERT INTO meta (key, value) VALUES ('trainingFold', $f)"; meta.Parameters.AddWithValue("$f", trainingFold); meta.ExecuteNonQuery(); }
        if (dimensions is { } dims) { using var meta = conn.CreateCommand(); meta.CommandText = "INSERT INTO meta (key, value) VALUES ('dimensions', $d)"; meta.Parameters.AddWithValue("$d", dims.ToString(CultureInfo.InvariantCulture)); meta.ExecuteNonQuery(); }
        return path;
    }
    private static void Execute(SqliteConnection conn, string sql) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private sealed class FakeAppSettings : IAppSettings {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string? value, CancellationToken ct = default) { Values[key] = value; return CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken ct = default) { Values.Remove(key); return CompletedTask; }
        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default) => FromResult(Values.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!));
    }
    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class StubHandler : HttpMessageHandler {
        public Dictionary<string, byte[]> Responses { get; } = new(StringComparer.Ordinal);
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Interlocked.Increment(ref Requests);
            var url = request.RequestUri?.ToString() ?? "";
            if (!Responses.TryGetValue(url, out var body)) { return FromResult(new HttpResponseMessage(NotFound)); }
            return FromResult(new HttpResponseMessage(OK) { Content = new ByteArrayContent(body), });
        }
    }
}
