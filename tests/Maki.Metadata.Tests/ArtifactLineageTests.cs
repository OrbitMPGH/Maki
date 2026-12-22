using System.Globalization;
using System.Net;
using System.Text;
using Maki.Core.Configuration;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class ArtifactLineageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-lineage-{Guid.NewGuid():N}");

    public ArtifactLineageTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CreateFeelDb(string name, string? formatVersion, string? reserveSpec, string? bundleVersion = null)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'),
                                    ('dimensions', '16'), ('trainingFold', 'all'), ('trainedReaders', '5000');
            """;
        cmd.ExecuteNonQuery();

        if (formatVersion is not null)
        {
            using var f = conn.CreateCommand();
            f.CommandText = "INSERT INTO meta VALUES ('formatVersion', $v)";
            f.Parameters.AddWithValue("$v", formatVersion);
            f.ExecuteNonQuery();
        }

        if (reserveSpec is not null)
        {
            using var r = conn.CreateCommand();
            r.CommandText = "INSERT INTO meta VALUES ('reserveSpec', $v)";
            r.Parameters.AddWithValue("$v", reserveSpec);
            r.ExecuteNonQuery();
        }

        if (bundleVersion is not null)
        {
            using var b = conn.CreateCommand();
            b.CommandText = "INSERT INTO meta VALUES ('bundleVersion', $v)";
            b.Parameters.AddWithValue("$v", bundleVersion);
            b.ExecuteNonQuery();
        }

        var blob = new byte[16];
        blob[0] = 100;
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO item_vectors VALUES ($id, 0.01, $vec)";
        var pid = ins.Parameters.Add("$id", SqliteType.Integer);
        ins.Parameters.AddWithValue("$vec", blob);
        for (var i = 1; i <= 1050; i++)
        {
            pid.Value = i;
            ins.ExecuteNonQuery();
        }

        tx.Commit();
        return path;
    }

    private string CreatePageShareDb(string name, string? formatVersion, string? reserveSpec)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'),
                                    ('trainingFold', 'all'), ('readers', '2000');
            """;
        cmd.ExecuteNonQuery();
        if (formatVersion is not null)
        {
            using var f = conn.CreateCommand();
            f.CommandText = "INSERT INTO meta VALUES ('formatVersion', $v)";
            f.Parameters.AddWithValue("$v", formatVersion);
            f.ExecuteNonQuery();
        }

        if (reserveSpec is not null)
        {
            using var r = conn.CreateCommand();
            r.CommandText = "INSERT INTO meta VALUES ('reserveSpec', $v)";
            r.Parameters.AddWithValue("$v", reserveSpec);
            r.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO share VALUES ($id, 0.05)";
        var pid = ins.Parameters.Add("$id", SqliteType.Integer);
        for (var i = 1; i <= 1050; i++)
        {
            pid.Value = i;
            ins.ExecuteNonQuery();
        }

        tx.Commit();
        return path;
    }

    private string CreateCoReadDb(string name, string? formatVersion, string? reserveSpec)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL, strength REAL NOT NULL, PRIMARY KEY (a_id, b_id));
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'), ('trainingFold', 'all');
            """;
        cmd.ExecuteNonQuery();
        if (formatVersion is not null)
        {
            using var f = conn.CreateCommand();
            f.CommandText = "INSERT INTO meta VALUES ('formatVersion', $v)";
            f.Parameters.AddWithValue("$v", formatVersion);
            f.ExecuteNonQuery();
        }

        if (reserveSpec is not null)
        {
            using var r = conn.CreateCommand();
            r.CommandText = "INSERT INTO meta VALUES ('reserveSpec', $v)";
            r.Parameters.AddWithValue("$v", reserveSpec);
            r.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO pair VALUES ($a, $b, 5, 0.25)";
        var pa = ins.Parameters.Add("$a", SqliteType.Integer);
        var pb = ins.Parameters.Add("$b", SqliteType.Integer);
        for (var i = 1; i <= 1050; i++)
        {
            pa.Value = i;
            pb.Value = i + 10000;
            ins.ExecuteNonQuery();
        }

        tx.Commit();
        return path;
    }

    [Fact]
    public void FeelAndTasteInstallers_RefuseFutureFormatVersionAndReservedBuild_AcceptLegacyAndV1()
    {
        var legacy = CreateFeelDb("feel-legacy.db", formatVersion: null, reserveSpec: null);
        var v1 = CreateFeelDb("feel-v1.db", formatVersion: "1", reserveSpec: "none", bundleVersion: "2026-12-17-v10");
        var v2 = CreateFeelDb("feel-v2.db", formatVersion: "2", reserveSpec: "none");
        var reserved = CreateFeelDb("feel-res.db", formatVersion: "1", reserveSpec: "maki-reserve-v2:1500");

        Assert.Equal(1050, FeelVectorInstaller.ValidateStaged(legacy));
        Assert.Equal(1050, FeelVectorInstaller.ValidateStaged(v1));
        Assert.Equal(1050, TasteVectorInstaller.ValidateStaged(legacy));
        Assert.Equal(1050, TasteVectorInstaller.ValidateStaged(v1));

        var exFeelFmt = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(v2));
        Assert.Contains("formatVersion 2", exFeelFmt.Message);
        var exFeelRes = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(reserved));
        Assert.Contains("maki-reserve-v2:1500", exFeelRes.Message);

        var exTasteFmt = Assert.Throws<InvalidOperationException>(() => TasteVectorInstaller.ValidateStaged(v2));
        Assert.Contains("formatVersion 2", exTasteFmt.Message);
        var exTasteRes = Assert.Throws<InvalidOperationException>(() => TasteVectorInstaller.ValidateStaged(reserved));
        Assert.Contains("maki-reserve-v2:1500", exTasteRes.Message);

        var lineage = ArtifactChecks.ReadLineage(v1);
        Assert.NotNull(lineage);
        Assert.Equal(1, lineage!.FormatVersion);
        Assert.Equal("2026-12-17-v10", lineage.BundleVersion);
        Assert.Equal("all", lineage.TrainingFold);
        Assert.Equal("none", lineage.ReserveSpec);
    }

    [Fact]
    public void PageShareAndCoReadInstallers_RefuseFutureFormatAndReservedBuild()
    {
        var psOk = CreatePageShareDb("ps-ok.db", "1", "none");
        var psV2 = CreatePageShareDb("ps-v2.db", "2", "none");
        var psRes = CreatePageShareDb("ps-res.db", "1", "maki-reserve-v2:1500");
        Assert.Equal(1050, PageShareInstaller.ValidateStaged(psOk));
        Assert.Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(psV2));
        Assert.Throws<InvalidOperationException>(() => PageShareInstaller.ValidateStaged(psRes));

        var crManifest = new CoReadManifest { SchemaVersion = 1, PairCount = 1050 };
        var crOk = CreateCoReadDb("cr-ok.db", "1", "none");
        var crV2 = CreateCoReadDb("cr-v2.db", "2", "none");
        var crRes = CreateCoReadDb("cr-res.db", "1", "maki-reserve-v2:1500");
        Assert.Equal(1050, CoReadInstaller.ValidateStaged(crOk, crManifest));
        Assert.Throws<InvalidOperationException>(() => CoReadInstaller.ValidateStaged(crV2, crManifest));
        Assert.Throws<InvalidOperationException>(() => CoReadInstaller.ValidateStaged(crRes, crManifest));
    }

    [Fact]
    public void EaseCohortAndRecoGraphInstallers_RefuseFutureFormatAndReservedBuilds()
    {
        // 1. EASE installer
        string CreateEaseDb(string name, string? fmt, string? res)
        {
            var path = Path.Combine(_dir, name);
            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'), ('trainingFold', 'all');
                """;
            cmd.ExecuteNonQuery();
            if (fmt is not null)
            {
                using var c = conn.CreateCommand();
                c.CommandText = "INSERT INTO meta VALUES ('formatVersion', $v)";
                c.Parameters.AddWithValue("$v", fmt);
                c.ExecuteNonQuery();
            }

            if (res is not null)
            {
                using var c = conn.CreateCommand();
                c.CommandText = "INSERT INTO meta VALUES ('reserveSpec', $v)";
                c.Parameters.AddWithValue("$v", res);
                c.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.CommandText = """
                WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 100000)
                INSERT INTO weight SELECT x, x + 200000, 0.2 FROM cnt;
                """;
            ins.ExecuteNonQuery();
            return path;
        }

        Assert.Equal(100_000, EaseInstaller.ValidateStaged(CreateEaseDb("ease-ok.db", "1", "none")));
        Assert.Equal(100_000, EaseInstaller.ValidateStaged(CreateEaseDb("ease-v2.db", "2", "none")));
        var exEaseFmt = Assert.Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(CreateEaseDb("ease-v3.db", "3", "none")));
        Assert.Contains("formatVersion 3", exEaseFmt.Message);
        var exEaseRes = Assert.Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(CreateEaseDb("ease-res.db", "1", "maki-reserve-v2:1500")));
        Assert.Contains("maki-reserve-v2:1500", exEaseRes.Message);

        // 2. ReaderCohortInstaller (including inherited tasteReserveSpec)
        string CreateCohortDb(string name, string? fmt, string? res, string? tasteRes = null)
        {
            var path = Path.Combine(_dir, name);
            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, centroid BLOB NOT NULL);
                CREATE TABLE cohort_item (cohort INTEGER NOT NULL, series_id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, series_id));
                CREATE TABLE item_global (series_id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'), ('trainingFold', 'all'), ('tasteTrainingFold', 'all');
                INSERT INTO cohort VALUES (0, 5000, X'0000803F00000000');
                """;
            cmd.ExecuteNonQuery();
            void PutMeta(string k, string? v)
            {
                if (v is null) return;
                using var c = conn.CreateCommand();
                c.CommandText = "INSERT INTO meta VALUES ($k, $v)";
                c.Parameters.AddWithValue("$k", k);
                c.Parameters.AddWithValue("$v", v);
                c.ExecuteNonQuery();
            }

            PutMeta("formatVersion", fmt);
            PutMeta("reserveSpec", res);
            PutMeta("tasteReserveSpec", tasteRes);
            using var tx = conn.BeginTransaction();
            using var ins1 = conn.CreateCommand();
            ins1.Transaction = tx;
            ins1.CommandText = "INSERT INTO item_global VALUES ($id, 100, 50, 80.0)";
            var p1 = ins1.Parameters.Add("$id", SqliteType.Integer);
            using var ins2 = conn.CreateCommand();
            ins2.Transaction = tx;
            ins2.CommandText = "INSERT INTO cohort_item VALUES (0, $id, 100, 50, 80.0)";
            var p2 = ins2.Parameters.Add("$id", SqliteType.Integer);
            for (var i = 1; i <= 1050; i++)
            {
                p1.Value = i;
                ins1.ExecuteNonQuery();
                p2.Value = i;
                ins2.ExecuteNonQuery();
            }

            tx.Commit();
            return path;
        }

        var cohortManifest = new ReaderCohortManifest { SchemaVersion = 1, CohortCount = 1, CohortItemCount = 1050, ItemCount = 1050, TrainedReaders = 5000, TrainingFold = "all" };
        Assert.Equal(1050, ReaderCohortInstaller.ValidateStaged(CreateCohortDb("coh-ok.db", "1", "none", "none"), cohortManifest));
        Assert.Throws<InvalidOperationException>(() => ReaderCohortInstaller.ValidateStaged(CreateCohortDb("coh-v2.db", "2", "none"), cohortManifest));
        Assert.Throws<InvalidOperationException>(() => ReaderCohortInstaller.ValidateStaged(CreateCohortDb("coh-res.db", "1", "maki-reserve-v2:1500"), cohortManifest));
        Assert.Throws<InvalidOperationException>(() => ReaderCohortInstaller.ValidateStaged(CreateCohortDb("coh-inh.db", "1", "none", "maki-reserve-v2:1500"), cohortManifest));

        // 3. RecoGraphInstaller
        string CreateRecoDb(string name, string? fmt, string? res)
        {
            var path = Path.Combine(_dir, name);
            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, anilist_votes INTEGER NOT NULL, mal_votes INTEGER NOT NULL, directions INTEGER NOT NULL, PRIMARY KEY (a_id, b_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z');
                """;
            cmd.ExecuteNonQuery();
            if (fmt is not null)
            {
                using var c = conn.CreateCommand();
                c.CommandText = "INSERT INTO meta VALUES ('formatVersion', $v)";
                c.Parameters.AddWithValue("$v", fmt);
                c.ExecuteNonQuery();
            }

            if (res is not null)
            {
                using var c = conn.CreateCommand();
                c.CommandText = "INSERT INTO meta VALUES ('reserveSpec', $v)";
                c.Parameters.AddWithValue("$v", res);
                c.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO pair VALUES ($a, $b, 5, 3, 2)";
            var pa = ins.Parameters.Add("$a", SqliteType.Integer);
            var pb = ins.Parameters.Add("$b", SqliteType.Integer);
            for (var i = 1; i <= 1050; i++)
            {
                pa.Value = i;
                pb.Value = i + 50000;
                ins.ExecuteNonQuery();
            }

            tx.Commit();
            return path;
        }

        var recoManifest = new RecoGraphManifest { SchemaVersion = 1, PairCount = 1050 };
        Assert.Equal(1050, RecoGraphInstaller.ValidateStaged(CreateRecoDb("reco-ok.db", "1", "none"), recoManifest));
        Assert.Throws<InvalidOperationException>(() => RecoGraphInstaller.ValidateStaged(CreateRecoDb("reco-v2.db", "2", "none"), recoManifest));
        Assert.Throws<InvalidOperationException>(() => RecoGraphInstaller.ValidateStaged(CreateRecoDb("reco-res.db", "1", "maki-reserve-v2:1500"), recoManifest));
        Assert.True(ArtifactChecks.IsManifestFormatNewer(0, 1));
        Assert.True(ArtifactChecks.IsManifestFormatNewer(-1, 1));
        Assert.True(ArtifactChecks.IsManifestFormatNewer(2, 1));
        Assert.False(ArtifactChecks.IsManifestFormatNewer(1, 1));
        Assert.False(ArtifactChecks.IsManifestFormatNewer(null, 1));
    }

    [Fact]
    public void ArtifactChecks_FailsClosedOnCorruptMetaMalformedValuesAndInheritedTasteReserve()
    {
        // 1. Inherited tasteReserveSpec refused even when reserveSpec='none'
        var inherited = CreateFeelDb("inherited-res.db", "1", "none");
        using (var conn = new SqliteConnection($"Data Source={inherited};Pooling=False"))
        {
            conn.Open();
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO meta VALUES ('tasteReserveSpec', 'maki-reserve-v2:1500')";
            ins.ExecuteNonQuery();
            var ex = Assert.Throws<InvalidOperationException>(() => ArtifactChecks.RefuseReservedBuild(conn, "reader cohorts"));
            Assert.Contains("tasteReserveSpec", ex.Message);
        }

        // 2. Declared empty formatVersion or empty reserveSpec refused as malformed
        var emptyFmt = CreateFeelDb("empty-fmt.db", "", "none");
        using (var conn = new SqliteConnection($"Data Source={emptyFmt};Pooling=False"))
        {
            conn.Open();
            Assert.Throws<InvalidOperationException>(() => ArtifactChecks.RequireCompatibleFormat(conn, 1, "feel vectors"));
        }

        var emptyRes = CreateFeelDb("empty-res.db", "1", "");
        using (var conn = new SqliteConnection($"Data Source={emptyRes};Pooling=False"))
        {
            conn.Open();
            Assert.Throws<InvalidOperationException>(() => ArtifactChecks.RefuseReservedBuild(conn, "feel vectors"));
        }

        // 3. Corrupted meta schema (missing expected columns) throws SqliteException instead of silently passing
        var brokenMeta = Path.Combine(_dir, "broken-meta.db");
        using (var conn = new SqliteConnection($"Data Source={brokenMeta};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE meta (wrong_col INTEGER);";
            cmd.ExecuteNonQuery();
            Assert.Throws<SqliteException>(() => ArtifactChecks.RequireCompatibleFormat(conn, 1, "feel vectors"));
            Assert.Throws<SqliteException>(() => ArtifactChecks.RefuseReservedBuild(conn, "feel vectors"));
        }

        // 4. Case-variant table name ("Meta") is still detected and enforced
        var mixedCaseMeta = Path.Combine(_dir, "mixed-case-meta.db");
        using (var conn = new SqliteConnection($"Data Source={mixedCaseMeta};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO Meta VALUES ('formatVersion', '2'), ('reserveSpec', 'maki-reserve-v2:1500');
                """;
            cmd.ExecuteNonQuery();
            Assert.Throws<InvalidOperationException>(() => ArtifactChecks.RequireCompatibleFormat(conn, 1, "feel vectors"));
            Assert.Throws<InvalidOperationException>(() => ArtifactChecks.RefuseReservedBuild(conn, "feel vectors"));
        }
    }

    [Fact]
    public async Task FeelVectorInstaller_ManifestFutureFormat_RefusesWithoutTouchingExistingLiveFile()
    {
        var livePath = CreateFeelDb("live-feel.db", "1", "none");
        var liveBytesBefore = await File.ReadAllBytesAsync(livePath);

        var manifestJson = """
            {
              "schemaVersion": 1,
              "formatVersion": 2,
              "bundleVersion": "2027-01-01-v11",
              "itemCount": 50000,
              "dimensions": 256,
              "trainingFold": "all",
              "reserveSpec": "none",
              "generatedAt": "2027-01-01T00:00:00Z",
              "url": "https://example.invalid/feel-v2.db.zst"
            }
            """;

        var httpFactory = new StubHttpFactory(manifestJson);
        var settings = new StubSettings();
        var embOpts = new EmbeddingOptions(_dir, Path.Combine(_dir, "emb.db"), _dir, EmbeddingModelProfile.Base);
        var dumpOpts = new MangaBakaDumpOptions(Path.Combine(_dir, "dump.db"), _dir);
        var cache = new VectorIndexCache(embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance);
        var installer = new FeelVectorInstaller(
            httpFactory,
            new FeelVectorOptions(livePath, _dir),
            cache,
            settings,
            NullLogger<FeelVectorInstaller>.Instance);

        var result = await installer.InstallAsync(force: true);
        Assert.False(result.Installed);
        Assert.Equal("install.feelVectors.schemaNewer", result.Reason);
        Assert.Equal(liveBytesBefore, await File.ReadAllBytesAsync(livePath));
    }

    private sealed class StubHttpFactory(string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(body));
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class StubSettings : IAppSettings
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
