using Maki.Metadata.CoRead;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>The co-read graph reloads from a snapshot of its folded arrays, keyed to the artifact file.</summary>
public class CoReadSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-coreadsnap-" + Guid.NewGuid().ToString("N"))).FullName;

    private string DbPath => Path.Combine(_dir, "coread-edges.db");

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

    private void Write(params (long A, long B, float Strength)[] pairs)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL DEFAULT 3,
                strength REAL NOT NULL, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('generated_at', '2026-10-01T00:00:00Z');
            """ + $"INSERT INTO pair (a_id, b_id, strength) VALUES {string.Join(",", pairs.Select(p => $"({p.A}, {p.B}, {p.Strength.ToString(System.Globalization.CultureInfo.InvariantCulture)})"))};";
        cmd.ExecuteNonQuery();
    }

    private CoReadCache Cache(RecordingLogger? logger = null) =>
        new(new CoReadOptions(DbPath, _dir), (ILogger<CoReadCache>?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CoReadCache>.Instance);

    private static string Describe(PairGraphIndex graph)
    {
        var lines = new List<string> { $"{graph.Count}/{graph.EdgeCount}/{graph.GeneratedAt:O}" };
        for (var node = 0; node < graph.Count; node++)
        {
            var edges = graph.EdgesAt(node);
            var parts = new List<string>();
            for (var i = 0; i < edges.Length; i++)
            {
                parts.Add($"{graph.IdAt(edges.Neighbour(i))}={edges.Weight(i)}");
            }

            lines.Add($"{graph.IdAt(node)}:" + string.Join(",", parts));
        }

        return string.Join("\n", lines);
    }

    [Fact]
    public async Task A_fresh_cache_reads_the_snapshot_and_gets_the_same_graph()
    {
        Write((1, 2, 0.5f), (1, 3, 0.25f), (900_000, 2, 1.5f), (4, 5, 0.125f));
        var first = Cache();
        var loaded = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        Assert.True(File.Exists(first.SnapshotPath));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;

        Assert.Contains(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.Equal(Describe(loaded), Describe(reloaded));
    }

    [Fact]
    public async Task A_cold_load_streams_and_maps_the_snapshot_directly()
    {
        Write((1, 2, 0.5f), (1, 3, 0.25f), (4, 5, 0.125f));
        var cache = Cache();
        var loaded = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        var published = (await cache.GetAsync())!;

        Assert.True(loaded.IsMapped);
        Assert.Same(loaded, published);
        Assert.True(File.Exists(cache.SnapshotPath));
    }

    [Fact]
    public void Streamed_dense_snapshot_matches_in_memory_build()
    {
        var pairs = new (long A, long B, float Weight)[]
        {
            (1, 2, 0.5f), (1, 3, 0.25f), (900_000, 2, 1.5f), (4, 5, 0.125f),
        };
        var generatedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var inMemory = PairGraphBuilder.Build(() => pairs, generatedAt);

        using var map = new Maki.Metadata.Catalogue.NativeLongIntMap(16);
        var ids = new List<long>();
        var degrees = new List<int>();
        var provA = new int[pairs.Length];
        var provB = new int[pairs.Length];
        var weights = new Half[pairs.Length];
        for (var i = 0; i < pairs.Length; i++)
        {
            var idxA = map.GetOrAddDense(pairs[i].A, out var addedA);
            if (addedA)
            {
                ids.Add(pairs[i].A);
                degrees.Add(0);
            }

            var idxB = map.GetOrAddDense(pairs[i].B, out var addedB);
            if (addedB)
            {
                ids.Add(pairs[i].B);
                degrees.Add(0);
            }

            degrees[idxA]++;
            degrees[idxB]++;
            provA[i] = idxA;
            provB[i] = idxB;
            weights[i] = (Half)Math.Min(pairs[i].Weight, (float)Half.MaxValue);
        }

        var path = Path.Combine(_dir, "streamed.pairs");
        var idsArr = ids.ToArray();
        SnapshotFile.Save(path, 0x3144414552434B4D, "parity", writer =>
            Assert.True(PairGraphBuilder.WriteSnapshotStreamedFromDense(
                writer, idsArr, degrees.ToArray(), provA, provB, weights, generatedAt)));
        var streamed = SnapshotFile.Load(path, 0x3144414552434B4D, "parity", PairGraphIndex.ReadFrom)!;

        Assert.True(streamed.IsMapped);
        Assert.Equal(Describe(inMemory), Describe(streamed));
    }

    [Fact]
    public async Task A_replaced_artifact_is_read_instead_of_the_old_snapshot()
    {
        Write((1, 2, 0.5f));
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        Write((7, 8, 0.75f), (7, 9, 0.5f));
        var second = Cache();
        var reloaded = (await second.GetAsync())!;
        await second.SnapshotSavedForTest;

        Assert.True(reloaded.TryGetNode(9, out _));
        Assert.False(reloaded.TryGetNode(1, out _));
    }

    [Fact]
    public void NativeLongIntMap_handles_edge_keys_and_growth()
    {
        using var map = new Maki.Metadata.Catalogue.NativeLongIntMap(expectedItems: 4);
        long[] keys = [0, -1, long.MinValue, long.MaxValue, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 42, -9999999999L];
        for (var i = 0; i < keys.Length; i++)
        {
            var id = map.GetOrAddDense(keys[i], out var added);
            Assert.True(added);
            Assert.Equal(i, id);
        }

        Assert.Equal(keys.Length, map.Count);
        for (var i = 0; i < keys.Length; i++)
        {
            var id = map.GetOrAddDense(keys[i], out var added);
            Assert.False(added);
            Assert.Equal(i, id);
        }
    }

    [Fact]
    public async Task Cold_sqlite_streamed_load_matches_in_memory_build_with_filters_and_repeated_sources()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL DEFAULT 3,
                    strength REAL, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('generatedAt', '2026-10-01T00:00:00Z'), ('pairCount', '8'), ('seriesCount', '6');
                INSERT INTO pair (a_id, b_id, strength) VALUES
                    (10, 10, 0.9),
                    (10, 20, 0.5),
                    (10, 30, 0.25),
                    (10, 40, NULL),
                    (10, 50, 0.0),
                    (10, 60, -0.5),
                    (5, 20, 1.25),
                    (900000, 30, 0.75);
                """;
            cmd.ExecuteNonQuery();
        }

        var expectedPairs = new (long A, long B, float Weight)[]
        {
            (5, 20, 1.25f), (10, 20, 0.5f), (10, 30, 0.25f), (900000, 30, 0.75f),
        };
        var expected = PairGraphBuilder.Build(
            () => expectedPairs,
            DateTime.Parse("2026-10-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind));

        var cache = Cache();
        var loaded = (await cache.GetAsync())!;
        Assert.True(loaded.IsMapped);
        Assert.Equal(Describe(expected), Describe(loaded));
    }

    [Fact]
    public async Task Oversized_meta_hints_are_clamped_before_native_allocation()
    {
        Assert.Equal(2048, Maki.Metadata.Catalogue.NativeLongIntMap.ClampInitialHint(100_000_000, 4096, 1 << 21, 16_384));
        Assert.Equal(16, Maki.Metadata.Catalogue.NativeLongIntMap.ClampInitialHint(100_000_000, 4096, 1 << 21, 64));

        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL DEFAULT 3,
                    strength REAL NOT NULL, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('pairCount', '100000000'), ('seriesCount', '100000000');
                INSERT INTO pair (a_id, b_id, strength) VALUES (1, 2, 0.5), (2, 3, 0.75);
                """;
            cmd.ExecuteNonQuery();
        }

        var loaded = (await Cache().GetAsync())!;
        Assert.True(loaded.IsMapped);
        Assert.Equal(3, loaded.Count);
    }

    [Fact]
    public async Task Invalidate_and_swap_delete_the_snapshot()
    {
        Write((1, 2, 0.5f));
        var cache = Cache();
        await cache.GetAsync();
        await cache.SnapshotSavedForTest;
        cache.Invalidate();
        Assert.False(File.Exists(cache.SnapshotPath));

        await cache.GetAsync();
        await cache.SnapshotSavedForTest;
        var staged = Path.Combine(_dir, "staged.db");
        File.Copy(DbPath, staged);
        await cache.SwapDatabaseAsync(staged);
        Assert.False(File.Exists(cache.SnapshotPath));
    }

    private sealed class RecordingLogger : ILogger<CoReadCache>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
