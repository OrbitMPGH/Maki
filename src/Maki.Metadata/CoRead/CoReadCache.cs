using Maki.Core;
using Maki.Core.Io;
using System.Globalization;
using Maki.Metadata.Catalogue;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLitePCL;

namespace Maki.Metadata.CoRead;

/// <summary>
/// Where the co-read edge database lives. Constructed from AppPaths in the API host
/// (Maki.Metadata cannot reference Maki.Api).
/// <para>
/// This is <c>coread-edges.db</c>, the folded artifact, never <c>coread-graph.db</c> — that second
/// file is <c>distribution/fetch-coread-graph.cs</c>'s working state and holds <c>user_entry</c>,
/// which is per-user reading data and must never leave the machine that fetched it.
/// </para>
/// </summary>
public record CoReadOptions(string DatabasePath, string StagingDirectory);

/// <summary>
/// Owns the process-wide co-read <see cref="PairGraphIndex"/>: loads it on first use from
/// <c>coread-edges.db</c> and hands the same instance to every request.
///
/// <para>
/// Deliberately mirrors <see cref="RecoGraphCache"/>, including the swap semantics, because the
/// file arrives the same way — a downloaded artifact replaced under a running process.
/// </para>
///
/// <para>
/// <b>An absent file is normal, not an error.</b> <see cref="GetAsync"/> returns null and every
/// caller treats that as "no graph", leaving recommendations exactly as they were before this
/// channel existed.
/// </para>
/// </summary>
public sealed class CoReadCache(CoReadOptions options, ILogger<CoReadCache> logger)
{
    private sealed record Loaded(PairGraphIndex Graph, int Generation);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _publish = new();
    private PairGraphIndex? _graph;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();
    private readonly SharedBuild<Loaded> _loads = new();

    /// <summary>Whether the artifact is currently in memory, for the memory diagnostics.</summary>
    public bool IsLoaded => Volatile.Read(ref _graph) is not null;

    /// <summary>How long since anything last read it. Meaningless while unloaded.</summary>
    public TimeSpan IdleFor => _idle.Idle;

    private int _generation;

    /// <summary>
    /// Goes up whenever the artifact on disk may have changed, so a caller holding results that
    /// used the graph can tell they are stale. An idle unload does not move it.
    /// </summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// Where the loaded graph is kept between unloads (<see cref="SnapshotFile"/>): the folded CSR
    /// arrays, read back in one pass instead of re-reading and re-sorting ~2M pairs from SQLite.
    /// Keyed by the artifact's write time and length, since the artifact is only ever replaced whole.
    /// </summary>
    internal string SnapshotPath => Path.ChangeExtension(options.DatabasePath, ".pairs");

    /// <summary>
    /// Durable, independently versioned memory-mapped graph decoded once from the compact wire
    /// artifact. Unlike <see cref="SnapshotPath"/>, this survives app upgrades and replaces the
    /// duplicate SQLite <c>.db</c> file at runtime.
    /// </summary>
    internal string DurablePath => Path.ChangeExtension(options.DatabasePath, ".mkpairs");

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

    internal const ulong SnapshotMagic = 0x3144414552434B4D; // "MKCREAD1"

    /// <summary>Test hook: the latest background snapshot write.</summary>
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    /// <summary>Drops the loaded graph so the next request reloads it. Cheap; safe any time.</summary>
    public void Invalidate()
    {
        lock (_publish)
        {
            Volatile.Write(ref _graph, null);
            Interlocked.Increment(ref _generation);
            _failed.Clear();
            SnapshotFile.TryDelete(SnapshotPath);
        }

        logger.LogDebug("Co-read graph invalidated");
    }

