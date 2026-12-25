using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Metadata.Ranking;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ZstdSharp;

namespace Maki.Metadata.Tests;

public sealed class RankerInstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-ranker-install-{Guid.NewGuid():N}");
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();

    public RankerInstallerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>A one-tree model: linear bias 0.5, one split on the semantic feature.</summary>
    private static byte[] Payload()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("MKRNK1\0\0"u8);
        bw.Write(1);
        bw.Write(RankerFeatureSchema.FeatureCount);
        bw.Write(0.5f);
        bw.Write(1f);
        bw.Write(0f);
        bw.Write(1);
        bw.Write(RankerFeatureSchema.Taste);
        bw.Write(2f);
        bw.Write(1);
        bw.Write(3);
        bw.Write(RankerFeatureSchema.Semantic);
        bw.Write(0.5f);
        bw.Write(1);
        bw.Write(2);
        bw.Write(-1);
        bw.Write(-0.25f);
        bw.Write(-1);
        bw.Write(-1);
        bw.Write(-1);
        bw.Write(0.25f);
        bw.Write(-1);
        bw.Write(-1);
        return ms.ToArray();
    }

    private static string PayloadSha() => Convert.ToHexStringLower(SHA256.HashData(Payload()));

    private string WriteBundle(
        string name,
        int shareRows = 2_000,
        string? payloadSha = null,
        string trainingFold = "all",
        string pageShareFold = "all",
        string? pageShareReserve = "none",
        string? requiresMixedEase = "true",
        string? pairedPayload = null,
        string? extraTable = null,
        bool secondModelRow = false)
    {
        var payload = Payload();
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE model (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);
                CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
                """;
            create.ExecuteNonQuery();
        }

        using (var tx = conn.BeginTransaction())
        {
            using var meta = conn.CreateCommand();
            meta.CommandText = "INSERT INTO meta VALUES ($k, $v)";
            var k = meta.Parameters.Add("$k", SqliteType.Text);
            var v = meta.Parameters.Add("$v", SqliteType.Text);
            foreach (var (key, value) in new (string, string?)[]
            {
                ("formatVersion", "1"), ("schemaVersion", "1"), ("featureSchema", "v1"), ("modelKind", "gbdt"),
                ("generatedAt", "2026-12-21T00:00:00Z"), ("trainingFold", trainingFold),
                ("reserveSpec", "maki-reserve-v2:1500"), ("pageShareTrainingFold", pageShareFold),
                ("pageShareReserveSpec", pageShareReserve), ("requiresMixedEase", requiresMixedEase),
                ("payloadSha256", payloadSha ?? PayloadSha()),
                ("pageShareRankerPayloadSha256", pairedPayload ?? PayloadSha()),
            })
            {
                if (value is null)
                {
                    continue;
                }

                k.Value = key;
                v.Value = value;
                meta.ExecuteNonQuery();
            }

            using var model = conn.CreateCommand();
            model.CommandText = "INSERT INTO model VALUES (1, $blob)";
            model.Parameters.AddWithValue("$blob", payload);
            model.ExecuteNonQuery();
            if (secondModelRow)
            {
                using var second = conn.CreateCommand();
                second.CommandText = "INSERT INTO model VALUES (2, $blob)";
                second.Parameters.AddWithValue("$blob", payload);
                second.ExecuteNonQuery();
            }

            using var share = conn.CreateCommand();
            share.CommandText = "INSERT INTO share VALUES ($id, $s)";
            var id = share.Parameters.Add("$id", SqliteType.Integer);
            var s = share.Parameters.Add("$s", SqliteType.Real);
            for (var i = 1; i <= shareRows; i++)
            {
                id.Value = i;
                s.Value = 1.0 / i;
                share.ExecuteNonQuery();
            }

            if (extraTable is not null)
            {
                using var extra = conn.CreateCommand();
                extra.CommandText = $"CREATE TABLE {extraTable} (a INTEGER, b INTEGER)";
                extra.ExecuteNonQuery();
            }

            tx.Commit();
        }

        return path;
    }

    [Fact]
    public void A_complete_bundle_validates_and_loads_with_its_page_share_table()
    {
        var path = WriteBundle("ok.db");

        var rows = RankerInstaller.ValidateStaged(path, advertisedRows: 2_000);
        var bundle = RankerCache.Load(path);

        Assert.Equal(2_000, rows);
        Assert.Equal(1, bundle.Model.TreeCount);
        Assert.Equal(2_000, bundle.PageShare.Count);
        Assert.True(bundle.Model.RequiresMixedEase);
        Assert.Equal(new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc), bundle.GeneratedAt);
    }

    [Fact]
    public void A_payload_that_does_not_match_its_recorded_hash_is_refused()
    {
        var path = WriteBundle("tampered.db", payloadSha: new string('0', 64));

        var ex = Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(path));
        Assert.Contains("recorded hash", ex.Message);
    }

    [Fact]
    public void A_page_share_table_built_from_another_models_pages_is_refused()
    {
        var path = WriteBundle("other-model.db", pairedPayload: new string('a', 64));

        var ex = Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(path));
        Assert.Contains("another model", ex.Message);
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("unpaired.db", pairedPayload: "")));
    }

    [Fact]
    public void A_page_share_table_from_some_readers_only_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("fold.db", pageShareFold: "1,2,3")));
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("reserve.db", pageShareReserve: "maki-reserve-v2:1500")));
        // Silence is not "every reader": a missing or blank declaration fails closed.
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("no-reserve-key.db", pageShareReserve: null)));
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("blank-reserve.db", pageShareReserve: " ")));
    }

    [Fact]
    public void A_model_trained_on_a_fold_subset_is_refused_but_a_held_out_reserve_is_not()
    {
        var fold = WriteBundle("model-fold.db", trainingFold: "1,2,3");

        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(fold));
        // WriteBundle always declares reserveSpec for the model: that alone must not refuse it.
        Assert.Equal(2_000, RankerInstaller.ValidateStaged(WriteBundle("reserve-model.db")));
    }

    [Fact]
    public void A_bundle_must_say_whether_it_needs_mixed_EASE()
    {
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("no-mixed.db", requiresMixedEase: null)));
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("yes-mixed.db", requiresMixedEase: "yes")));
        Assert.False(RankerCache.Load(WriteBundle("plain.db", requiresMixedEase: "false")).Model.RequiresMixedEase);
    }

    [Fact]
    public void Only_the_bundles_own_tables_may_ship()
    {
        var perUser = WriteBundle("private.db", extraTable: "user_entry");
        var scratch = WriteBundle("scratch.db", extraTable: "reader_shelves");

        Assert.ThrowsAny<Exception>(() => RankerInstaller.ValidateStaged(perUser));
        Assert.Contains("reader_shelves", Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(scratch)).Message);
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(WriteBundle("two-models.db", secondModelRow: true)));
    }

    [Fact]
    public void A_bundle_without_enough_page_share_rows_is_refused()
    {
        var path = WriteBundle("small.db", shareRows: 50);

        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(path));
    }

    [Fact]
    public async Task The_cache_returns_null_without_a_file_and_moves_its_generation_on_swap()
    {
        var live = Path.Combine(_dir, "ranker.db");
        var cache = new RankerCache(new RankerOptions(live), NullLogger<RankerCache>.Instance);

        Assert.Null(await cache.GetAsync());

        var before = cache.Generation;
        await cache.SwapDatabaseAsync(WriteBundle("staged.db"));

        Assert.True(cache.Generation > before);
        var bundle = await cache.GetAsync();
        Assert.NotNull(bundle);
        Assert.Same(bundle, await cache.GetAsync());
    }

    [Fact]
    public async Task Installs_a_published_bundle_and_skips_it_once_current()
    {
        Publish(WriteBundle("published.db"));
        var (installer, cache) = Installer();

        var first = await installer.InstallAsync(ct: CancellationToken.None);
        var second = await installer.InstallAsync(ct: CancellationToken.None);

        Assert.True(first.Installed, first.Reason);
        Assert.Equal(2_000, first.RowCount);
        Assert.NotNull(await cache.GetAsync());
        Assert.NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsRankerGeneratedAt));
        Assert.Contains(_handler.Urls, url => url.Contains("/ranker-v1-latest/manifest.json", StringComparison.Ordinal));
        Assert.False(second.Installed);
        Assert.Equal("install.ranker.current", second.Reason);
    }

    [Fact]
    public async Task A_file_that_no_longer_loads_is_downloaded_again()
    {
        Publish(WriteBundle("published.db"));
        var (installer, cache) = Installer();
        Assert.True((await installer.InstallAsync(ct: CancellationToken.None)).Installed);
        await File.WriteAllTextAsync(cache.DatabasePath, "damaged");
        Assert.Null(await cache.GetAsync());

        var repaired = await installer.InstallAsync(ct: CancellationToken.None);

        Assert.True(repaired.Installed, repaired.Reason);
        Assert.NotNull(await cache.GetAsync());
    }

    [Fact]
    public async Task A_corrupted_download_or_an_unreadable_feature_schema_installs_nothing()
    {
        Publish(WriteBundle("published.db"), sha256: new string('0', 64));
        var (installer, cache) = Installer();
        var corrupted = await installer.InstallAsync(ct: CancellationToken.None);

        Publish(WriteBundle("published2.db"), featureSchema: "v2");
        var newer = await installer.InstallAsync(ct: CancellationToken.None);

        Assert.False(corrupted.Installed);
        Assert.Contains("checksum", corrupted.Reason);
        Assert.Equal("install.ranker.schemaNewer", newer.Reason);
        Assert.Null(await cache.GetAsync());
    }

    [Fact]
    public async Task The_kill_switch_stops_the_download_before_any_request()
    {
        Publish(WriteBundle("published.db"));
        await _settings.SetAsync(SettingKeys.RecommendationsRanker, "false");

        var result = await Installer().Installer.InstallAsync(ct: CancellationToken.None);

        Assert.Equal("install.ranker.disabled", result.Reason);
        Assert.Equal(0, _handler.Requests);
    }

    private (RankerInstaller Installer, RankerCache Cache) Installer()
    {
        var options = new RankerOptions(Path.Combine(_dir, "ranker.db"), _dir);
        var cache = new RankerCache(options, NullLogger<RankerCache>.Instance);
        return (new RankerInstaller(new StubHttpClientFactory(_handler), options, cache, _settings, NullLogger<RankerInstaller>.Instance), cache);
    }

    private void Publish(string path, string? sha256 = null, string featureSchema = "v1")
    {
        using var compressor = new Compressor(3);
        var compressed = compressor.Wrap(File.ReadAllBytes(path)).ToArray();
        _handler.Artifact = compressed;
        _handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            formatVersion = 1,
            featureSchema,
            rowCount = 2_000,
            generatedAt = DateTime.UtcNow,
            sizeBytes = compressed.Length,
            sha256 = sha256 ?? Convert.ToHexStringLower(SHA256.HashData(compressed)),
            url = "https://example.test/ranker.db.zst",
        }));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public byte[]? Manifest { get; set; }

        public byte[]? Artifact { get; set; }

        public int Requests;

        public readonly List<string> Urls = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            lock (Urls)
            {
                Urls.Add(request.RequestUri!.AbsoluteUri);
            }

            var body = request.RequestUri!.AbsoluteUri.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? Manifest : Artifact;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }
}
