using System.Globalization;
using Maki.Core;
using Maki.Core.Io;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Ease;

/// <summary>
/// Where the "readers who finished" weight table lives, and where its download is staged.
/// Constructed from AppPaths in the API host.
/// </summary>
public record EaseOptions(string DatabasePath, string? StagingDirectory = null);

/// <summary>
/// Owns the process-wide <see cref="EaseTable"/>: loads it on first use from <c>ease-table.db</c>
/// and hands the same instance to every request.
///
/// <para>
/// Mirrors <see cref="CoRead.CoReadCache"/> on purpose, because the file arrives the same way: a
/// downloaded artifact replaced whole under a running process. That includes the idle unload, the
/// swap under the load lock and the memory-mapped snapshot, which turns a ~1 s, 12 MB rebuild from
/// SQLite into a near-instant reload whose pages live in the file rather than on the heap.
/// </para>
///
/// <para>
/// <b>An absent file is normal, not an error.</b> <see cref="GetAsync"/> returns null and
/// <c>SemanticRecommender</c> then behaves exactly as it does without the channel.
/// </para>
/// </summary>
public sealed class EaseCache(EaseOptions options, ILogger<EaseCache> logger)
{
    private sealed record Loaded(EaseTable Table, int Generation);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _publish = new();
    private EaseTable? _table;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();
    private readonly SharedBuild<Loaded> _loads = new();
    private volatile TaskCompletionSource? _published;
    private int _generation;

    /// <summary>Moves on every swap or invalidation, so a recommendation pool built on the old table is not served.</summary>
    public int Generation => Volatile.Read(ref _generation);

    internal const ulong SnapshotMagic = 0x3445534145434B4D; // "MKCEASE4"

    /// <summary>The layout before the factors. Every install updating from it has one, so it stays readable.</summary>
    internal const ulong WeightsOnlyMagic = 0x3345534145434B4D; // "MKCEASE3"

    public string DatabasePath => options.DatabasePath;

    /// <summary>Durable, independently versioned memory-mapped table decoded from the compact wire artifact.</summary>
    internal string DurablePath => Path.ChangeExtension(options.DatabasePath, ".mkweights");

    /// <summary>
    /// True when a durable file this build can read, or the legacy SQLite database, is on disk. A durable
    /// file in another layout or cut short counts as missing, so the installer fetches a readable one
    /// instead of calling it current.
    /// </summary>
    public bool HasArtifact => DurableLayoutIsKnown(whole: true) || File.Exists(options.DatabasePath);

    private bool DurableLayoutIsKnown(bool whole) =>
        SnapshotFile.HasHeader(DurablePath, SnapshotMagic, CompactGraphWire.DurableSnapshotKey, whole)
        || SnapshotFile.HasHeader(DurablePath, WeightsOnlyMagic, CompactGraphWire.DurableSnapshotKey, whole);

    /// <summary>Whether the table is currently in memory, for the memory diagnostics.</summary>
    public bool IsLoaded => Volatile.Read(ref _table) is not null;

    /// <summary>How long since anything last read it. Meaningless while unloaded.</summary>
    public TimeSpan IdleFor => _idle.Idle;

    /// <summary>
    /// The loaded table's CSR arrays, kept between unloads. Keyed by the artifact's write time and
    /// length, since the artifact is only ever replaced whole.
    /// </summary>
    internal string SnapshotPath => Path.ChangeExtension(options.DatabasePath, ".weights");

    /// <summary>Test hook: the latest background snapshot write.</summary>
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    /// <summary>Drops the loaded table so the next request reloads it. Cheap; safe any time.</summary>
    public void Invalidate()
    {
        lock (_publish)
        {
            Volatile.Write(ref _table, null);
            Interlocked.Increment(ref _generation);
            _failed.Clear();
            SnapshotFile.TryDelete(SnapshotPath);
        }

        logger.LogDebug("Readers-also-finished table invalidated");
    }

