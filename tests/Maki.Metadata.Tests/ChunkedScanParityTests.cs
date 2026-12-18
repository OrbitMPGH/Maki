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
/// Pins parity for the SOH-bounded scan primitives: <see cref="TopRowHeap{T}"/> (float and
/// double), <see cref="PagedScoreBuffer"/>, paged crowd scorers, and
/// concurrent <see cref="SemanticRecommender"/> execution against serial execution.
/// </summary>
public class ChunkedScanParityTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-cscan-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData(5000, 1)]
    [InlineData(5000, 400)]
    [InlineData(200, 500)]
    [InlineData(0, 50)]
    [InlineData(50, 0)]
    public void TopRowHeap_matches_full_sort_with_lower_row_tie_break(int count, int capacity)
    {
        var rng = new Random(42);
        var values = new float[count];
        for (var i = 0; i < count; i++)
        {
            // Coarse values force frequent ties; include NaN to verify CompareTo ordering.
            values[i] = i % 97 == 5
                ? float.NaN
                : MathF.Round((float)(rng.NextDouble() * 2.0 - 1.0), 2);
        }

        var heap = new TopRowHeap<float>(capacity);
        for (var i = 0; i < count; i++)
        {
            heap.Offer(values[i], i);
        }

        var expected = Enumerable.Range(0, count)
            .OrderByDescending(i => values[i])
            .ThenBy(i => i)
            .Take(capacity)
            .ToArray();

        Assert.Equal(expected, heap.DrainRowsDescending());
    }

    [Fact]
    public void TopRowHeap_of_double_matches_full_sort_with_ties_and_nan()
    {
        var rng = new Random(99);
        const int count = 1500;
        const int capacity = 120;
        var values = new double[count];
        var heap = new TopRowHeap<double>(capacity);
        for (var i = 0; i < count; i++)
        {
            values[i] = i % 113 == 7 ? double.NaN : Math.Round(rng.NextDouble(), 2);
            heap.Offer(values[i], i);
        }

        var expected = Enumerable.Range(0, count)
            .OrderByDescending(i => values[i])
            .ThenBy(i => i)
            .Take(capacity)
            .Select((row, rank) => (row, rank))
            .ToList();

        Assert.Equal(expected, heap.DrainRankedDescending());
    }

    [Fact]
    public void PagedScoreBuffer_lazy_pages_return_zero_when_untouched()
    {
        using var emptyBuffer = PagedScoreBuffer.Rent(100_000);
        Assert.Equal(0, emptyBuffer.TouchedCount);
        Assert.Equal(0.0, emptyBuffer.Get(0));
        Assert.Equal(0.0, emptyBuffer.Get(99_999));

        emptyBuffer.Add(50_000, 3.5);
        Assert.Equal(1, emptyBuffer.TouchedCount);
        Assert.Equal(0.0, emptyBuffer.Get(0));
        Assert.Equal(3.5, emptyBuffer.Get(50_000));
    }

    [Fact]
    public void ScanAndPool_matches_legacy_full_scan_across_chunk_boundaries_ties_and_non_finite_scales()
    {
        // 10,000 rows crosses the 8,192-row chunk boundary while exercising ties, -Infinity, NaN,
        // TasteClusters mixture, and AvoidNeutralize.Standardized.
        const int rows = 10_000;
        const int dims = 8;
        const int tasteDims = 4;
        var rng = new Random(123);

        var ids = Enumerable.Range(1, rows).Select(i => (long)i).ToArray();
        var data = new sbyte[rows * dims];
        var scales = new float[rows];
        var vec = new float[dims];
        for (var r = 0; r < rows; r++)
        {
            for (var d = 0; d < dims; d++)
            {
                vec[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            EmbeddingMath.NormalizeInPlace(vec);
            scales[r] = EmbeddingMath.Quantize(vec, data.AsSpan(r * dims, dims));
        }

        // Force exact ties across chunk boundary (rows 100 and 8500 share identical vector/scale)
        // plus non-finite scales (-Infinity and NaN).
        data.AsSpan(100 * dims, dims).CopyTo(data.AsSpan(8500 * dims, dims));
        scales[8500] = scales[100];
        scales[50] = float.NegativeInfinity;
        scales[8300] = float.NaN;

        var tasteSlots = new int[rows];
        var tasteData = new sbyte[rows * tasteDims];
        var tasteScales = new float[rows];
        var tVec = new float[tasteDims];
        for (var r = 0; r < rows; r++)
        {
            tasteSlots[r] = r;
            for (var d = 0; d < tasteDims; d++)
            {
                tVec[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            EmbeddingMath.NormalizeInPlace(tVec);
            tasteScales[r] = EmbeddingMath.Quantize(tVec, tasteData.AsSpan(r * tasteDims, tasteDims));
        }

        var tasteLayer = new TasteLayer(tasteSlots, tasteData, tasteScales, tasteDims);
        var index = VectorIndex.FromQuantized(
            ids,
            data,
            scales,
            dims,
            new VectorIndexColumns(
                Years: Enumerable.Repeat(2020, rows).ToArray(),
                Ratings: Enumerable.Repeat(80f, rows).ToArray(),
                Chapters: Enumerable.Repeat(50, rows).ToArray(),
                Types: new byte[rows],
                Statuses: new byte[rows],
                Genres: JaggedInts.From(new int[rows][]),
                Authors: JaggedInts.From(new int[rows][]),
                Artists: JaggedInts.From(new int[rows][]),
                Popularity: Enumerable.Range(1, rows).ToArray(),
                Tags: PackedTags.From(new byte[]?[rows]),
                ContentRatings: new byte[rows],
                Franchise: Enumerable.Repeat(VectorIndex.Unknown, rows).ToArray()),
            new VectorIndexVocabularies(
                new Dictionary<string, byte>(), new Dictionary<string, byte>(),
                new Dictionary<string, int>(), new Dictionary<string, int>(),
                new Dictionary<string, int[]>(), new Dictionary<string, byte>()),
            taste: tasteLayer);

        List<SemanticRecommender.SeedQuery> queries =
        [
            MakeQuery(dims, rng, isCentroid: true),
            MakeQuery(dims, rng, isCentroid: false),
            MakeQuery(dims, rng, isCentroid: false),
        ];
        List<SemanticRecommender.SeedQuery> tasteQueries =
        [
            MakeQuery(tasteDims, rng, isCentroid: false),
            MakeQuery(tasteDims, rng, isCentroid: false),
        ];
        double[] clusterShares = [0.6, 0.4];
        const double clusterTemp = 0.08;
        List<SemanticRecommender.SeedQuery> avoidQueries =
        [
            MakeQuery(dims, rng, isCentroid: false),
            MakeQuery(dims, rng, isCentroid: false),
        ];
        var exclude = new HashSet<long> { 1, 2, 8192, 8193 };
        const int poolPerQuery = 250;

        // Legacy full-array reference scan.
        var refCosines = Enumerable.Range(0, queries.Count).Select(_ => new float[rows]).ToArray();
        var refTaste = Enumerable.Range(0, tasteQueries.Count).Select(_ => new float[rows]).ToArray();
        var refAvoid = Enumerable.Range(0, avoidQueries.Count).Select(_ => new float[rows]).ToArray();
        Span<sbyte> unpacked = stackalloc sbyte[dims];
        for (var r = 0; r < rows; r++)
        {
            if (exclude.Contains(index.IdAt(r)))
            {
                for (var q = 0; q < queries.Count; q++) refCosines[q][r] = float.NegativeInfinity;
                for (var q = 0; q < tasteQueries.Count; q++) refTaste[q][r] = float.NegativeInfinity;
                for (var q = 0; q < avoidQueries.Count; q++) refAvoid[q][r] = float.NegativeInfinity;
                continue;
            }

            index.UnpackRow(r, unpacked);
            var rowScale = index.ScaleAt(r);
            for (var q = 0; q < queries.Count; q++)
            {
                refCosines[q][r] = EmbeddingMath.QuantizedDot(queries[q].Packed, queries[q].Scale, unpacked, rowScale);
            }

            for (var q = 0; q < tasteQueries.Count; q++)
            {
                refTaste[q][r] = index.TasteCosineAt(r, tasteQueries[q].Packed, tasteQueries[q].Scale);
            }

            for (var q = 0; q < avoidQueries.Count; q++)
            {
                refAvoid[q][r] = EmbeddingMath.QuantizedDot(avoidQueries[q].Packed, avoidQueries[q].Scale, unpacked, rowScale);
            }
        }

        var refPooled = SemanticRecommender.FuseByRank(refCosines, rows, poolPerQuery);
        var refScales = SemanticRecommender.MeasureQueries(refCosines, rows);
        var refAvoidScales = SemanticRecommender.MeasureQueries(refAvoid, rows);
        var refTasteMerged = TasteClusters.CombineMixture(refTaste, clusterShares, rows, clusterTemp);

        using var chunked = SemanticRecommender.ScanAndPool(
            index, FilterPlan.None, queries, tasteQueries, clusterShares, clusterTemp,
            avoidQueries, exclude, feel: null, bridge: null, poolPerQuery,
            needQueryScales: true, needAvoidScales: true, CancellationToken.None);

        Assert.Equal(refPooled, chunked.Pooled);
        Assert.DoesNotContain(50, chunked.Pooled);
        Assert.DoesNotContain(8300, chunked.Pooled);
        Assert.Equal(refScales, chunked.Scales);
        Assert.All(chunked.Scales!, s => Assert.True(double.IsFinite(s.Mean) && double.IsFinite(s.Deviation)));
        Assert.Equal(refAvoidScales, chunked.AvoidScales);
        Assert.All(chunked.AvoidScales!, s => Assert.True(double.IsFinite(s.Mean) && double.IsFinite(s.Deviation)));
        for (var r = 0; r < rows; r++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(refTasteMerged[r]), BitConverter.SingleToInt32Bits(chunked.TasteByRow[r]));
            var expectedKept = float.IsFinite(refCosines[0][r]);
            var actualKept = (chunked.KeptBits[r >> 6] & (1UL << (r & 63))) != 0;
            Assert.Equal(expectedKept, actualKept);
        }
    }

    private static SemanticRecommender.SeedQuery MakeQuery(int dims, Random rng, bool isCentroid)
    {
        var vec = new float[dims];
        for (var d = 0; d < dims; d++)
        {
            vec[d] = (float)(rng.NextDouble() * 2 - 1);
        }

        EmbeddingMath.NormalizeInPlace(vec);
        var packed = EmbeddingMath.QuantizeQuery(vec, out var scale);
        return new SemanticRecommender.SeedQuery(packed, scale, null, isCentroid);
    }

    [Fact]
    public void PagedScoreBuffer_tracks_multi_page_sums_negatives_and_insertion_order()
    {
        const int capacity = 9500; // spans 3 x 4,096-double pages
        using var buffer = PagedScoreBuffer.Rent(capacity);
        int[] indices = [0, 4095, 4096, 8191, 8192, 9499, 4096, 8192];
        double[] deltas = [1.5, -2.0, 3.0, 4.25, -1.0, 0.5, -3.0, 2.5];

        for (var i = 0; i < indices.Length; i++)
        {
            buffer.Add(indices[i], deltas[i]);
        }

        Assert.Equal(6, buffer.TouchedCount);
        Assert.Equal([0, 4095, 4096, 8191, 8192, 9499], Enumerable.Range(0, buffer.TouchedCount).Select(buffer.TouchedAt));
        Assert.Equal(1.5, buffer.Get(0));
        Assert.Equal(-2.0, buffer.Get(4095));
        Assert.Equal(0.0, buffer.Get(4096)); // cancelled back to zero, still tracked as touched
        Assert.Equal(4.25, buffer.Get(8191));
        Assert.Equal(1.5, buffer.Get(8192));
        Assert.Equal(0.5, buffer.Get(9499));
        Assert.Equal(0.0, buffer.Get(1234)); // untouched
    }

    [Fact]
    public async Task Paged_crowd_scorers_match_dictionary_scorers_bit_for_bit()
    {
        var graphPath = Path.Combine(_dir, "paged-graph.db");
        using (var conn = new SqliteConnection($"Data Source={graphPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, strength REAL NOT NULL, PRIMARY KEY (a_id, b_id));
                INSERT INTO pair VALUES (1, 10, 4.5), (1, 11, 12.0), (1, 12, 2.0), (2, 10, 6.0), (2, 12, 9.0), (2, 999, 30.0);
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var graph = (await new CoReadCache(new CoReadOptions(graphPath, _dir), NullLogger<CoReadCache>.Instance).GetAsync())!;
        long[] seeds = [1L, 2L];
        var weights = new Dictionary<long, double> { [1L] = 1.3, [2L] = 0.8 };

        var recoDict = RecoGraphScorer.Score(graph, seeds, weights, RecoGraphTuning.Default);
        using (var recoPaged = RecoGraphScorer.ScorePaged(graph, seeds, weights, RecoGraphTuning.Default))
        {
            Assert.Equal(recoDict.Count, recoPaged.TouchedCount);
            foreach (var (id, expected) in recoDict)
            {
                Assert.True(graph.TryGetNode(id, out var node));
                Assert.Equal(expected, recoPaged.Get(node));
            }
        }

        var coReadDict = CoReadScorer.Score(graph, seeds, weights, CoReadTuning.Default);
        using (var coReadPaged = CoReadScorer.ScorePaged(graph, seeds, weights, CoReadTuning.Default))
        {
            Assert.Equal(coReadDict.Count, coReadPaged.TouchedCount);
            foreach (var (id, expected) in coReadDict)
            {
                Assert.True(graph.TryGetNode(id, out var node));
                Assert.Equal(expected, coReadPaged.Get(node));
            }
        }

        var easeTable = EaseTable.Build([
            (1L, 10L, 0.4f),
            (1L, 11L, -0.25f),
            (1L, 12L, 0.1f),
            (2L, 10L, 0.2f),
            (2L, 11L, -0.5f),
            (2L, 12L, -0.05f),
            (2L, 999L, 0.9f),
        ]);
        var easeDict = EaseScorer.Score(easeTable, seeds, weights, EaseTuning.Default);
        using (var easePaged = EaseScorer.ScorePaged(easeTable, seeds, weights, EaseTuning.Default))
        {
            Assert.Equal(easeDict.Count, easePaged.TouchedCount);
            foreach (var (id, expected) in easeDict)
            {
                Assert.True(easeTable.TryGetItem(id, out var item));
                Assert.Equal(expected, easePaged.Get(item));
            }
        }
    }

    [Fact]
    public async Task Concurrent_recommendation_burst_matches_serial_results_bit_for_bit()
    {
        var dumpPath = Path.Combine(_dir, "mangabaka.db");
        var embPath = Path.Combine(_dir, "embeddings.db");
        var tastePath = Path.Combine(_dir, "taste-vectors.db");
        var feelPath = Path.Combine(_dir, "feel-vectors.db");
        var recoPath = Path.Combine(_dir, "reco-edges.db");
        var coReadPath = Path.Combine(_dir, "coread-edges.db");
        var easePath = Path.Combine(_dir, "ease-table.db");

        const int rows = 160;
        const int dims = 8;
        SeedFixture(dumpPath, embPath, tastePath, feelPath, recoPath, coReadPath, easePath, rows, dims);

        var embOpts = new EmbeddingOptions(_dir, embPath, _dir, EmbeddingModelProfile.Base with { Dimensions = dims });
        var dumpOpts = new MangaBakaDumpOptions(dumpPath, _dir);
        var store = new EmbeddingStore(embOpts);
        var vecCache = new VectorIndexCache(
            embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance,
            new TasteVectorOptions(tastePath, _dir), new FeelVectorOptions(feelPath, _dir));
        var recoCache = new RecoGraphCache(new RecoGraphOptions(recoPath, _dir), NullLogger<RecoGraphCache>.Instance);
        var coReadCache = new CoReadCache(new CoReadOptions(coReadPath, _dir), NullLogger<CoReadCache>.Instance);
        var easeCache = new EaseCache(new EaseOptions(easePath, _dir), NullLogger<EaseCache>.Instance);

        var recommender = new SemanticRecommender(
            embOpts, dumpOpts, store, vecCache,
            recoCache, RecoGraphTuning.Default,
            coReadCache, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            RecommenderTuning.Default,
            TasteVectorTuning.Default with { ClusterCount = 2, MinClusterSeeds = 2 },
            easeCache, EaseTuning.Default);

        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8];
        var seedWeights = seeds.ToDictionary(id => id, id => 0.8 + (id % 3) * 0.3);
        var avoidWeights = new Dictionary<long, double> { [15] = 0.9, [16] = 0.7 };
        RecommendationFilters[] filters =
        [
            RecommendationFilters.None,
            new(Types: ["manga"]),
            new(Types: ["manhwa"]),
            new(Genres: ["Action"]),
            new(Genres: ["Romance"]),
            new(YearMin: 2010),
            new(MinRating: 65),
            new(Statuses: ["completed"]),
        ];

        // Serial baseline
        var serial = new string[filters.Length];
        for (var i = 0; i < filters.Length; i++)
        {
            var feats = new List<EmbeddingMath.CandidateFeatures>();
            var pool = await recommender.GetSimilarPoolAsync(
                seeds, [], limit: 20, depth: 40, filters: filters[i],
                seedWeights: seedWeights, avoidWeights: avoidWeights,
                diversity: 0.15, features: feats, feel: i % 2 == 0);
            serial[i] = Digest(pool, feats);
        }

        // Concurrent burst across all 8 requests simultaneously
        var concurrent = await Task.WhenAll(Enumerable.Range(0, filters.Length).Select(i => Task.Run(async () =>
        {
            var feats = new List<EmbeddingMath.CandidateFeatures>();
            var pool = await recommender.GetSimilarPoolAsync(
                seeds, [], limit: 20, depth: 40, filters: filters[i],
                seedWeights: seedWeights, avoidWeights: avoidWeights,
                diversity: 0.15, features: feats, feel: i % 2 == 0);
            return Digest(pool, feats);
        })));

        Assert.Equal(serial, concurrent);
    }

    // The eval harness collects features on the sequential path while production scores on the
    // parallel one, so every per-row term has to agree between them. The second row turns on the
    // terms the plain request leaves at zero: demotion, the page-share penalty, taste imputation for
    // rows with no taste vector, and EASE (the plain fixture's weights net out negative everywhere,
    // so the channel drops out).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fused_parallel_pool_scoring_matches_sequential_features_path_above_threshold(bool everyTerm)
    {
        var dir = Path.Combine(_dir, "fused-parity");
        Directory.CreateDirectory(dir);
        var dumpPath = Path.Combine(dir, "mangabaka.db");
        var embPath = Path.Combine(dir, "embeddings.db");
        var tastePath = Path.Combine(dir, "taste-vectors.db");
        var feelPath = Path.Combine(dir, "feel-vectors.db");
        var recoPath = Path.Combine(dir, "reco-edges.db");
        var coReadPath = Path.Combine(dir, "coread-edges.db");
        var easePath = Path.Combine(dir, "ease-table.db");

        // Large enough that the fused pool exceeds PoolParallelThreshold (512).
        const int rows = 700;
        const int dims = 8;
        SeedFixture(
            dumpPath, embPath, tastePath, feelPath, recoPath, coReadPath, easePath, rows, dims,
            tasteGapEvery: everyTerm ? 4 : 0, easeMixedTargets: everyTerm);

        var embOpts = new EmbeddingOptions(dir, embPath, dir, EmbeddingModelProfile.Base with { Dimensions = dims });
        var dumpOpts = new MangaBakaDumpOptions(dumpPath, dir);
        var store = new EmbeddingStore(embOpts);
        var vecCache = new VectorIndexCache(
            embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance,
            new TasteVectorOptions(tastePath, dir), new FeelVectorOptions(feelPath, dir));
        var recoCache = new RecoGraphCache(new RecoGraphOptions(recoPath, dir), NullLogger<RecoGraphCache>.Instance);
        var coReadCache = new CoReadCache(new CoReadOptions(coReadPath, dir), NullLogger<CoReadCache>.Instance);
        var easeCache = new EaseCache(new EaseOptions(easePath, dir), NullLogger<EaseCache>.Instance);

        var recommender = new SemanticRecommender(
            embOpts, dumpOpts, store, vecCache,
            recoCache, RecoGraphTuning.Default,
            coReadCache, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            RecommenderTuning.Default,
            TasteVectorTuning.Default with { ClusterCount = 2, MinClusterSeeds = 2, MissingShare = everyTerm ? 0.5 : 0 },
            easeCache, EaseTuning.Default,
            pageFrequency: everyTerm
                ? PageFrequency.From(Enumerable.Range(9, rows - 8).ToDictionary(id => (long)id, id => (id % 7) * 0.01))
                : null);

        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8];
        var seedWeights = seeds.ToDictionary(id => id, id => 0.8 + (id % 3) * 0.3);
        var avoidWeights = new Dictionary<long, double> { [15] = 0.9, [16] = 0.7 };
        var demote = everyTerm
            ? Enumerable.Range(9, rows - 8).Where(id => id % 5 == 0).ToDictionary(id => (long)id, id => 0.05 * (id % 3 + 1))
            : null;

        foreach (var useFeel in new[] { true, false })
        {
            var feats = new List<EmbeddingMath.CandidateFeatures>();
            var sequential = await recommender.GetSimilarPoolAsync(
                seeds, [], limit: 80, depth: 600,
                seedWeights: seedWeights, avoidWeights: avoidWeights,
                diversity: 0.15, features: feats, demote: demote, common: everyTerm, feel: useFeel);
            Assert.True(feats.Count >= 512, $"Expected >= 512 scored candidates to exercise parallel path, got {feats.Count}");
            if (everyTerm)
            {
                Assert.Contains(feats, f => f.Ease != 0);
                Assert.Contains(feats, f => f.Id % 4 == 0 && f.Taste > 0); // imputed: no taste vector
            }

            var parallel = await recommender.GetSimilarPoolAsync(
                seeds, [], limit: 80, depth: 600,
                seedWeights: seedWeights, avoidWeights: avoidWeights,
                diversity: 0.15, features: null, demote: demote, common: everyTerm, feel: useFeel);

            Assert.Equal(Digest(sequential, []), Digest(parallel, []));
        }
    }

    [Fact]
    public async Task PrefetchCaches_migrates_legacy_embeddings_database_before_index_build()
    {
        var dir = Path.Combine(_dir, "legacy-prefetch");
        Directory.CreateDirectory(dir);
        var dumpPath = Path.Combine(dir, "mangabaka.db");
        var embPath = Path.Combine(dir, "embeddings.db");
        var recoPath = Path.Combine(dir, "reco-edges.db");
        var coReadPath = Path.Combine(dir, "coread-edges.db");

        const int dims = 4;
        using (var conn = new SqliteConnection($"Data Source={dumpPath};Pooling=False"))
        {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, title TEXT, titles TEXT, native_title TEXT, romaji_title TEXT,
                    state TEXT, rating REAL, content_rating TEXT, type TEXT, status TEXT, year INTEGER,
                    total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, published_start_date TEXT,
                    cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, description TEXT, tags_v2 TEXT);
                """;
            create.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO series (id, title, state, rating, content_rating, type, status, year, total_chapters, genres, authors, popularity_global_current)
                VALUES ($id, $t, 'active', 80, 'safe', 'manga', 'completed', 2020, '20', '["Action"]', '["Author"]', $id)
                """;
            for (var id = 1; id <= 10; id++)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$t", $"Series {id}");
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // Legacy embeddings DB: has series_vectors but predates series_tags and tag_vocab.
        using (var conn = new SqliteConnection($"Data Source={embPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series_vectors (id INTEGER PRIMARY KEY, hash TEXT NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """;
            cmd.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO series_vectors VALUES ($id, 'h', 1.0, $vec)";
            for (var id = 1; id <= 10; id++)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$vec", new byte[] { 100, (byte)(id * 5), 20, 10 });
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        var embOpts = new EmbeddingOptions(dir, embPath, dir, EmbeddingModelProfile.Base with { Dimensions = dims });
        var dumpOpts = new MangaBakaDumpOptions(dumpPath, dir);
        var store = new EmbeddingStore(embOpts);
        var vecCache = new VectorIndexCache(embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance);
        var recoCache = new RecoGraphCache(new RecoGraphOptions(recoPath, dir), NullLogger<RecoGraphCache>.Instance);
        var coReadCache = new CoReadCache(new CoReadOptions(coReadPath, dir), NullLogger<CoReadCache>.Instance);
        var recommender = new SemanticRecommender(
            embOpts, dumpOpts, store, vecCache,
            recoCache, RecoGraphTuning.Default,
            coReadCache, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);

        recommender.PrefetchCaches(coGraph: false, coRead: false, ease: false, common: false);
        var pool = await recommender.GetSimilarPoolAsync(
            [1], [], limit: 5, depth: 5, coGraph: false, coRead: false, taste: false, ease: false);

        Assert.NotEmpty(pool.Picks);
    }

    [Fact]
    public async Task Cold_setup_discards_stale_dump_metadata_when_dump_swaps_before_index_completes()
    {
        var dir = Path.Combine(_dir, "dump-swap-race");
        Directory.CreateDirectory(dir);
        var dumpPath = Path.Combine(dir, "mangabaka.db");
        var dumpBPath = Path.Combine(dir, "mangabaka-b.db");
        var embPath = Path.Combine(dir, "embeddings.db");
        var recoPath = Path.Combine(dir, "reco-edges.db");
        var coReadPath = Path.Combine(dir, "coread-edges.db");

        const int dims = 4;
        static void WriteDump(string path, string seedTitle, long duplicateCandidateId, string genre, int rowCount)
        {
            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, title TEXT, titles TEXT, native_title TEXT, romaji_title TEXT,
                    state TEXT, rating REAL, content_rating TEXT, type TEXT, status TEXT, year INTEGER,
                    total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, published_start_date TEXT,
                    cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, description TEXT, tags_v2 TEXT);
                """;
            create.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO series (id, title, state, rating, content_rating, type, status, year, total_chapters, genres, authors, popularity_global_current)
                VALUES ($id, $t, 'active', 80, 'safe', 'manga', 'completed', 2020, '20', $g, '["Author"]', $id)
                """;
            for (var id = 1; id <= rowCount; id++)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$t", id == 1 || id == duplicateCandidateId ? seedTitle : $"Candidate {id}");
                ins.Parameters.AddWithValue("$g", $"[\"{genre}\"]");
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // Dump A marks candidate 5 as a duplicate title of seed 1; Dump B marks candidate 6 instead.
        WriteDump(dumpPath, "Seed From Dump A", duplicateCandidateId: 5, "Action", 12);
        WriteDump(dumpBPath, "Seed From Dump B", duplicateCandidateId: 6, "Mystery", 25);
        File.SetLastWriteTimeUtc(dumpPath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(dumpBPath, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        var embOpts = new EmbeddingOptions(dir, embPath, dir, EmbeddingModelProfile.Base with { Dimensions = dims });
        var dumpOpts = new MangaBakaDumpOptions(dumpPath, dir);
        var store = new EmbeddingStore(embOpts);
        store.EnsureSchema();
        store.UpsertBatch(Enumerable.Range(1, 25).Select(id =>
            ((long)id, $"h{id}", new float[] { 1f, (id % 5) * 0.1f, 0.2f, 0.1f })).ToList());

        var vecCache = new VectorIndexCache(embOpts, dumpOpts, NullLogger<VectorIndexCache>.Instance);
        var recoCache = new RecoGraphCache(new RecoGraphOptions(recoPath, dir), NullLogger<RecoGraphCache>.Instance);
        var coReadCache = new CoReadCache(new CoReadOptions(coReadPath, dir), NullLogger<CoReadCache>.Instance);
        var recommender = new SemanticRecommender(
            embOpts, dumpOpts, store, vecCache,
            recoCache, RecoGraphTuning.Default,
            coReadCache, CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance);

        using var buildEntered = new ManualResetEventSlim();
        using var setupAttached = new ManualResetEventSlim();
        using var allowSwapComplete = new ManualResetEventSlim();
        var swapped = 0;

        // First caller's build blocks in AfterBuildForTest until setup has attached dump A and we swap in dump B.
        vecCache.AfterBuildForTest = () =>
        {
            if (Interlocked.CompareExchange(ref swapped, 1, 0) == 0)
            {
                buildEntered.Set();
                Assert.True(setupAttached.Wait(TimeSpan.FromSeconds(5)));
                SqliteConnection.ClearAllPools();
                File.Copy(dumpBPath, dumpPath, overwrite: true);
                File.SetLastWriteTimeUtc(dumpPath, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
                allowSwapComplete.Set();
            }
        };

        recommender.AfterSetupAttachForTest = () =>
        {
            setupAttached.Set();
            Assert.True(allowSwapComplete.Wait(TimeSpan.FromSeconds(5)));
        };

        // Start a build on dump A and wait until it is running so GetSimilarPoolAsync joins it
        // while setupTask attaches dump A, then indexTask retries against dump B.
        var firstBuild = vecCache.GetAsync();
        Assert.True(buildEntered.Wait(TimeSpan.FromSeconds(5)));
        var pool = await recommender.GetSimilarPoolAsync(
            [1], [], limit: 25, depth: 25, coGraph: false, coRead: false, taste: false, ease: false);
        await firstBuild;

        var pickedIds = pool.Picks.Select(p => p.SeriesId).ToHashSet();
        Assert.Contains(5L, pickedIds);
        Assert.DoesNotContain(6L, pickedIds);
        Assert.Contains(25L, pickedIds);
    }

    private static string Digest(RankedRecommendationPool pool, List<EmbeddingMath.CandidateFeatures> features)
    {
        var picks = string.Join(";", pool.Picks.Select(p =>
            $"{p.SeriesId}:{p.AuthorMatch}:{p.CoRecommended}:{p.CoRead}:{p.TasteMatch}:" +
            $"{string.Join(",", p.FeelSeedIds ?? [])}:{string.Join(",", p.CoReadSeedIds ?? [])}"));
        var scores = string.Join(";", features.Select(f => $"{f.Id}:{f.Score:R}:{f.Semantic:R}:{f.Taste:R}:{f.Avoid:R}:{f.Ease:R}"));
        return $"{picks}||{scores}";
    }

    private static void SeedFixture(
        string dumpPath, string embPath, string tastePath, string feelPath,
        string recoPath, string coReadPath, string easePath, int rows, int dims,
        int tasteGapEvery = 0, bool easeMixedTargets = false)
    {
        using (var conn = new SqliteConnection($"Data Source={dumpPath};Pooling=False"))
        {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, title TEXT, titles TEXT, native_title TEXT, romaji_title TEXT,
                    state TEXT, rating REAL, content_rating TEXT, type TEXT, status TEXT, year INTEGER,
                    total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, published_start_date TEXT,
                    cover_raw_url TEXT, cover_x250_x1 TEXT, cover_x250_x2 TEXT, description TEXT, tags_v2 TEXT);
                """;
            create.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO series (
                    id, title, state, rating, content_rating, type, status, year,
                    total_chapters, genres, authors, popularity_global_current)
                VALUES ($id, $t, 'active', $r, 'safe', $type, $st, $y, '20', $g, $a, $pop)
                """;
            for (var id = 1; id <= rows; id++)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$t", $"Series {id}");
                ins.Parameters.AddWithValue("$r", 55.0 + (id % 40));
                ins.Parameters.AddWithValue("$type", id % 3 == 0 ? "manhwa" : "manga");
                ins.Parameters.AddWithValue("$st", id % 2 == 0 ? "completed" : "releasing");
                ins.Parameters.AddWithValue("$y", 2000 + (id % 25));
                ins.Parameters.AddWithValue("$g", id % 2 == 0 ? "[\"Action\",\"Drama\"]" : "[\"Romance\",\"Comedy\"]");
                ins.Parameters.AddWithValue("$a", $"[\"Author {id % 12}\"]");
                ins.Parameters.AddWithValue("$pop", id * 17);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        var store = new EmbeddingStore(new EmbeddingOptions(Path.GetDirectoryName(embPath)!, embPath, Path.GetDirectoryName(embPath)!, EmbeddingModelProfile.Base with { Dimensions = dims }));
        store.EnsureSchema();
        var rng = new Random(7);
        var vectors = new List<(long, string, float[])>(rows);
        for (var id = 1; id <= rows; id++)
        {
            var vec = new float[dims];
            for (var d = 0; d < dims; d++)
            {
                vec[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            EmbeddingMath.NormalizeInPlace(vec);
            vectors.Add((id, "h" + id, vec));
        }

        store.UpsertBatch(vectors);

        WriteVectorLayer(tastePath, rows, 6, 11, tasteGapEvery);
        WriteVectorLayer(feelPath, rows, dims, 29);
        WriteRecoGraph(recoPath, rows, 3);
        WriteCoReadGraph(coReadPath, rows, 5);
        WriteEase(easePath, rows, easeMixedTargets);
        SqliteConnection.ClearAllPools();
    }

    /// <param name="gapEvery">Leaves out every id divisible by it; 0 writes every row.</param>
    private static void WriteVectorLayer(string path, int rows, int dims, int seed, int gapEvery = 0)
    {
        var rng = new Random(seed);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = $"""
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL, vec BLOB);
                INSERT INTO meta VALUES ('dimensions', '{dims}');
                """;
            create.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO item_vectors VALUES ($id, $scale, $vec)";
        for (var id = 1; id <= rows; id++)
        {
            var vec = new byte[dims];
            rng.NextBytes(vec);
            for (var d = 0; d < dims; d++)
            {
                if ((sbyte)vec[d] == -128)
                {
                    vec[d] = 129;
                }
            }

            if (gapEvery > 0 && id % gapEvery == 0)
            {
                continue;
            }

            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("$id", id);
            ins.Parameters.AddWithValue("$scale", 0.01);
            ins.Parameters.AddWithValue("$vec", vec);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void WriteRecoGraph(string path, int rows, int step)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL DEFAULT 0, mal_votes INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (a_id, b_id));
                """;
            create.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO pair (a_id, b_id, anilist_votes, mal_votes) VALUES ($a, $b, $av, $mv)";
        for (var a = 1; a <= 12; a++)
        {
            for (var b = a + step; b <= rows; b += step * 2)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$a", a);
                ins.Parameters.AddWithValue("$b", b);
                ins.Parameters.AddWithValue("$av", (a + b) % 10 + 3);
                ins.Parameters.AddWithValue("$mv", (a + b) % 5 + 1);
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private static void WriteCoReadGraph(string path, int rows, int step)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, strength REAL NOT NULL, PRIMARY KEY (a_id, b_id));
                """;
            create.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO pair VALUES ($a, $b, $w)";
        for (var a = 1; a <= 12; a++)
        {
            for (var b = a + step; b <= rows; b += step * 2)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$a", a);
                ins.Parameters.AddWithValue("$b", b);
                ins.Parameters.AddWithValue("$w", (double)((a + b) % 10 + 1) / 10.0);
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    /// <param name="mixedTargets">Flips the sign pattern on every other target so some targets net positive.</param>
    private static void WriteEase(string path, int rows, bool mixedTargets = false)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id));
                """;
            create.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO weight VALUES ($s, $t, $w)";
        for (var s = 1; s <= 10; s++)
        {
            for (var t = 15; t <= rows; t += 4)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$s", s);
                ins.Parameters.AddWithValue("$t", t);
                var parity = mixedTargets ? s + (t / 4) : s + t;
                ins.Parameters.AddWithValue("$w", (parity % 2 == 0 ? 1 : -1) * 0.15);
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }
}
