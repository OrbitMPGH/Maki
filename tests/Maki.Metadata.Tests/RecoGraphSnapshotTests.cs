using System.Collections.Concurrent;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>The co-recommendation graph reloads from a snapshot of its folded arrays, keyed to the artifact file.</summary>
public class RecoGraphSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-recosnap-" + Guid.NewGuid().ToString("N"))).FullName;

    private string DbPath => Path.Combine(_dir, "reco-edges.db");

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

    private void Write(params (long A, long B, int AniList, int Mal)[] pairs)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, anilist_votes INTEGER NOT NULL DEFAULT 0,
                mal_votes INTEGER NOT NULL DEFAULT 0, directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('generatedAt', '2026-10-01T00:00:00Z');
            """ + $"INSERT INTO pair (a_id, b_id, anilist_votes, mal_votes) VALUES {string.Join(",", pairs.Select(p => $"({p.A}, {p.B}, {p.AniList}, {p.Mal})"))};";
        cmd.ExecuteNonQuery();
    }

    private RecoGraphCache Cache(RecordingLogger? logger = null) =>
        new(new RecoGraphOptions(DbPath, _dir), (ILogger<RecoGraphCache>?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RecoGraphCache>.Instance);

    private static string Describe(PairGraphIndex graph)
    {
        var lines = new List<string> { $"{graph.Count}/{graph.EdgeCount}/{graph.GeneratedAt:O}/{graph.GeneratedAt?.Kind}" };
        for (var node = 0; node < graph.Count; node++)
        {
            var edges = graph.EdgesAt(node);
            var parts = new List<string>();
            for (var i = 0; i < edges.Length; i++)
            {
                parts.Add($"{graph.IdAt(edges.Neighbour(i))}={edges.Weight(i)}");
            }

            lines.Add($"{graph.IdAt(node)}:{graph.DegreeAt(node)}:" + string.Join(",", parts));
        }

        return string.Join("\n", lines);
    }

    private static readonly (long, long, int, int)[] Pairs =
        [(1, 2, 300, 4), (1, 3, 12, 0), (900_000, 2, 0, 9), (4, 5, 3200, 29), (5, 6, 1, 1), (7, 7, 5, 5)];

    [Fact]
    public async Task A_fresh_cache_reads_the_snapshot_and_gets_the_same_graph()
    {
        Write(Pairs);
        var first = Cache();
        var loaded = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        Assert.True(File.Exists(first.SnapshotPath));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;

        Assert.Contains(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.True(reloaded.IsMapped);
        Assert.Equal(Describe(loaded), Describe(reloaded));
    }

    [Fact]
    public async Task A_cold_load_maps_the_streamed_snapshot_without_moving_the_generation()
    {
        Write(Pairs);
        var cache = Cache();
        var loaded = (await cache.GetAsync())!;
        var generation = cache.Generation;
        await cache.SnapshotSavedForTest;

        var published = (await cache.GetAsync())!;

        Assert.True(loaded.IsMapped);
        Assert.Same(loaded, published);
        Assert.Equal(generation, cache.Generation);
    }

    [Fact]
    public async Task Cold_sqlite_streamed_load_matches_in_memory_build_and_clamps_oversized_meta_hints()
    {
        Write(Pairs);
        using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO meta VALUES
                    ('pairCount', '100000000'),
                    ('seriesCount', '100000000');
                """;
            cmd.ExecuteNonQuery();
        }

        var valid = Pairs.Where(p => p.Item1 != p.Item2 && (p.Item3 > 0 || p.Item4 > 0)).ToArray();
        var aniNonZero = valid.Select(p => p.Item3).Where(v => v > 0).OrderBy(v => v).ToArray();
        var malNonZero = valid.Select(p => p.Item4).Where(v => v > 0).OrderBy(v => v).ToArray();
        static int Percentile90(int[] sorted) => sorted.Length == 0
            ? 0
            : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.9))];
        var aniScale = Percentile90(aniNonZero);
        var malScale = Percentile90(malNonZero);
        var ratio = aniScale > 0 && malScale > 0 ? (double)aniScale / malScale : 1.0;

        var cache = Cache();
        var streamed = (await cache.GetAsync())!;
        var inMemory = PairGraphBuilder.Build(
            () => valid.Select(p => (p.Item1, p.Item2, p.Item3 + (float)Math.Round(p.Item4 * ratio))),
            streamed.GeneratedAt);

        Assert.True(streamed.IsMapped);
        Assert.Equal(Describe(inMemory), Describe(streamed));
    }

    [Fact]
    public async Task A_replaced_artifact_is_read_instead_of_the_old_snapshot()
    {
        Write((1, 2, 10, 1));
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        Write((7, 8, 10, 1), (7, 9, 4, 2));
        var logger = new RecordingLogger();
        var second = Cache(logger);
        var reloaded = (await second.GetAsync())!;
        await second.SnapshotSavedForTest;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.True(reloaded.TryGetNode(9, out _));
        Assert.False(reloaded.TryGetNode(1, out _));
    }

    [Fact]
    public async Task Invalidate_and_swap_delete_the_snapshot()
    {
        Write((1, 2, 10, 1));
        var cache = Cache();
        await cache.GetAsync();
        await cache.SnapshotSavedForTest;
        cache.Invalidate();
        Assert.False(File.Exists(cache.SnapshotPath));

        await cache.GetAsync();
        await cache.SnapshotSavedForTest;
        Assert.True(File.Exists(cache.SnapshotPath));
        var staged = Path.Combine(_dir, "staged.db");
        File.Copy(DbPath, staged);
        await cache.SwapDatabaseAsync(staged);
        Assert.False(File.Exists(cache.SnapshotPath));
    }

    private sealed class RecordingLogger : ILogger<RecoGraphCache>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
