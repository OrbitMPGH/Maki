using System.Security.Cryptography;
using Maki.Metadata.Ranking;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class RankerInstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-ranker-install-{Guid.NewGuid():N}");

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

    private string WriteBundle(
        string name,
        int shareRows = 2_000,
        string? payloadSha = null,
        string trainingFold = "all",
        string pageShareFold = "all",
        string pageShareReserve = "none",
        bool requiresMixedEase = true,
        bool perUserTable = false)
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
            foreach (var (key, value) in new (string, string)[]
            {
                ("formatVersion", "1"), ("schemaVersion", "1"), ("featureSchema", "v1"), ("modelKind", "gbdt"),
                ("generatedAt", "2026-12-21T00:00:00Z"), ("trainingFold", trainingFold),
                ("reserveSpec", "maki-reserve-v2:1500"), ("pageShareTrainingFold", pageShareFold),
                ("pageShareReserveSpec", pageShareReserve), ("requiresMixedEase", requiresMixedEase ? "true" : "false"),
                ("payloadSha256", payloadSha ?? Convert.ToHexStringLower(SHA256.HashData(payload))),
            })
            {
                k.Value = key;
                v.Value = value;
                meta.ExecuteNonQuery();
            }

            using var model = conn.CreateCommand();
            model.CommandText = "INSERT INTO model VALUES (1, $blob)";
            model.Parameters.AddWithValue("$blob", payload);
            model.ExecuteNonQuery();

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

            if (perUserTable)
            {
                using var user = conn.CreateCommand();
                user.CommandText = "CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER)";
                user.ExecuteNonQuery();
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
        Assert.True(bundle.RequiresMixedEase);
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
    public void A_page_share_table_from_some_readers_only_is_refused()
    {
        var fold = WriteBundle("fold.db", pageShareFold: "1,2,3");
        var reserve = WriteBundle("reserve.db", pageShareReserve: "maki-reserve-v2:1500");

        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(fold));
        Assert.Throws<InvalidOperationException>(() => RankerInstaller.ValidateStaged(reserve));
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
    public void A_bundle_carrying_per_user_tables_is_refused()
    {
        var path = WriteBundle("private.db", perUserTable: true);

        Assert.ThrowsAny<Exception>(() => RankerInstaller.ValidateStaged(path));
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
}
