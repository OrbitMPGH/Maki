using System.Collections.Concurrent;
using System.Text;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// A reload after an idle unload reads the built index back from disk. It has to be the index a
/// build would have produced, and it has to be ignored the moment anything it was built from moves.
/// </summary>
public class VectorIndexSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-vsnap-" + Guid.NewGuid().ToString("N"))).FullName;

    private string DumpPath => Path.Combine(_dir, "mangabaka.db");
    private string VectorPath => Path.Combine(_dir, "embeddings.db");

    public VectorIndexSnapshotTests()
    {
        using var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE series (
                id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                popularity_global_current INTEGER, published_start_date TEXT);
            INSERT INTO series VALUES (1, 'active', 80, 'safe', 'manga', 'completed', 1999, '12', '["Action","Drama"]', '["Miura"]', '["Miura"]', 3, '1999-04-01');
            INSERT INTO series VALUES (2, 'active', 70, 'erotica', 'manhwa', 'releasing', 2015, '30.5', '["Romance"]', '["Miura","Other"]', NULL, 240, NULL);
            INSERT INTO series VALUES (3, 'active', 60, 'safe', 'manga', 'completed', NULL, NULL, NULL, NULL, '["Artist"]', NULL, '2001-02-03');
            INSERT INTO series VALUES (4, 'active', 90, 'pornographic', 'manhua', 'hiatus', 2000, '5', '["Ecchi"]', '["Anthology","Real"]', NULL, 9, NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A background save or a mapping still open; only leaves a temp folder behind.
        }
    }

    private EmbeddingStore Store()
    {
        var store = new EmbeddingStore(new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base));
        store.EnsureSchema();
        return store;
    }

    private VectorIndexCache Cache(RecordingLogger? logger = null) =>
        new(new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(DumpPath, _dir),
            (ILogger<VectorIndexCache>?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<VectorIndexCache>.Instance);

    private void Seed()
    {
        var store = Store();
        store.UpsertBatch([
            (1L, "h", [1f, 0.5f, 0f, -0.25f]),
            (2L, "h", [0f, 1f, 0.75f, 0f]),
            (3L, "h", [0.1f, 0.2f, 0.3f, 0.4f]),
            (4L, "h", [-1f, 0f, 0f, 1f]),
        ]);
        store.UpsertTagsBatch([(1L, [1, 2, 3, 4]), (3L, [9, 8])]);
    }

    private static string Fingerprint(VectorIndex index)
    {
        var sb = new StringBuilder();
        for (var row = 0; row < index.Count; row++)
        {
            sb.Append(index.IdAt(row)).Append('|').Append(index.ScaleAt(row)).Append('|')
                .AppendJoin(',', index.VectorAt(row)).Append('|').Append(index.RatingAt(row)).Append('|')
                .Append(index.PopularityAt(row)).Append('|').Append(index.YearAt(row)).Append('|')
                .Append(index.StartDayAt(row)).Append('|').AppendJoin(',', index.GenresAt(row).ToArray()).Append('|')
                .AppendJoin(',', index.AuthorsAt(row).ToArray()).Append('|').AppendJoin(',', index.ArtistsAt(row).ToArray()).Append('|')
                .Append(Convert.ToHexString(index.TagsAt(row).ToWideBlob())).Append('|');
            foreach (var filters in new RecommendationFilters[]
            {
                new(Types: ["manhwa"]), new(Statuses: ["hiatus"]), new(MinChapters: 10), new(YearMin: 2000),
                new(Genres: ["Drama"]), new(ContentRatings: ["safe"]), new(ContentRatings: ["erotica", "pornographic"]),
            })
            {
                sb.Append(index.Matches(row, index.Plan(filters)) ? '1' : '0');
            }

            sb.Append('\n');
        }

        sb.AppendJoin(',', index.GenreVocabulary.Select(kv => $"{kv.Key}={kv.Value}"));
        foreach (var name in new[] { "Miura", "miura", "Other", "Artist", "Real", "Anthology", "Nobody" })
        {
            sb.Append('|').Append(name).Append(index.TryGetAuthorId(name, out var id) ? id : -9);
        }

        return sb.ToString();
    }

    [Fact]
    public async Task A_fresh_cache_reads_the_snapshot_and_gets_the_index_a_build_would()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        Assert.True(File.Exists(first.SnapshotPath));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;

        Assert.Contains(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.DoesNotContain(logger.Messages, m => m.StartsWith("Built the search vector index"));
        Assert.Equal(Fingerprint(built), Fingerprint(reloaded));
    }

    [Fact]
    public async Task A_built_index_maps_the_streamed_snapshot_and_a_reload_maps_it()
    {
        Seed();
        var cache = Cache();
        var built = (await cache.GetAsync())!;
        Assert.True(built.IsMapped);
        await cache.SnapshotSavedForTest;

        var published = (await cache.GetAsync())!;
        var reloaded = (await Cache().GetAsync())!;

        Assert.Same(built, published);
        Assert.True(reloaded.IsMapped);
        Assert.Equal(Fingerprint(built), Fingerprint(reloaded));
    }

    [Fact]
    public async Task A_late_save_never_rehomes_an_index_it_did_not_build()
    {
        // A dump swap rebuilds under the same generation, so the guard has to be the instance.
        Seed();
        var cache = Cache();
        var built = (await cache.GetAsync())!;
        var replacement = built.Requantized(4, includeTaste: false, out _, out _);
        cache.ReplaceLoadedForEval(replacement);
        await cache.SnapshotSavedForTest;

        Assert.Same(replacement, await cache.GetAsync());
    }

    private string TastePath => Path.Combine(_dir, "taste-vectors.db");

    private VectorIndexCache TasteCache() =>
        new(new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(DumpPath, _dir),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VectorIndexCache>.Instance,
            new Maki.Metadata.Taste.TasteVectorOptions(TastePath, _dir));

    private void WriteTaste(params (long Id, byte[] Vector)[] rows)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(TastePath);
        using var conn = new SqliteConnection($"Data Source={TastePath};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL, vec BLOB);
                INSERT INTO meta VALUES ('dimensions', '4');
                """;
            create.ExecuteNonQuery();
        }

        foreach (var (id, vector) in rows)
        {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO item_vectors VALUES ($id, 0.5, $vec)";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$vec", vector);
            insert.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task A_taste_database_that_cannot_be_read_is_marked_for_replacement()
    {
        Seed();
        File.WriteAllText(TastePath, "damaged");
        var cache = TasteCache();

        Assert.Null((await cache.GetAsync())!.Taste);

        Assert.True(cache.LayerLoadFailed(TastePath));
        WriteTaste((1, [1, 2, 3, 4]));
        Assert.False(cache.LayerLoadFailed(TastePath));
    }

    [Fact]
    public async Task A_cut_short_taste_layer_is_deleted_so_the_next_install_repairs_it()
    {
        Seed();
        var path = Path.ChangeExtension(TastePath, ".mkvec");
        using (var stream = File.Create(path))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(DurableVectorLayer.TasteMagic);
            writer.Write(CompactGraphWire.DurableSnapshotKey);
            writer.Write(4);
        }

        Assert.Null((await TasteCache().GetAsync())!.Taste);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task The_taste_layer_reloads_mapped_and_a_new_taste_file_rebuilds()
    {
        Seed();
        WriteTaste((1, [1, 2, 3, 4]), (3, [4, 3, 2, 1]));
        var first = TasteCache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        var reloaded = (await TasteCache().GetAsync())!;

        Assert.True(reloaded.Taste!.Data.IsMapped);
        Assert.Equal(2, reloaded.Taste.Covered);
        Assert.True(reloaded.TryGetRow(3, out var row));
        Assert.Equal(new sbyte[] { 4, 3, 2, 1 }, reloaded.Taste.VectorAt(row).ToArray());

        WriteTaste((2, [9, 9, 9, 9]));
        File.SetLastWriteTimeUtc(TastePath, DateTime.UtcNow.AddMinutes(1));
        var rebuilt = (await TasteCache().GetAsync())!;

        Assert.Equal(1, rebuilt.Taste!.Covered);
        Assert.True(rebuilt.TryGetRow(2, out var other));
        Assert.True(rebuilt.HasTasteAt(other));
    }

    [Fact]
    public async Task A_new_snapshot_replaces_one_that_is_still_mapped()
    {
        Seed();
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;
        var old = (await first.GetAsync())!;
        var before = Fingerprint(old);

        Store().UpsertBatch([(1L, "h2", [0f, 0f, 0f, 1f])]);
        var second = Cache();
        await second.GetAsync();
        await second.SnapshotSavedForTest;
        var fresh = (await second.GetAsync())!;

        Assert.True(fresh.IsMapped);
        Assert.True(fresh.TryGetRow(1, out var row));
        Assert.Equal(0, fresh.VectorAt(row)[0], 3);
        Assert.Equal(before, Fingerprint(old));
    }

    [Fact]
    public async Task A_write_to_the_vectors_makes_the_snapshot_stale_even_without_an_invalidate()
    {
        Seed();
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        Store().UpsertBatch([(1L, "h2", [0f, 0f, 0f, 1f])]);
        var logger = new RecordingLogger();
        var rebuilt = (await Cache(logger).GetAsync())!;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.True(rebuilt.TryGetRow(1, out var row));
        Assert.Equal(0, rebuilt.VectorAt(row)[0], 3);
    }

    [Fact]
    public async Task A_new_dump_makes_the_snapshot_stale()
    {
        Seed();
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET popularity_global_current = 77 WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        File.SetLastWriteTimeUtc(DumpPath, DateTime.UtcNow.AddMinutes(1));
        var reloaded = (await Cache().GetAsync())!;

        Assert.True(reloaded.TryGetRow(1, out var row));
        Assert.Equal(77, reloaded.PopularityAt(row));
    }

    [Fact]
    public async Task Invalidate_deletes_the_snapshot()
    {
        Seed();
        var cache = Cache();
        await cache.GetAsync();
        await cache.SnapshotSavedForTest;

        cache.Invalidate();

        Assert.False(File.Exists(cache.SnapshotPath));
    }

    [Fact]
    public async Task A_damaged_snapshot_is_ignored_and_rebuilt_over()
    {
        Seed();
        var first = Cache();
        var built = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;

        var bytes = File.ReadAllBytes(first.SnapshotPath);
        // Replaced rather than written in place: the live cache has the file mapped.
        File.Delete(first.SnapshotPath);
        File.WriteAllBytes(first.SnapshotPath, bytes[..(bytes.Length / 2)]);

        var cache = Cache();
        var rebuilt = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.Equal(Fingerprint(built), Fingerprint(rebuilt));
        Assert.Equal(bytes.Length, new FileInfo(cache.SnapshotPath).Length);
    }

    [Fact]
    public async Task An_invalidate_mid_streamed_build_does_not_publish_a_stale_snapshot()
    {
        Seed();
        WriteTaste((1, [1, 2, 3, 4]), (3, [4, 3, 2, 1]));
        var cache = TasteCache();
        cache.DuringLayerReadForTest = label =>
        {
            if (label == "behavioural")
            {
                cache.DuringLayerReadForTest = null;
                Store().UpsertBatch([(1L, "h2", [0f, 0f, 0f, 1f])]);
                cache.Invalidate();
            }
        };

        var built = (await cache.GetAsync())!;
        Assert.True(built.IsMapped);
        Assert.False(cache.IsLoaded);
        Assert.False(File.Exists(cache.SnapshotPath));

        var rebuilt = (await cache.GetAsync())!;
        Assert.True(rebuilt.TryGetRow(1, out var row));
        Assert.Equal(0, rebuilt.VectorAt(row)[0], 3);
        Assert.True(File.Exists(cache.SnapshotPath));
    }

    [Fact]
    public async Task Escaped_and_malformed_json_arrays_parse_identically_and_preserve_vocab_order()
    {
        Seed();
        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET authors = '["Oda, \"Eiichiro\"", "Miura\\u0020Kentaro", "Anthology"]', genres = '["Ghost A","Ghost B",123]' WHERE id = 1;
                UPDATE series SET authors = '["GhostAuthor", broken', genres = '["Action","Drama"]' WHERE id = 2;
                UPDATE series SET authors = '["\uD800"]', genres = $nbsp WHERE id = 3;
                """;
            cmd.Parameters.AddWithValue("$nbsp", "[\u00A0\"BadSpace\"]");
            cmd.ExecuteNonQuery();
        }

        var cache = Cache();
        var index = (await cache.GetAsync())!;
        var dirtyBytes = File.ReadAllBytes(cache.SnapshotPath);

        Assert.True(index.TryGetAuthorId("Oda, \"Eiichiro\"", out var oda));
        Assert.True(index.TryGetAuthorId("Miura\\u0020Kentaro", out _));
        Assert.False(index.TryGetAuthorId("Anthology", out _));
        Assert.False(index.TryGetAuthorId("GhostAuthor", out _));
        Assert.True(index.TryGetRow(1, out var row1));
        Assert.Contains(oda, index.AuthorsAt(row1).ToArray());
        Assert.Empty(index.GenresAt(row1).ToArray());
        Assert.True(index.TryGetRow(2, out var row2));
        Assert.Empty(index.AuthorsAt(row2).ToArray());
        Assert.Equal(2, index.GenresAt(row2).Length);
        Assert.True(index.TryGetRow(3, out var row3));
        Assert.Empty(index.AuthorsAt(row3).ToArray());
        Assert.Empty(index.GenresAt(row3).ToArray());

        // Building without the malformed arrays must yield the exact same serialized genre vocab order.
        cache.Invalidate();
        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET genres = '[]' WHERE id = 1;
                UPDATE series SET authors = '[]' WHERE id = 2;
                UPDATE series SET authors = '[]', genres = '[]' WHERE id = 3;
                """;
            cmd.ExecuteNonQuery();
        }

        File.SetLastWriteTimeUtc(DumpPath, DateTime.UtcNow.AddMinutes(2));
        var cleanCache = Cache();
        await cleanCache.GetAsync();
        var cleanBytes = File.ReadAllBytes(cleanCache.SnapshotPath);

        // Payload bytes after the variable-length snapshot key must be byte-for-byte identical.
        static byte[] PayloadAfterKey(byte[] file)
        {
            using var ms = new MemoryStream(file);
            using var reader = new BinaryReader(ms);
            _ = reader.ReadUInt64(); // magic
            _ = reader.ReadString(); // key
            return file[(int)ms.Position..];
        }

        Assert.Equal(PayloadAfterKey(cleanBytes), PayloadAfterKey(dirtyBytes));
    }

    [Fact]
    public async Task Authors_and_franchises_are_mapped_in_snapshot_and_missing_franchise_table_falls_back()
    {
        Seed();
        var withoutFranchises = Cache();
        var builtNoF = (await withoutFranchises.GetAsync())!;
        await withoutFranchises.SnapshotSavedForTest;
        var reloadedNoF = (await Cache().GetAsync())!;

        Assert.True(builtNoF.AuthorsMapped);
        Assert.True(reloadedNoF.AuthorsMapped);
        Assert.False(builtNoF.FranchisesMapped);
        Assert.False(reloadedNoF.FranchisesMapped);

        // Add maki_franchise to the dump and rebuild: franchises are now snapshotted and mapped.
        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE maki_franchise (id INTEGER PRIMARY KEY, component INTEGER NOT NULL);
                INSERT INTO maki_franchise VALUES (1, 100), (2, 100), (4, 200), (999, 300);
                """;
            cmd.ExecuteNonQuery();
        }

        File.SetLastWriteTimeUtc(DumpPath, DateTime.UtcNow.AddMinutes(3));
        var withFranchises = Cache();
        var built = (await withFranchises.GetAsync())!;
        await withFranchises.SnapshotSavedForTest;
        var reloaded = (await Cache().GetAsync())!;

        Assert.True(built.AuthorsMapped);
        Assert.True(built.FranchisesMapped);
        Assert.True(reloaded.AuthorsMapped);
        Assert.True(reloaded.FranchisesMapped);
        Assert.True(reloaded.TryGetRow(1, out var row1));
        Assert.True(reloaded.TryGetRow(2, out var row2));
        Assert.True(reloaded.TryGetRow(3, out var row3));
        Assert.True(reloaded.TryGetRow(4, out var row4));
        Assert.Equal(100, reloaded.FranchiseAt(row1));
        Assert.Equal(100, reloaded.FranchiseAt(row2));
        Assert.Equal(-1, reloaded.FranchiseAt(row3));
        Assert.Equal(200, reloaded.FranchiseAt(row4));
        Assert.Equal(built.FranchiseAt(row1), reloaded.FranchiseAt(row1));
        Assert.Equal(100, reloaded.SharedFranchises()[row1]);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 1)]
    [InlineData(1, 0)]
    public void Corrupt_name_map_order_is_rejected(int first, int second)
    {
        var path = Path.Combine(_dir, $"corrupt-namemap-{first}-{second}.bin");
        SnapshotFile.Save(path, 0x3150414D4E4B4D50, "k", writer =>
        {
            Maki.Metadata.Catalogue.TextBlob.WriteFromStrings(writer, ["Alpha", "Beta"]);
            SnapshotFile.WriteArray<int>(writer, [first, second]);
        });

        var loaded = SnapshotFile.Load(path, 0x3150414D4E4B4D50, "k", NameMap.ReadFrom);
        Assert.Null(loaded);
    }

    [Fact]
    public async Task Tag_vocabulary_and_subtrees_round_trip_in_snapshot_and_invalidate_on_vocab_update()
    {
        Seed();
        Store().UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Time Loop", 10, false, "Themes", "Themes > Time Loop"),
            [2] = new("Time Travel", 20, false, "Themes", "Themes > Time Loop > Time Travel"),
        });

        var first = Cache();
        var built = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;

        var reloadLogger = new RecordingLogger();
        var reloaded = (await Cache(reloadLogger).GetAsync())!;
        Assert.Contains(reloadLogger.Messages, m => m.Contains("from its snapshot"));
        Assert.True(reloaded.TryGetTagIds("Time Loop", out var ids));
        Assert.Equal([1], ids);
        Assert.Equal(built.TagVocabulary.Count, reloaded.TagVocabulary.Count);

        // Re-upserting the exact same vocab leaves content_version unchanged and reuses the snapshot.
        Store().UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Time Loop", 10, false, "Themes", "Themes > Time Loop"),
            [2] = new("Time Travel", 20, false, "Themes", "Themes > Time Loop > Time Travel"),
        });
        var noopLogger = new RecordingLogger();
        _ = (await Cache(noopLogger).GetAsync())!;
        Assert.Contains(noopLogger.Messages, m => m.Contains("from its snapshot"));

        // Updating tag_vocab bumps content_version so a later load rebuilds instead of serving stale vocab.
        Store().UpsertVocab(new Dictionary<int, TagInfo>
        {
            [3] = new("Cooking", 5, false, "Activities", "Activities > Cooking"),
        });
        var rebuildLogger = new RecordingLogger();
        var rebuilt = (await Cache(rebuildLogger).GetAsync())!;
        Assert.Contains(rebuildLogger.Messages, m => m.StartsWith("Built the search vector index"));
        Assert.True(rebuilt.TryGetTagIds("Cooking", out var cookingIds));
        Assert.Equal([3], cookingIds);
    }

    [Fact]
    public async Task Malformed_tag_vocabulary_counts_in_snapshot_are_rejected_without_allocating()
    {
        Seed();
        Store().UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Time Loop", 10, false, "Themes", "Themes > Time Loop"),
        });

        var first = Cache();
        _ = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;

        var original = File.ReadAllBytes(first.SnapshotPath);
        // Locate the tag_vocab entry count right before "Time Loop" and overwrite it with an
        // impossible count (100_000_000) while keeping the trailer intact.
        var nameBytes = System.Text.Encoding.UTF8.GetBytes("Time Loop");
        var namePos = original.AsSpan().IndexOf(nameBytes);
        Assert.True(namePos > 5);
        // Preceding bytes: [int32 mapCount][byte nameLen]["Time Loop"]
        var countPos = namePos - 1 - sizeof(int);
        BitConverter.GetBytes(100_000_000).CopyTo(original, countPos);

        // Re-sign is unnecessary: TryRead checks length bounds before allocating and fails cleanly.
        var corruptPath = Path.Combine(_dir, "corrupt-vocab.vecindex");
        File.WriteAllBytes(corruptPath, original);
        using var ms = new MemoryStream(original);
        using var reader = new BinaryReader(ms);
        _ = reader.ReadUInt64();
        var key = reader.ReadString();
        Assert.Null(VectorIndexSnapshot.TryRead(corruptPath, key));
    }

    private sealed class RecordingLogger : ILogger<VectorIndexCache>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