    /// <summary>
    /// Replaces the edge database with <paramref name="stagedPath"/> and drops the loaded graph.
    /// Runs under the load lock so a swap can never race a load midway through reading the old
    /// file. The WAL sidecars belong to the file being replaced, so they go with it — leaving them
    /// would let SQLite reconstruct pages of the <em>previous</em> database over the new one.
    /// </summary>
    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _graph, null);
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
            logger.LogInformation("Swapped in a new co-read graph at {Path}", options.DatabasePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Replaces the durable binary graph with <paramref name="stagedDurablePath"/> under the load
    /// lock and removes any redundant legacy SQLite database and disposable MVID snapshot.
    /// </summary>
    public async Task SwapDurableAsync(string stagedDurablePath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _loads.DrainAsync();
            lock (_publish)
            {
                Volatile.Write(ref _graph, null);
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
            logger.LogInformation("Swapped in a new durable co-read graph at {Path}", DurablePath);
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
        if (Volatile.Read(ref _graph) is null || idle < idleFor)
        {
            return false;
        }

        Interlocked.Exchange(ref _graph, null);
        logger.LogInformation(
            "Unloaded the co-read graph after {Minutes:F0} idle minute(s); it reloads on next use",
            idle.TotalMinutes);
        return true;
    }

    /// <summary>
    /// The graph, loading it if needed. Null when there is nothing to read: no file, an empty one,
    /// or one that fails to open.
    /// </summary>
    public async Task<PairGraphIndex?> GetAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _graph) is { } cached)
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
                if (Volatile.Read(ref _graph) is { } raced)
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
                                Volatile.Write(ref _graph, loaded);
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
                        logger.LogWarning(ex, "Loading the co-read graph failed");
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
                return result?.Graph;
            }
        }
    }

    private volatile TaskCompletionSource? _published;

    private PairGraphIndex? Load(int generation, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        if (SnapshotFile.PreferDurable(DurablePath, options.DatabasePath))
        {
            var durable = SnapshotFile.LoadDurable(
                DurablePath,
                "co-read graph",
                logger,
                () => SnapshotFile.Load(DurablePath, SnapshotMagic, CompactGraphWire.DurableSnapshotKey, PairGraphIndex.ReadFrom),
                () => DurableLayoutIsKnown(whole: false));
            if (durable is not null)
            {
                logger.LogInformation(
                    "Loaded durable co-read graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                    durable.Count, durable.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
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
            if (SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, PairGraphIndex.ReadFrom) is { } saved)
            {
                logger.LogInformation(
                    "Loaded co-read graph from its snapshot: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                    saved.Count, saved.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
                return saved;
            }
        }
        catch (Exception ex)
        {
            // A damaged or half-written file only costs this load its shortcut.
            logger.LogInformation(ex, "Ignoring an unreadable co-read snapshot; reloading");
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
            {
                logger.LogInformation(ex, "Could not stream the co-read snapshot; falling back to an in-memory build");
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
                        if (ReferenceEquals(Volatile.Read(ref _graph), loaded)
                            && SnapshotFile.Load(SnapshotPath, SnapshotMagic, key, PairGraphIndex.ReadFrom) is { IsMapped: true } mapped)
                        {
                            Interlocked.CompareExchange(ref _graph, mapped, loaded);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation(ex, "Could not save the co-read snapshot");
                }
            });
        }

        return loaded;
    }

    private (bool Handled, PairGraphIndex? Graph) LoadStreamedSnapshot(
        DateTime started, string key, int generation, CancellationToken ct)
    {
        try
        {
            using var conn = new SqliteConnection(
                $"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            var fileLength = new FileInfo(options.DatabasePath).Length;
            var (generatedAt, expectedPairs, expectedSeries) = ReadMeta(conn);
            var seriesCap = NativeLongIntMap.ClampInitialHint(expectedSeries, 4096, 1 << 21, fileLength);
            var pairCap = NativeLongIntMap.ClampInitialHint(expectedPairs, 16_384, 1 << 23, fileLength);
            using var nodeMap = new NativeLongIntMap(seriesCap);
            using var ids = new NativeList<long>(seriesCap);
            using var degrees = new NativeList<int>(seriesCap);
            using var provA = new NativeList<int>(pairCap);
            using var provB = new NativeList<int>(pairCap);
            using var edgeW = new NativeList<Half>(pairCap);

            using (var query = RawSql.Prepare(conn.Handle, "SELECT a_id, b_id, strength FROM pair"))
            {
                var stmt = query.Handle;
                var hasLastA = false;
                long lastA = 0;
                var lastProvA = 0;
                var tick = 0;
                while (query.Step())
                {
                    if ((++tick & 4095) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var a = raw.sqlite3_column_int64(stmt, 0);
                    var b = raw.sqlite3_column_int64(stmt, 1);
                    if (a == b || raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL)
                    {
                        continue;
                    }

                    var strength = (float)raw.sqlite3_column_double(stmt, 2);
                    if (strength <= 0 || !float.IsFinite(strength))
                    {
                        continue;
                    }

                    int idxA;
                    if (hasLastA && a == lastA)
                    {
                        idxA = lastProvA;
                    }
                    else
                    {
                        idxA = nodeMap.GetOrAddDense(a, out var addedA);
                        if (addedA)
                        {
                            ids.Add(a);
                            degrees.Add(0);
                        }

                        lastA = a;
                        lastProvA = idxA;
                        hasLastA = true;
                    }

                    var idxB = nodeMap.GetOrAddDense(b, out var addedB);
                    if (addedB)
                    {
                        ids.Add(b);
                        degrees.Add(0);
                    }

                    degrees.RefAt(idxA)++;
                    degrees.RefAt(idxB)++;
                    provA.Add(idxA);
                    provB.Add(idxB);
                    edgeW.Add((Half)Math.Min(strength, (float)Half.MaxValue));
                }
            }

            nodeMap.Dispose();
            if (provA.Count == 0)
            {
                return (true, null);
            }

            using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
            if (!PairGraphBuilder.WriteSnapshotStreamedFromDense(
                    temp.Writer, ids.AsSpan(), degrees.AsSpan(), provA.AsSpan(), provB.AsSpan(), edgeW.AsSpan(), generatedAt))
            {
                return (true, null);
            }

            var loaded = SnapshotFile.PublishAndLoad(
                temp, SnapshotPath, _publish, () => generation == _generation,
                path => SnapshotFile.Load(path, SnapshotMagic, key, PairGraphIndex.ReadFrom),
                logger, "co-read");
            if (loaded is null)
            {
                return (false, null);
            }

            logger.LogInformation(
                "Loaded co-read graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                loaded.Count, loaded.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not read the co-read graph at {Path}", options.DatabasePath);
            return (true, null);
        }
        finally
        {
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    private PairGraphIndex? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = new SqliteConnection(
                $"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            // No floor on how small a graph may be, for the same reason RecoGraphCache has none:
            // judging an artifact too small to be real is the installer's job, since it is the only
            // thing that knows a download was meant to be complete.
            var graph = PairGraphBuilder.Build(() => ReadPairs(conn, ct), ReadGeneratedAt(conn));
            if (graph.Count == 0)
            {
                return null;
            }

            logger.LogInformation(
                "Loaded co-read graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                graph.Count, graph.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return graph;
        }
        catch (SqliteException ex)
        {
            // A corrupt or half-written artifact must not take recommendations down with it: the
            // whole channel is an optional bonus on top of a working content-based recommender.
            logger.LogWarning(ex, "Could not read the co-read graph at {Path}", options.DatabasePath);
            return null;
        }
        finally
        {
            // Every pair was read; the snapshot serves reloads until the artifact is replaced.
            PageCache.DropAfterScan(options.DatabasePath);
        }
    }

    /// <summary>
    /// Reads the pair table. Simpler than <see cref="RecoGraphCache"/>'s equivalent because there
    /// is one provider and one already-comparable unit: the build has divided every co-occurrence
    /// by both endpoints' popularity, so a strength means the same thing across the whole file and
    /// needs no rescaling. <c>support</c> is deliberately not carried — it is a build-time filter
    /// (<c>minSupport</c>) already applied to every row that reached the artifact, and a second
    /// array would double the index for a floor nothing has measured a use for.
    /// </summary>
    private static IEnumerable<(long A, long B, float Weight)> ReadPairs(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT a_id, b_id, strength FROM pair";
        cmd.CommandTimeout = 120;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();

            var a = reader.GetInt64(0);
            var b = reader.GetInt64(1);
            if (a == b)
            {
                continue; // a series cannot corroborate itself
            }

            var strength = reader.IsDBNull(2) ? 0 : reader.GetFloat(2);
            if (strength <= 0 || !float.IsFinite(strength))
            {
                continue;
            }

            yield return (a, b, strength);
        }
    }

    private static (DateTime? GeneratedAt, int PairCount, int SeriesCount) ReadMeta(SqliteConnection conn)
    {
        DateTime? generatedAt = null;
        var pairCount = 0;
        var seriesCount = 0;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('generatedAt', 'pairCount', 'seriesCount')";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var k = reader.GetString(0);
                var v = reader.GetString(1);
                if (k == "generatedAt"
                    && DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    generatedAt = parsed;
                }
                else if (k == "pairCount"
                         && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pairs)
                         && pairs > 0)
                {
                    pairCount = pairs;
                }
                else if (k == "seriesCount"
                         && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var series)
                         && series > 0)
                {
                    seriesCount = series;
                }
            }
        }
        catch (SqliteException)
        {
        }

        return (generatedAt, pairCount, seriesCount);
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
