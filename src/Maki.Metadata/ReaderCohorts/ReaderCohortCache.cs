using Maki.Core;
using Maki.Core.Io;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.ReaderCohorts;

/// <summary>
/// Owns the process-wide <see cref="ReaderCohortIndex"/>: loads it on first use from
/// <c>reader-cohorts.db</c> and hands the same instance to every request.
///
/// <para>
/// Deliberately shaped like <see cref="CoRead.CoReadCache"/> rather than like the behavioural
/// vectors, which live inside <c>VectorIndexCache</c> and so make installing them invalidate the
/// whole vector index. Nothing here is scanned per catalogue row, so this file can be swapped under
/// a running process at a cost of one reload. Like the co-read graph it keeps a memory-mapped
/// snapshot between idle unloads.
/// </para>
///
/// <para>
/// <b>An absent file is normal, not an error.</b> <see cref="GetAsync"/> returns null; the hint
/// does not render, the rail returns null, and the taste page falls back to the popularity proxy
/// it used before this artifact existed.
/// </para>
/// </summary>
public sealed class ReaderCohortCache(ReaderCohortOptions options, ILogger<ReaderCohortCache> logger)
{
    private sealed record Loaded(ReaderCohortIndex Index, int Generation);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _publish = new();
    private ReaderCohortIndex? _index;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();
    private readonly SharedBuild<Loaded> _loads = new();
    private int _generation;

    /// <summary>Whether the artifact is currently in memory, for the memory diagnostics.</summary>
    public bool IsLoaded => Volatile.Read(ref _index) is not null;

    /// <summary>How long since anything last read it. Meaningless while unloaded.</summary>
    public TimeSpan IdleFor => _idle.Idle;

    /// <summary>
    /// The loaded index's columns, kept between unloads (<see cref="SnapshotFile"/>). Keyed by the
    /// artifact's write time and length, since the artifact is only ever replaced whole.
    /// </summary>
    internal string SnapshotPath => Path.ChangeExtension(options.DatabasePath, ".cohorts");

    /// <summary>Durable, independently versioned memory-mapped cohorts decoded from the compact wire artifact.</summary>
    internal string DurablePath => Path.ChangeExtension(options.DatabasePath, ".mkcohorts");

    /// <summary>
    /// True when a durable file this build can read, or the legacy SQLite database, is on disk. A durable
    /// file in another layout or cut short counts as missing, and so does either when the last load
    /// failed, so the installer fetches a readable one instead of calling it current.
    /// </summary>
    public bool HasArtifact =>
        (DurableLayoutIsKnown(whole: true) || File.Exists(options.DatabasePath)) && !_failed.LastLoadFailed(SourcePath);

    private string SourcePath =>
        SnapshotFile.PreferDurable(DurablePath, options.DatabasePath) ? DurablePath : options.DatabasePath;

    private bool DurableLayoutIsKnown(bool whole) =>
        SnapshotFile.HasHeader(DurablePath, SnapshotMagic, CompactGraphWire.DurableSnapshotKey, whole);

    internal const ulong SnapshotMagic = 0x325452484F434B4D; // "MKCOHRT2"

    /// <summary>Test hook: the latest background snapshot write.</summary>
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    private volatile TaskCompletionSource? _published;

    /// <summary>Drops the loaded index so the next request reloads it. Cheap; safe any time.</summary>
    public void Invalidate()
    {
        lock (_publish)
        {
            Volatile.Write(ref _index, null);
            Interlocked.Increment(ref _generation);
            _failed.Clear();
            SnapshotFile.TryDelete(SnapshotPath);
        }

        logger.LogDebug("Reader cohorts invalidated");
    }

