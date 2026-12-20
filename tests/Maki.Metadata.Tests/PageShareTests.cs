namespace Maki.Metadata.Tests;
public class PageShareTests : IDisposable {
    private readonly TempDir _dir = new();
    private readonly string _tablePath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();
    public PageShareTests() { _tablePath = Combine(_dir, "page-share.db"); }
    [Fact] public void Load_ReadsTheArtifact_AndTheHarnessTextFormat() {
        var db = Build(rows: 3);
        var text = Combine(_dir, "table.tsv");
        File.WriteAllText(text, "10\t0.4\n11\t0.2\nnot a row\n");
        var fromDb = PageFrequency.Load(db);
        var fromText = PageFrequency.Load(text);
        Equal(3, fromDb.Count);
        Equal(0.5, fromDb.ShareOf(1_000_000), 6);
        Equal(0, fromDb.ShareOf(42));
        NotNull(fromDb.GeneratedAt);
        Equal(2, fromText.Count);
        Equal(0.4, fromText.ShareOf(10), 6);
    }
    [Fact] public async Task TheCache_IsEmptyWithoutAFile_AndReadsOneSwappedIn() { var cache = Cache(); Null(await cache.GetAsync()); await cache.SwapDatabaseAsync(Build()); var table = await cache.GetAsync(); NotNull(table); Equal(PageShareInstaller.MinRows, table.Count); Same(table, await cache.GetAsync()); }
    [Fact] public async Task Installs_AValidTable_AndTheCacheReadsIt() {
        Publish(Build());
        var cache = Cache();
        var result = await Installer(cache).InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(PageShareInstaller.MinRows, result.RowCount);
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsPageShareGeneratedAt));
        NotNull(await cache.GetAsync());
    }
    [Fact] public async Task TheFeelTable_IsPolledOnItsOwnTag_AndRecordedApart() {
        Publish(Build());
        var feelPath = Combine(_dir, "page-share-feel.db");
        var options = new PageShareOptions(feelPath, _dir, Feel: true);
        var cache = new PageShareCache(options, NullLogger<PageShareCache>.Instance);
        var installer = new PageShareInstaller(new StubHttpClientFactory(_handler), options, cache, _settings, NullLogger<PageShareInstaller>.Instance);
        var result = await installer.InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(PageShareInstaller.FeelReleaseTag, installer.Tag);
        Contains(_handler.Urls, url => url.Contains("/page-share-feel-latest/manifest.json", Ordinal));
        DoesNotContain(_handler.Urls, url => url.Contains("/page-share-latest/", Ordinal));
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsPageShareFeelGeneratedAt));
        Null(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsPageShareGeneratedAt));
        True(File.Exists(feelPath));
        False(File.Exists(_tablePath));
        NotNull(await cache.GetAsync());
    }
    [Fact] public async Task TheKillSwitch_StopsTheDownload_BeforeAnyRequest() {
        Publish(Build());
        await _settings.SetAsync(SettingKeys.RecommendationsPageShare, "false");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.pageShare.disabled", result.Reason);
        Equal(0, _handler.Requests);
        False(File.Exists(_tablePath));
    }
    [Fact] public async Task AFoldLimitedBuild_IsRefusedFromTheManifest_AndFromTheFile() {
        Publish(Build(), manifestFold: "readers 0/4");
        var fromManifest = await Installer().InstallAsync(ct: CancellationToken.None);
        Equal("install.pageShare.evaluationBuild", fromManifest.Reason);
        Equal(1, _handler.Requests);
        Contains("evaluation build", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(trainingFold: "ease 1,2,3"))).Message);
        Contains("which readers", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(trainingFold: ""))).Message);
    }
    [Fact] public void ValidateStaged_RefusesPerUserTables_ShortTables_AndBadShares() {
        Contains("per-user", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(extraTable: "CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT)"))).Message);
        Contains("only 10", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(rows: 10))).Message);
        Contains("out-of-range", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(badShare: 1.5))).Message);
        Contains("out-of-range", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(Build(badShare: double.NaN))).Message);
        Equal(PageShareInstaller.MinRows, PageShareInstaller.ValidateStaged(Build()));
    }
    [Fact] public void ValidateStaged_RefusesRowsWithoutAnIntegerSeriesId() {
        var path = Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            Execute(conn, """
                CREATE TABLE share (series_id, share REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('trainingFold', 'all');
                """);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO share VALUES ($id, 0.1)";
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            for (var i = 0L; i < PageShareInstaller.MinRows; i++) { id.Value = i == 0 ? DBNull.Value : 1_000_000 + i; cmd.ExecuteNonQuery(); }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();
        Contains("integer series id", Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(path)).Message);
    }
    private PageShareCache Cache() => new(new PageShareOptions(_tablePath, _dir), NullLogger<PageShareCache>.Instance);
    private PageShareInstaller Installer(PageShareCache? cache = null) => new(new StubHttpClientFactory(_handler), new PageShareOptions(_tablePath, _dir), cache ?? Cache(), _settings, NullLogger<PageShareInstaller>.Instance);
    internal static string Build(string dir, long rows = PageShareInstaller.MinRows, string trainingFold = "all", string? extraTable = null, double? badShare = null) {
        var path = Combine(dir, Guid.NewGuid().ToString("N") + ".db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            Execute(conn, """
                CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """);
            if (extraTable is not null) { Execute(conn, extraTable); }
            using (var tx = conn.BeginTransaction()) {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO share VALUES ($id, $share)";
                var id = cmd.Parameters.Add("$id", SqliteType.Integer);
                var share = cmd.Parameters.Add("$share", SqliteType.Real);
                for (var i = 0L; i < rows; i++) {
                    id.Value = 1_000_000 + i;
                    share.Value = i == 0 && badShare is { } bad ? (double.IsNaN(bad) ? DBNull.Value : bad) : 0.5 / (i + 1);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            using var meta = conn.CreateCommand();
            meta.CommandText = "INSERT INTO meta VALUES ('schemaVersion', '1'), ('trainingFold', $f), ('generatedAt', $g)";
            meta.Parameters.AddWithValue("$f", trainingFold);
            meta.Parameters.AddWithValue("$g", DateTime.UtcNow.ToString("O"));
            meta.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return path;
    }
    private string Build(long rows = PageShareInstaller.MinRows, string trainingFold = "all", string? extraTable = null, double? badShare = null) => Build(_dir, rows, trainingFold, extraTable, badShare);
    private void Publish(string path, string manifestFold = "all") {
        using var compressor = new Compressor(3);
        var compressed = compressor.Wrap(File.ReadAllBytes(path)).ToArray();
        _handler.Artifact = compressed;
        _handler.Manifest = UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion = 1, rowCount = PageShareInstaller.MinRows, readers = 3000, trainingFold = manifestFold, generatedAt = DateTime.UtcNow, sizeBytes = compressed.Length, sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed)), url = "https://example.test/page-share.db.zst", }));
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
        public readonly List<string> Urls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Interlocked.Increment(ref Requests);
            lock (Urls) { Urls.Add(request.RequestUri!.AbsoluteUri); }
            var body = request.RequestUri!.AbsoluteUri.EndsWith(".json", OrdinalIgnoreCase) ? Manifest : Artifact;
            return FromResult(body is null ? new HttpResponseMessage(NotFound) : new HttpResponseMessage(OK) { Content = new ByteArrayContent(body) });
        }
    }
}
