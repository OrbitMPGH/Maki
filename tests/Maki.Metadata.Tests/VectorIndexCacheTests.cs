using System.Collections.Concurrent;
using System.Text;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

public class VectorIndexCacheTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dumpPath;
    private readonly string _vectorPath;

    private static readonly Lazy<byte[]> SeedDumpBytes = new(() =>
    {
        var temp = Path.Combine(Path.GetTempPath(), $"maki-vindex-seed-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA synchronous = OFF;
                    PRAGMA journal_mode = MEMORY;
                    CREATE TABLE series (
                        id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                        status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                        popularity_global_current INTEGER);
                    INSERT INTO series VALUES (1, 'active', 80, 'safe', 'manga', 'completed', 1999, '12', '["Action"]', '["Miura"]', NULL, 3);
                    INSERT INTO series VALUES (2, 'active', 70, 'safe', 'manhwa', 'releasing', 2015, '30.5', '["Romance"]', '["Miura","Other"]', NULL, 240);
                    INSERT INTO series VALUES (3, 'active', 60, 'safe', 'manga', 'completed', NULL, NULL, NULL, NULL, NULL, NULL);
                    INSERT INTO series VALUES (4, 'active', 90, 'pornographic', 'manga', 'completed', 2000, '5', NULL, NULL, NULL, 9);
                    """;
                cmd.ExecuteNonQuery();
            }

            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    });

    public VectorIndexCacheTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "maki-vindex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dumpPath = Path.Combine(_dir, "mangabaka.db");
        _vectorPath = Path.Combine(_dir, "embeddings.db");
        File.WriteAllBytes(_dumpPath, SeedDumpBytes.Value);
    }

    [Fact]
    public async Task Build_ReadsCandidatesAndTheirDumpColumns()
    {
        Store().UpsertBatch([
            (1L, "h", [1f, 0f, 0f, 0f]),
            (2L, "h", [0f, 1f, 0f, 0f]),
            (3L, "h", [0f, 0f, 1f, 0f]),
        ]);

        var index = await Cache(dimensions: 4).GetAsync();

        Assert.NotNull(index);
        Assert.Equal(3, index!.Count);
        Assert.Equal(4, index.Dimensions);

        // Filters read the dump columns the build copied in.
        Assert.True(index.TryGetRow(2, out var manhwaRow));
        Assert.True(index.Matches(manhwaRow, index.Plan(new RecommendationFilters(Types: ["manhwa"]))));
        Assert.True(index.Matches(manhwaRow, index.Plan(new RecommendationFilters(MinChapters: 30))));
        Assert.True(index.TryGetRow(1, out var actionRow));
        Assert.True(index.Matches(actionRow, index.Plan(new RecommendationFilters(Genres: ["Action"]))));
        Assert.False(index.Matches(actionRow, index.Plan(new RecommendationFilters(Genres: ["Romance"]))));

        // Scoring columns: authors are interned and shared across rows, popularity is the raw
        // rank, and a null one reads as Unknown rather than 0 (which would be "most popular").
        Assert.True(index.TryGetAuthorId("Miura", out var miura));
        Assert.Contains(miura, index.AuthorsAt(actionRow).ToArray());
        Assert.Contains(miura, index.AuthorsAt(manhwaRow).ToArray());
        Assert.Equal(3, index.PopularityAt(actionRow));
        Assert.True(index.TryGetRow(3, out var sparseRow));
        Assert.Equal(VectorIndex.Unknown, index.PopularityAt(sparseRow));
        Assert.Empty(index.AuthorsAt(sparseRow).ToArray());
    }

    [Fact]
    public async Task Build_TrimsIneligibleAndMissingDumpRowsFromVectorCapacity()
    {
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET type = 'novel' WHERE id = 1;
                UPDATE series SET state = 'merged' WHERE id = 2;
                UPDATE series SET rating = NULL WHERE id = 3;
                """;
            cmd.ExecuteNonQuery();
        }

        Store().UpsertBatch(Enumerable.Range(1, 5)
            .Select(id => ((long)id, "h", new[] { 1f, 0f, 0f, 0f })).ToList());

        var index = await Cache(dimensions: 4).GetAsync();

        Assert.NotNull(index);
        Assert.Equal(1, index.Count);
        Assert.Equal(4L, index.IdAt(0));
        Assert.Equal(2000, index.YearAt(0));
        Assert.Equal(90, index.RatingAt(0));
        Assert.Equal(9, index.PopularityAt(0));
        Assert.Equal([1f, 0f, 0f, 0f], index.VectorAt(0));
        Assert.False(index.TryGetRow(0, out _));
        Assert.False(index.TryGetRow(5, out _));
    }

    [Fact]
    public async Task Build_VectorsWithoutAnyEligibleDumpRows_IsEmpty()
    {
        Store().UpsertBatch([(999L, "h", [1f, 0f, 0f, 0f])]);

        Assert.Null(await Cache(dimensions: 4).GetAsync());
    }

    [Fact]
    public async Task Build_LoadsPornographicRowsButOnlyASearchWithThatCeilingMatchesThem()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f]), (4L, "h", [0f, 1f, 0f, 0f])]);

        var index = await Cache(dimensions: 4).GetAsync();

        // Loaded into the index like any other rated row — content rating is bounded per search
        // (see VectorIndex.Matches), not by excluding the row from the build.
        Assert.Equal(2, index!.Count);
        Assert.True(index.TryGetRow(4, out var pornographicRow));
        Assert.True(index.Matches(
            pornographicRow, index.Plan(new RecommendationFilters(ContentRatings: [ContentRating.Pornographic]))));
        Assert.False(index.Matches(
            pornographicRow, index.Plan(new RecommendationFilters(ContentRatings: [ContentRating.Safe]))));
    }

    [Fact]
    public async Task A_safe_ceiling_asking_for_only_pornographic_rows_gets_none()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f]), (4L, "h", [0f, 1f, 0f, 0f])]);
        var index = await Cache(dimensions: 4).GetAsync();
        Assert.True(index!.TryGetRow(4, out var pornographicRow));

        // What a tampered request used to produce: the clamp dropped every requested rating and the
        // empty list that was left read as "no constraint", so every rating came back.
        var clamped = ContentRating.Clamp([ContentRating.Pornographic], ContentRating.Safe);

        Assert.False(index.Matches(pornographicRow, index.Plan(new RecommendationFilters(ContentRatings: clamped))));
        Assert.True(index.Plan(new RecommendationFilters(ContentRatings: [])).Impossible);
    }

    [Fact]
    public async Task Build_KeepsOnlyVectorsMatchingTheConfiguredModelWidth()
    {
        // What a model change looks like mid-migration: the table holds both widths at once.
        Store().UpsertBatch([
            (1L, "old", [1f, 0f, 0f, 0f]),          // previous model, 4 dims
            (2L, "new", [0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f]), // current model, 8 dims
            (3L, "new", [0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f]),
        ]);

        var index = await Cache(dimensions: 8).GetAsync();

        Assert.NotNull(index);
        Assert.Equal(8, index!.Dimensions);
        Assert.Equal([2L, 3L], Enumerable.Range(0, index.Count).Select(index.IdAt));
    }

    [Fact]
    public async Task An_empty_build_is_not_repeated_until_the_vectors_change()
    {
        // After a model change every stored vector has the old width, and without a memo each
        // search and recommendation request ran the full scan again to find nothing.
        Store().UpsertBatch([(1L, "old", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 8);
        var builds = 0;
        cache.AfterBuildForTest = () => builds++;

        Assert.Null(await cache.GetAsync());
        Assert.Null(await cache.GetAsync());
        cache.WarmInBackground();
        Assert.Equal(1, builds);

        Store().UpsertBatch([(2L, "new", [0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f])]);

        var index = await cache.GetAsync();
        Assert.Equal(2, builds);
        Assert.Equal([2L], Enumerable.Range(0, index!.Count).Select(index.IdAt));
    }

    [Fact]
    public async Task A_taste_artifact_holding_a_null_vector_does_not_break_the_build()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f]), (2L, "h", [0f, 1f, 0f, 0f])]);
        var tastePath = Path.Combine(_dir, "taste-vectors.db");
        using (var conn = new SqliteConnection($"Data Source={tastePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL, vec BLOB);
                INSERT INTO meta VALUES ('dimensions', '4');
                INSERT INTO item_vectors VALUES (1, 0.1, NULL);
                INSERT INTO item_vectors VALUES (2, 0.1, x'01020304');
                """;
            cmd.ExecuteNonQuery();
        }

        var cache = new VectorIndexCache(
            new EmbeddingOptions(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(_dumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance,
            new Maki.Metadata.Taste.TasteVectorOptions(tastePath, _dir));

        var index = await cache.GetAsync();

        Assert.NotNull(index);
        Assert.Equal(1, index!.Taste?.Covered);
    }

    [Fact]
    public async Task Only_a_build_that_reads_every_vector_reports_itself_as_from_scratch()
    {
        var store = Store();
        store.UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);
        bool? duringBuild = null;
        cache.AfterBuildForTest = () => duringBuild = cache.IsBuildingFromScratch;

        Assert.NotNull(await cache.GetAsync());
        await cache.SnapshotSavedForTest;
        Assert.True(duringBuild);
        Assert.False(cache.IsBuildingFromScratch);

        var reloaded = Cache(dimensions: 4);
        bool? duringReload = null;
        reloaded.AfterBuildForTest = () => duringReload = reloaded.IsBuildingFromScratch;
        Assert.NotNull(await reloaded.GetAsync());
        Assert.False(duringReload);
    }

    [Fact]
    public async Task Invalidate_ForcesARebuild()
    {
        var store = Store();
        store.UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);

        var first = await cache.GetAsync();
        // A fresh build is swapped for its memory-mapped twin once the background snapshot save lands.
        await cache.SnapshotSavedForTest;
        first = await cache.GetAsync();
        Assert.Equal(1, first!.Count);
        Assert.Same(first, await cache.GetAsync()); // cached instance, not rebuilt

        store.UpsertBatch([(2L, "h", [0f, 1f, 0f, 0f])]);
        Assert.Equal(1, (await cache.GetAsync())!.Count); // still the stale index
        cache.Invalidate();
        Assert.Equal(2, (await cache.GetAsync())!.Count);
    }

    [Fact]
    public async Task An_invalidate_landing_during_a_build_is_not_lost()
    {
        var store = Store();
        store.UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);
        cache.AfterBuildForTest = () =>
        {
            cache.AfterBuildForTest = null;
            store.UpsertBatch([(2L, "h", [0f, 1f, 0f, 0f])]);
            cache.Invalidate();
        };

        Assert.Equal(1, (await cache.GetAsync())!.Count);
        Assert.False(cache.IsLoaded);
        Assert.Equal(2, (await cache.GetAsync())!.Count);
    }

    [Fact]
    public async Task A_caller_arriving_after_an_invalidate_does_not_take_the_build_it_outdated()
    {
        var store = Store();
        store.UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);
        Task<VectorIndex?>? late = null;
        cache.AfterBuildForTest = () =>
        {
            cache.AfterBuildForTest = null;
            store.UpsertBatch([(2L, "h", [0f, 1f, 0f, 0f])]);
            cache.Invalidate();
            // Joins the build that is still running, which read the file before the invalidate.
            late = cache.GetAsync();
        };

        Assert.Equal(1, (await cache.GetAsync())!.Count);
        Assert.NotNull(late);
        Assert.Equal(2, (await late!)!.Count);
    }

    [Fact]
    public async Task A_cancelled_caller_does_not_abort_the_shared_build()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);
        var built = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var builds = 0;
        cache.AfterBuildForTest = () =>
        {
            Interlocked.Increment(ref builds);
            built.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        using var cts = new CancellationTokenSource();
        var first = cache.GetAsync(cts.Token);
        Assert.True(built.Wait(TimeSpan.FromSeconds(10)));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = cache.GetAsync();
        release.Set();

        Assert.Equal(1, (await second)!.Count);
        Assert.True(cache.IsLoaded);
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task Franchises_LoadOnlyOnDemand_OnceAcrossConcurrentReaders()
    {
        AddFranchiseColumns();
        Store().UpsertBatch([
            (1L, "h", [1f, 0f, 0f, 0f]),
            (3L, "h", [0f, 1f, 0f, 0f]),
            (4L, "h", [0f, 0f, 1f, 0f]),
        ]);
        var logger = new RecordingLogger();
        var index = (await Cache(dimensions: 4, logger).GetAsync())!;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("Franchise graph:"));
        Assert.True(index.TryGetRow(1, out var first));
        Assert.True(index.TryGetRow(3, out var last));
        Assert.True(index.TryGetRow(4, out var unrelated));

        var components = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => index.FranchiseAt(first))));

        Assert.NotEqual(VectorIndex.Unknown, components[0]);
        Assert.All(components, c => Assert.Equal(components[0], c));
        // The middle volume (2) has no vector, but still connects 1 and 3.
        Assert.Equal(components[0], index.FranchiseAt(last));
        Assert.Equal(VectorIndex.Unknown, index.FranchiseAt(unrelated));
        Assert.Single(logger.Messages, m => m.Contains("Franchise graph:"));
    }

    [Fact]
    public async Task Franchises_OldDumpWithoutRelationshipsFallsBackOnlyWhenRequested()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var logger = new RecordingLogger();
        var index = (await Cache(dimensions: 4, logger).GetAsync())!;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("Could not build the franchise graph"));
        Assert.Equal(VectorIndex.Unknown, index.FranchiseAt(0));
        Assert.Equal(VectorIndex.Unknown, index.FranchiseAt(0));
        Assert.Single(logger.Messages, m => m.Contains("Could not build the franchise graph"));
    }

    [Fact]
    public async Task Franchises_RebuildAfterInvalidation_WithoutChangingAnAlreadyLoadedIndex()
    {
        AddFranchiseColumns();
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var logger = new RecordingLogger();
        var cache = Cache(dimensions: 4, logger);
        var first = (await cache.GetAsync())!;
        var original = first.FranchiseAt(0);
        Assert.NotEqual(VectorIndex.Unknown, original);

        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET relationships_sequel = NULL";
            cmd.ExecuteNonQuery();
        }

        cache.Invalidate();
        var rebuilt = (await cache.GetAsync())!;
        Assert.Single(logger.Messages, m => m.Contains("Franchise graph:"));
        Assert.Equal(VectorIndex.Unknown, rebuilt.FranchiseAt(0));
        Assert.Equal(original, first.FranchiseAt(0));
        Assert.Equal(2, logger.Messages.Count(m => m.Contains("Franchise graph:")));
    }

    [Fact]
    public async Task Build_WithoutAPublishedStartDateColumn_StillBuilds_FallingBackToTheYear()
    {
        // The fixture's schema in the constructor never had this column — the old-dump case.
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);

        var index = await Cache(dimensions: 4).GetAsync();

        Assert.NotNull(index);
        Assert.True(index!.TryGetRow(1, out var row));
        Assert.Equal(new DateOnly(1999, 1, 1).DayNumber, index.StartDayAt(row));
    }

    [Fact]
    public async Task Build_WithAPublishedStartDateColumn_ReadsItOverTheYear()
    {
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE series ADD COLUMN published_start_date TEXT;
                UPDATE series SET published_start_date = '1990-07-08' WHERE id = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var index = await Cache(dimensions: 4).GetAsync();

        Assert.True(index!.TryGetRow(1, out var row));
        Assert.Equal(new DateOnly(1990, 7, 8).DayNumber, index.StartDayAt(row));
    }

    [Theory]
    [InlineData("2020-05-15", 2020, 5, 15)]
    [InlineData("2020-05", 2020, 5, 1)]
    [InlineData("2020", 2020, 1, 1)]
    [InlineData("2020-05-15T10:30:00Z", 2020, 5, 15)]
    public void ParseStartDayUtf8_ParsesFullAndPartialDates(string value, int year, int month, int day)
    {
        Assert.Equal(new DateOnly(year, month, day).DayNumber, VectorIndexCache.ParseStartDayUtf8(Encoding.UTF8.GetBytes(value)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not a date")]
    [InlineData("2020-13-40")]
    public void ParseStartDayUtf8_ReturnsNull_ForGarbage(string? value)
    {
        var utf8 = value is null ? default : Encoding.UTF8.GetBytes(value);
        Assert.Null(VectorIndexCache.ParseStartDayUtf8(utf8));
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData(" 30.5 ", 30)]
    [InlineData("   ", null)]
    [InlineData("abc", null)]
    public void ParseCountUtf8_ParsesWholeAndFractionalNumbers(string value, int? expected)
    {
        Assert.Equal(expected, VectorIndexCache.ParseCountUtf8(Encoding.UTF8.GetBytes(value)));
    }

    [Fact]
    public async Task Utf16_dump_preserves_metadata_escaped_json_and_numeric_chapter_affinity()
    {
        var utf16Dump = Path.Combine(_dir, "mangabaka-utf16.db");
        var utf16Vectors = Path.Combine(_dir, "embeddings-utf16.db");
        using (var conn = new SqliteConnection($"Data Source={utf16Dump};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA encoding = 'UTF-16le';
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                    status TEXT, year INTEGER, total_chapters NUMERIC, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER, published_start_date TEXT);
                INSERT INTO series VALUES (
                    1, 'active', 82.5, 'safe', 'manga', 'completed', 2020, 48,
                    '["Action","Sci-Fi"]', '["Oda\u0020Eiichiro", null]', '["Oda\"Art\""]',
                    12, '2020-04-15');
                """;
            cmd.ExecuteNonQuery();
        }

        // SQLite requires attached databases to share the main database's text encoding,
        // and only writes the encoding header once at least one page is allocated.
        using (var conn = new SqliteConnection($"Data Source={utf16Vectors};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA encoding = 'UTF-16le'; CREATE TABLE _init(x); DROP TABLE _init;";
            cmd.ExecuteNonQuery();
        }

        var utf16Opts = new EmbeddingOptions(_dir, utf16Vectors, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 });
        var utf16Store = new EmbeddingStore(utf16Opts);
        utf16Store.EnsureSchema();
        utf16Store.UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);

        var cache = new VectorIndexCache(
            utf16Opts,
            new MangaBakaDumpOptions(utf16Dump, _dir),
            NullLogger<VectorIndexCache>.Instance);

        var index = (await cache.GetAsync())!;
        Assert.True(index.TryGetRow(1, out var row));
        Assert.Equal(new DateOnly(2020, 4, 15).DayNumber, index.StartDayAt(row));
        Assert.True(index.TryGetGenreId("Action", out var actionId));
        Assert.True(index.TryGetGenreId("Sci-Fi", out var scifiId));
        Assert.Contains(actionId, index.GenresAt(row).ToArray());
        Assert.Contains(scifiId, index.GenresAt(row).ToArray());
        Assert.True(index.TryGetAuthorId("Oda Eiichiro", out var authorId));
        Assert.Contains(authorId, index.AuthorsAt(row).ToArray());
        Assert.True(index.TryGetAuthorId("Oda\"Art\"", out var artistId));
        Assert.Contains(artistId, index.ArtistsAt(row).ToArray());

        var plan = index.Plan(new(MinChapters: 48, MaxChapters: 48, Types: ["manga"], Statuses: ["completed"], ContentRatings: ["safe"]));
        Assert.False(plan.Impossible);
        Assert.True(index.Matches(row, plan));
    }

    [Fact]
    public async Task Out_of_order_franchise_and_layer_rows_are_not_dropped()
    {
        var dumpPath = Path.Combine(_dir, "mangabaka-unordered.db");
        var tastePath = Path.Combine(_dir, "taste-unordered.db");
        using (var conn = new SqliteConnection($"Data Source={dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                    status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                    popularity_global_current INTEGER);
                INSERT INTO series VALUES (10, 'active', 80, 'safe', 'manga', 'completed', 2000, '10', '["Action"]', '["A"]', NULL, 1);
                INSERT INTO series VALUES (20, 'active', 80, 'safe', 'manga', 'completed', 2001, '10', '["Action"]', '["A"]', NULL, 2);
                INSERT INTO series VALUES (100, 'active', 80, 'safe', 'manga', 'completed', 2002, '10', '["Action"]', '["A"]', NULL, 3);
                CREATE TABLE maki_franchise (id INTEGER NOT NULL, component INTEGER NOT NULL);
                INSERT INTO maki_franchise VALUES (100, 7), (10, 7), (20, 7);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var conn = new SqliteConnection($"Data Source={tastePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('dimensions', '4');
                CREATE TABLE item_vectors (id INTEGER NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
                INSERT INTO item_vectors VALUES (100, 1.0, X'7F000000'), (10, 1.0, X'007F0000'), (20, 1.0, X'00007F00');
                """;
            cmd.ExecuteNonQuery();
        }

        Store().UpsertBatch([
            (10L, "h10", [1f, 0f, 0f, 0f]),
            (20L, "h20", [0f, 1f, 0f, 0f]),
            (100L, "h100", [0f, 0f, 1f, 0f]),
        ]);
        var cache = new VectorIndexCache(
            new EmbeddingOptions(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(dumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance,
            new TasteVectorOptions(tastePath, _dir));

        var index = (await cache.GetAsync())!;
        Assert.NotNull(index.Taste);
        foreach (var id in new long[] { 10, 20, 100 })
        {
            Assert.True(index.TryGetRow(id, out var row));
            Assert.Equal(7, index.FranchiseAt(row));
            Assert.True(index.Taste!.Slots[row] >= 0, $"Taste row for id {id} was dropped");
        }
    }

    [Fact]
    public async Task A_new_dump_file_rebuilds_the_index()
    {
        Store().UpsertBatch([(1L, "h", [1f, 0f, 0f, 0f])]);
        var cache = Cache(dimensions: 4);

        var first = await cache.GetAsync();
        Assert.True(cache.IsCurrent);
        Assert.True(first!.TryGetRow(1, out var row));
        Assert.Equal(80.0, first.RatingAt(row), 1);

        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET rating = 20 WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        File.SetLastWriteTimeUtc(_dumpPath, DateTime.UtcNow.AddMinutes(1));
        Assert.False(cache.IsCurrent);

        var second = await cache.GetAsync();
        Assert.NotSame(first, second);
        Assert.True(second!.TryGetRow(1, out row));
        Assert.Equal(20.0, second.RatingAt(row), 1);
        // A fresh build is swapped for its memory-mapped twin once the background snapshot save lands.
        await cache.SnapshotSavedForTest;
        second = await cache.GetAsync();
        Assert.Same(second, await cache.GetAsync());
    }

    [Fact]
    public async Task NoVectorDb_IsNull() =>
        Assert.Null(await new VectorIndexCache(
            new EmbeddingOptions(_dir, Path.Combine(_dir, "missing.db"), _dir, EmbeddingModelProfile.Base),
            new MangaBakaDumpOptions(_dumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance).GetAsync());

    [Fact]
    public async Task A_swap_copies_into_the_existing_database_instead_of_replacing_it()
    {
        Store().UpsertBatch([(1L, "old", [1f, 0f, 0f, 0f])]);
        var staged = Path.Combine(_dir, "embeddings.db.partial");
        var stagedStore = new EmbeddingStore(new EmbeddingOptions(_dir, staged, _dir, EmbeddingModelProfile.Base));
        stagedStore.EnsureSchema();
        stagedStore.UpsertBatch([(2L, "new", [0f, 1f, 0f, 0f]), (3L, "new", [0f, 0f, 1f, 0f])]);
        SqliteKeeper.Release(staged);
        SqliteConnection.ClearAllPools();
        var logger = new RecordingLogger();

        Assert.True(await Cache(dimensions: 4, logger).SwapDatabaseAsync(staged));

        Assert.DoesNotContain(logger.Messages, m => m.Contains("replacing the file instead"));
        Assert.Equal(["new", "new"], Store().GetHashes().OrderBy(kv => kv.Key).Select(kv => kv.Value));
        // The staged file's own count comes across with it, still valid under its content version.
        Assert.Equal(2, EmbeddingStoreTests.StoredCount(_vectorPath));
        Assert.Equal(2, Store().Count());
        Assert.True(!File.Exists(_vectorPath + "-wal") || new FileInfo(_vectorPath + "-wal").Length == 0);
    }

    [Fact]
    public async Task A_swap_while_a_writer_holds_the_database_changes_nothing()
    {
        Store().UpsertBatch([(1L, "old", [1f, 0f, 0f, 0f])]);
        var staged = Path.Combine(_dir, "embeddings.db.partial");
        var stagedStore = new EmbeddingStore(new EmbeddingOptions(_dir, staged, _dir, EmbeddingModelProfile.Base));
        stagedStore.EnsureSchema();
        stagedStore.UpsertBatch([(2L, "new", [0f, 1f, 0f, 0f])]);
        SqliteKeeper.Release(staged);

        using (var writer = new SqliteConnection($"Data Source={_vectorPath};Pooling=False"))
        {
            writer.Open();
            using var begin = writer.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();

            var cache = Cache(dimensions: 4);
            cache.SwapBusyTimeoutMs = 50;
            Assert.False(await cache.SwapDatabaseAsync(staged));
        }

        Assert.True(File.Exists(staged));
        Assert.Equal(["old"], Store().GetHashes().Values);
    }

    private EmbeddingStore Store()
    {
        var store = new EmbeddingStore(new EmbeddingOptions(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base));
        store.EnsureSchema();
        return store;
    }

    private VectorIndexCache Cache(int dimensions, ILogger<VectorIndexCache>? logger = null) =>
        new(new EmbeddingOptions(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = dimensions }),
            new MangaBakaDumpOptions(_dumpPath, _dir),
            logger ?? NullLogger<VectorIndexCache>.Instance);

    private void AddFranchiseColumns()
    {
        using var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE series ADD COLUMN relationships_v2 TEXT;
            ALTER TABLE series ADD COLUMN relationships_sequel TEXT;
            ALTER TABLE series ADD COLUMN relationships_prequel TEXT;
            ALTER TABLE series ADD COLUMN relationships_spin_off TEXT;
            ALTER TABLE series ADD COLUMN relationships_side_story TEXT;
            ALTER TABLE series ADD COLUMN relationships_main_story TEXT;
            UPDATE series SET relationships_sequel = '[2]' WHERE id = 1;
            UPDATE series SET relationships_sequel = '[3]' WHERE id = 2;
            """;
        cmd.ExecuteNonQuery();
    }

    private sealed class RecordingLogger : ILogger<VectorIndexCache>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
