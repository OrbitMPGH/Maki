namespace Maki.Metadata.Tests;
public class FeelVectorsTests : IDisposable {
    private readonly TempDir _dir = new();
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    [Fact] public void SearchIgnoresFeelLayerAndReadsTextVectors() {
        const int dims = 4;
        var ids = new long[] { 10, 20 };
        var textRaw = new float[][] { [1, 0, 0, 0], [0, 1, 0, 0], };
        var feelRaw = new float[][] { [0, 1, 0, 0], [1, 0, 0, 0], };
        var textData = new sbyte[ids.Length * dims];
        var textScales = new float[ids.Length];
        var feelData = new sbyte[ids.Length * dims];
        var feelScales = new float[ids.Length];
        for (var i = 0; i < ids.Length; i++) { var tq = EmbeddingMath.QuantizeQuery(textRaw[i], out var ts); tq.CopyTo(textData, i * dims); textScales[i] = ts; var fq = EmbeddingMath.QuantizeQuery(feelRaw[i], out var fs); fq.CopyTo(feelData, i * dims); feelScales[i] = fs; }
        var feelLayer = TasteLayer.FromRows(feelData, feelScales, dims);
        var columns = new VectorIndexColumns(new[] { 2020, 2021 }, new[] { 8.0f, 8.0f }, new[] { 10, 10 }, new byte[] { 0, 0 }, new byte[] { 0, 0 }, JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), new[] { 100, 200 }, new PackedTags([], new int[ids.Length + 1]),
            new byte[] { 0, 0 },
            new[] { VectorIndex.Unknown, VectorIndex.Unknown });
        var vocab = new VectorIndexVocabularies(new Dictionary<string, byte>(), new Dictionary<string, byte>(), new Dictionary<string, int>(), new NameMap([]), new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, dims, columns, vocab, feel: feelLayer);
        var hits = index.Search([1, 0, 0, 0], FilterPlan.None, 2);
        Equal(2, hits.Count);
        Equal(0, hits[0].Row);
        True(hits[0].Cosine > 0.9f);
        var q = EmbeddingMath.QuantizeQuery([1, 0, 0, 0], out var qs);
        True(index.FeelCosineAt(1, q, qs) > 0.9f);
        True(index.FeelCosineAt(0, q, qs) < 0.1f);
        True(index.FeelCosineBetween(0, 1) < 0.1f);
    }
    [Fact] public void SnapshotRoundTripsFeelLayer() {
        const int dims = 4;
        var ids = new long[] { 1, 2 };
        var packedStride = EmbeddingMath.PackedStride(dims);
        var data = new byte[ids.Length * packedStride];
        var scales = new float[] { 0.01f, 0.01f };
        var feelData = new sbyte[] { 100, 0, 0, 0, 0, 100, 0, 0 };
        var feelScales = new float[] { 0.01f, 0.01f };
        var feel = TasteLayer.FromRows(feelData, feelScales, dims);
        var parts = new VectorIndexParts(ids, data, scales, dims, new VectorIndexColumns(new[] { 2020, 2021 }, new[] { 7.5f, 8.0f }, new[] { 12, 24 }, new byte[] { 0, 0 }, new byte[] { 0, 0 }, JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]), new[] { 50, 60 },
                new PackedTags([], new int[ids.Length + 1]),
                new byte[] { 0, 0 },
                [],
                new[] { 1, 2 }),
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            new NameMap([]),
            new Dictionary<string, byte>(),
            Taste: null,
            Feel: feel);
        var snap = Combine(_dir, "test.vecindex");
        VectorIndexSnapshot.Write(snap, "key-v1", parts);
        var loaded = VectorIndexSnapshot.TryRead(snap, "key-v1");
        NotNull(loaded);
        NotNull(loaded!.Feel);
        Equal(dims, loaded.Feel!.Dimensions);
        True(loaded.Feel.Has(0));
        True(loaded.Feel.Has(1));
        Equal(100, loaded.Feel.VectorAt(0)[0]);
        Equal(100, loaded.Feel.VectorAt(1)[1]);
    }
    [Fact] public async Task RecommenderUsesFeelWhenRequestedAndFallsBackCleanlyWhenSeedOrArtifactLacksFeel() {
        var dumpPath = Combine(_dir, "mangabaka.db");
        var embPath = Combine(_dir, "embeddings.db");
        var feelPath = Combine(_dir, "feel-vectors.db");
        using (var dump = new SqliteConnection($"Data Source={dumpPath};Pooling=False")) {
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
                    (1, 'Seed A', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 100, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL),
                    (2, 'Text Match', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL),
                    (3, 'Feel Match', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL),
                    (4, 'Cold Seed', NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga', 2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        var embOptions = new EmbeddingOptions(Combine(_dir, "m"), embPath, Combine(_dir, "c"), EmbeddingModelProfile.Base);
        var store = new EmbeddingStore(embOptions);
        store.EnsureSchema();
        float[] Vec(int hot) { var v = new float[embOptions.Dimensions]; v[hot] = 1f; return v; }
        store.UpsertBatch([(1L, "h1", Vec(0)), (2L, "h2", Vec(0)), (3L, "h3", Vec(1)), (4L, "h4", Vec(0)),]);
        using (var feel = new SqliteConnection($"Data Source={feelPath};Pooling=False")) {
            feel.Open();
            using var cmd = feel.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('dimensions', $d), ('trainingFold', 'all'), ('schemaVersion', '1');
                """;
            cmd.Parameters.AddWithValue("$d", embOptions.Dimensions.ToString());
            cmd.ExecuteNonQuery();
            void InsertFeel(long id, int hot) {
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
        var dumpOptions = new MangaBakaDumpOptions(dumpPath, Combine(_dir, "c"));
        var feelOptions = new FeelVectorOptions(feelPath, Combine(_dir, "s"));
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: feelOptions);
        var recoGraph = new RecoGraphCache(new RecoGraphOptions(Combine(_dir, "missing-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance);
        var coRead = new CoReadCache(new CoReadOptions(Combine(_dir, "missing-coread.db"), _dir), NullLogger<CoReadCache>.Instance);
        var recommender = new SemanticRecommender(embOptions, dumpOptions, store, cache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance);
        var withFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Equal("3", withFeel[0].ProviderId);
        var byDefault = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false);
        Equal("3", byDefault[0].ProviderId);
        var withoutFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: false);
        Equal("2", withoutFeel[0].ProviderId);
        var coldFallback = await recommender.GetSimilarAsync([4L], [1L], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Equal("2", coldFallback[0].ProviderId);
        var missingCache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: new FeelVectorOptions(Combine(_dir, "absent-feel.db"), Combine(_dir, "s")));
        var missingRecommender = new SemanticRecommender(embOptions, dumpOptions, store, missingCache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance);
        var absentFallback = await missingRecommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Equal("2", absentFallback[0].ProviderId);
        var absentByDefault = await missingRecommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false);
        Equal("2", absentByDefault[0].ProviderId);
    }
    [Fact] public async Task A_candidate_with_no_feel_vector_is_scored_on_its_text_vector_not_dropped() {
        var (recommender, cache, _) = Fixture("feelless", (1, 0, 0), (2, 1, 1), (3, 2, 0), (5, 0, null));
        var index = await cache.GetAsync();
        NotNull(index);
        False(index.FeelCoversEveryRow);
        var picks = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        var ids = picks.Select(p => p.ProviderId).ToList();
        Contains("3", ids);
        Contains("5", ids);
        DoesNotContain("2", ids);
    }
    [Fact] public async Task A_shelf_mostly_without_feel_vectors_runs_in_the_text_space() {
        var (recommender, cache, store) = Fixture("mixed", (1, 0, 0), (4, 2, null), (2, 0, 1), (3, 1, 0), (7, 2, 3));
        var textSide = await recommender.GetSimilarAsync([1L, 4L], [], limit: 4, seedWeights: new Dictionary<long, double> { [1] = 1, [4] = 3 }, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        var textIds = textSide.Select(p => p.ProviderId).ToList();
        Contains("2", textIds);
        Contains("7", textIds);
        DoesNotContain("3", textIds);
        var feelSide = await recommender.GetSimilarAsync([1L, 4L], [], limit: 4, seedWeights: new Dictionary<long, double> { [1] = 3, [4] = 1 }, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        Equal("3", feelSide[0].ProviderId);
        var index = await cache.GetAsync();
        var (queries, _, textOnly) = SemanticRecommender.BuildAvoidQueries(store, index, new Dictionary<long, double> { [1] = 1, [4] = 1 }, RecommenderTuning.Default, useFeel: true);
        Equal(2, queries.Count);
        Equal([false, true], queries.Select((q, i) => (q.SeedId, textOnly[i])).OrderBy(x => x.SeedId).Select(x => x.Item2));
        False(SemanticRecommender.FeelCoversSeeds([1L], [1L, 4L], new Dictionary<long, double> { [1] = 1, [4] = 1 }, 0.6));
        True(SemanticRecommender.FeelCoversSeeds([1L], [1L, 4L], new Dictionary<long, double> { [1] = 2, [4] = 1 }, 0.6));
        False(SemanticRecommender.FeelCoversSeeds([], [1L], null, 0.6));
    }
    [Fact] public async Task A_feel_request_reads_the_feel_engines_page_share_table_and_a_text_request_the_other() {
        var dir = Combine(_dir, "tables");
        Directory.CreateDirectory(dir);
        var textPath = Combine(dir, "page-share.txt");
        var feelPath = Combine(dir, "page-share-feel.txt");
        File.WriteAllText(textPath, "2\t0.9\n");
        File.WriteAllText(feelPath, "3\t0.9\n");
        var text = new PageShareCache(new PageShareOptions(textPath, dir), NullLogger<PageShareCache>.Instance);
        var feelOptions = new PageShareOptions(feelPath, dir, Feel: true);
        var feelCache = new PageShareCache(feelOptions, NullLogger<PageShareCache>.Instance);
        var feelTable = new FeelPageShare(feelCache, new PageShareInstaller(null!, feelOptions, feelCache, null!, NullLogger<PageShareInstaller>.Instance));
        var (recommender, _, _) = Fixture("tables-fixture", text, feelTable, [(1, 0, 0), (2, 0, 0), (3, 0, 0), (4, 1, 1)]);
        var inFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, common: true, feel: true);
        var inText = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, common: true, feel: false);
        Equal("2", inFeel[0].ProviderId);
        Equal("3", inText[0].ProviderId);
    }
    [Fact] public async Task A_feel_request_uses_the_text_engines_page_share_table_until_its_own_is_installed() {
        var dir = Combine(_dir, "tables-fallback");
        Directory.CreateDirectory(dir);
        var textPath = Combine(dir, "page-share.txt");
        var feelPath = Combine(dir, "page-share-feel.txt");
        File.WriteAllText(textPath, "2\t0.9\n");
        var text = new PageShareCache(new PageShareOptions(textPath, dir), NullLogger<PageShareCache>.Instance);
        var feelOptions = new PageShareOptions(feelPath, dir, Feel: true);
        var feelCache = new PageShareCache(feelOptions, NullLogger<PageShareCache>.Instance);
        var feelTable = new FeelPageShare(feelCache, new PageShareInstaller(null!, feelOptions, feelCache, null!, NullLogger<PageShareInstaller>.Instance));
        var (recommender, _, _) = Fixture("tables-fallback-fixture", text, feelTable, [(1, 0, 0), (2, 0, 0), (3, 0, 0), (4, 1, 1)]);
        var inFeel = await recommender.GetSimilarAsync([1L], [], limit: 3, coGraph: false, coRead: false, taste: false, ease: false, common: true, feel: true);
        Equal("3", inFeel[0].ProviderId);
    }
    [Theory] [InlineData(0.9f, 1f)]
    [InlineData(-0.9f, -1f)]
    [InlineData(0.1f, 0.5f)]
    public void A_space_map_stays_inside_the_cosine_range(float text, float expected) { var map = new SpaceMap(0.3f, 2f); Equal(expected, map.Apply(text), 3); }
    [Fact] public async Task A_layer_replaced_while_a_build_reads_it_waits_for_that_build() {
        var (_, cache, _) = Fixture("replace", (1, 0, 0), (2, 1, 1), (5, 0, null));
        var live = Combine(_dir, "replace", "feel-vectors.db");
        var staged = Combine(_dir, "replace", "staged-feel.db");
        File.Copy(live, staged);
        using (var conn = new SqliteConnection($"Data Source={staged};Pooling=False")) { conn.Open(); using var cmd = conn.CreateCommand(); cmd.CommandText = "INSERT INTO item_vectors SELECT 5, scale, vec FROM item_vectors WHERE id = 1"; cmd.ExecuteNonQuery(); }
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        cache.DuringLayerReadForTest = label => {
            if (label == "feel") { entered.Release(); release.Wait(); }
        };
        var build = Task.Run(() => cache.GetAsync());
        True(await entered.WaitAsync(Secs(30)));
        var generation = cache.Generation;
        var replace = cache.ReplaceLayerAsync(staged, live);
        await Task.Delay(300);
        False(replace.IsCompleted);
        cache.DuringLayerReadForTest = null;
        release.Release();
        await build;
        await replace;
        Equal(generation + 1, cache.Generation);
        False(File.Exists(staged));
        var index = await cache.GetAsync();
        NotNull(index);
        True(index.FeelCoversEveryRow);
    }
    private (SemanticRecommender Recommender, VectorIndexCache Cache, EmbeddingStore Store) Fixture(string name, params (long Id, int Text, int? Feel)[] rows) => Fixture(name, null, null, rows);
    private (SemanticRecommender Recommender, VectorIndexCache Cache, EmbeddingStore Store) Fixture(string name, PageShareCache? textTable, FeelPageShare? feelTable, (long Id, int Text, int? Feel)[] rows) {
        var dir = Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var dumpPath = Combine(dir, "mangabaka.db");
        var embPath = Combine(dir, "embeddings.db");
        var feelPath = Combine(dir, "feel-vectors.db");
        using (var dump = new SqliteConnection($"Data Source={dumpPath};Pooling=False")) {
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
                """;
            cmd.ExecuteNonQuery();
            foreach (var (id, _, _) in rows) {
                using var ins = dump.CreateCommand();
                ins.CommandText = """
                    INSERT INTO series VALUES ($id, $title, NULL, NULL, NULL, 'desc', 'completed', 80, '10', 'manga',
                        2020, '[]', '[]', '[]', 200, 'safe', 'active', '[]', NULL, NULL, NULL, NULL, NULL)
                    """;
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$title", $"Series {id}");
                ins.ExecuteNonQuery();
            }
        }
        var embOptions = new EmbeddingOptions(Combine(dir, "m"), embPath, Combine(dir, "c"), EmbeddingModelProfile.Base);
        var store = new EmbeddingStore(embOptions);
        store.EnsureSchema();
        float[] Vec(int hot) { var v = new float[embOptions.Dimensions]; v[hot] = 1f; return v; }
        store.UpsertBatch([.. rows.Select(r => (r.Id, $"h{r.Id}", Vec(r.Text)))]);
        using (var feel = new SqliteConnection($"Data Source={feelPath};Pooling=False")) {
            feel.Open();
            using var cmd = feel.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('dimensions', $d), ('trainingFold', 'all'), ('schemaVersion', '1');
                """;
            cmd.Parameters.AddWithValue("$d", embOptions.Dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
            foreach (var (id, _, hot) in rows) {
                if (hot is not { } feelHot) { continue; }
                var q = EmbeddingMath.QuantizeQuery(Vec(feelHot), out var scale);
                var bytes = new byte[q.Length];
                Buffer.BlockCopy(q, 0, bytes, 0, q.Length);
                using var ins = feel.CreateCommand();
                ins.CommandText = "INSERT INTO item_vectors VALUES ($id, $s, $v)";
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$s", scale);
                ins.Parameters.AddWithValue("$v", bytes);
                ins.ExecuteNonQuery();
            }
        }
        var dumpOptions = new MangaBakaDumpOptions(dumpPath, Combine(dir, "c"));
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: new FeelVectorOptions(feelPath, Combine(dir, "s")));
        var recoGraph = new RecoGraphCache(new RecoGraphOptions(Combine(dir, "missing-reco.db"), dir), NullLogger<RecoGraphCache>.Instance);
        var coRead = new CoReadCache(new CoReadOptions(Combine(dir, "missing-coread.db"), dir), NullLogger<CoReadCache>.Instance);
        var recommender = new SemanticRecommender(embOptions, dumpOptions, store, cache, recoGraph, RecoGraphTuning.Default, coRead, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance, pageShareCache: textTable, feelPageShare: feelTable);
        return (recommender, cache, store);
    }
    [Fact] public async Task Full_feel_coverage_still_falls_back_to_text_when_unindexed_seed_carries_most_weight() {
        var (recommender, cache, store) = Fixture("full-feel-unindexed-seed", (1, 0, 0), (2, 0, 1), (3, 1, 0), (7, 2, 3));
        var unindexedText = new float[EmbeddingModelProfile.Base.Dimensions];
        unindexedText[2] = 1f;
        store.UpsertBatch([(99L, "h99", unindexedText)]);
        var index = await cache.GetAsync();
        NotNull(index);
        True(index.FeelCoversEveryRow);
        False(index.TryGetRow(99L, out _));
        var picks = await recommender.GetSimilarAsync([1L, 99L], [], limit: 4, seedWeights: new Dictionary<long, double> { [1] = 1, [99] = 4 }, coGraph: false, coRead: false, taste: false, ease: false, feel: true);
        var ids = picks.Select(p => p.ProviderId).ToList();
        Contains("7", ids);
        Contains("2", ids);
        DoesNotContain("3", ids);
    }
}
