using Maki.Core.Recommendations;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

public class FeelVectorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-feel-test-{Guid.NewGuid():N}");

    public FeelVectorsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup failure on Windows.
        }
    }

    [Fact]
    public void SearchIgnoresFeelLayerAndReadsTextVectors()
    {
        const int dims = 4;
        var ids = new long[] { 10, 20 };
        var textRaw = new float[][]
        {
            [1, 0, 0, 0],
            [0, 1, 0, 0],
        };
        var feelRaw = new float[][]
        {
            [0, 1, 0, 0],
            [1, 0, 0, 0],
        };

        var textData = new sbyte[ids.Length * dims];
        var textScales = new float[ids.Length];
        var feelData = new sbyte[ids.Length * dims];
        var feelScales = new float[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var tq = EmbeddingMath.QuantizeQuery(textRaw[i], out var ts);
            tq.CopyTo(textData, i * dims);
            textScales[i] = ts;

            var fq = EmbeddingMath.QuantizeQuery(feelRaw[i], out var fs);
            fq.CopyTo(feelData, i * dims);
            feelScales[i] = fs;
        }

        var feelLayer = TasteLayer.FromRows(feelData, feelScales, dims);
        var columns = new VectorIndexColumns(
            new[] { 2020, 2021 },
            new[] { 8.0f, 8.0f },
            new[] { 10, 10 },
            new byte[] { 0, 0 },
            new byte[] { 0, 0 },
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            new[] { 100, 200 },
            new PackedTags([], new int[ids.Length + 1]),
            new byte[] { 0, 0 },
            new[] { VectorIndex.Unknown, VectorIndex.Unknown });
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            new NameMap([]),
            new Dictionary<string, int[]>(),
            new Dictionary<string, byte>());

        var index = VectorIndex.FromQuantized(ids, textData, textScales, dims, columns, vocab, feel: feelLayer);

        // Search must read text vectors (row 0 = [1,0,0,0]), NOT feel vectors (row 1 = [1,0,0,0])
        var hits = index.Search([1, 0, 0, 0], FilterPlan.None, 2);
        Assert.Equal(2, hits.Count);
        Assert.Equal(0, hits[0].Row);
        Assert.True(hits[0].Cosine > 0.9f);

        // Feel helpers must read feel vectors (row 1 = [1,0,0,0])
        var q = EmbeddingMath.QuantizeQuery([1, 0, 0, 0], out var qs);
        Assert.True(index.FeelCosineAt(1, q, qs) > 0.9f);
        Assert.True(index.FeelCosineAt(0, q, qs) < 0.1f);
        Assert.True(index.FeelCosineBetween(0, 1) < 0.1f);
    }

    [Fact]
    public void SnapshotRoundTripsFeelLayer()
    {
        const int dims = 4;
        var ids = new long[] { 1, 2 };
        var packedStride = EmbeddingMath.PackedStride(dims);
        var data = new byte[ids.Length * packedStride];
        var scales = new float[] { 0.01f, 0.01f };
        var feelData = new sbyte[] { 100, 0, 0, 0, 0, 100, 0, 0 };
        var feelScales = new float[] { 0.01f, 0.01f };
        var feel = TasteLayer.FromRows(feelData, feelScales, dims);

        var parts = new VectorIndexParts(
            ids,
            data,
            scales,
            dims,
            new VectorIndexColumns(
                new[] { 2020, 2021 },
                new[] { 7.5f, 8.0f },
                new[] { 12, 24 },
                new byte[] { 0, 0 },
                new byte[] { 0, 0 },
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                new[] { 50, 60 },
                new PackedTags([], new int[ids.Length + 1]),
                new byte[] { 0, 0 },
                [],
                new[] { 1, 2 }),
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            [],
            new Dictionary<string, byte>(),
            Taste: null,
            Feel: feel);

        var snap = Path.Combine(_dir, "test.vecindex");
        VectorIndexSnapshot.Write(snap, "key-v1", parts);
        var loaded = VectorIndexSnapshot.TryRead(snap, "key-v1");

        Assert.NotNull(loaded);
        Assert.NotNull(loaded!.Feel);
        Assert.Equal(dims, loaded.Feel!.Dimensions);
        Assert.True(loaded.Feel.Has(0));
        Assert.True(loaded.Feel.Has(1));
        Assert.Equal(100, loaded.Feel.VectorAt(0)[0]);
        Assert.Equal(100, loaded.Feel.VectorAt(1)[1]);
    }

    [Fact]
    public async Task RecommenderUsesFeelWhenRequestedAndFallsBackCleanlyWhenSeedOrArtifactLacksFeel()
    {
        var dumpPath = Path.Combine(_dir, "mangabaka.db");
        var embPath = Path.Combine(_dir, "embeddings.db");
        var feelPath = Path.Combine(_dir, "feel-vectors.db");

        // 4 series:
        //  1 (seed with feel), 2 (text-close to 1, feel-far from 1), 3 (feel-close to 1, text-far from 1),
        //  4 (seed WITHOUT a feel vector; text-close to 2).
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
                    state TEXT, tags_v2 TEXT, cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, published_start_date TEXT
                );
                INSERT INTO series VALUES
                    (1, 'Seed A', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 100, 'safe', 'active', '[]', NULL, NULL, NULL, NULL),
                    (2, 'Text Match', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL),
                    (3, 'Feel Match', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL),
                    (4, 'Cold Seed', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        var embOptions = new EmbeddingOptions(Path.Combine(_dir, "m"), embPath, Path.Combine(_dir, "c"), EmbeddingModelProfile.Base);
        var store = new EmbeddingStore(embOptions);
        store.EnsureSchema();
        float[] Vec(int hot)
        {
            var v = new float[embOptions.Dimensions];
            v[hot] = 1f;
            return v;
        }

        // In text space: 1, 2, 4 point along dim 0; 3 points along dim 1.
        store.UpsertBatch(
        [
            (1L, "h1", Vec(0)),
            (2L, "h2", Vec(0)),
            (3L, "h3", Vec(1)),
            (4L, "h4", Vec(0)),
        ]);

        // In feel space: 1 and 3 point along dim 0; 2 points along dim 1; 4 has NO feel vector.
        using (var feel = new SqliteConnection($"Data Source={feelPath};Pooling=False"))
        {
            feel.Open();
            using var cmd = feel.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('dimensions', $d), ('trainingFold', 'all'), ('schemaVersion', '1');
                """;
            cmd.Parameters.AddWithValue("$d", embOptions.Dimensions.ToString());
            cmd.ExecuteNonQuery();

            void InsertFeel(long id, int hot)
            {
                var q = EmbeddingMath.QuantizeQuery(Vec(hot), out var scale);
                var bytes = new byte[q.Length];
                Buffer.BlockCopy(q, 0, bytes, 0, q.Length);
                using var ins = feel.CreateCommand();
                ins.CommandText = "INSERT INTO item_vectors VALUES ($id, $s, $v)";
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$s", scale);
                ins.Parameters.AddWithValue("$v", bytes);
                ins.ExecuteNonQuery();
            }

            InsertFeel(1, 0);
            InsertFeel(2, 1);
            InsertFeel(3, 0);
        }

        var dumpOptions = new MangaBakaDumpOptions(dumpPath, Path.Combine(_dir, "c"));
        var feelOptions = new FeelVectorOptions(feelPath, Path.Combine(_dir, "s"));
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: feelOptions);
        var recoGraph = new RecoGraphCache(new RecoGraphOptions(Path.Combine(_dir, "missing-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance);
        var coRead = new CoReadCache(new CoReadOptions(Path.Combine(_dir, "missing-coread.db"), _dir), NullLogger<CoReadCache>.Instance);
        var recommender = new SemanticRecommender(
            embOptions, dumpOptions, store, cache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);

        // With feel: true, seed 1 prefers Feel Match (3) over Text Match (2).
        var withFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Assert.Equal("3", withFeel[0].ProviderId);

        // No per-call choice follows RecommenderTuning.UseFeelVectors, which ships on.
        var byDefault = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false);
        Assert.Equal("3", byDefault[0].ProviderId);

        // With feel: false (the kill switch), seed 1 prefers Text Match (2).
        var withoutFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: false);
        Assert.Equal("2", withoutFeel[0].ProviderId);

        // Seed 4 has no feel vector -> feel: true falls back cleanly to Arctic text space (prefers 1 or 2 over 3).
        var coldFallback = await recommender.GetSimilarAsync([4L], [1L], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Assert.Equal("2", coldFallback[0].ProviderId);

        // Absent feel-vectors.db -> feel: true falls back cleanly to Arctic text space.
        var missingCache = new VectorIndexCache(
            embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance,
            feelOptions: new FeelVectorOptions(Path.Combine(_dir, "absent-feel.db"), Path.Combine(_dir, "s")));
        var missingRecommender = new SemanticRecommender(
            embOptions, dumpOptions, store, missingCache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);
        var absentFallback = await missingRecommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Assert.Equal("2", absentFallback[0].ProviderId);
        var absentByDefault = await missingRecommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false);
        Assert.Equal("2", absentByDefault[0].ProviderId);
    }
}
