namespace Maki.Metadata.Tests;
public class EaseInstallerTests : IDisposable {
    private readonly TempDir _dir = new();
    private readonly string _tablePath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();
    public EaseInstallerTests() { _tablePath = Combine(_dir, "ease-table.db"); }
    [Fact] public async Task Installs_AValidTable_AndTheCacheReadsIt() {
        Publish(Build());
        var cache = Cache();
        Null(await cache.GetAsync());
        var result = await Installer(cache).InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(EaseInstaller.MinWeights, result.WeightCount);
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsEaseGeneratedAt));
        var table = await cache.GetAsync();
        NotNull(table);
        Equal(EaseInstaller.MinWeights, table.WeightCount);
    }
    [Fact] public async Task TheKillSwitch_StopsTheDownload_BeforeAnyRequest() {
        Publish(Build());
        await _settings.SetAsync(SettingKeys.RecommendationsEase, "false");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.ease.disabled", result.Reason);
        Equal(0, _handler.Requests);
        False(File.Exists(_tablePath));
    }
    [Fact] public async Task AMissingManifest_IsTheNormalState_NotAnError() { var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Equal("install.ease.manifestUnavailable", result.Reason); }
    [Fact] public async Task AFoldLimitedManifest_IsRefused_WithoutDownloading() { Publish(Build(), manifestFold: "1,2,3"); var result = await Installer().InstallAsync(ct: CancellationToken.None); Equal("install.ease.evaluationBuild", result.Reason); Equal(1, _handler.Requests); }
    [Fact] public async Task AFileThatDoesNotSayWhoItWasTrainedOn_IsRefused() { Publish(Build(trainingFold: "")); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("which readers", result.Reason); False(File.Exists(_tablePath)); }
    [Fact] public async Task AFoldLimitedFile_IsRefused_EvenWhenTheManifestSaysAll() { Publish(Build(trainingFold: "1,2,3")); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("fold-limited", result.Reason); False(File.Exists(_tablePath)); }
    [Fact] public async Task AFileHoldingPerUserReadingRows_IsRefused() {
        Publish(Build(extraTable: "CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT)"));
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Contains("per-user reading tables", result.Reason);
        False(File.Exists(_tablePath));
    }
    [Fact] public async Task AChecksumMismatch_IsRefused() { Publish(Build(), sha256: new string('0', 64)); var result = await Installer().InstallAsync(ct: CancellationToken.None); Contains("checksum mismatch", result.Reason); False(File.Exists(_tablePath)); }
    [Fact] public async Task ANewerSchema_IsRefused() { Publish(Build(), schemaVersion: EaseInstaller.SupportedSchemaVersion + 1); Equal("install.ease.schemaNewer", (await Installer().InstallAsync(ct: CancellationToken.None)).Reason); }
    [Fact] public async Task ATruncatedManifest_IsRefused() { Publish(Build(), advertised: 10); Equal("install.ease.truncated", (await Installer().InstallAsync(ct: CancellationToken.None)).Reason); }
    [Fact] public async Task ASecondRun_IsCurrent_UnlessForced() {
        Publish(Build());
        var installer = Installer();
        True((await installer.InstallAsync(ct: CancellationToken.None)).Installed);
        Equal("install.ease.current", (await installer.InstallAsync(ct: CancellationToken.None)).Reason);
        True((await installer.InstallAsync(force: true, ct: CancellationToken.None)).Installed);
    }
    [Fact] public void ValidateStaged_RefusesASmallFile_SelfWeightsAndEmptyWeights() {
        Contains("only 10 weights", Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(Build(rows: 10))).Message);
        Contains("self-weights", Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(Build(selfRows: 2))).Message);
        Contains("missing, zero or non-finite", Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(Build(zeroRows: 2))).Message);
    }
    [Theory] [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e300)]
    public void ValidateStaged_RefusesWeightsTheTableWouldDrop(double bad) { Contains("non-finite", Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(Build(badRows: 2, badWeight: bad))).Message); }
    [Fact] public void ValidateStaged_RefusesAFileWithNoWeightTable() {
        var path = Combine(_dir, "empty.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) { conn.Open(); Execute(conn, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)"); }
        Contains("'weight'", Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(path)).Message);
    }
    private EaseCache Cache() => new(new EaseOptions(_tablePath, _dir), NullLogger<EaseCache>.Instance);
    private EaseInstaller Installer(EaseCache? cache = null) => new(new StubHttpClientFactory(_handler), new EaseOptions(_tablePath, _dir), cache ?? Cache(), _settings, NullLogger<EaseInstaller>.Instance);
    private static readonly Lazy<(byte[] DbBytes, byte[] ZstBytes, string ZstSha)> DefaultArtifact = new(() => { var tempPath = Combine(GetTempPath(), $"maki-ease-default-{Guid.NewGuid():N}.db"); try { BuildDbFile(tempPath, EaseInstaller.MinWeights, "all", null, 0, 0, 0, 0); var dbBytes = File.ReadAllBytes(tempPath); using var compressor = new Compressor(1);
            var zstBytes = compressor.Wrap(dbBytes).ToArray();
            var zstSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zstBytes));
            return (dbBytes, zstBytes, zstSha);
        } finally {
            try { File.Delete(tempPath); } catch (IOException) { }
        }
    });
    private string? _lastDefaultPath;
    private string Build(long rows = EaseInstaller.MinWeights, string trainingFold = "all", string? extraTable = null, int selfRows = 0, int zeroRows = 0, int badRows = 0, double badWeight = 0) {
        var path = Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        if (rows == EaseInstaller.MinWeights && trainingFold == "all" && extraTable is null && selfRows == 0 && zeroRows == 0 && badRows == 0) { File.WriteAllBytes(path, DefaultArtifact.Value.DbBytes); _lastDefaultPath = path; return path; }
        BuildDbFile(path, rows, trainingFold, extraTable, selfRows, zeroRows, badRows, badWeight);
        return path;
    }
    private static void BuildDbFile(string path, long rows, string trainingFold, string? extraTable, int selfRows, int zeroRows, int badRows, double badWeight) {
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            Execute(conn, "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;");
            Execute(conn, """
                CREATE TABLE weight (
                    seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL,
                    PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """);
            if (extraTable is not null) { Execute(conn, extraTable); }
            using (var tx = conn.BeginTransaction()) {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO weight VALUES ($s, $t, $w)";
                var s = cmd.Parameters.Add("$s", SqliteType.Integer);
                var t = cmd.Parameters.Add("$t", SqliteType.Integer);
                var w = cmd.Parameters.Add("$w", SqliteType.Real);
                for (var i = 0L; i < rows; i++) { s.Value = (i / 100) + 1; t.Value = 1_000_000 + (i % 100); w.Value = i < zeroRows ? 0.0 : i < zeroRows + badRows ? badWeight : (i % 2 == 0 ? 0.01 : -0.01); cmd.ExecuteNonQuery(); }
                for (var i = 0; i < selfRows; i++) { s.Value = 5_000_000 + i; t.Value = 5_000_000 + i; w.Value = 0.5; cmd.ExecuteNonQuery(); }
                tx.Commit();
            }
            using var meta = conn.CreateCommand();
            meta.CommandText = "INSERT INTO meta VALUES ('schemaVersion', '1'), ('trainingFold', $f), ('generatedAt', $g)";
            meta.Parameters.AddWithValue("$f", trainingFold);
            meta.Parameters.AddWithValue("$g", DateTime.UtcNow.ToString("O"));
            meta.ExecuteNonQuery();
        }
    }
    private void Publish(string path, string manifestFold = "all", string? sha256 = null, int schemaVersion = 1, long? advertised = null) {
        byte[] compressed;
        string defaultSha;
        if (string.Equals(path, _lastDefaultPath, Ordinal)) { compressed = DefaultArtifact.Value.ZstBytes; defaultSha = DefaultArtifact.Value.ZstSha; }
        else { using var compressor = new Compressor(1); compressed = compressor.Wrap(File.ReadAllBytes(path)).ToArray(); defaultSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed)); }
        _handler.Artifact = compressed;
        _handler.Manifest = UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion, weightCount = advertised ?? EaseInstaller.MinWeights, itemCount = 20000, trainedReaders = 20179, trainingFold = manifestFold, generatedAt = DateTime.UtcNow, sizeBytes = compressed.Length, sha256 = sha256 ?? defaultSha, url = "https://example.test/ease-table.db.zst", }));
    }
    private static void Execute(SqliteConnection conn, string sql) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class StubHandler : HttpMessageHandler {
        public byte[]? Manifest { get; set; }
        public byte[]? Artifact { get; set; }
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Interlocked.Increment(ref Requests);
            var body = request.RequestUri!.AbsoluteUri.EndsWith(".json", OrdinalIgnoreCase) ? Manifest : Artifact;
            return FromResult(body is null ? new HttpResponseMessage(NotFound) : new HttpResponseMessage(OK) { Content = new ByteArrayContent(body) });
        }
    }
}