    /// <summary>
    /// Replaces the database with <paramref name="stagedPath"/> and drops the loaded index. Runs
    /// under the load lock so a swap can never race a load midway through reading the old file. The
    /// WAL sidecars belong to the file being replaced, so they go with it — leaving them would let
    /// SQLite reconstruct pages of the <em>previous</em> database over the new one.
    /// </summary>
    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _index, null);
                Interlocked.Increment(ref _generation);
                SnapshotFile.TryDelete(SnapshotPath);
            }

            SqliteConnection.ClearAllPools();
            SnapshotFile.TryDelete(DurablePath);

            foreach (var sidecar in new[] { options.DatabasePath + "-wal", options.DatabasePath + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            File.Move(stagedPath, options.DatabasePath, overwrite: true);
            _failed.Clear();
            logger.LogInformation("Swapped in new reader cohorts at {Path}", options.DatabasePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Replaces the durable binary reader cohorts with <paramref name="stagedDurablePath"/> under
    /// the load lock and removes any redundant legacy SQLite database and disposable MVID snapshot.
    /// </summary>
    public async Task SwapDurableAsync(string stagedDurablePath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _index, null);
                Interlocked.Increment(ref _generation);
                SnapshotFile.TryDelete(SnapshotPath);
            }

            SqliteConnection.ClearAllPools();
            SnapshotFile.ReplaceFile(stagedDurablePath, DurablePath);

            foreach (var legacy in new[] { options.DatabasePath, options.DatabasePath + "-wal", options.DatabasePath + "-shm" })
            {
                SnapshotFile.TryDelete(legacy);
            }

            _failed.Clear();
            logger.LogInformation("Swapped in new durable reader cohorts at {Path}", DurablePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Drops the loaded artifact when nothing has read it for <paramref name="idleFor"/>, and
    /// reports whether it did.
    ///
    /// <para>
    /// No lock, unlike the embedder's equivalent. What is handed out here is an immutable index and
    /// a caller holds its own reference to it, so clearing the field only makes it collectable once
    /// the last reader is finished with it - there is no native handle to dispose out from under a
    /// pass. A request that arrives mid-unload either sees the old index or rebuilds, and both are
    /// correct.
    /// </para>
    /// </summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var idle = _idle.Idle;
        if (Volatile.Read(ref _index) is null || idle < idleFor)
        {
            return false;
        }

        Interlocked.Exchange(ref _index, null);
        logger.LogInformation(
            "Unloaded the reader cohorts after {Minutes:F0} idle minute(s); it reloads on next use",
            idle.TotalMinutes);
        return true;
    }

    /// <summary>
    /// The index, loading it if needed. Null when there is nothing to read: no file, an empty one,
    /// or one that fails to open.
    /// </summary>
    public async Task<ReaderCohortIndex?> GetAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _index) is { } cached)
        {
            _idle.Touch();
            return cached;
        }

        while (true)
        {
            var callerGen = Volatile.Read(ref _generation);
            Task<Loaded?> load;
            await _lock.WaitAsync(ct);
            try
            {
                if (Volatile.Read(ref _index) is { } raced)
                {
                    _idle.Touch();
                    return raced;
                }

                var sourcePath = SourcePath;
                if (!File.Exists(sourcePath) || _failed.ShouldSkip(sourcePath))
                {
                    return null;
                }

                load = _loads.Join(() =>
                {
                    var observed = _failed.Observe(sourcePath);
                    int generation;
                    lock (_publish)
                    {
                        generation = Volatile.Read(ref _generation);
                    }

                    try
                    {
                        var loaded = Load(generation, CancellationToken.None);
                        lock (_publish)
                        {
                            if (generation == Volatile.Read(ref _generation))
                            {
                                Volatile.Write(ref _index, loaded);
                            }
                        }

                        _published?.TrySetResult();
                        _idle.Touch();
                        if (loaded is null)
                        {
                            _failed.Record(observed);
                        }
                        else
                        {
                            _failed.Clear();
                        }

                        return loaded is null ? null : new Loaded(loaded, generation);
                    }
                    catch (Exception ex)
                    {
                        _failed.Record(observed);
                        // Logged here because every caller may have stopped waiting by now.
                        logger.LogWarning(ex, "Loading the reader cohorts failed");
                        throw;
                    }
                });
            }
            finally
            {
                _lock.Release();
            }

            var result = await load.WaitAsync(ct);
            if (result is null || result.Generation >= callerGen)
            {
                return result?.Index;
            }
        }
    }

    private ReaderCohortIndex? Load(int generation, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        if (SnapshotFile.PreferDurable(DurablePath, options.DatabasePath))
        {
            var durable = SnapshotFile.LoadDurable(
                DurablePath,
                "reader cohorts",
                logger,
                () => SnapshotFile.Load(DurablePath, SnapshotMagic, CompactGraphWire.DurableSnapshotKey, ReaderCohortIndex.ReadFrom),
                () => DurableLayoutIsKnown(whole: false));
            if (durable is not null)
            {
                logger.LogInformation(
                    "Loaded durable reader cohorts: {Cohorts} cohorts, {Series} series, {Rows} cohort rows in {Elapsed:F0}ms",
                    durable.CohortCount, durable.Count, durable.EntryCount, (DateTime.UtcNow - started).TotalMilliseconds);
                return durable;
            }

            if (!File.Exists(options.DatabasePath))
            {
                return null;
            }
        }

        var file = new FileInfo(options.DatabasePath);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        try
        {
            if (SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, ReaderCohortIndex.ReadFrom) is { } saved)
            {
                logger.LogInformation(
                    "Loaded reader cohorts from their snapshot: {Cohorts} cohorts, {Series} series, {Rows} cohort rows in {Elapsed:F0}ms",
                    saved.CohortCount, saved.Count, saved.EntryCount, (DateTime.UtcNow - started).TotalMilliseconds);
                return saved;
            }
        }
        catch (Exception ex)
        {
            // A damaged or half-written file only costs this load its shortcut.
            logger.LogInformation(ex, "Ignoring an unreadable reader cohort snapshot; reloading");
        }

        if (SnapshotFile.IsMappingEnabled)
        {
            try
            {
                var (handled, streamed) = LoadStreamedSnapshot(started, key, generation, ct);
                if (handled)
                {
                    return streamed;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                logger.LogInformation(ex, "Could not stream the reader cohort snapshot; falling back to an in-memory build");
            }
        }

        var loaded = LoadFromDatabase(ct, started);
        if (loaded is not null)
        {
            // Then trade the copy just built on the heap for one reading the snapshot in place.
            var published = _published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SnapshotSavedForTest = Task.Run(async () =>
            {
                try
                {
                    using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
                    loaded.WriteTo(temp.Writer);
                    temp.Finish();
                    // The caller publishes `loaded` after this task starts; the swap needs it in place.
                    await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    lock (_publish)
                    {
                        if (generation != Volatile.Read(ref _generation))
                        {
                            return;
                        }

                        temp.Commit(SnapshotPath);
                        if (ReferenceEquals(Volatile.Read(ref _index), loaded)
                            && SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, ReaderCohortIndex.ReadFrom) is { IsMapped: true } mapped)
                        {
                            Interlocked.CompareExchange(ref _index, mapped, loaded);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation(ex, "Could not save the reader cohort snapshot");
                }
            });
        }

        return loaded;
    }

    private (bool Handled, ReaderCohortIndex? Index) LoadStreamedSnapshot(
        DateTime started, string key, int generation, CancellationToken ct)
    {
        try
        {
            using var conn = new SqliteConnection(
                $"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            var cohortReaders = ReadCohorts(conn);
            if (cohortReaders.Length == 0)
            {
                return (true, null);
            }

            using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
            if (!ReaderCohortIndexBuilder.WriteSnapshotStreamedFromSqlite(
                    temp.Writer,
                    conn,
                    cohortReaders,
                    ReadInt(conn, "completionP99"),
                    ReadGeneratedAt(conn),
                    ct))
            {
                return (true, null);
            }

            var loaded = SnapshotFile.PublishAndLoad(
                temp, SnapshotPath, _publish, () => generation == _generation,
                path => SnapshotFile.Load(path, SnapshotMagic, key, ReaderCohortIndex.ReadFrom),
                logger, "reader cohort");
            if (loaded is null)
            {
                return (false, null);
            }

            logger.LogInformation(
                "Loaded reader cohorts: {Cohorts} cohorts over {Readers} readers, {Series} series, "
                + "{Rows} cohort rows in {Elapsed:F0}ms",
                loaded.CohortCount, loaded.TotalReaders, loaded.Count, loaded.EntryCount,
                (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (Exception ex) when (ex is SqliteException or ArgumentOutOfRangeException)
        {
            logger.LogWarning(ex, "Could not read reader cohorts at {Path}", options.DatabasePath);
            return (true, null);
        }
        finally
        {
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    private ReaderCohortIndex? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = new SqliteConnection(
                $"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            var cohortReaders = ReadCohorts(conn);
            if (cohortReaders.Length == 0)
            {
                return null;
            }

            var globalRows = ReadGlobal(conn, ct);
            if (globalRows.Count == 0)
            {
                return null;
            }

            var cohortRows = ReadCohortItems(conn, ct);
            var index = ReaderCohortIndexBuilder.Build(
                globalRows, cohortRows, cohortReaders, ReadInt(conn, "completionP99"), ReadGeneratedAt(conn));

            logger.LogInformation(
                "Loaded reader cohorts: {Cohorts} cohorts over {Readers} readers, {Series} series, "
                + "{Rows} cohort rows in {Elapsed:F0}ms",
                index.CohortCount, index.TotalReaders, index.Count, index.EntryCount,
                (DateTime.UtcNow - started).TotalMilliseconds);
            return index;
        }
        catch (Exception ex) when (ex is SqliteException or ArgumentOutOfRangeException)
        {
            // A corrupt or half-written artifact must not take the Discover page down with it:
            // every surface reading this treats null as "no cohorts" and renders as it did before
            // the feature existed.
            logger.LogWarning(ex, "Could not read reader cohorts at {Path}", options.DatabasePath);
            return null;
        }
        finally
        {
            // Every row was read; the snapshot serves reloads until the artifact is replaced.
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    private static int[] ReadCohorts(SqliteConnection conn)
    {
        var readers = new List<int>(32);
        using var cmd = conn.CreateCommand();
        // Ordered so the list index IS the cohort id, which is what every row's `cohort` column
        // refers to and what the serving side indexes its weight array by.
        cmd.CommandText = "SELECT cohort, readers FROM cohort ORDER BY cohort";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetInt32(0) != readers.Count)
            {
                // A gap means the file was written by something that renumbered cohorts, and every
                // row's cohort column would then point at the wrong group.
                return [];
            }

            readers.Add(reader.GetInt32(1));
        }

        return [.. readers];
    }

    private static List<(long Id, int Completions, int Raters, float? Mean)> ReadGlobal(
        SqliteConnection conn, CancellationToken ct)
    {
        var rows = new List<(long, int, int, float?)>(80_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, completions, raters, mean FROM item_global";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add((
                reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : (float)reader.GetDouble(3)));
        }

        return rows;
    }

    private static List<(long Id, int Cohort, int Completions, int Raters, float? Mean)> ReadCohortItems(
        SqliteConnection conn, CancellationToken ct)
    {
        var rows = new List<(long, int, int, int, float?)>(200_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, cohort, completions, raters, mean FROM cohort_item";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add((
                reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : (float)reader.GetDouble(4)));
        }

        return rows;
    }

    private static int ReadInt(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() is string raw
               && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    private static DateTime? ReadGeneratedAt(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'generatedAt'";
            var value = cmd.ExecuteScalar() as string;
            return DateTime.TryParse(
                value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        }
        catch (SqliteException)
        {
            return null;
        }
    }
}
