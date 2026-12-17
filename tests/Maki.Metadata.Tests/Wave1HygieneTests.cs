using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// Wave 1 scoring hygiene and channel normalization instrumentation tests:
/// feel-vector fallback in <see cref="ShelfLanes.HybridSides"/>, artist-match symmetry,
/// deterministic id tie-breaks, non-finite scale guards in <see cref="VectorIndexCache"/>,
/// and <see cref="ChannelNormAudit"/>.
/// </summary>
public class Wave1HygieneTests : SemanticRecommenderTestBase
{
    private static float[] Unit(params float[] v)
    {
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm > 0 ? [.. v.Select(x => x / norm)] : v;
    }

    [Fact]
    public void HybridSides_cold_candidate_fallback_uses_feel_vectors_when_active()
    {
        // Rows 0..6: dominant manga cluster A (taste [1,0,0,0], feel [1,0,0,0], text [1,0,0,0])
        // Rows 7..9: side manga cluster B (taste [0,0,1,0], feel [0,0,1,0], text [0,0,1,0])
        // Row 10: cold candidate (no taste vector): text points to A, feel points to B.
        const int count = 11;
        const int dim = 4;
        var textData = new sbyte[count * dim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * dim];
        var tasteScales = new float[count];
        var feelData = new sbyte[count * dim];
        var feelScales = new float[count];
        var ids = new long[count];

        for (var i = 0; i < count; i++)
        {
            ids[i] = 1000 + i;
            if (i < 7)
            {
                var vec = Unit(1f, 0.05f * (i % 2), 0f, 0f);
                textScales[i] = EmbeddingMath.Quantize(vec, textData.AsSpan(i * dim, dim));
                tasteScales[i] = EmbeddingMath.Quantize(vec, tasteData.AsSpan(i * dim, dim));
                feelScales[i] = EmbeddingMath.Quantize(vec, feelData.AsSpan(i * dim, dim));
            }
            else if (i < 10)
            {
                var vec = Unit(0f, 0f, 1f, 0.05f * (i % 2));
                textScales[i] = EmbeddingMath.Quantize(vec, textData.AsSpan(i * dim, dim));
                tasteScales[i] = EmbeddingMath.Quantize(vec, tasteData.AsSpan(i * dim, dim));
                feelScales[i] = EmbeddingMath.Quantize(vec, feelData.AsSpan(i * dim, dim));
            }
            else
            {
                // Cold candidate: text points to cluster A, feel points to cluster B, no taste vector.
                textScales[i] = EmbeddingMath.Quantize(Unit(1f, 0f, 0f, 0f), textData.AsSpan(i * dim, dim));
                feelScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0f), feelData.AsSpan(i * dim, dim));
            }
        }

        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, dim);
        var feelLayer = TasteLayer.FromRows(feelData, feelScales, dim);
        var columns = new VectorIndexColumns(
            new int[count], new float[count], new int[count], new byte[count], new byte[count],
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            new int[count], PackedTags.From(new byte[]?[count]), new byte[count],
            [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(), new Dictionary<string, byte>(),
            new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, dim, columns, vocab, tasteLayer, feel: feelLayer);
        var seeds = ids.Take(10).ToList();

        var (feelSides, feelKeyOf) = ShelfLanes.HybridSides(
            index, seeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.78, useFeel: true);
        var feelSide = Assert.Single(feelSides);
        Assert.Equal(feelSide.Key, feelKeyOf(10));

        var (textSides, textKeyOf) = ShelfLanes.HybridSides(
            index, seeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.78, useFeel: false);
        var textSide = Assert.Single(textSides);
        Assert.NotEqual(textSide.Key, textKeyOf(10));
    }

    [Fact]
    public void HybridSides_falls_back_to_text_when_any_cluster_lacks_feel_vectors()
    {
        // Rows 0..6: dominant manga cluster A (has taste, text, and feel vectors).
        // Rows 7..9: side manga cluster B (has taste and text vectors, NO feel vectors).
        // Row 10: cold candidate (no taste vector): feel points to A, text points to B.
        // Because cluster B has no feel centroid, classification must fall back to the common text
        // space rather than forcing every cold candidate into the feel-covered cluster A.
        const int count = 11;
        const int dim = 4;
        var textData = new sbyte[count * dim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * dim];
        var tasteScales = new float[count];
        var feelData = new sbyte[count * dim];
        var feelScales = new float[count];
        var ids = new long[count];

        for (var i = 0; i < count; i++)
        {
            ids[i] = 2000 + i;
            if (i < 7)
            {
                var vec = Unit(1f, 0.05f * (i % 2), 0f, 0f);
                textScales[i] = EmbeddingMath.Quantize(vec, textData.AsSpan(i * dim, dim));
                tasteScales[i] = EmbeddingMath.Quantize(vec, tasteData.AsSpan(i * dim, dim));
                feelScales[i] = EmbeddingMath.Quantize(vec, feelData.AsSpan(i * dim, dim));
            }
            else if (i < 10)
            {
                var vec = Unit(0f, 0f, 1f, 0.05f * (i % 2));
                textScales[i] = EmbeddingMath.Quantize(vec, textData.AsSpan(i * dim, dim));
                tasteScales[i] = EmbeddingMath.Quantize(vec, tasteData.AsSpan(i * dim, dim));
                // feelScales[i] stays 0f (no feel vector for cluster B)
            }
            else
            {
                textScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0f), textData.AsSpan(i * dim, dim));
                feelScales[i] = EmbeddingMath.Quantize(Unit(1f, 0f, 0f, 0f), feelData.AsSpan(i * dim, dim));
            }
        }

        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, dim);
        var feelLayer = TasteLayer.FromRows(feelData, feelScales, dim);
        var columns = new VectorIndexColumns(
            new int[count], new float[count], new int[count], new byte[count], new byte[count],
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            new int[count], PackedTags.From(new byte[]?[count]), new byte[count],
            [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(), new Dictionary<string, byte>(),
            new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, dim, columns, vocab, tasteLayer, feel: feelLayer);
        var seeds = ids.Take(10).ToList();

        var (sides, keyOf) = ShelfLanes.HybridSides(
            index, seeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.78, useFeel: true);
        var side = Assert.Single(sides);
        Assert.Equal(side.Key, keyOf(10));
    }

    [Fact]
    public async Task Author_match_does_not_leak_seed_artists_when_artists_are_disabled()
    {
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA synchronous = OFF;
                PRAGMA journal_mode = MEMORY;
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                    status TEXT, year INTEGER, title TEXT, titles TEXT, cover_raw_url TEXT, description TEXT,
                    total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT, popularity_global_current INTEGER,
                    cover_x250_x1 TEXT, cover_x250_x2 TEXT, tags_v2 TEXT, cover_raw_thumbhash TEXT);
                INSERT INTO series (
                    id, state, rating, content_rating, type, status, year, title, cover_raw_url,
                    description, total_chapters, genres, authors, artists, popularity_global_current)
                VALUES
                    (1, 'active', 80, 'safe', 'manga', 'completed', 2020, 'Seed', 'http://c/1.jpg', 'desc', '12', '["Action"]', '["Writer A"]', '["Artist B"]', 10),
                    (2, 'active', 80, 'safe', 'manga', 'completed', 2020, 'ArtistAsAuthor', 'http://c/2.jpg', 'desc', '12', '["Action"]', '["Artist B"]', '["Artist B"]', 20),
                    (3, 'active', 80, 'safe', 'manga', 'completed', 2020, 'Unrelated', 'http://c/3.jpg', 'desc', '12', '["Action"]', '["Writer C"]', '["Artist C"]', 30);
                """;
            cmd.ExecuteNonQuery();
        }

        var store = Store();
        var vec = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0.1f).ToArray());
        store.UpsertBatch([(1L, "h1", vec), (2L, "h2", vec), (3L, "h3", vec)]);

        var offRec = Recommender(tuning: RecommenderTuning.Default with { CreditsIncludeArtists = false });
        var offPool = await offRec.GetSimilarPoolAsync([1L], [], limit: 10, depth: 10, feel: false);
        Assert.False(offPool.Picks.Single(p => p.SeriesId == 2).AuthorMatch);

        var onRec = Recommender(tuning: RecommenderTuning.Default with { CreditsIncludeArtists = true });
        var onPool = await onRec.GetSimilarPoolAsync([1L], [], limit: 10, depth: 10, feel: false);
        Assert.True(onPool.Picks.Single(p => p.SeriesId == 2).AuthorMatch);
        Assert.False(onPool.Picks.Single(p => p.SeriesId == 3).AuthorMatch);
    }

    [Fact]
    public async Task Tied_candidates_and_injectors_break_ties_deterministically_by_id()
    {
        // Insert out of id order; identical metadata and vectors must still return ascending MangaBaka id.
        Add(30, "Thirty");
        Add(10, "Ten");
        Add(20, "Twenty");
        Add(1, "Seed");
        WriteDump();

        var store = Store();
        var vec = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", vec), (30L, "h30", vec), (10L, "h10", vec), (20L, "h20", vec)]);

        var rec = Recommender();
        var pool = await rec.GetSimilarPoolAsync([1L], [], limit: 10, depth: 10, feel: false);

        Assert.Equal([10L, 20L, 30L], pool.Picks.Select(p => p.SeriesId).ToArray());

        // Internal injector tie-breaks: identical scores keep lowest rows deterministically.
        float[][] cosines = [[0.5f, 0.5f, 0.5f, 0.5f, 0.5f]];
        var graphInjected = SemanticRecommender.InjectGraphCandidates(
            cosines, [0], new Dictionary<int, double> { [4] = 0.9, [2] = 0.9, [3] = 0.9, [1] = 0.9 },
            RecoGraphTuning.Default with { MaxInjected = 2, MinInjectedScore = 0.5 });
        Assert.Equal([1, 2], graphInjected);

        var coReadInjected = SemanticRecommender.InjectCoReadCandidates(
            cosines, [0], [], new Dictionary<int, double> { [4] = 0.9, [2] = 0.9, [3] = 0.9, [1] = 0.9 },
            CoReadTuning.Default with { MaxInjected = 2, MinInjectedScore = 0.5 });
        Assert.Equal([1, 2], coReadInjected);

        var tasteInjected = SemanticRecommender.InjectTasteCandidates(
            cosines, [0], [], [0.1f, 0.9f, 0.9f, 0.9f, 0.9f],
            TasteVectorTuning.Default with { MaxInjected = 2, MinInjectedScore = 0.5 });
        Assert.Equal([1, 2], tasteInjected);
    }

    [Fact]
    public async Task LoadLayer_skips_negative_and_non_finite_scales()
    {
        Add(1, "Good");
        Add(2, "Negative");
        Add(3, "Infinite");
        WriteDump();

        var store = Store();
        var vec = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        store.UpsertBatch([(1L, "h1", vec), (2L, "h2", vec), (3L, "h3", vec)]);

        var feelPath = Path.Combine(_dir, "feel-vectors.db");
        using (var conn = new SqliteConnection($"Data Source={feelPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            var blob = new byte[Dim];
            blob[0] = 100;
            cmd.CommandText = """
                CREATE TABLE item_vectors (
                    id INTEGER PRIMARY KEY,
                    scale REAL NOT NULL,
                    vec BLOB NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta (key, value) VALUES ('dimensions', $d), ('formatVersion', '1'), ('reserveSpec', 'none');
                INSERT INTO item_vectors (id, scale, vec) VALUES (1, 0.01, $b);
                INSERT INTO item_vectors (id, scale, vec) VALUES (2, -0.01, $b);
                INSERT INTO item_vectors (id, scale, vec) VALUES (3, 1e999, $b);
                """;
            cmd.Parameters.AddWithValue("$d", Dim.ToString());
            cmd.Parameters.AddWithValue("$b", blob);
            cmd.ExecuteNonQuery();
        }

        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var cache = new VectorIndexCache(
            Options(), dump, NullLogger<VectorIndexCache>.Instance,
            feelOptions: new FeelVectorOptions(feelPath, _dir));
        var index = await cache.GetAsync();

        Assert.NotNull(index);
        Assert.NotNull(index!.Feel);
        Assert.True(index.TryGetRow(1, out var r1) && index.HasFeelAt(r1));
        Assert.True(index.TryGetRow(2, out var r2) && !index.HasFeelAt(r2));
        Assert.True(index.TryGetRow(3, out var r3) && !index.HasFeelAt(r3));
    }

    [Fact]
    public async Task ChannelNormAudit_detects_excluded_global_max_and_injected_set_change()
    {
        // Two seeds (1, 2); excluded item 3 holds the global EASE max (2.0);
        // eligible item 4 is orthogonal in text space (so not pooled by top-K if poolPerQuery is small,
        // wait: with 4 items poolPerQuery=200 pools all items; create 205 items so item 4 is outside top-200!).
        Add(1, "Seed 1");
        Add(2, "Seed 2");
        Add(3, "Excluded Hub");
        Add(4, "Eligible Cold Target");
        for (long id = 100; id < 305; id++)
        {
            Add(id, $"Filler {id}");
        }

        WriteDump();

        var store = Store();
        var seedVec = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 1f : 0f).ToArray());
        var fillerVec = Unit(Enumerable.Range(0, Dim).Select(i => i == 0 ? 0.9f : i == 1 ? 0.4f : 0f).ToArray());
        var coldVec = Unit(Enumerable.Range(0, Dim).Select(i => i == 2 ? 1f : 0f).ToArray());
        var batch = new List<(long, string, float[])> { (1L, "h1", seedVec), (2L, "h2", seedVec), (3L, "h3", fillerVec), (4L, "h4", coldVec) };
        for (long id = 100; id < 305; id++)
        {
            batch.Add((id, $"h{id}", fillerVec));
        }

        store.UpsertBatch(batch);

        // Under global max (2.0 from excluded item 3): item 4 scores 0.8 / 2.0 = 0.40 < MinInjectedScore (0.60) -> NOT injected.
        // Under eligible max (0.8 from item 4): item 4 scores 0.8 / 0.8 = 1.00 >= 0.60 -> WOULD be injected!
        var easePath = WriteEase((1L, 3L, 1.0f), (2L, 3L, 1.0f), (1L, 4L, 0.4f), (2L, 4L, 0.4f));
        var rec = Recommender(easePath: easePath, easeTuning: EaseTuning.Default);
        var audit = new ChannelNormAudit();

        await rec.GetSimilarPoolWithTraceAsync(
            seedIds: [1L, 2L],
            excludeIds: [3L],
            limit: 10,
            depth: 10,
            funnel: null,
            feel: false,
            normAudit: audit);

        Assert.Equal(1, audit.Ease.ActiveRequests);
        Assert.Equal(1, audit.Ease.MaxIneligibleRequests);
        Assert.Equal(1, audit.Ease.MaxExcludedRequests);
        Assert.Equal(0, audit.Ease.MaxFilteredRequests);
        Assert.Equal(0, audit.Ease.MaxUnindexedRequests);
        Assert.Single(audit.Ease.IneligibleMaxRatios);
        Assert.Equal(0.4, audit.Ease.IneligibleMaxRatios[0], 3);
        Assert.Equal(0, audit.Ease.BaselineInjectedTotal);
        Assert.Equal(1, audit.Ease.EligibleNormInjectedTotal);
        Assert.Equal(1, audit.Ease.InjectedAddedTotal);
        Assert.Equal(1, audit.Ease.InjectedChangedRequests);
    }
}
