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

    internal static byte[] BuildPayload(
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

    /// <summary>Seed 1, candidate 2 (same space as the seed) and 3 (another space). The blend ranks 2
    /// first; <see cref="InvertingPayload"/> ranks 3 first, so the top pick shows which one ran.</summary>
    private SemanticRecommender CreateRecommender(string sub, RankerModel? ranker, RankerCache? rankerCache, string easeStatuses, bool cold = false, bool crowd = false,
        string factors = "none", bool rankerWithFactors = false)
    {
        var dir = Path.Combine(_dir, sub);
        Directory.CreateDirectory(dir);
        var embPath = Path.Combine(dir, "embeddings.db");
        var dumpPath = Path.Combine(dir, "mangabaka.db");
        var feelPath = Path.Combine(dir, "feel.db");
        var tastePath = Path.Combine(dir, "taste.db");
        var easePath = Path.Combine(dir, "ease.db");

        var embOptions = new EmbeddingOptions(Path.Combine(dir, "m"), embPath, Path.Combine(dir, "c"), EmbeddingModelProfile.Base);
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
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '2'), ('trainingFold', 'all'), ('statuses', $st);
                INSERT INTO weight VALUES (1, 2, 0.2), (1, 3, 0.05);
                """;
            cmd.Parameters.AddWithValue("$st", easeStatuses);
            cmd.ExecuteNonQuery();
            if (factors != "none")
            {
                WriteFactors(easeConn, factors);
            }
        }

        if (crowd)
        {
            foreach (var (file, columns, values) in new[]
            {
                ("missing-reco.db", "anilist_votes INTEGER NOT NULL, mal_votes INTEGER NOT NULL", "50, 0"),
                ("missing-coread.db", "strength REAL NOT NULL", "10.0"),
            })
            {
                using var graph = new SqliteConnection($"Data Source={Path.Combine(dir, file)};Pooling=False");
                graph.Open();
                using var cmd = graph.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, {columns}, PRIMARY KEY (a_id, b_id));
                    INSERT INTO pair VALUES (1, 3, {values});
                    """;
                cmd.ExecuteNonQuery();
            }
        }

        var dumpOptions = new MangaBakaDumpOptions(dumpPath, Path.Combine(dir, "c"));
        var cache = new VectorIndexCache(
            embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance,
            tasteOptions: new TasteVectorOptions(tastePath, Path.Combine(dir, "ts")),
            feelOptions: new FeelVectorOptions(feelPath, Path.Combine(dir, "fs")));
        var recoGraph = new RecoGraphCache(new RecoGraphOptions(Path.Combine(dir, "missing-reco.db"), dir), NullLogger<RecoGraphCache>.Instance);
        var coRead = new CoReadCache(new CoReadOptions(Path.Combine(dir, "missing-coread.db"), dir), NullLogger<CoReadCache>.Instance);
        var easeCache = new EaseCache(new EaseOptions(easePath), NullLogger<EaseCache>.Instance);
        var tuning = RecommenderTuning.Default with { CosineFloor = -1.0, CommonWeight = 0, Lanes = 0, ColdCandidates = cold, RankerWithFactors = rankerWithFactors };

        var recommender = new SemanticRecommender(
            embOptions, dumpOptions, store, cache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance, tuning, TasteVectorTuning.Default, easeCache,
            EaseTuning.Default with { MinSeeds = 1 },
            ranker: ranker,
            rankerCache: rankerCache);
        return recommender;
    }

    /// <summary>
    /// A factor table for the three titles, all of them on the seed's side. "damaged" has a gain of 0,
    /// "uncovered" leaves the seed out of both tables.
    /// </summary>
    private static void WriteFactors(SqliteConnection conn, string kind)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL);
            INSERT INTO meta VALUES ('factorDims', '2'), ('factorUnobserved', '0.1'), ('factorRidge', '0.003'),
                                    ('factorTrainItems', '3'), ('factorSeedScale', '1');
            INSERT INTO factor VALUES (1, {(kind == "damaged" ? 0 : 1)}, x'003C003C'), (2, 1, x'003C003C'), (3, 1, x'00380038');
            {(kind == "uncovered" ? "UPDATE factor SET item_id = 901 WHERE item_id = 1; UPDATE weight SET seed_id = 901;" : "")}
            """;
        cmd.ExecuteNonQuery();
    }

    private RankerCache InstalledRanker(string name)
    {
        var path = WriteDb(name, InvertingPayload());
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL); INSERT INTO share VALUES (999, 0.5);";
        cmd.ExecuteNonQuery();
        return new RankerCache(new RankerOptions(path), NullLogger<RankerCache>.Instance);
    }

    /// <summary>Title 3 first means the ranker ordered the page, title 2 that the blend did.</summary>
    [Theory]
    [InlineData("none", true, 3)]
    [InlineData("damaged", true, 3)]
    [InlineData("uncovered", true, 3)]
    [InlineData("factors", true, 2)]
    [InlineData("factors", false, 2)]
    [InlineData("none", false, 2)]
    public async Task The_blend_replaces_the_installed_ranker_only_where_the_factors_took_part(string factors, bool useRanker, long first)
    {
        var installed = InstalledRanker($"installed-{factors}-{useRanker}.db");
        var recommender = CreateRecommender($"gate-{factors}-{useRanker}", null, installed, "COMPLETED,CURRENT", factors: factors);

        async Task<long> Top() => (await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, weights: EmbeddingMath.Weights.PersonalShelf, coGraph: false, coRead: false,
            taste: true, ease: true, feel: true, useRanker: useRanker)).Picks[0].SeriesId;

        Assert.Equal(first, await Top());
        Assert.Equal(first == 3, installed.IsLoaded);
        Assert.Equal(first == 3 ? 1 : 0, recommender.RankedRequests);

        // Loaded by something else, such as the status page: a request that asked and did not need it lets go.
        Assert.NotNull(await installed.GetAsync());
        Assert.Equal(first, await Top());
        Assert.Equal(first == 3 || !useRanker, installed.IsLoaded);
    }

    [Fact]
    public async Task A_ranker_allowed_on_factors_still_runs()
    {
        var recommender = CreateRecommender(
            "allowed", RankerModel.LoadFromBytes(InvertingPayload()), null, "COMPLETED,CURRENT", factors: "factors", rankerWithFactors: true);

        var pool = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);

        Assert.Equal(3L, pool.Picks[0].SeriesId);
        Assert.Equal(1, recommender.RankedRequests);
    }

    /// <summary>The table knows one seed. At a quarter of the shelf its factors take part and the blend orders the page.</summary>
    [Theory]
    [InlineData(1_000, 3)]
    [InlineData(5, 3)]
    [InlineData(4, 2)]
    public async Task The_installed_ranker_keeps_a_shelf_the_table_knows_too_little_of(int shelf, long first)
    {
        var recommender = CreateRecommender(
            $"known-{shelf}", null, InstalledRanker($"known-{shelf}.db"), "COMPLETED,CURRENT", factors: "factors");
        long[] seeds = [1, .. Enumerable.Range(5_000, shelf - 1).Select(i => (long)i)];

        var pool = await recommender.GetSimilarPoolAsync(
            seeds, [], limit: 2, depth: 2, weights: EmbeddingMath.Weights.PersonalShelf, coGraph: false, coRead: false,
            taste: true, ease: true, feel: true, useRanker: true);

        Assert.Equal(first, pool.Picks[0].SeriesId);
        Assert.Equal(first == 3 ? 1 : 0, recommender.RankedRequests);
    }

    internal static byte[] InvertingPayload() => BuildPayload(
        linearBias: 0f, outputScale: 1f, outputIntercept: 0f,
        linearTerms: [(RankerFeatureSchema.Semantic, -10f)], trees: []);

    [Fact]
    public async Task SemanticRecommender_OnlyActivatesRankerWhenFeelTasteAndEaseAreLive()
    {
        var recommender = CreateRecommender("explicit", RankerModel.LoadFromBytes(InvertingPayload()), null, "COMPLETED,CURRENT");

        // 1) All channels live + useRanker=true -> ranker activates (3 beats 2)
        var active = await recommender.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);
        Assert.Equal(3L, active.Picks[0].SeriesId);
        Assert.Equal(1, recommender.RankedRequests);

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

        // The evaluation harness fails a run on the first count and reports the second.
        Assert.Equal(1, recommender.RankedRequests);
        Assert.Equal(3, recommender.RankerFallbacks);
    }

    [Fact]
    public async Task Cold_candidates_are_ranked_without_their_crowd_signals()
    {
        var ranker = RankerModel.LoadFromBytes(BuildPayload(
            linearBias: 0f, outputScale: 1f, outputIntercept: 0f,
            linearTerms: [(RankerFeatureSchema.Taste, -10f), (RankerFeatureSchema.Semantic, 1f)], trees: []));

        async Task<(long First, List<EmbeddingMath.CandidateFeatures> Features, long Ranked)> Rank(string name, bool cold, bool useRanker = true)
        {
            var recommender = CreateRecommender(name, ranker, null, "COMPLETED,CURRENT", cold, crowd: true);
            var features = new List<EmbeddingMath.CandidateFeatures>();
            var pool = await recommender.GetSimilarPoolAsync(
                [1L], [], limit: 2, depth: 2, obscurity: 0.5, coGraph: true, coRead: true, taste: true, ease: true,
                features: features, feel: true, useRanker: useRanker);
            return (pool.Picks[0].SeriesId, features, recommender.RankedRequests);
        }

        var warm = await Rank("warm", cold: false);
        var cold = await Rank("cold", cold: true);

        Assert.Equal(3L, warm.First);
        Assert.Contains(warm.Features, f => f.Taste > 0);
        Assert.Contains(warm.Features, f => f.Ease > 0);
        Assert.Contains(warm.Features, f => f.Graph > 0);
        Assert.Contains(warm.Features, f => f.CoRead > 0);
        Assert.True(warm.Features.Select(f => f.PopularityRank).Distinct().Count() > 1);

        Assert.Equal(2L, cold.First);
        Assert.All(cold.Features, f => Assert.Equal((0.0, 0.0, 0.0, 0.0), (f.Taste, f.Ease, f.Graph, f.CoRead)));
        Assert.All(cold.Features, f => Assert.Equal(0, f.PopularityRank));
        Assert.Single(cold.Features.Select(f => f.Percentile).Distinct());
        Assert.Single(cold.Features.Select(f => f.Quality).Distinct());
        Assert.All(cold.Features, f => Assert.Equal(0, f.AvailabilityFlags & EmbeddingMath.AvailTaste));
        Assert.Contains(cold.Features, f => f.Semantic > 0);
        Assert.Equal(1, cold.Ranked);
    }

    private string WriteBundle(string name, bool requiresMixedEase)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE model (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);
            CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('featureSchema', 'v1'),
                                    ('modelKind', 'linear'), ('requiresMixedEase', $mixed);
            INSERT INTO model VALUES (1, $blob);
            INSERT INTO share VALUES (1, 0.1), (2, 0.1), (3, 0.1);
            """;
        cmd.Parameters.AddWithValue("$mixed", requiresMixedEase ? "true" : "false");
        cmd.Parameters.AddWithValue("$blob", InvertingPayload());
        cmd.ExecuteNonQuery();
        return path;
    }

    [Fact]
    public async Task An_installed_bundle_ranks_only_on_an_EASE_table_of_the_kind_it_was_trained_on()
    {
        var bundleCache = new RankerCache(new RankerOptions(WriteBundle("mixed-bundle.db", requiresMixedEase: true)), NullLogger<RankerCache>.Instance);

        var mixed = CreateRecommender("mixed", null, bundleCache, "COMPLETED,CURRENT=0.5");
        var completionOnly = CreateRecommender("completion", null, bundleCache, "COMPLETED");

        var ranked = await mixed.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);
        var fellBack = await completionOnly.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);
        var notAsked = await mixed.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: false);

        Assert.Equal(3L, ranked.Picks[0].SeriesId);
        Assert.Equal(2L, fellBack.Picks[0].SeriesId);
        Assert.Equal(2L, notAsked.Picks[0].SeriesId);
    }

    [Fact]
    public async Task A_bundle_that_does_not_ask_for_mixed_EASE_ranks_on_a_completion_only_table()
    {
        var bundleCache = new RankerCache(new RankerOptions(WriteBundle("plain-bundle.db", requiresMixedEase: false)), NullLogger<RankerCache>.Instance);
        var completionOnly = CreateRecommender("plain", null, bundleCache, "COMPLETED");

        var ranked = await completionOnly.GetSimilarPoolAsync(
            [1L], [], limit: 2, depth: 2, coGraph: false, coRead: false, taste: true, ease: true, feel: true, useRanker: true);

        Assert.Equal(3L, ranked.Picks[0].SeriesId);
    }
}
