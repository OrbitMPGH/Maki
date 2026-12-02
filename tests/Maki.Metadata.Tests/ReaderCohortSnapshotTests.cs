using System.Collections.Concurrent;
using Maki.Metadata.ReaderCohorts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// The reader cohorts reload from a snapshot of their columns, keyed to the artifact file, and
/// answer every lookup as the index built from SQLite does.
/// </summary>
public class ReaderCohortSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-cohortsnap-" + Guid.NewGuid().ToString("N"))).FullName;

    private string DbPath => Path.Combine(_dir, "reader-cohorts.db");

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

    /// <summary>Recorded on the index that assigned slots in order of first sight.</summary>
    [Fact]
    public void The_built_index_answers_as_recorded()
    {
        Assert.Equal(
            "2DC5E1A16294BB81D56ED06B00C40A223607BE939C69AB34E2609102B701A1C8",
            ReaderCohortFixture.Hash(ReaderCohortFixture.Describe(ReaderCohortFixture.Build())));
    }

    [Fact]
    public async Task A_fresh_cache_reads_the_snapshot_and_gets_the_same_index()
    {
        Write();
        var first = Cache();
        var loaded = (await first.GetAsync())!;
        await first.SnapshotSavedForTest;
        Assert.True(File.Exists(first.SnapshotPath));

        var logger = new RecordingLogger();
        var reloaded = (await Cache(logger).GetAsync())!;

        Assert.Contains(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.False(loaded.IsMapped);
        Assert.True(reloaded.IsMapped);
        Assert.Equal(ReaderCohortFixture.Describe(loaded), ReaderCohortFixture.Describe(reloaded));
    }

    [Fact]
    public async Task A_loaded_index_is_swapped_for_the_mapped_snapshot()
    {
        Write();
        var cache = Cache();
        var loaded = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        var published = (await cache.GetAsync())!;

        Assert.True(published.IsMapped);
        Assert.Equal(ReaderCohortFixture.Describe(loaded), ReaderCohortFixture.Describe(published));
    }

    [Fact]
    public async Task A_replaced_artifact_is_read_instead_of_the_old_snapshot()
    {
        Write();
        var first = Cache();
        await first.GetAsync();
        await first.SnapshotSavedForTest;

        Write(globalOnly: 424_242);
        var logger = new RecordingLogger();
        var second = Cache(logger);
        var reloaded = (await second.GetAsync())!;
        await second.SnapshotSavedForTest;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.True(reloaded.TryGetSlot(424_242, out _));
    }

    [Fact]
    public async Task Invalidate_and_swap_delete_the_snapshot()
    {
        Write();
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

    private ReaderCohortCache Cache(RecordingLogger? logger = null) =>
        new(new ReaderCohortOptions(DbPath, _dir),
            (ILogger<ReaderCohortCache>?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ReaderCohortCache>.Instance);

    /// <summary>
    /// The fixture as the artifact stores it: one global row per id (the last of a repeated one,
    /// which is the one the builder keeps) and every cohort row, those naming a missing cohort too.
    /// </summary>
    private void Write(long? globalOnly = null)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(DbPath);
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        Execute(conn, tx, """
            CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
            CREATE TABLE cohort_item (cohort INTEGER NOT NULL, id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, id)) WITHOUT ROWID;
            CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('completionP99', '36'), ('generatedAt', '2026-10-26T09:57:45Z');
            """);
        for (var cohort = 0; cohort < ReaderCohortFixture.CohortReaders.Length; cohort++)
        {
            Execute(conn, tx, $"INSERT INTO cohort VALUES ({cohort}, {ReaderCohortFixture.CohortReaders[cohort]}, 1.0, zeroblob(4))");
        }

        var global = ReaderCohortFixture.Global();
        if (globalOnly is { } extra)
        {
            global.Add((extra, 3, 1, null));
        }

        foreach (var (id, completions, raters, mean) in global)
        {
            Insert(conn, tx, "INSERT OR REPLACE INTO item_global VALUES ($a, $b, $c, $d)", id, completions, raters, mean);
        }

        foreach (var (id, cohort, completions, raters, mean) in ReaderCohortFixture.Cells())
        {
            Insert(conn, tx, $"INSERT INTO cohort_item VALUES ({cohort}, $a, $b, $c, $d)", id, completions, raters, mean);
        }

        tx.Commit();
    }

    private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void Insert(SqliteConnection conn, SqliteTransaction tx, string sql, long id, int completions, int raters, float? mean)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$a", id);
        cmd.Parameters.AddWithValue("$b", completions);
        cmd.Parameters.AddWithValue("$c", raters);
        cmd.Parameters.AddWithValue("$d", mean is { } m ? (double)m : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private sealed class RecordingLogger : ILogger<ReaderCohortCache>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
