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
        Assert.True(loaded.IsMapped);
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

    private const ulong Magic = 0x315452484F434B4D;

    /// <summary>A two-series, two-cohort snapshot in the current layout, valid or not.</summary>
    private static void SaveColumns(string path, string key, long[] ids, int[] offsets, byte[] cohorts) =>
        SnapshotFile.Save(path, Magic, key, writer =>
        {
            SnapshotFile.WriteArray<long>(writer, ids);
            SnapshotFile.WriteArray<int>(writer, [4, 2]);
            SnapshotFile.WriteArray<int>(writer, [3, 1]);
            SnapshotFile.WriteArray<float>(writer, [70f, 0f]);
            SnapshotFile.WriteArray<int>(writer, offsets);
            SnapshotFile.WriteArray<byte>(writer, cohorts);
            SnapshotFile.WriteArray<int>(writer, [2, 1]);
            SnapshotFile.WriteArray<int>(writer, [1, 1]);
            SnapshotFile.WriteArray<float>(writer, [65f, 0f]);
            SnapshotFile.WriteArray<int>(writer, [10, 20]);
            writer.Write(4);
            writer.Write(0L);
            writer.Write(false);
        });

    [Theory]
    [InlineData("valid")]
    [InlineData("ids-not-ascending")]
    [InlineData("offsets-go-back")]
    [InlineData("first-offset-not-zero")]
    [InlineData("cohort-past-the-cohorts")]
    public void A_snapshot_whose_indices_do_not_check_out_reads_as_none(string corruption)
    {
        long[] ids = corruption == "ids-not-ascending" ? [9, 5] : [5, 9];
        int[] offsets = corruption switch
        {
            "offsets-go-back" => [0, 3, 2],
            "first-offset-not-zero" => [1, 1, 2],
            _ => [0, 1, 2],
        };
        byte[] cohorts = corruption == "cohort-past-the-cohorts" ? [0, 2] : [0, 1];
        var path = Path.Combine(_dir, corruption + ".cohorts");
        SaveColumns(path, "k", ids, offsets, cohorts);

        var read = SnapshotFile.Load(path, Magic, "k", ReaderCohortIndex.ReadFrom);

        if (corruption == "valid")
        {
            Assert.NotNull(read);
            Assert.True(read.TryGetSlot(9, out var slot));
            Assert.Equal([new CohortEntry(1, 1, 1, null)], read.EntriesAt(slot));
        }
        else
        {
            Assert.Null(read);
        }
    }

    [Fact]
    public async Task A_corrupt_snapshot_under_the_right_key_is_rebuilt_from_the_database()
    {
        Write();
        var file = new FileInfo(DbPath);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        var first = Cache();
        var expected = ReaderCohortFixture.Describe((await first.GetAsync())!);
        await first.SnapshotSavedForTest;
        SaveColumns(first.SnapshotPath, key, [5, 9], [0, 1, 2], [0, 200]);

        var logger = new RecordingLogger();
        var rebuilt = Cache(logger);
        var loaded = (await rebuilt.GetAsync())!;
        await rebuilt.SnapshotSavedForTest;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from their snapshot"));
        Assert.True(loaded.IsMapped);
        Assert.Equal(expected, ReaderCohortFixture.Describe(loaded));
    }

    [Fact]
    public void Streamed_snapshot_matches_in_memory_build()
    {
        var inMemory = ReaderCohortFixture.Build();
        var path = Path.Combine(_dir, "streamed.cohorts");
        SnapshotFile.Save(path, Magic, "parity", writer =>
            Assert.True(ReaderCohortIndexBuilder.WriteSnapshotStreamed(
                writer,
                ReaderCohortFixture.Global(),
                ReaderCohortFixture.Cells(),
                ReaderCohortFixture.CohortReaders,
                inMemory.CompletionP99,
                inMemory.GeneratedAt)));

        var streamed = SnapshotFile.Load(path, Magic, "parity", ReaderCohortIndex.ReadFrom)!;

        Assert.True(streamed.IsMapped);
        Assert.Equal(ReaderCohortFixture.Describe(inMemory), ReaderCohortFixture.Describe(streamed));
    }

    [Fact]
    public async Task Streamed_sqlite_snapshot_matches_in_memory_and_enumerable_streamed_bytes()
    {
        Write(globalOnly: 424_242);
        var cache = Cache();
        var fromSqlite = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        var file = new FileInfo(DbPath);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        var global = ReaderCohortFixture.Global();
        global.Add((424_242, 3, 1, null));
        // SQLite stores cohort_item as PRIMARY KEY (cohort, id) WITHOUT ROWID, so a table scan
        // visits rows in (cohort, id) order; order the reference enumerable the same way.
        var orderedCells = ReaderCohortFixture.Cells()
            .OrderBy(c => c.Cohort)
            .ThenBy(c => c.Id)
            .ToList();
        var referencePath = Path.Combine(_dir, "reference.cohorts");
        SnapshotFile.Save(referencePath, Magic, key, writer =>
            Assert.True(ReaderCohortIndexBuilder.WriteSnapshotStreamed(
                writer,
                global,
                orderedCells,
                ReaderCohortFixture.CohortReaders,
                fromSqlite.CompletionP99,
                fromSqlite.GeneratedAt)));

        Assert.True(fromSqlite.IsMapped);
        Assert.Equal(File.ReadAllBytes(referencePath), File.ReadAllBytes(cache.SnapshotPath));
    }

    [Fact]
    public void Streamed_sqlite_builder_matches_in_memory_build_with_duplicate_globals_and_out_of_range_cohorts()
    {
        var dbPath = Path.Combine(_dir, "edge-cohorts.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE item_global (id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
                CREATE TABLE cohort_item (cohort INTEGER NOT NULL, id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
                INSERT INTO item_global VALUES (10, 5, 2, 70.0), (10, 9, 4, 82.5), (20, 3, 1, -1.0);
                INSERT INTO cohort_item VALUES (-1, 99, 1, 1, 50.0), (0, 10, 4, 2, 85.0), (2, 10, 9, 9, 90.0), (1, 30, 2, 1, NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        int[] cohortReaders = [100, 200];
        var expected = ReaderCohortIndexBuilder.Build(
            [(10, 5, 2, 70f), (10, 9, 4, 82.5f), (20, 3, 1, -1f)],
            [(-1, 99, 1, 1, 50f), (10, 0, 4, 2, 85f), (10, 2, 9, 9, 90f), (30, 1, 2, 1, null)],
            cohortReaders,
            completionP99: 12,
            generatedAt: null);

        var snapPath = Path.Combine(_dir, "edge.cohorts");
        using (var readConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
        {
            readConn.Open();
            SnapshotFile.Save(snapPath, Magic, "edge", writer =>
                Assert.True(ReaderCohortIndexBuilder.WriteSnapshotStreamedFromSqlite(
                    writer, readConn, cohortReaders, completionP99: 12, generatedAt: null, CancellationToken.None)));
        }

        var actual = SnapshotFile.Load(snapPath, Magic, "edge", ReaderCohortIndex.ReadFrom)!;
        Assert.Equal(ReaderCohortFixture.Describe(expected), ReaderCohortFixture.Describe(actual));
        Assert.False(actual.TryGetSlot(99, out _));
        Assert.True(actual.TryGetSlot(10, out var slot10));
        Assert.Equal(9, actual.GlobalCompletionsAt(slot10));
        Assert.Equal(82.5f, actual.GlobalMeanAt(slot10));
        Assert.True(actual.TryGetSlot(20, out var slot20));
        Assert.Null(actual.GlobalMeanAt(slot20));
        Assert.True(actual.TryGetSlot(30, out var slot30));
        Assert.Equal(0, actual.GlobalCompletionsAt(slot30));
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
