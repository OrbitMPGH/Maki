namespace Maki.Metadata.Tests;
public class RecoGraphInstallerTests : IDisposable {
    private readonly TempDir _dir = new();
    private readonly string _graphPath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();
    public RecoGraphInstallerTests() { _graphPath = Combine(_dir, "reco-edges.db"); }
    [Fact] public async Task Installs_AValidArtifact() {
        Publish(pairs: 2000);
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(2000, result.PairCount);
        True(File.Exists(_graphPath));
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsCoGraphGeneratedAt));
    }
    [Fact] public async Task InstalledGraph_IsImmediatelyReadable() {
        Publish(pairs: 2000);
        var cache = Cache();
        Null(await cache.GetAsync());
        var before = cache.Generation;
        True((await Installer(cache).InstallAsync(ct: CancellationToken.None)).Installed);
        var graph = await cache.GetAsync();
        NotNull(graph);
        Equal(2000 * 2, graph.EdgeCount);
        NotEqual(before, cache.Generation);
    }
    [Fact] public async Task Refuses_TheFetchersWorkingDatabase() { PublishWorkingDatabase(); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("no 'pair' table", result.Reason); False(File.Exists(_graphPath)); }
    [Fact] public async Task Refuses_AnArtifactWithNegativeVotes() { Publish(pairs: 2000, negativeVoteRows: 3); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("negative vote", result.Reason); False(File.Exists(_graphPath)); }
    [Fact] public async Task Refuses_AnArtifactMuchSmallerThanAdvertised() { Publish(pairs: 2000, advertisedPairs: 100_000); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("well short", result.Reason); }
    [Fact] public async Task Refuses_ANewerSchemaThanThisBuildReads() {
        Publish(pairs: 2000, schemaVersion: RecoGraphInstaller.SupportedSchemaVersion + 1);
        var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.graph.schemaNewer", result.Reason);
        False(File.Exists(_graphPath));
    }
    [Fact] public async Task Refuses_WhenTheChecksumDoesNotMatch() { Publish(pairs: 2000, sha256Override: new string('a', 64)); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("checksum mismatch", result.Reason); False(File.Exists(_graphPath)); }
    [Fact]
    public async Task Skips_WhenTheGraphIsAlreadyCurrent() { Publish(pairs: 2000); var installer = Installer(); True((await installer.InstallAsync(ct: CancellationToken.None)).Installed); var second = await installer.InstallAsync(ct: CancellationToken.None); False(second.Installed); Equal("install.recoGraph.current", second.Reason); }
    [Fact] public async Task Force_ReinstallsEvenWhenCurrent() { Publish(pairs: 2000); var installer = Installer(); await installer.InstallAsync(ct: CancellationToken.None); var forced = await installer.InstallAsync(force: true, ct: CancellationToken.None); True(forced.Installed, forced.Reason); }
    [Fact] public async Task Force_StillRespectsValidation() { Publish(pairs: 2000, selfPairRows: 1); var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None); False(result.Installed); Contains("self-pair", result.Reason); }
    [Fact] public async Task Skips_WhenTheChannelIsTurnedOff() {
        Publish(pairs: 2000);
        _settings.Values[SettingKeys.RecommendationsCoGraph] = "false";
        var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.recoGraph.disabled", result.Reason);
        False(File.Exists(_graphPath));
    }
    [Fact] public async Task Skips_WhenNothingIsPublished() { _handler.ManifestStatus = NotFound; var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("manifest", result.Reason); False(File.Exists(_graphPath)); }
    [Fact] public async Task Installs_OverAHandPlacedFileWithNoMarker() { await File.WriteAllTextAsync(_graphPath, "hand-placed, provenance unknown"); Publish(pairs: 2000); var result = await Installer().InstallAsync(ct: CancellationToken.None); True(result.Installed, result.Reason); }
    [Fact] public async Task Tolerates_AManifestWithAByteOrderMark() { Publish(pairs: 2000, withBom: true); var result = await Installer().InstallAsync(ct: CancellationToken.None); True(result.Installed, result.Reason); }
    private RecoGraphCache Cache() => new(new RecoGraphOptions(_graphPath, _dir), NullLogger<RecoGraphCache>.Instance);
    private RecoGraphInstaller Installer(RecoGraphCache? cache = null) => new(new StubHttpClientFactory(_handler), new RecoGraphOptions(_graphPath, _dir), cache ?? Cache(), _settings, NullLogger<RecoGraphInstaller>.Instance);
    private void Publish(int pairs, long? advertisedPairs = null, int schemaVersion = 1, int negativeVoteRows = 0, int selfPairRows = 0, string? sha256Override = null, bool withBom = false) {
        var sourcePath = Combine(_dir, $"artifact-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={sourcePath};Pooling=False")) {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL DEFAULT 0, mal_votes INTEGER NOT NULL DEFAULT 0,
                    directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """;
            create.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO pair (a_id, b_id, anilist_votes) VALUES ($a, $b, $v)";
            var a = insert.Parameters.Add("$a", SqliteType.Integer);
            var b = insert.Parameters.Add("$b", SqliteType.Integer);
            var v = insert.Parameters.Add("$v", SqliteType.Integer);
            for (var i = 0; i < pairs; i++) { a.Value = i + 1; b.Value = 1_000_000 + i; v.Value = i < negativeVoteRows ? -1 : (i % 50) + 1; insert.ExecuteNonQuery(); }
            for (var i = 0; i < selfPairRows; i++) { a.Value = 5_000_000 + i; b.Value = 5_000_000 + i; v.Value = 3; insert.ExecuteNonQuery(); }
            using var meta = conn.CreateCommand();
            meta.Transaction = tx;
            meta.CommandText =
                "INSERT INTO meta (key, value) VALUES ('schemaVersion', $s), ('generatedAt', $at)";
            meta.Parameters.AddWithValue("$s", schemaVersion.ToString());
            meta.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
            meta.ExecuteNonQuery();
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();
        PublishBytes(File.ReadAllBytes(sourcePath), pairs + selfPairRows, advertisedPairs, schemaVersion, sha256Override, withBom);
    }
    private void PublishWorkingDatabase() {
        var sourcePath = Combine(_dir, $"working-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={sourcePath};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE edge (
                    provider TEXT NOT NULL, from_id INTEGER NOT NULL,
                    to_id INTEGER NOT NULL, votes INTEGER NOT NULL);
                CREATE TABLE fetch_state (provider TEXT, remote_id INTEGER, status TEXT);
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        PublishBytes(File.ReadAllBytes(sourcePath), 50_000, null, 1, null, withBom: false);
    }
    private void PublishBytes(byte[] raw, long pairCount, long? advertisedPairs, int schemaVersion, string? sha256Override, bool withBom) {
        using var compressor = new Compressor(1);
        var compressed = compressor.Wrap(raw).ToArray();
        _handler.Artifact = compressed;
        var manifest = JsonSerializer.Serialize(new { schemaVersion, pairCount = advertisedPairs ?? pairCount, seriesCount = pairCount * 2, providers = "anilist", generatedAt = DateTime.UtcNow, fileName = "reco-edges.db.zst", sizeBytes = compressed.Length, sha256 = sha256Override ?? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed)),
            url = "https://example.test/reco-edges.db.zst",
        });
        _handler.Manifest = withBom ? [.. UTF8.GetPreamble(), .. UTF8.GetBytes(manifest)] : UTF8.GetBytes(manifest);
    }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class StubHandler : HttpMessageHandler {
        public byte[]? Manifest { get; set; }
        public byte[]? Artifact { get; set; }
        public HttpStatusCode ManifestStatus { get; set; } = OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var isManifest = request.RequestUri!.AbsoluteUri.EndsWith(".json", OrdinalIgnoreCase);
            if (isManifest) {
                if (ManifestStatus != OK || Manifest is null) { return FromResult(new HttpResponseMessage(NotFound)); }
                return FromResult(new HttpResponseMessage(OK) { Content = new ByteArrayContent(Manifest), });
            }
            return FromResult(Artifact is null ? new HttpResponseMessage(NotFound) : new HttpResponseMessage(OK) { Content = new ByteArrayContent(Artifact) });
        }
    }
}
