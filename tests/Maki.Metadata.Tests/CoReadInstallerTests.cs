using ZstdSharp;
namespace Maki.Metadata.Tests;
public class CoReadInstallerTests : IDisposable {
    private readonly string _dir;
    private readonly string _graphPath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();
    public CoReadInstallerTests() { _dir = Path.Combine(Path.GetTempPath(), "maki-coread-install-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); _graphPath = Path.Combine(_dir, "coread-edges.db"); }
    [Fact] public async Task Installs_AValidArtifact() {
        Publish(pairs: 2000); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.True(result.Installed, result.Reason); Assert.Equal(2000, result.PairCount); Assert.True(File.Exists(_graphPath));
        Assert.NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsCoReadGeneratedAt));
    }
    [Fact] public async Task InstalledGraph_IsImmediatelyReadable() { Publish(pairs: 2000); var cache = Cache(); Assert.Null(await cache.GetAsync()); Assert.True((await Installer(cache).InstallAsync(ct: CancellationToken.None)).Installed); var graph = await cache.GetAsync(); Assert.NotNull(graph); Assert.Equal(2000 * 2, graph.EdgeCount); }
    [Fact] public async Task Refuses_AFileHoldingPerUserReadingRows() { PublishWorkingDatabase(); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("per-user reading tables", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task Refuses_AFileHoldingPerUserRows_EvenWhenItAlsoHasAValidPairTable() {
        PublishWorkingDatabase(withPairTable: true, pairs: 2000); var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None); Assert.False(result.Installed);
        Assert.Contains("per-user reading tables", result.Reason); Assert.False(File.Exists(_graphPath));
    }
    [Fact] public async Task Refuses_AnArtifactWithMissingOrNonPositiveStrengths() { Publish(pairs: 2000, nullStrengthRows: 2); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("missing or non-positive", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task Refuses_AnArtifactWithZeroStrengths() { Publish(pairs: 2000, zeroStrengthRows: 3); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("missing or non-positive", result.Reason); }
    [Fact] public async Task Refuses_AGraphBuiltWithoutSomeOfTheReaders() { Publish(pairs: 2000, trainingFold: "1,2,3"); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("fold-limited", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task Installs_AGraphThatSaysItSawEveryReader() { Publish(pairs: 2000, trainingFold: "all"); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.True(result.Installed); }
    [Fact] public async Task Refuses_AnArtifactWithSelfPairs() { Publish(pairs: 2000, selfPairRows: 3); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("self-pair", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task Refuses_AnArtifactMuchSmallerThanAdvertised() { Publish(pairs: 2000, advertisedPairs: 100_000); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("well short", result.Reason); }
    [Fact] public async Task Refuses_ANewerSchemaThanThisBuildReads() {
        Publish(pairs: 2000, schemaVersion: CoReadInstaller.SupportedSchemaVersion + 1); var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None); Assert.False(result.Installed);
        Assert.Equal("install.graph.schemaNewer", result.Reason); Assert.False(File.Exists(_graphPath));
    }
    [Fact] public async Task Refuses_WhenTheChecksumDoesNotMatch() { Publish(pairs: 2000, sha256Override: new string('a', 64)); var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("checksum mismatch", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact]
    public async Task Skips_WhenTheGraphIsAlreadyCurrent() { Publish(pairs: 2000); var installer = Installer(); Assert.True((await installer.InstallAsync(ct: CancellationToken.None)).Installed); var second = await installer.InstallAsync(ct: CancellationToken.None); Assert.False(second.Installed); Assert.Equal("install.coread.current", second.Reason); }
    [Fact] public async Task Force_ReinstallsEvenWhenCurrent() { Publish(pairs: 2000); var installer = Installer(); await installer.InstallAsync(ct: CancellationToken.None); Assert.True((await installer.InstallAsync(force: true, ct: CancellationToken.None)).Installed); }
    [Fact]
    public async Task Skips_WhenTheChannelIsTurnedOff() { Publish(pairs: 2000); _settings.Values[SettingKeys.RecommendationsCoRead] = "false"; var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None); Assert.False(result.Installed); Assert.Equal("install.coread.disabled", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task ItsOwnSwitch_NotTheCoRecommendationOne() { Publish(pairs: 2000); _settings.Values[SettingKeys.RecommendationsCoGraph] = "false"; Assert.True((await Installer().InstallAsync(ct: CancellationToken.None)).Installed); }
    [Fact] public async Task Skips_WhenNothingIsPublished() { _handler.ManifestStatus = HttpStatusCode.NotFound; var result = await Installer().InstallAsync(ct: CancellationToken.None); Assert.False(result.Installed); Assert.Contains("manifest", result.Reason); Assert.False(File.Exists(_graphPath)); }
    [Fact] public async Task ASecondInstall_WhileOneIsDownloading_IsTurnedAway() {
        Publish(pairs: 2000); var release = new TaskCompletionSource(); _handler.ArtifactStarted = new TaskCompletionSource(); _handler.ArtifactBlock = release.Task; var installer = Installer();
        var first = installer.InstallAsync(ct: CancellationToken.None); await _handler.ArtifactStarted.Task; var second = await installer.InstallAsync(force: true, ct: CancellationToken.None); release.SetResult();
        Assert.False(second.Installed); Assert.Equal("install.alreadyRunning", second.Reason); Assert.True((await first).Installed);
    }
    [Fact] public async Task Tolerates_AManifestWithAByteOrderMark() { Publish(pairs: 2000, withBom: true); Assert.True((await Installer().InstallAsync(ct: CancellationToken.None)).Installed); }
    private CoReadCache Cache() => new(new CoReadOptions(_graphPath, _dir), NullLogger<CoReadCache>.Instance);
    private CoReadInstaller Installer(CoReadCache? cache = null) => new(new StubHttpClientFactory(_handler), new CoReadOptions(_graphPath, _dir), cache ?? Cache(), _settings, NullLogger<CoReadInstaller>.Instance);
    private void Publish(int pairs, long? advertisedPairs = null, int schemaVersion = 1, int nullStrengthRows = 0, int zeroStrengthRows = 0, int selfPairRows = 0, string? sha256Override = null, bool withBom = false, string? trainingFold = null) {
        var sourcePath = Path.Combine(_dir, $"artifact-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={sourcePath};Pooling=False")) {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;\n" + PairSchema + """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """;
            create.ExecuteNonQuery(); InsertPairs(conn, pairs, nullStrengthRows, zeroStrengthRows, selfPairRows);
            using var meta = conn.CreateCommand();
            meta.CommandText =
                "INSERT INTO meta (key, value) VALUES ('schemaVersion', $s), ('generatedAt', $at)";
            meta.Parameters.AddWithValue("$s", schemaVersion.ToString()); meta.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O")); meta.ExecuteNonQuery();
            if (trainingFold is not null) { using var fold = conn.CreateCommand(); fold.CommandText = "INSERT INTO meta (key, value) VALUES ('trainingFold', $f)"; fold.Parameters.AddWithValue("$f", trainingFold); fold.ExecuteNonQuery(); }
        }
        SqliteConnection.ClearAllPools(); PublishBytes(File.ReadAllBytes(sourcePath), pairs + selfPairRows, advertisedPairs, schemaVersion, sha256Override, withBom);
    }
    private void PublishWorkingDatabase(bool withPairTable = false, int pairs = 0) {
        var sourcePath = Path.Combine(_dir, $"working-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={sourcePath};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE user_entry (
                    user_id INTEGER NOT NULL, media_id INTEGER NOT NULL,
                    score INTEGER, status TEXT);
                CREATE TABLE user_state (user_id INTEGER PRIMARY KEY, status TEXT, entries INTEGER);
                CREATE TABLE pending_user (user_id INTEGER PRIMARY KEY);
                CREATE TABLE cooccurrence (
                    a_id INTEGER, b_id INTEGER, support INTEGER, strength REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO user_entry VALUES (7, 30002, 90, 'COMPLETED');
                INSERT INTO meta (key, value) VALUES ('schemaVersion', '1');
                """ + (withPairTable ? PairSchema : string.Empty);
            cmd.ExecuteNonQuery();
            if (withPairTable && pairs > 0) { InsertPairs(conn, pairs, 0, 0, 0); }
        }
        SqliteConnection.ClearAllPools(); PublishBytes(File.ReadAllBytes(sourcePath), Math.Max(pairs, 50_000), null, 1, null, withBom: false);
    }
    private const string PairSchema = """
        CREATE TABLE pair (
            a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
            support INTEGER NOT NULL DEFAULT 3, strength REAL,
            PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
        """;
    private static void InsertPairs(SqliteConnection conn, int pairs, int nullStrengthRows, int zeroStrengthRows, int selfPairRows) {
        using var tx = conn.BeginTransaction();
        using var insert = conn.CreateCommand();
        insert.Transaction = tx; insert.CommandText = "INSERT INTO pair (a_id, b_id, strength) VALUES ($a, $b, $s)"; var a = insert.Parameters.Add("$a", SqliteType.Integer); var b = insert.Parameters.Add("$b", SqliteType.Integer);
        var st = insert.Parameters.Add("$s", SqliteType.Real);
        for (var i = 0; i < pairs; i++) {
            a.Value = i + 1; b.Value = 1_000_000 + i;
            if (i < nullStrengthRows) { st.Value = DBNull.Value; }
            else if (i < nullStrengthRows + zeroStrengthRows) { st.Value = 0.0; }
            else { st.Value = 0.01 + (i % 50 * 0.001); }
            insert.ExecuteNonQuery();
        }
        for (var i = 0; i < selfPairRows; i++) { a.Value = 5_000_000 + i; b.Value = 5_000_000 + i; st.Value = 0.5; insert.ExecuteNonQuery(); }
        tx.Commit();
    }
    private void PublishBytes(byte[] raw, long pairCount, long? advertisedPairs, int schemaVersion, string? sha256Override, bool withBom) {
        using var compressor = new Compressor(1);
        var compressed = compressor.Wrap(raw).ToArray(); _handler.Artifact = compressed;
        var manifest = JsonSerializer.Serialize(new { schemaVersion, pairCount = advertisedPairs ?? pairCount, seriesCount = pairCount * 2, userCount = 8828, generatedAt = DateTime.UtcNow, fileName = "coread-edges.db.zst", sizeBytes = compressed.Length, sha256 = sha256Override ?? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed)),
            url = "https://example.test/coread-edges.db.zst",
        });
        _handler.Manifest = withBom ? [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(manifest)] : Encoding.UTF8.GetBytes(manifest);
    }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class StubHandler : HttpMessageHandler {
        public byte[]? Manifest { get; set; }
        public byte[]? Artifact { get; set; }
        public HttpStatusCode ManifestStatus { get; set; } = HttpStatusCode.OK;
        public TaskCompletionSource? ArtifactStarted { get; set; }
        public Task? ArtifactBlock { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var isManifest = request.RequestUri!.AbsoluteUri.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            if (isManifest) {
                if (ManifestStatus != HttpStatusCode.OK || Manifest is null) { return new HttpResponseMessage(HttpStatusCode.NotFound); }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest), };
            }
            ArtifactStarted?.TrySetResult();
            if (ArtifactBlock is not null) { await ArtifactBlock; }
            return Artifact is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Artifact) };
        }
    }
}
