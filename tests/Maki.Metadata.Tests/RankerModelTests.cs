using System.Buffers.Binary;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Ranking;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class RankerModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-ranker-{Guid.NewGuid():N}");

    public RankerModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] BuildPayload(
        float linearBias,
        float outputScale,
        float outputIntercept,
        (int Feat, float Weight)[] linearTerms,
        (int Feat, float Val, int Left, int Right)[][] trees)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("MKRNK1\0\0"u8);
        bw.Write(1); // version
        bw.Write(RankerFeatureSchema.FeatureCount);
        bw.Write(linearBias);
        bw.Write(outputScale);
        bw.Write(outputIntercept);
        bw.Write(linearTerms.Length);
        foreach (var (f, w) in linearTerms)
        {
            bw.Write(f);
            bw.Write(w);
        }

        bw.Write(trees.Length);
        foreach (var tree in trees)
        {
            bw.Write(tree.Length);
            foreach (var (f, v, l, r) in tree)
            {
                bw.Write(f);
                bw.Write(v);
                bw.Write(l);
                bw.Write(r);
            }
        }

        return ms.ToArray();
    }

    private string WriteDb(string name, byte[] payload, string formatVersion = "1", string schemaVersion = "1", string featureSchema = "v1")
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE model (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion', $sv), ('formatVersion', $fv), ('featureSchema', $fs),
                                    ('modelKind', 'gbdt'), ('generatedAt', '2026-12-20T00:00:00Z');
            INSERT INTO model VALUES (1, $blob);
            """;
        cmd.Parameters.AddWithValue("$sv", schemaVersion);
        cmd.Parameters.AddWithValue("$fv", formatVersion);
        cmd.Parameters.AddWithValue("$fs", featureSchema);
        cmd.Parameters.AddWithValue("$blob", payload);
        cmd.ExecuteNonQuery();
        return path;
    }

    [Fact]
    public void LinearAndTrees_EvaluateWithStrictLessThanAndCalibration()
    {
        // Tree 0: if semantic < 0.5 -> +0.25 else (if taste < 0.3 -> -0.10 else +0.75)
        var payload = BuildPayload(
            linearBias: 0.1f,
            outputScale: 2.0f,
            outputIntercept: 1.5f,
            linearTerms: [(RankerFeatureSchema.Semantic, 3.0f), (RankerFeatureSchema.Taste, 2.0f)],
            trees:
            [
                [
                    (RankerFeatureSchema.Semantic, 0.5f, 1, 2),
                    (-1, 0.25f, -1, -1),
                    (RankerFeatureSchema.Taste, 0.3f, 3, 4),
                    (-1, -0.10f, -1, -1),
                    (-1, 0.75f, -1, -1),
                ],
            ]);

        var db = WriteDb("ok.db", payload);
        var model = RankerModel.LoadFromSqlite(db);
        Assert.Equal(1, model.TreeCount);
        Assert.Equal(5, model.NodeCount);
        Assert.Equal(2, model.LinearTermCount);

        var f = new float[RankerFeatureSchema.FeatureCount];
        // Left branch: semantic = 0.4 (< 0.5)
        f[RankerFeatureSchema.Semantic] = 0.4f;
        f[RankerFeatureSchema.Taste] = 0.8f;
        var expectedLeft = ((0.1f + 3.0f * 0.4f + 2.0f * 0.8f + 0.25f) * 2.0f) + 1.5f;
        Assert.Equal(expectedLeft, model.Score(f), precision: 5);

        // Exact boundary: semantic == 0.5 goes RIGHT (strict <), taste == 0.3 goes RIGHT
        f[RankerFeatureSchema.Semantic] = 0.5f;
        f[RankerFeatureSchema.Taste] = 0.3f;
        var expectedBoundary = ((0.1f + 3.0f * 0.5f + 2.0f * 0.3f + 0.75f) * 2.0f) + 1.5f;
        Assert.Equal(expectedBoundary, model.Score(f), precision: 5);
    }

    [Fact]
    public void LoadFromSqlite_RejectsNewerFormatOrUnknownFeatureSchema()
    {
        var payload = BuildPayload(0f, 1f, 0f, [], []);
        var newerFmt = WriteDb("fmt2.db", payload, formatVersion: "2");
        Assert.Throws<InvalidOperationException>(() => RankerModel.LoadFromSqlite(newerFmt));

        var badSchema = WriteDb("fs2.db", payload, featureSchema: "v2");
        Assert.Throws<InvalidDataException>(() => RankerModel.LoadFromSqlite(badSchema));
    }

    [Fact]
    public void LoadFromBytes_RejectsCyclesNonFiniteAndInvalidScale()
    {
        // Cycle: node 0 points back to node 0
        var cyclic = BuildPayload(0f, 1f, 0f, [], [[(0, 0.5f, 0, 1), (-1, 0f, -1, -1)]]);
        Assert.Throws<InvalidDataException>(() => RankerModel.LoadFromBytes(cyclic));

        // Non-finite weight
        var nanWeight = BuildPayload(0f, 1f, 0f, [(0, float.NaN)], []);
        Assert.Throws<InvalidDataException>(() => RankerModel.LoadFromBytes(nanWeight));

        // Non-positive output scale
        var zeroScale = BuildPayload(0f, 0f, 0f, [], []);
        Assert.Throws<InvalidDataException>(() => RankerModel.LoadFromBytes(zeroScale));

        // Trailing bytes
        var ok = BuildPayload(0f, 1f, 0f, [], []);
        var trailing = new byte[ok.Length + 1];
        ok.CopyTo(trailing, 0);
        Assert.Throws<InvalidDataException>(() => RankerModel.LoadFromBytes(trailing));
    }

    [Fact]
    public async Task SemanticRecommender_OnlyActivatesRankerWhenFeelTasteAndEaseAreLive()
    {
        var embPath = Path.Combine(_dir, "embeddings.db");
        var dumpPath = Path.Combine(_dir, "mangabaka.db");
        var feelPath = Path.Combine(_dir, "feel.db");
        var tastePath = Path.Combine(_dir, "taste.db");
        var easePath = Path.Combine(_dir, "ease.db");

        var embOptions = new EmbeddingOptions(Path.Combine(_dir, "m"), embPath, Path.Combine(_dir, "c"), EmbeddingModelProfile.Base);
        float[] Vec(int hot)
        {
            var v = new float[embOptions.Dimensions];
            v[hot] = 1f;
            return v;
        }

        using (var dump = new SqliteConnection($"Data Source={dumpPath};Pooling=False"))
        {
            dump.Open();
            using var cmd = dump.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, title TEXT, titles TEXT, native_title TEXT, romanized_title TEXT,
                    description TEXT, status TEXT, rating REAL, total_chapters TEXT, type TEXT,
                    year INTEGER, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, content_rating TEXT,
                    state TEXT, tags_v2 TEXT, cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, cover_raw_thumbhash TEXT, published_start_date TEXT
                );
                INSERT INTO series VALUES
                    (1, 'Seed', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 500, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL),
                    (2, 'Match', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2021, '[]', '[]', '[]', 600, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL),
                    (3, 'Mismatch', NULL, NULL, NULL, 'desc', 'releasing', 80, '10', 'manhwa', 2010, '[]', '[]', '[]', 700, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new EmbeddingStore(embOptions);
        store.EnsureSchema();
        store.UpsertBatch(
        [
            (1L, "h1", Vec(0)),
            (2L, "h2", Vec(0)),
            (3L, "h3", Vec(1)),
        ]);

        void CreateVecDb(string path, int dims, (long Id, int Hot)[] rows)
        {
            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('dimensions', $d), ('trainingFold', 'all'), ('schemaVersion', '1');
                """;
            cmd.Parameters.AddWithValue("$d", dims.ToString());
            cmd.ExecuteNonQuery();
            foreach (var (id, hot) in rows)
            {
                var q = EmbeddingMath.QuantizeQuery(Vec(hot), out var scale);
                var bytes = new byte[q.Length];
                Buffer.BlockCopy(q, 0, bytes, 0, q.Length);
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO item_vectors VALUES ($id, $s, $v)";
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$s", scale);
                ins.Parameters.AddWithValue("$v", bytes);
                ins.ExecuteNonQuery();
            }
        }

        CreateVecDb(feelPath, embOptions.Dimensions, [(1, 0), (2, 0), (3, 1)]);
        CreateVecDb(tastePath, embOptions.Dimensions, [(1, 0), (2, 0), (3, 1)]);

        using (var easeConn = new SqliteConnection($"Data Source={easePath};Pooling=False"))
        {
            easeConn.Open();
            using var cmd = easeConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id));
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '2'), ('trainingFold', 'all'), ('statuses', 'COMPLETED,CURRENT');
                INSERT INTO weight VALUES (1, 2, 0.2), (1, 3, 0.05);
                """;
            cmd.ExecuteNonQuery();
        }

        var invertingRanker = RankerModel.LoadFromBytes(BuildPayload(
            linearBias: 0f,
            outputScale: 1f,
            outputIntercept: 0f,
            linearTerms: [(RankerFeatureSchema.Semantic, -10f)],
            trees: []));

        var dumpOptions = new MangaBakaDumpOptions(dumpPath, Path.Combine(_dir, "c"));
        var cache = new VectorIndexCache(
            embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance,
            tasteOptions: new TasteVectorOptions(tastePath, Path.Combine(_dir, "ts")),
            feelOptions: new FeelVectorOptions(feelPath, Path.Combine(_dir, "fs")));
        var recoGraph = new RecoGraphCache(new RecoGraphOptions(Path.Combine(_dir, "missing-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance);
        var coRead = new CoReadCache(new CoReadOptions(Path.Combine(_dir, "missing-coread.db"), _dir), NullLogger<CoReadCache>.Instance);
        var easeCache = new EaseCache(new EaseOptions(easePath), NullLogger<EaseCache>.Instance);
        var tuning = RecommenderTuning.Default with { CosineFloor = -1.0, CommonWeight = 0, Lanes = 0 };

        var recommender = new SemanticRecommender(
            embOptions, dumpOptions, store, cache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance, tuning, TasteVectorTuning.Default, easeCache,
            EaseTuning.Default with { MinSeeds = 1 },
            ranker: invertingRanker);

        // 1) All channels live + useRanker=true -> ranker activates (3 beats 2)
        var active = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);
        Assert.Equal(3L, active.Picks[0].SeriesId);

        // 2) useRanker=false -> legacy HybridScore (2 beats 3)
        var optOut = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: false);
        Assert.Equal(2L, optOut.Picks[0].SeriesId);

        // 3) taste=false even though index.Taste is loaded -> ranker MUST fall back to HybridScore (2 beats 3)
        var tasteOff = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: false, ease: true, feel: true, useRanker: true);
        Assert.Equal(2L, tasteOff.Picks[0].SeriesId);

        // 4) feel=false -> ranker MUST fall back (2 beats 3)
        var feelOff = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: false, useRanker: true);
        Assert.Equal(2L, feelOff.Picks[0].SeriesId);

        // 5) ease=false -> ranker MUST fall back (2 beats 3)
        var easeOff = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: false, feel: true, useRanker: true);
        Assert.Equal(2L, easeOff.Picks[0].SeriesId);
    }
}