    /// <summary>
    /// Replaces the table file with <paramref name="stagedPath"/> and drops the loaded table, under
    /// the load lock so a swap never races a load reading the old file.
    /// </summary>
    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _table, null);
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
            logger.LogInformation("Swapped in a new readers-also-finished table at {Path}", options.DatabasePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Replaces the durable binary EASE table with <paramref name="stagedDurablePath"/> under the
    /// load lock and removes any redundant legacy SQLite database and disposable MVID snapshot.
    /// </summary>
    public async Task SwapDurableAsync(string stagedDurablePath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _table, null);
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
            logger.LogInformation("Swapped in a new durable readers-also-finished table at {Path}", DurablePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Drops the loaded table when nothing has read it for <paramref name="idleFor"/>. No lock, for
    /// the reason <see cref="CoRead.CoReadCache.ReleaseIfIdle"/> gives: the table is immutable and a
    /// caller holds its own reference.
    /// </summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var idle = _idle.Idle;
        if (Volatile.Read(ref _table) is null || idle < idleFor)
        {
            return false;
        }

        Interlocked.Exchange(ref _table, null);
        logger.LogInformation(
            "Unloaded the readers-also-finished table after {Minutes:F0} idle minute(s); it reloads on next use",
            idle.TotalMinutes);
        return true;
    }

    /// <summary>
    /// The table, loading it if needed. Null when there is nothing to read: no file, an empty one,
    /// or one that fails to open.
    /// </summary>
    public async Task<EaseTable?> GetAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _table) is { } cached)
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
                if (Volatile.Read(ref _table) is { } raced)
                {
                    _idle.Touch();
                    return raced;
                }

                var sourcePath = SnapshotFile.PreferDurable(DurablePath, options.DatabasePath)
                    ? DurablePath
                    : options.DatabasePath;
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
                        var loaded = Load(generation);
                        lock (_publish)
                        {
                            if (generation == Volatile.Read(ref _generation))
                            {
                                Volatile.Write(ref _table, loaded);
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
                        logger.LogWarning(ex, "Loading the readers-also-finished table failed");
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
                return result?.Table;
            }
        }
    }

    private EaseTable? Load(int generation)
    {
        var started = DateTime.UtcNow;
        if (SnapshotFile.PreferDurable(DurablePath, options.DatabasePath))
        {
            // Only bad content is deleted. A file that could not be read just now may be fine, and one in
            // another build's layout is still of use to that build until an install replaces it.
            var keep = false;
            try
            {
                var durable = SnapshotFile.Load(DurablePath, SnapshotMagic, CompactGraphWire.DurableSnapshotKey, EaseTable.ReadFrom)
                    ?? SnapshotFile.Load(DurablePath, WeightsOnlyMagic, CompactGraphWire.DurableSnapshotKey, EaseTable.ReadWeightsOnlyFrom);
                if (durable is not null)
                {
                    logger.LogInformation(
                        "Loaded durable readers-also-finished table: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                        durable.Count, durable.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
                    return durable;
                }

                keep = !DurableLayoutIsKnown(whole: false);
                logger.LogWarning(
                    keep
                        ? "Durable readers-also-finished table at {Path} has a layout this build does not know; waiting for the next install to replace it"
                        : "Durable readers-also-finished table at {Path} is damaged; deleting so next install repairs it",
                    DurablePath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or OutOfMemoryException or (IOException and not EndOfStreamException))
            {
                keep = true;
                logger.LogWarning(ex, "Could not read durable readers-also-finished table at {Path} for now; keeping it", DurablePath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not read durable readers-also-finished table at {Path}; deleting so next install repairs it", DurablePath);
            }

            if (!keep)
            {
                SnapshotFile.TryDelete(DurablePath);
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
            if (SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, EaseTable.ReadFrom) is { } saved)
            {
                logger.LogInformation(
                    "Loaded readers-also-finished table from its snapshot: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                    saved.Count, saved.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
                return saved;
            }
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Ignoring an unreadable readers-also-finished snapshot; reloading");
        }

        if (SnapshotFile.IsMappingEnabled)
        {
            try
            {
                var (handled, streamed) = LoadStreamedSnapshot(started, key, generation);
                if (handled)
                {
                    return streamed;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                logger.LogInformation(ex, "Could not stream the readers-also-finished snapshot; falling back to an in-memory build");
            }
        }

        var loaded = LoadFromDatabase(started);
        if (loaded is not null)
        {
            // Trade the heap copy for one reading the snapshot in place once it is written.
            var published = _published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SnapshotSavedForTest = Task.Run(async () =>
            {
                try
                {
                    using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
                    loaded.WriteTo(temp.Writer);
                    temp.Finish();
                    await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    lock (_publish)
                    {
                        if (generation != Volatile.Read(ref _generation))
                        {
                            return;
                        }

                        temp.Commit(SnapshotPath);
                        if (ReferenceEquals(Volatile.Read(ref _table), loaded)
                            && SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, EaseTable.ReadFrom) is { IsMapped: true } mapped)
                        {
                            Interlocked.CompareExchange(ref _table, mapped, loaded);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation(ex, "Could not save the readers-also-finished snapshot");
                }
            });
        }

        return loaded;
    }

    private (bool Handled, EaseTable? Table) LoadStreamedSnapshot(DateTime started, string key, int generation)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var fileLength = new FileInfo(options.DatabasePath).Length;
            var (generatedAt, expectedWeights, expectedItems, completionOnly) = ReadMeta(conn);
            using var factors = ReadFactors(conn);
            using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
            var streamed = EaseTable.TryWriteStreamedSnapshotFromSqlite(
                temp.Writer, conn, generatedAt, expectedWeights, expectedItems, fileLength, completionOnly, factors);
            if (streamed == EaseTable.StreamSnapshotResult.Empty)
            {
                return (true, null);
            }

            if (streamed == EaseTable.StreamSnapshotResult.Unsorted)
            {
                return (false, null);
            }

            var loaded = SnapshotFile.PublishAndLoad(
                temp, SnapshotPath, _publish, () => generation == _generation,
                path => SnapshotFile.Load(path, SnapshotMagic, key, EaseTable.ReadFrom),
                logger, "readers-also-finished");
            if (loaded is null)
            {
                return (false, null);
            }

            logger.LogInformation(
                "Loaded readers-also-finished table: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                loaded.Count, loaded.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not read the readers-also-finished table at {Path}", options.DatabasePath);
            return (true, null);
        }
        finally
        {
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    private EaseTable? LoadFromDatabase(DateTime started)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var (generatedAt, _, _, completionOnly) = ReadMeta(conn);
            using var factors = ReadFactors(conn);
            var table = EaseTable.Build(ReadWeights(conn), generatedAt, CountWeights(conn), completionOnly, factors);
            if (table.Count == 0)
            {
                return null;
            }

            logger.LogInformation(
                "Loaded readers-also-finished table: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                table.Count, table.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return table;
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not read the readers-also-finished table at {Path}", options.DatabasePath);
            return null;
        }
        finally
        {
            // Every row was read; the snapshot serves reloads until the artifact is replaced.
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    /// <summary>
    /// The file's factor rows, or null without any. A damaged factor table costs the factors, not the
    /// weights beside it; the installer refuses such a file, so this one was put here by hand.
    /// </summary>
    private EaseFactorRows? ReadFactors(SqliteConnection conn)
    {
        try
        {
            return EaseFactorRows.Read(conn);
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning(ex, "Ignoring the damaged factor rows in {Path}; the weights are used alone", options.DatabasePath);
            return null;
        }
    }

    private static IEnumerable<(long Seed, long Target, float Weight)> ReadWeights(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seed_id, item_id, weight FROM weight";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            yield return (reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? 0 : reader.GetFloat(2));
        }
    }

    /// <summary>The row count, so the build sizes its arrays once instead of growing them.</summary>
    private static int CountWeights(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM weight";
        cmd.CommandTimeout = 120;
        return (int)Math.Min(int.MaxValue, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    private static (DateTime? GeneratedAt, int WeightCount, int ItemCount, bool CompletionOnly) ReadMeta(SqliteConnection conn)
    {
        DateTime? generatedAt = null;
        var weightCount = 0;
        var itemCount = 0;
        string? statuses = null;
        string? targetStatuses = null;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('generatedAt', 'weightCount', 'itemCount', 'statuses', 'targetStatuses')";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var k = reader.GetString(0);
                var v = reader.GetString(1);
                if (k == "generatedAt"
                    && DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    generatedAt = parsed.ToUniversalTime();
                }
                else if (k == "weightCount"
                         && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var weights)
                         && weights > 0)
                {
                    weightCount = weights;
                }
                else if (k == "itemCount"
                         && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var items)
                         && items > 0)
                {
                    itemCount = items;
                }
                else if (k == "statuses")
                {
                    statuses = v;
                }
                else if (k == "targetStatuses")
                {
                    targetStatuses = v;
                }
            }
        }
        catch (SqliteException)
        {
        }

        var completionOnly = EaseTable.IsCompletionOnlyStatuses(statuses)
            && EaseTable.IsCompletionOnlyStatuses(targetStatuses);
        return (generatedAt, weightCount, itemCount, completionOnly);
    }
}
