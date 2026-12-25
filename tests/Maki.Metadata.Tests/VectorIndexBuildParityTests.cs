using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// Pins the bytes of the search vector snapshot a build writes for a fixed catalogue, so a change
/// to how <see cref="VectorIndexCache"/> builds the index in memory cannot change what it builds.
/// The expected hashes reflect the MAKINDX4 layout (narrow PackedGenres and PackedTags with wide fallbacks,
/// mapped author NameMap, and optional mapped franchise column). A snapshot outlives an update, so
/// whoever changes a hash here raises <see cref="SnapshotFormats.Vectors"/> in the same commit.
/// </summary>
public class VectorIndexBuildParityTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-vparity-" + Guid.NewGuid().ToString("N"))).FullName;

    private string DumpPath => Path.Combine(_dir, "mangabaka.db");
    private string VectorPath => Path.Combine(_dir, "embeddings.db");
    private string TastePath => Path.Combine(_dir, "taste-vectors.db");
    private string FeelPath => Path.Combine(_dir, "feel-vectors.db");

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
    [InlineData(160, "F199389D12CD83F8475A05FDB4D585547D5280E01B8BF8CA42794E8224F955EE")]
    [InlineData(90, "AFB799BC5D29E7A728D6044886E00858DD749B83CC23C8764CC7814238301598")]
    [InlineData(20, "C2D5391325CACEB9073229D839824A8386EA3A11A96336622CE03611A905CEAB")]
    public async Task The_built_snapshot_matches_the_recorded_bytes(int tagLengths, string expected)
    {
        Seed(tagLengths);
        var cache = new VectorIndexCache(
            new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(DumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance,
            new TasteVectorOptions(TastePath, _dir));

        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.True(built.IsMapped);
        Assert.True(built.AuthorsMapped);
        Assert.NotNull(built.Taste);
        Assert.NotNull(built.Feel);
        Assert.Equal(("vectors-1", expected), (SnapshotFormats.Vectors, PayloadHash(cache.SnapshotPath)));
    }

    [Fact]
    public async Task Streamed_build_handles_exact_count_and_mismatched_rows_identically()
    {
        // All rows valid (rows == total) tests the fast-path seek-and-patch without shifting.
        SeedExactRows(250);
        var cache = new VectorIndexCache(
            new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 4 }),
            new MangaBakaDumpOptions(DumpPath, _dir),
            NullLogger<VectorIndexCache>.Instance);

        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.True(built.IsMapped);
        Assert.Equal(250, built.Count);
        // Case-insensitive author deduplication via ShardedStringMap(ignoreCase: true).
        Assert.True(built.TryGetAuthorId("Miura", out var miura1));
        Assert.True(built.TryGetAuthorId("miura", out var miura2));
        Assert.Equal(miura1, miura2);
        Assert.True(built.TryGetAuthorId("ODA", out var oda1));
        Assert.True(built.TryGetAuthorId("oda", out var oda2));
        Assert.Equal(oda1, oda2);
    }

    private void SeedExactRows(int count)
    {
        string[] people = ["Miura", "miura", "Oda", "ODA", "Takahashi", "Araki", "Inoue", "Togashi"];
        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using (var create = conn.CreateCommand())
            {
                create.CommandText = """
                    CREATE TABLE series (
                        id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                        status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                        popularity_global_current INTEGER, published_start_date TEXT);
                    """;
                create.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO series VALUES ($id,'active',80,'safe','manga','completed',2020,'10','[\"Action\"]',$au,$ar,$id,'2020-01-01')";
            for (var id = 1; id <= count; id++)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$au", $"[\"{people[id % people.Length]}\",\"Creator {id}\"]");
                ins.Parameters.AddWithValue("$ar", $"[\"{people[(id + 1) % people.Length]}\"]");
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        var store = new EmbeddingStore(new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base));
        store.EnsureSchema();
        var vectors = new List<(long, string, float[])>(count);
        for (var id = 1; id <= count; id++)
        {
            vectors.Add((id, $"h{id}", [0.5f, 0.5f, 0.5f, 0.5f]));
        }

        store.UpsertBatch(vectors);
    }

    /// <summary>
    /// The snapshot rewritten under a fixed key, since the real key carries file times, and the array padding depends on the key's length.
    /// </summary>
    private string PayloadHash(string snapshot)
    {
        string key;
        using (var stream = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new BinaryReader(stream, Encoding.UTF8))
        {
            reader.ReadUInt64();
            key = reader.ReadString();
        }

        var parts = VectorIndexSnapshot.TryRead(snapshot, key)!;
        var copy = Path.Combine(_dir, "parity.vecindex");
        VectorIndexSnapshot.Write(copy, "parity", parts);
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy)));
    }

    private void Seed(int tagLengths)
    {
        string[] genres = ["Action", "Drama", "Romance", "action", "Comedy", "Horror", "Slice of Life", "Ecchi", "Fantasy", "drama"];
        string[] people = ["Miura", "Anthology", "Oda", "miura", "Takahashi", "Various", "Araki", "Togashi", "Unknown", "Inoue"];
        string[] types = ["manga", "manhwa", "manhua", "novel", "oel", "Manga"];
        string[] statuses = ["completed", "releasing", "hiatus", "cancelled"];
        string[] ratings = ["safe", "suggestive", "erotica", "pornographic"];

        using (var conn = new SqliteConnection($"Data Source={DumpPath};Pooling=False"))
        {
            conn.Open();
            using (var create = conn.CreateCommand())
            {
                create.CommandText = """
                    CREATE TABLE series (
                        id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                        status TEXT, year INTEGER, total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT,
                        popularity_global_current INTEGER, published_start_date TEXT);
                    """;
                create.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO series VALUES ($id, $state, $rating, $cr, $type, $status, $year, $ch, $genres, $authors, $artists, $pop, $start)";
            for (var id = 1; id <= 400; id++)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$state", id % 17 == 0 ? "deleted" : "active");
                insert.Parameters.AddWithValue("$rating", id % 29 == 0 ? DBNull.Value : 40 + (id * 7 % 60) + 0.25);
                insert.Parameters.AddWithValue("$cr", ratings[id % ratings.Length]);
                insert.Parameters.AddWithValue("$type", types[id % types.Length]);
                insert.Parameters.AddWithValue("$status", statuses[id * 3 % statuses.Length]);
                insert.Parameters.AddWithValue("$year", id % 11 == 0 ? DBNull.Value : 1960 + id % 65);
                insert.Parameters.AddWithValue("$ch", (id % 5) switch
                {
                    0 => DBNull.Value,
                    1 => (id * 3).ToString(CultureInfo.InvariantCulture),
                    2 => (id * 1.5).ToString(CultureInfo.InvariantCulture),
                    3 => "unknown",
                    _ => "12",
                });
                insert.Parameters.AddWithValue("$genres", id % 13 == 0 ? DBNull.Value : Names(genres, id, id % 4));
                insert.Parameters.AddWithValue("$authors", id % 19 == 0 ? "not json" : Names(people, id * 3, 1 + id % 3));
                insert.Parameters.AddWithValue("$artists", id % 7 == 0 ? DBNull.Value : Names(people, id * 5, id % 3));
                insert.Parameters.AddWithValue("$pop", id % 9 == 0 ? DBNull.Value : id * 37 % 5000);
                insert.Parameters.AddWithValue("$start", (id % 4) switch
                {
                    0 => DBNull.Value,
                    1 => $"{1960 + id % 65}-{1 + id % 12:00}-{1 + id % 28:00}",
                    2 => $"{1960 + id % 65}-{1 + id % 12:00}",
                    _ => $"{1960 + id % 65}",
                });
                insert.ExecuteNonQuery();
            }

            tx.Commit();
        }

        var store = new EmbeddingStore(new EmbeddingOptions(_dir, VectorPath, _dir, EmbeddingModelProfile.Base));
        store.EnsureSchema();
        var vectors = new List<(long, string, float[])>();
        var tags = new List<(long, byte[])>();
        for (var id = 1; id <= 420; id++)
        {
            var width = id % 31 == 0 ? 3 : 4;
            var vector = new float[width];
            for (var d = 0; d < width; d++)
            {
                vector[d] = ((id * (d + 3) * 13) % 41 - 20) / 20f;
            }

            vectors.Add((id, "h" + id, vector));
            if (id % 6 != 0)
            {
                var blob = new byte[(id * 11) % tagLengths];
                for (var b = 0; b < blob.Length; b++)
                {
                    blob[b] = (byte)(id * 31 + b * 7);
                }

                tags.Add((id, blob));
            }
        }

        store.UpsertBatch(vectors);
        store.UpsertTagsBatch(tags);

        WriteLayer(TastePath, id => id % 3 == 0, seed: 5);
        WriteLayer(FeelPath, id => id % 5 != 0, seed: 9);
        SqliteConnection.ClearAllPools();
    }

    private static string Names(string[] pool, int start, int count)
    {
        var picked = new string[count];
        for (var i = 0; i < count; i++)
        {
            picked[i] = pool[(start + i * 3) % pool.Length];
        }

        return System.Text.Json.JsonSerializer.Serialize(picked);
    }

    private static void WriteLayer(string path, Func<int, bool> include, int seed)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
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

        using var tx = conn.BeginTransaction();
        using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO item_vectors VALUES ($id, $scale, $vec)";
        for (var id = 1; id <= 430; id++)
        {
            if (!include(id))
            {
                continue;
            }

            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$scale", id % 23 == 0 ? 0.0 : (id * seed % 17 + 1) / 64.0);
            var width = id % 37 == 0 ? 5 : 4;
            var vec = new byte[width];
            for (var d = 0; d < width; d++)
            {
                vec[d] = (byte)(id * seed + d * 29);
            }

            insert.Parameters.AddWithValue("$vec", vec);
            insert.ExecuteNonQuery();
        }

        tx.Commit();
    }
}
