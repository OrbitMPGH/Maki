using Maki.Core.Io;
using Maki.Core;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLitePCL;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Owns the process-wide <see cref="VectorIndex"/>: builds it on first use from the vector DB
/// joined to the dump, then hands the same instance to every search. Vectors are stored int8
/// already, so the build copies payloads verbatim and only reads the dump columns the filters need. The build is a full scan of
/// both DBs (seconds), so it happens once. It is dropped when the embedding index is rebuilt (call
/// <see cref="Invalidate"/> after an indexing pass) and when the dump file changes, which the next
/// read notices by itself.
///
/// The index is immutable once built, so readers need no lock; only the build is serialized.
/// </summary>
public sealed class VectorIndexCache(
    EmbeddingOptions options,
    MangaBakaDumpOptions dumpOptions,
    ILogger<VectorIndexCache> logger,
    TasteVectorOptions? tasteOptions = null,
    FeelVectorOptions? feelOptions = null)
{
    /// <summary>
    /// Candidate predicate — must stay in sync with <see cref="SeriesEmbeddingIndexer"/>'s, since
    /// those are the rows that actually have vectors. No content-rating floor here either: rows of
    /// every rating load into the index, and <see cref="VectorIndex.Matches"/> is what bounds a
    /// given search to whatever ceiling the caller resolved into its <see cref="FilterPlan"/>.
    /// </summary>
    private const string CandidateWhere =
        "d.state = 'active' AND d.rating IS NOT NULL AND d.type != 'novel'";

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// The index with the dump's write time and length at build time. The index snapshots rating,
    /// popularity, genres and content rating from the dump, so a nightly swap has to rebuild it,
    /// the same way <see cref="Catalogue.CatalogueIndexCache"/> is stamped.
    /// </summary>
    private sealed record Loaded(VectorIndex Index, long DumpTicks, long DumpLength, long Generation);

    private volatile Loaded? _loaded;

    /// <summary>
    /// A build that found nothing usable, with what it read. Without it every search and every
    /// recommendation request after a model change re-runs a full scan that is still empty: the
    /// stored vectors all have the old width until the prebuilt index or a local pass replaces them.
    /// </summary>
    private sealed record EmptyBuild(long DumpTicks, long DumpLength, long Generation, string Vectors);

    private volatile EmptyBuild? _empty;
    private readonly IdleStamp _idle = new();

    // Bumped by every invalidation, so a build that was already reading when one landed cannot
    // publish what it read.
    private readonly object _publish = new();
    private long _generation;

    /// <summary>Test hook: the latest background snapshot write.</summary>
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    /// <summary>Test hook: runs after a build finishes reading and before it is published.</summary>
    internal Action? AfterBuildForTest { get; set; }

    /// <summary>Test hook: runs while a build holds a layer file ("behavioural" or "feel") open.</summary>
    internal Action<string>? DuringLayerReadForTest { get; set; }
    private readonly SharedBuild<Loaded> _builds = new();
    private int _warming;
    private volatile bool _scanning;

    /// <summary>Whether the search vectors are in memory, for the memory diagnostics.</summary>
    public bool IsLoaded => _loaded is not null;

    /// <summary>
    /// Identifies the loaded index: it changes when the dump it was built from is replaced or the
    /// index is invalidated. Null while nothing is loaded.
    /// </summary>
    public string? Stamp => _loaded is { } loaded ? $"{loaded.DumpTicks}:{loaded.DumpLength}:{loaded.Generation}" : null;

    /// <summary>
    /// Whether a snapshot is on disk, so a reload is likely to take a fraction of a second rather
    /// than a full build. Only likely: one written by another build or for another dump is rebuilt.
    /// </summary>
    public bool HasSnapshot => File.Exists(SnapshotPath);

    /// <summary>
    /// True while a build is reading every vector because no snapshot matched: seconds, where a
    /// reload from the snapshot is a fraction of one.
    /// </summary>
    public bool IsBuildingFromScratch => _scanning;

    /// <summary>Whether an index is loaded and was built from the dump on disk now.</summary>
    public bool IsCurrent => _loaded is { } loaded && MatchesDump(loaded);

    /// <summary>
    /// The loaded index when it is current, without building one or counting as a read. For a
    /// caller that only needs to know which index is live.
    /// </summary>
    public VectorIndex? TryGetLoaded() => _loaded is { } loaded && MatchesDump(loaded) ? loaded.Index : null;

    /// <summary>
    /// Starts building the index on the thread pool unless it is current or a build is already
    /// running. For a request that would rather answer without the index this time than wait
    /// seconds for it.
    /// </summary>
    public void WarmInBackground()
    {
        if (IsCurrent || _builds.IsRunning || KnownEmpty() || Interlocked.CompareExchange(ref _warming, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await GetAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Background build of the search vectors failed");
            }
            finally
            {
                Volatile.Write(ref _warming, 0);
            }
        });
    }

    private bool KnownEmpty() =>
        _empty is { } empty && DumpInfo() is { } info
        && info.LastWriteTimeUtc.Ticks == empty.DumpTicks && info.Length == empty.DumpLength
        && empty.Generation == Interlocked.Read(ref _generation) && empty.Vectors == VectorFileStamp();

    /// <summary>
    /// The vector database's content version, the same one the snapshot key carries. File times
    /// cannot stand in: a checkpoint or a reader moves them without changing anything stored.
    /// </summary>
    private string VectorFileStamp()
    {
        try
        {
            SqliteKeeper.For(options.VectorDbPath).Attach();
            using var conn = new SqliteConnection($"Data Source={options.VectorDbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            return ContentStamp(conn);
        }
        catch (SqliteException)
        {
            return "-";
        }
    }

    private bool MatchesDump(Loaded loaded) =>
        DumpInfo() is { } info && info.LastWriteTimeUtc.Ticks == loaded.DumpTicks && info.Length == loaded.DumpLength;

    private FileInfo? DumpInfo()
    {
        if (!File.Exists(dumpOptions.DatabasePath))
        {
            return null;
        }

        var info = new FileInfo(dumpOptions.DatabasePath);
        return info.Exists ? info : null;
    }

    /// <summary>How long since anything read them. Meaningless while unloaded.</summary>
    public TimeSpan IdleFor => _idle.Idle;

    /// <summary>Whether anything read them within <paramref name="window"/>, loaded now or not.</summary>
    public bool UsedWithin(TimeSpan window) => _idle.UsedWithin(window);

    /// <summary>
    /// Drops the built index when nothing has read it for <paramref name="idleFor"/>, and reports
    /// whether it did.
    ///
    /// <para>
    /// This used to be excluded from the idle unload on the grounds that every recommendation and
    /// every search needs it, so it is the likeliest artifact to be wanted again straight after
    /// being dropped. Measurement on a real instance is what changed that: at 16 minutes the
    /// process held 104 MB of large-object heap and the vectors were the largest single part of it,
    /// on an instance whose owner was not searching. A NAS with 8 GB cannot carry that for a
    /// feature nobody is using.
    /// </para>
    ///
    /// <para>
    /// Its window (<c>MAKI_VECTOR_IDLE_MINUTES</c>, default 1) was once longer than the graphs',
    /// when a reload meant reading every vector BLOB for eight seconds. A reload from the snapshot
    /// takes about 0.1 s. No lock, for the same reason as the other caches: the index is immutable
    /// and a reader holds its own reference.
    /// </para>
    /// </summary>
    /// <summary>Drops a loaded index that no longer matches the dump on disk, without touching a current one.</summary>
    public bool ReleaseIfStale()
    {
        var loaded = _loaded;
        return loaded is not null && !MatchesDump(loaded)
            && ReferenceEquals(Interlocked.CompareExchange(ref _loaded, null, loaded), loaded);
    }

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var idle = _idle.Idle;
        if (_loaded is null || idle < idleFor)
        {
            return false;
        }

        _loaded = null;
        SohPools.Reset();
        logger.LogInformation(
            "Unloaded the search vectors after {Minutes:F0} idle minute(s); they rebuild on next use",
            idle.TotalMinutes);
        return true;
    }

    /// <summary>
    /// Where the built index is kept between unloads (<see cref="VectorIndexSnapshot"/>), beside
    /// the vector database it is built from.
    /// </summary>
    internal string SnapshotPath =>
        Path.Combine(Path.GetDirectoryName(options.VectorDbPath) ?? ".", Path.GetFileNameWithoutExtension(options.VectorDbPath) + ".vecindex");

    private void DeleteSnapshot()
    {
        try
        {
            File.Delete(SnapshotPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete the search vector snapshot");
        }
    }

    /// <summary>
    /// Serves <paramref name="index"/> in place of the loaded one, for an eval tool grading a
    /// modified copy (<see cref="VectorIndex.Requantized"/>) through the services that read this cache.
    /// </summary>
    internal void ReplaceLoadedForEval(VectorIndex index)
    {
        lock (_publish)
        {
            if (_loaded is { } loaded)
            {
                _loaded = loaded with { Index = index };
            }
        }
    }

    /// <summary>Drops the cached index so the next search rebuilds it. Cheap; safe any time.</summary>
    public void Invalidate()
    {
        lock (_publish)
        {
            _generation++;
            _loaded = null;
            DeleteSnapshot();
        }

        logger.LogDebug("Search vector index invalidated");
    }

    /// <summary>
    /// Bumped by every invalidation and swap. Readable whether or not an index is loaded, so a pool
    /// cache can capture it before a scan and treat a later value as "built before an artifact
    /// changed", which <see cref="Stamp"/> (null while idle-unloaded) cannot say.
    /// </summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// Moves a staged taste or feel layer file over <paramref name="livePath"/> and drops the cached
    /// index, under the build lock and after draining any running build. A build reads the layer
    /// file through <c>LoadLayer</c>; replacing it mid-read fails on Windows (the file is open) and
    /// elsewhere hands that build a half-old layer.
    /// </summary>
    public async Task ReplaceLayerAsync(string stagedPath, string livePath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _builds.DrainAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
            SqliteConnection.ClearAllPools();
            foreach (var sidecar in new[] { livePath + "-wal", livePath + "-shm" })
            {
                File.Delete(sidecar);
            }

            File.Move(stagedPath, livePath, overwrite: true);
            lock (_publish)
            {
                _generation++;
                _loaded = null;
                DeleteSnapshot();
            }
        }
        finally
        {
            _lock.Release();
        }

        logger.LogDebug("Replaced {Path} and invalidated the search vector index", livePath);
    }

    /// <summary>
    /// Replaces the vector database with <paramref name="stagedPath"/> and drops the cached index.
    /// Waits out any running build under the build lock, so a swap can never race a build that is
    /// midway through reading the old file.
    /// <para>
    /// An existing database gets the new content copied into it with SQLite's backup API rather than
    /// a file moved over it, so the file and its <c>-shm</c> stay the ones every connection and the
    /// keeper share (see <see cref="SqliteKeeper"/>). Unlike the instant move it replaced, the copy
    /// holds the build lock and the database's write lock for its whole length, seconds on a NAS.
    /// A move is the fallback only when the copy cannot work (a page size the live file cannot take,
    /// or a corrupt live file), and then the WAL sidecars go with the old file: leaving them would
    /// let SQLite reconstruct pages of the *previous* database over the new one.
    /// </para>
    /// </summary>
    /// <returns>
    /// False when a writer held the database through the wait. Nothing changed and the staged file
    /// is left where it was; the caller tries again on its next run.
    /// </returns>
    public async Task<bool> SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _builds.DrainAsync();
            lock (_publish)
            {
                _generation++;
                _loaded = null;
                DeleteSnapshot();
            }

            SqliteConnection.ClearAllPools();
            var copy = File.Exists(options.VectorDbPath) ? CopyInto(stagedPath) : CopyResult.Unusable;
            if (copy == CopyResult.Busy)
            {
                logger.LogInformation("Did not swap in the new vector database: {Path} is being written to", options.VectorDbPath);
                return false;
            }

            if (copy == CopyResult.Unusable)
            {
                using var keeperClosed = SqliteKeeper.For(options.VectorDbPath).Suspend();
                foreach (var sidecar in new[] { options.VectorDbPath + "-wal", options.VectorDbPath + "-shm" })
                {
                    if (File.Exists(sidecar))
                    {
                        File.Delete(sidecar);
                    }
                }

                File.Move(stagedPath, options.VectorDbPath, overwrite: true);
            }

            logger.LogInformation("Swapped in a new vector database at {Path}", options.VectorDbPath);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    private enum CopyResult { Copied, Busy, Unusable }

    private CopyResult CopyInto(string stagedPath)
    {
        try
        {
            SqliteKeeper.For(options.VectorDbPath).Attach();
            using var source = new SqliteConnection($"Data Source={stagedPath};Mode=ReadOnly;Pooling=False");
            using var live = new SqliteConnection($"Data Source={options.VectorDbPath};Mode=ReadWrite;Pooling=False");
            source.Open();
            live.Open();
            using (var setup = live.CreateCommand())
            {
                setup.CommandText = "PRAGMA busy_timeout=5000; PRAGMA journal_size_limit=8388608;";
                setup.ExecuteNonQuery();
            }

            source.BackupDatabase(live);

            // The copy went through the WAL whole; give the space back.
            using var truncate = live.CreateCommand();
            truncate.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var result = truncate.ExecuteReader();
            if (result.Read() && result.GetInt32(0) != 0)
            {
                logger.LogInformation("The new vector database is in place, but a reader kept its WAL from being truncated");
            }

            return CopyResult.Copied;
        }
        catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) is 5 or 6)
        {
            return CopyResult.Busy;
        }
        catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) is 8 or 11 or 26)
        {
            logger.LogWarning("Could not copy the new vector database into {Path}, replacing the file instead: {Error}",
                options.VectorDbPath, ex.Message);
            return CopyResult.Unusable;
        }
    }

    /// <summary>
    /// The index, building it if needed. Null when there's nothing to search — no vector DB, no
    /// dump, or an index that hasn't been built yet. Embeddings being switched off does not stop it:
    /// the vectors stay on disk, and the never-show list, tag filters and franchise lookups all read
    /// the index whether or not the query model is loaded.
    /// </summary>
    public async Task<VectorIndex?> GetAsync(CancellationToken ct = default)
    {
        if (_loaded is { } cached && MatchesDump(cached))
        {
            _idle.Touch();
            return cached.Index;
        }

        while (true)
        {
            Task<Loaded?> build;
            bool started;
            await _lock.WaitAsync(ct);
            try
            {
                if (_loaded is { } raced && MatchesDump(raced))
                {
                    _idle.Touch();
                    return raced.Index;
                }

                if (!File.Exists(options.VectorDbPath) || DumpInfo() is null || KnownEmpty())
                {
                    return null;
                }

                if (_loaded is not null && !_builds.IsRunning)
                {
                    logger.LogInformation("Rebuilding the search vectors because the dump file changed");
                    _loaded = null;
                }

                build = _builds.Join(BuildAndPublish, out started);
            }
            finally
            {
                _lock.Release();
            }

            var loaded = await build.WaitAsync(ct);
            // A build this caller joined part way through may have read an older dump than the one
            // on disk now, or started before an invalidation; go round again rather than hand that out.
            if (loaded is null || started || DumpInfo() is null
                || MatchesDump(loaded) && loaded.Generation == Interlocked.Read(ref _generation))
            {
                return loaded?.Index;
            }
        }
    }

    private Loaded? BuildAndPublish()
    {
        if (DumpInfo() is not { } dump)
        {
            return null;
        }

        // Stamped before the build, so a dump swapped in while it runs reads as stale next time.
        var ticks = dump.LastWriteTimeUtc.Ticks;
        var length = dump.Length;
        long generation;
        lock (_publish)
        {
            generation = _generation;
        }

        try
        {
            var (built, fresh, key, vectors) = Build(ticks, length, generation, CancellationToken.None);
            if (built is not null)
            {
                built.DumpStamp = (ticks, length);
            }

            AfterBuildForTest?.Invoke();
            var loaded = built is null ? null : new Loaded(built, ticks, length, generation);
            var current = false;
            lock (_publish)
            {
                if (generation == _generation)
                {
                    _loaded = loaded;
                    _empty = loaded is null ? new EmptyBuild(ticks, length, generation, vectors) : null;
                    current = true;
                }
            }

            _idle.Touch();
            if (current && fresh is not null && built is not null)
            {
                SaveSnapshot(built, fresh, key, generation);
            }

            return loaded;
        }
        catch (Exception ex)
        {
            // Logged here because every caller may have stopped waiting by now.
            logger.LogWarning(ex, "Building the search vectors failed");
            throw;
        }
        finally
        {
            _scanning = false;

            // The build reads every vector BLOB in the file end to end; none of those pages is
            // wanted again until the next rebuild.
            PageCache.DropAfterScan(options.VectorDbPath);
        }
    }

    private sealed record VectorMeta(string ContentStamp, int? StoredCount, string? ModelVersion);

    private VectorMeta ReadVectorMeta(SqliteConnection conn)
    {
        string? contentVersion = null;
        string? storedCountRaw = null;
        string? modelVersion = null;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM main.meta WHERE key IN ($cv, $vc, $mv)";
            cmd.Parameters.AddWithValue("$cv", EmbeddingStore.ContentVersionKey);
            cmd.Parameters.AddWithValue("$vc", EmbeddingStore.VectorCountKey);
            cmd.Parameters.AddWithValue("$mv", "model_version");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var k = reader.GetString(0);
                var v = reader.GetString(1);
                if (k == EmbeddingStore.ContentVersionKey)
                {
                    contentVersion = v;
                }
                else if (k == EmbeddingStore.VectorCountKey)
                {
                    storedCountRaw = v;
                }
                else if (k == "model_version")
                {
                    modelVersion = v;
                }
            }
        }
        catch (SqliteException)
        {
        }

        int? storedCount = null;
        var at = storedCountRaw?.IndexOf(':') ?? -1;
        if (at >= 0 && string.Equals(storedCountRaw![(at + 1)..], contentVersion ?? string.Empty, StringComparison.Ordinal)
            && int.TryParse(storedCountRaw.AsSpan(0, at), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount))
        {
            storedCount = parsedCount;
        }

        var contentStamp = contentVersion;
        if (contentStamp is null)
        {
            var file = new FileInfo(options.VectorDbPath);
            contentStamp = $"file:{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        }

        return new VectorMeta(contentStamp, storedCount, modelVersion);
    }

    private (VectorIndex? Index, VectorIndexParts? Fresh, string Key, string Vectors) Build(
        long dumpTicks, long dumpLength, long generation, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        SqliteKeeper.For(options.VectorDbPath).Attach();
        using var conn = new SqliteConnection($"Data Source={options.VectorDbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();

        // Read content version, stored count, and model version in one query on one connection.
        var meta = ReadVectorMeta(conn);
        if (meta.StoredCount == 0)
        {
            logger.LogInformation("Search vector index empty: nothing embedded yet");
            return (null, null, string.Empty, meta.ContentStamp);
        }

        // Served anyway: refusing would turn search off for the hours a local re-embed takes, and
        // the nightly install replaces such a file. The log is what explains poor ranking until then.
        if (meta.ModelVersion is { } stored
            && !string.Equals(stored, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "The vector database holds {Stored} vectors but this install embeds queries with {Current}; "
                + "search ranks poorly until the prebuilt index is installed or the index is rebuilt",
                stored, options.ModelVersion);
        }

        var key = SnapshotKey(meta, dumpTicks, dumpLength);
        if (TryReadSnapshot(SnapshotPath, key) is { } saved)
        {
            logger.LogInformation(
                "Loaded the search vector index from its snapshot: {Rows} series × {Dim} dims in {Elapsed:F1}s",
                saved.Ids.Length, saved.Dimensions, (DateTime.UtcNow - started).TotalSeconds);
            return (Assemble(saved, conn), null, key, meta.ContentStamp);
        }

        // Only attach the 3.5 GB dump when the snapshot missed and we must scan.
        using (var attach = conn.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $dump AS dump";
            attach.Parameters.AddWithValue("$dump", dumpOptions.DatabasePath);
            attach.ExecuteNonQuery();
        }

        _scanning = true;

        // Size from the small vector table, then trim excluded rows after the scan. Joining the
        // dump just to count candidates can walk its multi-GB rows through a title index, costing
        // more than the entire build. The vector count is an upper bound on eligible candidates.
        int total;
        if (meta.StoredCount is { } storedCount)
        {
            total = storedCount;
        }
        else
        {
            using var count = conn.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM series_vectors";
            count.CommandTimeout = 600;
            total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (total == 0)
        {
            logger.LogInformation("Search vector index empty: nothing embedded yet");
            return (null, null, key, meta.ContentStamp);
        }

        // The configured model's dimensionality is authoritative, not whatever the first row
        // happens to be: after a model change the table holds both old and new vectors until the
        // re-embed finishes, and inferring the width from row one would throw away whichever
        // generation didn't come first.
        var dimensions = options.Dimensions;
        var cells = (long)total * dimensions;
        if (cells > int.MaxValue)
        {
            logger.LogWarning("Vector index too large to hold in memory ({Cells} cells)", cells);
            return (null, null, key, meta.ContentStamp);
        }

        var stride = EmbeddingMath.PackedStride(dimensions);
        if (SnapshotFile.IsMappingEnabled)
        {
            try
            {
                var streamed = BuildStreamed(conn, total, dimensions, stride, key, generation, started, ct);
                if (streamed.Handled)
                {
                    return (streamed.Index, null, key, meta.ContentStamp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                logger.LogInformation(ex, "Could not stream the search vector snapshot; falling back to an in-memory build");
            }
        }

        var (inMemIndex, inMemFresh, inMemKey) = BuildInMemory(conn, total, dimensions, stride, key, started, ct);
        return (inMemIndex, inMemFresh, inMemKey, meta.ContentStamp);
    }

    private sealed class BaseScanResult(
        NativeBuffer? nativeIds,
        long[]? managedIds,
        byte[]? managedData,
        PagedBuffer<float> scales,
        PagedBuffer<int> years,
        PagedBuffer<float> ratings,
        PagedBuffer<int> chapters,
        PagedBuffer<byte> typeIdx,
        PagedBuffer<byte> statusIdx,
        PagedBuffer<int> genreValues,
        PagedBuffer<int> genreOffsets,
        PagedBuffer<int> authorValues,
        PagedBuffer<int> authorOffsets,
        PagedBuffer<int> artistValues,
        PagedBuffer<int> artistOffsets,
        PagedBuffer<int> popularity,
        PagedBuffer<byte> tagBytes,
        PagedBuffer<int> tagOffsets,
        PagedBuffer<byte> contentRatingIdx,
        PagedBuffer<int> startDays,
        Dictionary<string, byte> typeIds,
        Dictionary<string, byte> statusIds,
        Dictionary<string, int> genreIds,
        Catalogue.PagedList<string> authorsById,
        Dictionary<string, byte> contentRatingIds,
        int rows,
        int mismatched) : IDisposable
    {
        public NativeBuffer? NativeIds { get; } = nativeIds;
        public long[]? ManagedIds { get; } = managedIds;
        public byte[]? ManagedData { get; } = managedData;
        public PagedBuffer<float> Scales { get; } = scales;
        public PagedBuffer<int> Years { get; } = years;
        public PagedBuffer<float> Ratings { get; } = ratings;
        public PagedBuffer<int> Chapters { get; } = chapters;
        public PagedBuffer<byte> TypeIdx { get; } = typeIdx;
        public PagedBuffer<byte> StatusIdx { get; } = statusIdx;
        public PagedBuffer<int> GenreValues { get; } = genreValues;
        public PagedBuffer<int> GenreOffsets { get; } = genreOffsets;
        public PagedBuffer<int> AuthorValues { get; } = authorValues;
        public PagedBuffer<int> AuthorOffsets { get; } = authorOffsets;
        public PagedBuffer<int> ArtistValues { get; } = artistValues;
        public PagedBuffer<int> ArtistOffsets { get; } = artistOffsets;
        public PagedBuffer<int> Popularity { get; } = popularity;
        public PagedBuffer<byte> TagBytes { get; } = tagBytes;
        public PagedBuffer<int> TagOffsets { get; } = tagOffsets;
        public PagedBuffer<byte> ContentRatingIdx { get; } = contentRatingIdx;
        public PagedBuffer<int> StartDays { get; } = startDays;
        public Dictionary<string, byte> TypeIds { get; } = typeIds;
        public Dictionary<string, byte> StatusIds { get; } = statusIds;
        public Dictionary<string, int> GenreIds { get; } = genreIds;
        public Catalogue.PagedList<string> AuthorsById { get; } = authorsById;
        public Dictionary<string, byte> ContentRatingIds { get; } = contentRatingIds;
        public int Rows { get; } = rows;
        public int Mismatched { get; } = mismatched;

        /// <summary>Releases everything except <see cref="NativeIds"/>, which layer projection still needs.</summary>
        public void ReleaseColumnsExceptIds()
        {
            Scales.Clear();
            Years.Clear();
            Ratings.Clear();
            Chapters.Clear();
            TypeIdx.Clear();
            StatusIdx.Clear();
            GenreValues.Clear();
            GenreOffsets.Clear();
            AuthorValues.Clear();
            AuthorOffsets.Clear();
            ArtistValues.Clear();
            ArtistOffsets.Clear();
            Popularity.Clear();
            TagBytes.Clear();
            TagOffsets.Clear();
            ContentRatingIdx.Clear();
            StartDays.Clear();
        }

        public void Dispose()
        {
            ReleaseColumnsExceptIds();
            NativeIds?.Dispose();
        }
    }

    private BaseScanResult ScanBaseColumns(
        SqliteConnection conn, int total, int dimensions, int stride, Stream? vectorStream, CancellationToken ct)
    {
        var streamed = vectorStream is not null;
        NativeBuffer? nativeIds = null;
        long[]? managedIds = null;
        byte[]? managedData = null;
        try
        {
            if (streamed)
            {
                nativeIds = NativeBuffer.Alloc((long)total * sizeof(long));
            }
            else
            {
                managedIds = new long[total];
                managedData = new byte[(long)total * stride];
            }

            var scales = new PagedBuffer<float>();
            var years = new PagedBuffer<int>();
            var ratings = new PagedBuffer<float>();
            var chapters = new PagedBuffer<int>();
            var typeIdx = new PagedBuffer<byte>();
            var statusIdx = new PagedBuffer<byte>();
            var genreValues = new PagedBuffer<int>();
            var genreOffsets = new PagedBuffer<int>();
            genreOffsets.Add(0);
            var authorValues = new PagedBuffer<int>();
            var authorOffsets = new PagedBuffer<int>();
            authorOffsets.Add(0);
            var artistValues = new PagedBuffer<int>();
            var artistOffsets = new PagedBuffer<int>();
            artistOffsets.Add(0);
            var popularity = new PagedBuffer<int>();
            var tagBytes = new PagedBuffer<byte>();
            var tagOffsets = new PagedBuffer<int>();
            tagOffsets.Add(0);
            var contentRatingIdx = new PagedBuffer<byte>();
            var startDays = new PagedBuffer<int>();

            var typeIds = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var typeLookup = typeIds.GetAlternateLookup<ReadOnlySpan<char>>();
            var statusIds = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var statusLookup = statusIds.GetAlternateLookup<ReadOnlySpan<char>>();
            var genreIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var genreLookup = genreIds.GetAlternateLookup<ReadOnlySpan<char>>();
            var contentRatingIds = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var contentRatingLookup = contentRatingIds.GetAlternateLookup<ReadOnlySpan<char>>();
            var authorIds = new Catalogue.ShardedStringMap<int>(ignoreCase: true);
            var authorsById = new Catalogue.PagedList<string>();

            var dumpTable = MangaBakaDumpService.BrowseSource(conn, "dump");
            var startDateColumn = HasDumpColumn(conn, dumpTable, "published_start_date")
                ? "d.published_start_date"
                : "NULL";

            var charScratch = new char[256];
            var plainSlicesScratch = new List<(int Start, int Length)>(8);
            var escapedNamesScratch = new List<string>(8);
            var writeBuf = streamed ? new byte[Math.Max(65_536, stride)] : null;
            var writePos = 0;
            var rows = 0;
            var mismatched = 0;

            var sql = $"""
                SELECT v.id, v.scale, v.vec, d.year, d.rating, d.total_chapters, d.type, d.status,
                       d.genres, t.tags, d.authors, d.popularity_global_current, d.content_rating,
                       d.artists, {startDateColumn}
                FROM series_vectors v
                CROSS JOIN dump.{dumpTable} d ON d.id = v.id
                LEFT JOIN series_tags t ON t.id = v.id
                WHERE {CandidateWhere}
                """;
            // CROSS JOIN keeps vectors outermost: visit only embedded dump rows by primary key,
            // rather than letting SQLite scan the whole catalogue through an unrelated index.
            raw.sqlite3_busy_timeout(conn.Handle, 600_000);
            var rc = raw.sqlite3_prepare_v2(conn.Handle, sql, out var stmt);
            if (rc != raw.SQLITE_OK)
            {
                SqliteException.ThrowExceptionForRC(rc, conn.Handle);
            }

            using (stmt)
            {
                var idSpan = streamed ? nativeIds!.AsSpan<long>(total) : managedIds.AsSpan();
                var dataSpan = streamed ? Span<byte>.Empty : managedData.AsSpan();
                var tick = 0;
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    if ((++tick & 1023) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    if (rows >= total || raw.sqlite3_column_type(stmt, 1) == raw.SQLITE_NULL
                        || raw.sqlite3_column_type(stmt, 2) != raw.SQLITE_BLOB)
                    {
                        continue;
                    }

                    var blob = raw.sqlite3_column_blob(stmt, 2);
                    if (blob.Length != dimensions)
                    {
                        mismatched++; // a row from an older model version; the next pass re-embeds it
                        continue;
                    }

                    idSpan[rows] = raw.sqlite3_column_int64(stmt, 0);
                    float step;
                    if (streamed)
                    {
                        if (writePos + stride > writeBuf!.Length)
                        {
                            vectorStream!.Write(writeBuf, 0, writePos);
                            writePos = 0;
                        }

                        step = EmbeddingMath.PackQuantized(
                            MemoryMarshal.Cast<byte, sbyte>(blob), writeBuf.AsSpan(writePos, stride));
                        writePos += stride;
                    }
                    else
                    {
                        step = EmbeddingMath.PackQuantized(
                            MemoryMarshal.Cast<byte, sbyte>(blob), dataSpan.Slice(rows * stride, stride));
                    }

                    scales.Add((float)raw.sqlite3_column_double(stmt, 1) * step);
                    years.Add(raw.sqlite3_column_type(stmt, 3) == raw.SQLITE_NULL ? VectorIndex.Unknown : raw.sqlite3_column_int(stmt, 3));
                    ratings.Add((float)raw.sqlite3_column_double(stmt, 4));
                    chapters.Add(ParseCountUtf8(ColumnUtf8(stmt, 5)) ?? VectorIndex.Unknown);
                    typeIdx.Add(InternUtf8(typeIds, typeLookup, ColumnUtf8(stmt, 6), ref charScratch));
                    statusIdx.Add(InternUtf8(statusIds, statusLookup, ColumnUtf8(stmt, 7), ref charScratch));
                    ParseNamesUtf8(ColumnUtf8(stmt, 8), genreIds, genreLookup, genreValues, ref charScratch, plainSlicesScratch, escapedNamesScratch);
                    genreOffsets.Add(genreValues.Count);
                    if (raw.sqlite3_column_type(stmt, 9) == raw.SQLITE_BLOB)
                    {
                        var tags = raw.sqlite3_column_blob(stmt, 9);
                        if (!tags.IsEmpty)
                        {
                            tagBytes.AddRange(tags);
                        }
                    }

                    tagOffsets.Add(tagBytes.Count);
                    ParseAuthorNamesUtf8(ColumnUtf8(stmt, 10), authorIds, authorsById, authorValues, ref charScratch, plainSlicesScratch, escapedNamesScratch);
                    authorOffsets.Add(authorValues.Count);
                    ParseAuthorNamesUtf8(ColumnUtf8(stmt, 13), authorIds, authorsById, artistValues, ref charScratch, plainSlicesScratch, escapedNamesScratch);
                    artistOffsets.Add(artistValues.Count);
                    popularity.Add(raw.sqlite3_column_type(stmt, 11) == raw.SQLITE_NULL ? VectorIndex.Unknown : raw.sqlite3_column_int(stmt, 11));
                    contentRatingIdx.Add(InternUtf8(contentRatingIds, contentRatingLookup, ColumnUtf8(stmt, 12), ref charScratch));
                    startDays.Add(ParseStartDayUtf8(ColumnUtf8(stmt, 14)) ?? VectorIndex.Unknown);
                    rows++;
                }

                if (rc != raw.SQLITE_DONE)
                {
                    SqliteException.ThrowExceptionForRC(rc, conn.Handle);
                }

                if (streamed && writePos > 0)
                {
                    vectorStream!.Write(writeBuf!, 0, writePos);
                }
            }

            if (!streamed && rows < total)
            {
                Array.Resize(ref managedIds, rows);
                Array.Resize(ref managedData, rows * stride);
            }

            authorIds.Clear();

            return new BaseScanResult(
                nativeIds, managedIds, managedData,
                scales, years, ratings, chapters, typeIdx, statusIdx,
                genreValues, genreOffsets, authorValues, authorOffsets, artistValues, artistOffsets,
                popularity, tagBytes, tagOffsets, contentRatingIdx, startDays,
                typeIds, statusIds, genreIds, authorsById, contentRatingIds, rows, mismatched);
        }
        catch
        {
            nativeIds?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Streams a cold build directly to the snapshot file section by section, streaming packed 4-bit
    /// vectors straight to disk during the base scan and freeing each layer's buffers before reading
    /// the next, then maps the finished file.
    /// </summary>
    private (bool Handled, VectorIndex? Index) BuildStreamed(
        SqliteConnection conn, int total, int dimensions, int stride, string key, long generation,
        DateTime started, CancellationToken ct)
    {
        using var temp = SnapshotFile.BeginSave(SnapshotPath, VectorIndexSnapshot.SnapshotMagic, key);
        var writer = temp.Writer;
        var stream = writer.BaseStream;

        // Reserve space for the row count, ids array, and data header so packed 4-bit vectors stream
        // straight to disk during the SQLite scan instead of holding a 16-48 MiB nativeData buffer.
        var rowsPos = stream.Position;
        writer.Write(total);
        writer.Write(dimensions);
        var idsHeaderPos = stream.Position;
        SnapshotFile.WriteArrayHeader(writer, total);
        var idsPayloadPos = stream.Position;
        var dataHeaderPos = idsPayloadPos + ((long)total * sizeof(long));
        stream.Position = dataHeaderPos;
        SnapshotFile.WriteArrayHeader(writer, checked(total * stride));
        var dataPayloadPos = stream.Position;

        using var scanned = ScanBaseColumns(conn, total, dimensions, stride, stream, ct);
        // Drop scanned embeddings.db pages before reading the layer databases and writing the snapshot.
        PageCache.DropAfterScan(options.VectorDbPath);
        var rows = scanned.Rows;
        var mismatched = scanned.Mismatched;
        if (rows == 0)
        {
            logger.LogInformation(
                "Search vector index empty: no eligible catalogue rows with usable vectors " +
                "({Mismatched} stored vector(s) have the wrong model width)",
                mismatched);
            return (true, null);
        }

        var dataBytes = (long)rows * stride;
        if (rows == total)
        {
            var afterDataPos = stream.Position;
            stream.Position = idsPayloadPos;
            stream.Write(MemoryMarshal.AsBytes(scanned.NativeIds!.AsSpan<long>(rows)));
            stream.Position = afterDataPos;
        }
        else
        {
            // Fewer eligible rows than the pre-scan count: rewrite headers and compact the streamed
            // vector payload left in place (newDataPayloadPos <= dataPayloadPos is guaranteed).
            stream.Position = rowsPos;
            writer.Write(rows);
            writer.Flush();

            stream.Position = idsHeaderPos;
            SnapshotFile.WriteArray(writer, scanned.NativeIds!.AsSpan<long>(rows));
            SnapshotFile.WriteArrayHeader(writer, checked((int)dataBytes));
            var newDataPayloadPos = stream.Position;
            if (newDataPayloadPos < dataPayloadPos)
            {
                ShiftStreamLeft(stream, dataPayloadPos, newDataPayloadPos, dataBytes);
            }
            else
            {
                stream.Position = newDataPayloadPos + dataBytes;
            }

            stream.SetLength(stream.Position);
        }

        scanned.Scales.WriteTo(writer);
        scanned.Years.WriteTo(writer);
        scanned.Ratings.WriteTo(writer);
        scanned.Chapters.WriteTo(writer);
        scanned.TypeIdx.WriteTo(writer);
        scanned.StatusIdx.WriteTo(writer);
        scanned.GenreValues.WriteTo(writer);
        scanned.GenreOffsets.WriteTo(writer);
        scanned.AuthorValues.WriteTo(writer);
        scanned.AuthorOffsets.WriteTo(writer);
        scanned.ArtistValues.WriteTo(writer);
        scanned.ArtistOffsets.WriteTo(writer);
        scanned.Popularity.WriteTo(writer);
        scanned.TagBytes.WriteTo(writer);
        scanned.TagOffsets.WriteTo(writer);
        scanned.ContentRatingIdx.WriteTo(writer);
        scanned.StartDays.WriteTo(writer);

        VectorIndexSnapshot.Vocabulary(writer, scanned.TypeIds, (w, v) => w.Write(v));
        VectorIndexSnapshot.Vocabulary(writer, scanned.StatusIds, (w, v) => w.Write(v));
        VectorIndexSnapshot.Vocabulary(writer, scanned.GenreIds, (w, v) => w.Write(v));
        NameMap.WriteFromStrings(writer, scanned.AuthorsById);

        VectorIndexSnapshot.Vocabulary(writer, scanned.ContentRatingIds, (w, v) => w.Write(v));

        // Base columns are on disk now; release them before reading taste and feel layers.
        scanned.ReleaseColumnsExceptIds();
        scanned.TypeIds.Clear();
        scanned.StatusIds.Clear();
        scanned.GenreIds.Clear();
        scanned.ContentRatingIds.Clear();
        scanned.AuthorsById.Clear();

        var idSpan = scanned.NativeIds!.AsSpan<long>(rows);
        StreamLayerToSnapshot(writer, idSpan, tasteOptions?.DatabasePath, "behavioural");
        StreamLayerToSnapshot(writer, idSpan, FeelDatabasePath(), FeelLabel);
        StreamFranchisesToSnapshot(writer, conn, idSpan);
        scanned.NativeIds!.Dispose();

        var tagVocabulary = ReadTagVocabulary(conn);
        if (tagVocabulary.Tags.Count > 0 || tagVocabulary.Subtrees.Count > 0)
        {
            VectorIndexSnapshot.WriteTagVocab(writer, tagVocabulary.Tags, tagVocabulary.Subtrees);
        }

        temp.Finish();

        VectorIndexParts? loaded = null;
        bool readFromTemp;
        lock (_publish)
        {
            var outdated = generation != _generation;
            if (outdated)
            {
                readFromTemp = true;
            }
            else
            {
                try
                {
                    temp.Commit(SnapshotPath);
                    // Open under _publish so a concurrent Invalidate() cannot delete the file first.
                    loaded = TryReadSnapshot(SnapshotPath, key);
                    readFromTemp = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogInformation(ex, "Could not commit the search vector snapshot; reading the completed temp copy");
                    readFromTemp = true;
                }
            }
        }

        if (readFromTemp)
        {
            temp.Detach();
            try
            {
                loaded = TryReadSnapshot(temp.TempPath, key);
            }
            finally
            {
                SnapshotFile.TryDelete(temp.TempPath);
            }
        }

        if (loaded is null)
        {
            return (false, null);
        }

        logger.LogInformation(
            "Built the search vector index: {Rows} series × {Dim} dims ({Mb:F0} MB) in {Elapsed:F1}s" +
            "{Stale}",
            rows, dimensions, rows * (double)stride / (1024 * 1024), (DateTime.UtcNow - started).TotalSeconds,
            mismatched > 0 ? $"; skipped {mismatched} vector(s) from an older model" : string.Empty);

        return (true, Assemble(loaded, conn));
    }

    private (VectorIndex? Index, VectorIndexParts? Fresh, string Key) BuildInMemory(
        SqliteConnection conn, int total, int dimensions, int stride, string key, DateTime started, CancellationToken ct)
    {
        using var scanned = ScanBaseColumns(conn, total, dimensions, stride, vectorStream: null, ct);
        PageCache.DropAfterScan(options.VectorDbPath);
        var rows = scanned.Rows;
        var mismatched = scanned.Mismatched;
        if (rows == 0)
        {
            logger.LogInformation(
                "Search vector index empty: no eligible catalogue rows with usable vectors " +
                "({Mismatched} stored vector(s) have the wrong model width)",
                mismatched);
            return (null, null, key);
        }

        var ids = scanned.ManagedIds!;
        var data = scanned.ManagedData!;
        var scales = scanned.Scales.ToArray();
        var years = scanned.Years.ToArray();
        var ratings = scanned.Ratings.ToArray();
        var chapters = scanned.Chapters.ToArray();
        var typeIdx = scanned.TypeIdx.ToArray();
        var statusIdx = scanned.StatusIdx.ToArray();
        var genres = JaggedInts.FromParts(scanned.GenreValues.ToArray(), scanned.GenreOffsets.ToArray());
        var authors = JaggedInts.FromParts(scanned.AuthorValues.ToArray(), scanned.AuthorOffsets.ToArray());
        var artists = JaggedInts.FromParts(scanned.ArtistValues.ToArray(), scanned.ArtistOffsets.ToArray());
        var popularity = scanned.Popularity.ToArray();
        var tags = new PackedTags(scanned.TagBytes.ToArray(), scanned.TagOffsets.ToArray());
        var contentRatingIdx = scanned.ContentRatingIdx.ToArray();
        var startDays = scanned.StartDays.ToArray();
        scanned.Dispose();

        logger.LogInformation(
            "Built the search vector index: {Rows} series × {Dim} dims ({Mb:F0} MB) in {Elapsed:F1}s" +
            "{Stale}",
            rows, dimensions, rows * (double)stride / (1024 * 1024), (DateTime.UtcNow - started).TotalSeconds,
            mismatched > 0 ? $"; skipped {mismatched} vector(s) from an older model" : string.Empty);

        var tagVocabulary = ReadTagVocabulary(conn);
        var parts = new VectorIndexParts(
            ids,
            data,
            scales,
            dimensions,
            new VectorIndexColumns(
                years, ratings, chapters, typeIdx, statusIdx,
                genres, authors, artists, popularity, tags, contentRatingIdx, [], startDays),
            scanned.TypeIds, scanned.StatusIds, scanned.GenreIds, new NameMap(scanned.AuthorsById), scanned.ContentRatingIds,
            LoadLayer(ids, tasteOptions?.DatabasePath, "behavioural"),
            LoadLayer(ids, FeelDatabasePath(), FeelLabel),
            tagVocabulary.Tags,
            tagVocabulary.Subtrees);
        return (Assemble(parts, conn), parts, key);
    }

    private const string FeelLabel = "feel";

    /// <summary>Below this share of index rows with a feel vector, the build says so as a warning.</summary>
    private const double FeelCoverageWarning = 0.98;

    private string? FeelDatabasePath()
    {
        if (!string.IsNullOrWhiteSpace(feelOptions?.DatabasePath))
        {
            return feelOptions.DatabasePath;
        }

        var dir = Path.GetDirectoryName(options.VectorDbPath);
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, "feel-vectors.db");
    }

    /// <summary>
    /// The index over <paramref name="parts"/>, with the pieces that are read live whichever way
    /// the parts arrived: the tag vocabulary (a few thousand rows) and the franchise components
    /// (deferred to first use). The behavioural layer travels in the parts, so it is mapped from the
    /// snapshot too; the snapshot key carries the taste file's stamp for that reason.
    /// </summary>
    private VectorIndex Assemble(VectorIndexParts parts, SqliteConnection conn)
    {
        var tagVocabulary = parts.TagVocab is not null && parts.TagSubtrees is not null
            ? (Tags: parts.TagVocab, Subtrees: parts.TagSubtrees)
            : ReadTagVocabulary(conn);
        var ids = parts.Ids;
        var hasPreloadedFranchises = parts.Columns.Franchise.Length == ids.Length;
        return new VectorIndex(
            ids,
            parts.Data,
            parts.Scales,
            parts.Dimensions,
            parts.Columns,
            new VectorIndexVocabularies(
                parts.Types, parts.Statuses, parts.Genres, parts.Authors, tagVocabulary.Tags,
                parts.ContentRatings, tagVocabulary.Subtrees),
            parts.Taste,
            franchiseLoader: hasPreloadedFranchises ? null : () => LoadFranchises(ids),
            feel: parts.Feel);
    }

    /// <summary>
    /// What a snapshot has to have been written under to stand in for a build: this assembly, the
    /// dump file, the vector database's content (<see cref="EmbeddingStore.ContentVersionKey"/>,
    /// or the file itself when nothing has written one yet, which is a downloaded artifact nothing
    /// has modified), and the model.
    /// </summary>
    private string SnapshotKey(VectorMeta meta, long dumpTicks, long dumpLength)
    {
        var tastePath = tasteOptions?.DatabasePath;
        var taste = !string.IsNullOrWhiteSpace(tastePath) && new FileInfo(tastePath) is { Exists: true } tasteFile
            ? $"taste:{tasteFile.LastWriteTimeUtc.Ticks}:{tasteFile.Length}"
            : "taste:none";
        var feelPath = FeelDatabasePath();
        var feel = !string.IsNullOrWhiteSpace(feelPath) && new FileInfo(feelPath) is { Exists: true } feelFile
            ? $"feel:{feelFile.LastWriteTimeUtc.Ticks}:{feelFile.Length}"
            : "feel:none";

        return string.Join('|',
            SnapshotFile.BuildIdentity, $"{dumpTicks}:{dumpLength}", meta.ContentStamp, meta.ModelVersion ?? "-",
            options.ModelVersion, options.Dimensions.ToString(CultureInfo.InvariantCulture), taste, feel);
    }

    private string ContentStamp(SqliteConnection conn)
    {
        string? content = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM main.meta WHERE key = $key";
            cmd.Parameters.AddWithValue("$key", EmbeddingStore.ContentVersionKey);
            try
            {
                content = cmd.ExecuteScalar() as string;
            }
            catch (SqliteException)
            {
            }
        }

        if (content is null)
        {
            var file = new FileInfo(options.VectorDbPath);
            content = $"file:{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        }

        return content;
    }

    private VectorIndexParts? TryReadSnapshot(string path, string key)
    {
        try
        {
            return VectorIndexSnapshot.TryRead(path, key);
        }
        catch (Exception ex)
        {
            // A damaged or half-written file only costs this load its shortcut.
            logger.LogInformation(ex, "Ignoring an unreadable search vector snapshot; rebuilding");
            return null;
        }
    }

    /// <summary>
    /// Writes the snapshot off the request path, then swaps the published index for one reading the
    /// snapshot in place, so the built copy on the heap can be collected. A build that an
    /// invalidation outdated while it was being written deletes its own file, so the next load
    /// cannot read what the invalidation meant to throw away.
    /// </summary>
    private void SaveSnapshot(VectorIndex built, VectorIndexParts parts, string key, long generation)
    {
        SnapshotSavedForTest = Task.Run(() =>
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var temp = SnapshotFile.BeginSave(SnapshotPath, VectorIndexSnapshot.SnapshotMagic, key);
                VectorIndexSnapshot.WriteBody(temp.Writer, parts);
                temp.Finish();
                VectorIndexParts? mapped = null;
                lock (_publish)
                {
                    if (generation != _generation || _loaded is not { } current
                        || !ReferenceEquals(current.Index, built))
                    {
                        return;
                    }

                    temp.Commit(SnapshotPath);
                    // A heap reread (mapping off or unavailable) would only be a second copy.
                    if (SnapshotFile.IsMappingEnabled
                        && TryReadSnapshot(SnapshotPath, key) is { Ids.IsMapped: true } m)
                    {
                        mapped = m;
                        _loaded = current with { Index = Rehome(current.Index, mapped) };
                    }
                }

                logger.LogDebug("Saved the search vector snapshot in {Elapsed:F1}s", clock.Elapsed.TotalSeconds);
            }
            catch (Exception ex)
            {
                // Only costs the next reload its shortcut.
                logger.LogInformation(ex, "Could not save the search vector snapshot");
            }
        });
    }

    /// <summary>
    /// <paramref name="built"/> over the mapped copy of its own parts, keeping everything that was
    /// read live: vocabularies, the behavioural layer, and the franchise components, loaded or not.
    /// </summary>
    private VectorIndex Rehome(VectorIndex built, VectorIndexParts mapped)
    {
        return new VectorIndex(
            mapped.Ids, mapped.Data, mapped.Scales, mapped.Dimensions, mapped.Columns,
            built.Vocabularies with { Authors = mapped.Authors },
            mapped.Taste ?? built.Taste, franchiseLoader: built.SharedFranchises, feel: mapped.Feel ?? built.Feel)
        {
            DumpStamp = built.DumpStamp,
        };
    }

    /// <summary>
    /// Streams prebuilt <c>maki_franchise</c> components directly into the snapshot using a native
    /// buffer when the table exists, so reloads map franchises with zero heap allocation and zero
    /// SQLite reads. Dumps without <c>maki_franchise</c> keep the lazy <see cref="LoadFranchises"/>
    /// fallback so a cold build never triggers a full <c>series</c> scan.
    /// </summary>
    private void StreamFranchisesToSnapshot(BinaryWriter writer, SqliteConnection conn, ReadOnlySpan<long> ids)
    {
        try
        {
            using var check = conn.CreateCommand();
            check.CommandText = $"SELECT 1 FROM dump.sqlite_master WHERE type = 'table' AND name = '{FranchiseGraph.TableName}'";
            if (check.ExecuteScalar() is null)
            {
                writer.Write(false);
                return;
            }

            using var buf = NativeBuffer.Alloc((long)ids.Length * sizeof(int));
            var franchise = buf.AsSpan<int>(ids.Length);
            franchise.Fill(VectorIndex.Unknown);
            var covered = FillFranchisesFromTable(conn, "dump", ids, franchise);

            writer.Write(true);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)franchise);
            logger.LogInformation(
                "Franchise graph: {Covered} of {Rows} rows in a same-work component (snapshotted)",
                covered, ids.Length);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not snapshot the franchise graph; keeping lazy load");
            writer.Write(false);
        }
    }

    private static int FillFranchisesFromTable(
        SqliteConnection conn, string schema, ReadOnlySpan<long> ids, Span<int> franchise)
    {
        Dictionary<long, int>? rowById = null;
        if (!VectorIndex.IsSorted(ids))
        {
            rowById = new Dictionary<long, int>(ids.Length);
            for (var i = 0; i < ids.Length; i++)
            {
                rowById[ids[i]] = i;
            }
        }

        raw.sqlite3_busy_timeout(conn.Handle, 300_000);
        var rc = raw.sqlite3_prepare_v2(conn.Handle, $"SELECT id, component FROM {schema}.{FranchiseGraph.TableName}", out var stmt);
        if (rc != raw.SQLITE_OK)
        {
            SqliteException.ThrowExceptionForRC(rc, conn.Handle);
        }

        using (stmt)
        {
            var covered = 0;
            var idCursor = 0;
            var lastId = long.MinValue;
            var ordered = true;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                var id = raw.sqlite3_column_int64(stmt, 0);
                int row;
                if (rowById is null)
                {
                    if (ordered && id > lastId)
                    {
                        while (idCursor < ids.Length && ids[idCursor] < id)
                        {
                            idCursor++;
                        }

                        row = idCursor < ids.Length && ids[idCursor] == id ? idCursor++ : -1;
                        lastId = id;
                    }
                    else
                    {
                        ordered = false;
                        row = ids.BinarySearch(id);
                    }

                    if (row < 0)
                    {
                        continue;
                    }
                }
                else if (!rowById.TryGetValue(id, out row))
                {
                    continue;
                }

                franchise[row] = raw.sqlite3_column_int(stmt, 1);
                covered++;
            }

            if (rc != raw.SQLITE_DONE)
            {
                SqliteException.ThrowExceptionForRC(rc, conn.Handle);
            }

            return covered;
        }
    }

    /// <summary>
    /// Same-work components, projected onto this index's rows on first FranchiseAt access. Warmup
    /// still skips this scan; it is paid by whichever request first asks for a component, which in
    /// practice is the first recommendation pool built after an index load. Only rows carrying a
    /// relation edge are read, so it is a fraction of the dump rather than another full pass, and
    /// the Lazy behind it means the request after that pays nothing. Unions still cover every id
    /// the dump mentions, including unembedded connecting volumes.
    /// </summary>
    private Column<int> LoadFranchises(Column<long> ids)
    {
        var franchise = new int[ids.Length];
        Array.Fill(franchise, VectorIndex.Unknown);

        var scannedSeries = false;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // The vector build's connection is already disposed. Open the current dump only for
            // this scan, so an unused lazy graph holds no file handle across a dump replacement.
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dumpOptions.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            conn.Open();

            // Stored when the dump was installed; stream directly into the row array without
            // materializing a 150k-entry Dictionary on the LOH.
            using var check = conn.CreateCommand();
            check.CommandText = $"SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = '{FranchiseGraph.TableName}'";
            int covered;
            if (check.ExecuteScalar() is not null)
            {
                covered = FillFranchisesFromTable(conn, "main", ids.Span, franchise);
            }
            else
            {
                scannedSeries = true;
                var componentOf = FranchiseGraph.Build(conn);
                covered = 0;
                for (var row = 0; row < ids.Length; row++)
                {
                    if (componentOf.TryGetValue(ids[row], out var component))
                    {
                        franchise[row] = component;
                        covered++;
                    }
                }
            }

            logger.LogInformation(
                "Franchise graph: {Covered} of {Rows} rows in a same-work component ({Elapsed:F1}s)",
                covered, ids.Length, clock.Elapsed.TotalSeconds);
        }
        catch (SqliteException ex)
        {
            // A dump too old to carry the relationship columns leaves every row franchise-less,
            // which is exactly how the recommender behaved before this existed.
            logger.LogWarning(ex, "Could not build the franchise graph; collapse is off this build");
        }
        finally
        {
            // Only the fallback series-table pass pulls a large share of the dump into the page
            // cache. Dropping the file after reading the small prebuilt maki_franchise table
            // evicts hot FTS5 and browse pages that searches need.
            if (scannedSeries)
            {
                PageCache.DropAfterScan(dumpOptions.DatabasePath);
            }
        }

        return franchise;
    }

    /// <summary>
    /// Streams a taste or feel layer straight from SQLite into the snapshot writer without
    /// materializing the full int8 vector matrix (up to ~32 MB) on the managed heap.
    /// </summary>
    private void StreamLayerToSnapshot(BinaryWriter writer, ReadOnlySpan<long> ids, string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            writer.Write(false);
            return;
        }

        var stream = writer.BaseStream;
        writer.Flush();
        var layerStart = stream.Position;

        try
        {
            using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            conn.Open();
            DuringLayerReadForTest?.Invoke(label);

            int dimensions;
            using (var meta = conn.CreateCommand())
            {
                meta.CommandText = "SELECT value FROM meta WHERE key = 'dimensions'";
                if (meta.ExecuteScalar()?.ToString() is not { Length: > 0 } value
                    || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dimensions)
                    || dimensions <= 0)
                {
                    logger.LogWarning("{Label} vectors at {Path} declare no usable dimension; ignored", label, path);
                    writer.Write(false);
                    return;
                }
            }

            Dictionary<long, int>? rowById = null;
            if (!VectorIndex.IsSorted(ids))
            {
                rowById = new Dictionary<long, int>(ids.Length);
                for (var i = 0; i < ids.Length; i++)
                {
                    rowById[ids[i]] = i;
                }
            }

            using var slotsBuffer = NativeBuffer.Alloc((long)ids.Length * sizeof(int));
            var slots = slotsBuffer.AsSpan<int>(ids.Length);
            slots.Fill(-1);
            var scales = new PagedBuffer<float>();
            var covered = 0;

            writer.Write(true);
            writer.Write(dimensions);
            SnapshotFile.WriteArrayHeader(writer, ids.Length);
            var slotsPayloadPos = stream.Position;
            stream.Position = slotsPayloadPos + ((long)ids.Length * sizeof(int));

            var dataHeaderPos = stream.Position;
            SnapshotFile.WriteArrayHeader(writer, 0);

            raw.sqlite3_busy_timeout(conn.Handle, 300_000);
            var rc = raw.sqlite3_prepare_v2(conn.Handle, "SELECT id, scale, vec FROM item_vectors", out var stmt);
            if (rc != raw.SQLITE_OK)
            {
                SqliteException.ThrowExceptionForRC(rc, conn.Handle);
            }

            using (stmt)
            {
                var writeBuf = new byte[Math.Max(65_536, dimensions)];
                var writePos = 0;
                var idCursor = 0;
                var lastId = long.MinValue;
                var ordered = true;
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    var id = raw.sqlite3_column_int64(stmt, 0);
                    int row;
                    if (rowById is null)
                    {
                        if (ordered && id > lastId)
                        {
                            while (idCursor < ids.Length && ids[idCursor] < id)
                            {
                                idCursor++;
                            }

                            row = idCursor < ids.Length && ids[idCursor] == id ? idCursor++ : -1;
                            lastId = id;
                        }
                        else
                        {
                            ordered = false;
                            row = ids.BinarySearch(id);
                        }

                        if (row < 0)
                        {
                            continue;
                        }
                    }
                    else if (!rowById.TryGetValue(id, out row))
                    {
                        continue;
                    }

                    if (raw.sqlite3_column_type(stmt, 2) != raw.SQLITE_BLOB)
                    {
                        continue;
                    }

                    var blob = raw.sqlite3_column_blob(stmt, 2);
                    if (blob.Length != dimensions)
                    {
                        continue;
                    }

                    var scale = (float)raw.sqlite3_column_double(stmt, 1);
                    if (scale == 0 || slots[row] >= 0)
                    {
                        continue;
                    }

                    if ((long)(covered + 1) * dimensions > int.MaxValue)
                    {
                        throw new InvalidOperationException($"{label} layer too large");
                    }

                    if (writePos + dimensions > writeBuf.Length)
                    {
                        stream.Write(writeBuf, 0, writePos);
                        writePos = 0;
                    }

                    blob.CopyTo(writeBuf.AsSpan(writePos, dimensions));
                    writePos += dimensions;
                    scales.Add(scale);
                    slots[row] = covered++;
                }

                if (rc != raw.SQLITE_DONE)
                {
                    SqliteException.ThrowExceptionForRC(rc, conn.Handle);
                }

                if (writePos > 0)
                {
                    stream.Write(writeBuf, 0, writePos);
                }
            }

            var share = ids.Length == 0 ? 0 : (double)covered / ids.Length;
            logger.LogInformation(
                "Loaded {Label} vectors: {Covered} of {Rows} index rows ({Percent:P1}), {Dim} dims",
                label, covered, ids.Length, share, dimensions);
            if (label == FeelLabel && covered > 0 && share < FeelCoverageWarning)
            {
                logger.LogWarning(
                    "Feel vectors cover {Percent:P1} of the index; {Missing} series rank on text vectors until feel-vectors-latest is rebuilt",
                    share, ids.Length - covered);
            }

            if (covered == 0)
            {
                stream.Position = layerStart;
                stream.SetLength(layerStart);
                writer.Write(false);
                return;
            }

            scales.WriteTo(writer);
            writer.Flush();
            var endPos = stream.Position;

            stream.Position = slotsPayloadPos;
            stream.Write(MemoryMarshal.AsBytes(slots));
            stream.Position = dataHeaderPos;
            writer.Write(covered * dimensions);
            writer.Flush();
            stream.Position = endPos;
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException and not NotSupportedException)
        {
            logger.LogWarning(ex, "Could not read {Label} vectors at {Path}; the layer stays off", label, path);
            stream.Position = layerStart;
            stream.SetLength(layerStart);
            writer.Write(false);
        }
        finally
        {
            PageCache.DropAfterScan(path);
        }
    }

    /// <summary>
    /// Projects the behavioural artifact onto this index's rows, or returns null when it is absent,
    /// which is the normal state of an install that has never downloaded one.
    ///
    /// <para>
    /// Loaded here, at index-build time, rather than kept in a cache of its own: the scan needs a
    /// vector per ROW and a dictionary lookup per candidate per query would cost more than the dot
    /// product it feeds. The price is that installing the artifact has to invalidate the index, the
    /// same way an indexing pass does.
    /// </para>
    /// </summary>
    private TasteLayer? LoadLayer(Column<long> ids, string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            conn.Open();
            DuringLayerReadForTest?.Invoke(label);

            int dimensions;
            using (var meta = conn.CreateCommand())
            {
                meta.CommandText = "SELECT value FROM meta WHERE key = 'dimensions'";
                if (meta.ExecuteScalar()?.ToString() is not { Length: > 0 } value
                    || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dimensions)
                    || dimensions <= 0)
                {
                    logger.LogWarning("{Label} vectors at {Path} declare no usable dimension; ignored", label, path);
                    return null;
                }
            }

            // The build reads ids in key order, so a binary search finds a row without a map of them.
            Dictionary<long, int>? rowById = null;
            if (!VectorIndex.IsSorted(ids))
            {
                rowById = new Dictionary<long, int>(ids.Length);
                for (var i = 0; i < ids.Length; i++)
                {
                    rowById[ids[i]] = i;
                }
            }

            long artifactRows;
            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM item_vectors";
                artifactRows = Math.Min(ids.Length, Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            var data = new sbyte[artifactRows * dimensions <= int.MaxValue
                ? artifactRows * dimensions
                : throw new InvalidOperationException($"{label} layer too large")];
            var scales = new float[artifactRows];
            var slots = new int[ids.Length];
            Array.Fill(slots, -1);
            var covered = 0;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, scale, vec FROM item_vectors";
            cmd.CommandTimeout = 300;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                int row;
                if (rowById is null)
                {
                    row = ids.Span.BinarySearch(id);
                    if (row < 0)
                    {
                        continue;
                    }
                }
                else if (!rowById.TryGetValue(id, out row))
                {
                    continue;
                }

                if (reader.GetValue(2) is not byte[] blob || blob.Length != dimensions)
                {
                    continue;
                }

                var scale = (float)reader.GetDouble(1);
                if (scale == 0 || slots[row] >= 0 || covered >= artifactRows)
                {
                    continue;
                }

                Buffer.BlockCopy(blob, 0, data, covered * dimensions, dimensions);
                scales[covered] = scale;
                slots[row] = covered++;
            }

            if (covered < artifactRows)
            {
                Array.Resize(ref data, covered * dimensions);
                Array.Resize(ref scales, covered);
            }

            var share = ids.Length == 0 ? 0 : (double)covered / ids.Length;
            logger.LogInformation(
                "Loaded {Label} vectors: {Covered} of {Rows} index rows ({Percent:P1}), {Dim} dims",
                label, covered, ids.Length, share, dimensions);
            if (label == FeelLabel && covered > 0 && share < FeelCoverageWarning)
            {
                // Rows past the file are newer than it. They still rank, on their text vectors
                // mapped onto the feel scale (SemanticRecommender.FeelBridge), until it is rebuilt.
                logger.LogWarning(
                    "Feel vectors cover {Percent:P1} of the index; {Missing} series rank on text vectors until feel-vectors-latest is rebuilt",
                    share, ids.Length - covered);
            }

            return covered == 0 ? null : new TasteLayer(slots, data, scales, dimensions);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read {Label} vectors at {Path}; the layer stays off", label, path);
            return null;
        }
        finally
        {
            PageCache.DropAfterScan(path);
        }
    }

    /// <summary>
    /// Tag name → the vocabulary ids carrying it, so a tag filter is an integer test against the
    /// packed blobs rather than a name lookup per row. Several ids per name is normal: the
    /// vocabulary interns casing variants separately.
    ///
    /// Empty on an index written before tag_vocab existed, which reads as "no tag matches anything"
    /// — the honest answer for a filter whose vocabulary isn't there, and the next indexing pass
    /// writes it.
    /// </summary>
    private static (IReadOnlyDictionary<string, int[]> Tags, IReadOnlyDictionary<string, int[]> Subtrees)
        ReadTagVocabulary(SqliteConnection conn)
    {
        var entries = new List<(int Id, string Name, string Path)>();
        // An index built before name_path existed still filters by name; it just has no subtags.
        foreach (var sql in (string[])["SELECT id, name, name_path FROM tag_vocab", "SELECT id, name, '' FROM tag_vocab"])
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (GetString(reader, 1) is { } name && !string.IsNullOrWhiteSpace(name))
                    {
                        entries.Add((reader.GetInt32(0), name, GetString(reader, 2) ?? string.Empty));
                    }
                }

                break;
            }
            catch (SqliteException)
            {
                entries.Clear();
            }
        }

        return (
            entries.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Id).ToArray(), StringComparer.OrdinalIgnoreCase),
            TagSubtrees.Build(entries));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> ColumnUtf8(sqlite3_stmt stmt, int col)
    {
        if (raw.sqlite3_column_type(stmt, col) == raw.SQLITE_NULL)
        {
            return default;
        }

        var text = raw.sqlite3_column_text(stmt, col);
        var len = raw.sqlite3_column_bytes(stmt, col);
        if (len <= 0)
        {
            return default;
        }

        ref readonly var first = ref text.GetPinnableReference();
        return Unsafe.IsNullRef(in first)
            ? default
            : MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in first), len);
    }

    private static byte InternUtf8(
        Dictionary<string, byte> vocab,
        Dictionary<string, byte>.AlternateLookup<ReadOnlySpan<char>> lookup,
        ReadOnlySpan<byte> utf8,
        ref char[] charScratch)
    {
        ReadOnlySpan<char> keySpan;
        if (utf8.IsEmpty)
        {
            keySpan = [];
        }
        else
        {
            var maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            if (maxChars > charScratch.Length)
            {
                charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];
            }

            var len = Encoding.UTF8.GetChars(utf8, charScratch);
            keySpan = charScratch.AsSpan(0, len);
        }

        if (lookup.TryGetValue(keySpan, out var id))
        {
            return id;
        }

        if (vocab.Count >= byte.MaxValue)
        {
            return byte.MaxValue;
        }

        id = (byte)vocab.Count;
        vocab[keySpan.IsEmpty ? string.Empty : new string(keySpan)] = id;
        return id;
    }

    private static bool IsJsonWhiteSpaceByte(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static ReadOnlySpan<byte> TrimJsonWhiteSpaceUtf8(ReadOnlySpan<byte> span)
    {
        var start = 0;
        while (start < span.Length && IsJsonWhiteSpaceByte(span[start]))
        {
            start++;
        }

        var end = span.Length;
        while (end > start && IsJsonWhiteSpaceByte(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }

    private static void ParseNamesUtf8(
        ReadOnlySpan<byte> utf8,
        Dictionary<string, int> vocab,
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup,
        PagedBuffer<int> result,
        ref char[] charScratch,
        List<(int Start, int Length)> plainSlices,
        List<string> escapedNames,
        bool ignoreSentinels = false)
    {
        if (utf8.Length <= 2)
        {
            return;
        }

        var span = TrimJsonWhiteSpaceUtf8(utf8);
        if (span.Length < 2 || span[0] != (byte)'[' || span[^1] != (byte)']')
        {
            return;
        }

        if (span.IndexOf((byte)'\\') < 0)
        {
            plainSlices.Clear();
            if (!TryParsePlainStringArrayUtf8(span, plainSlices, ignoreSentinels))
            {
                return;
            }

            foreach (var (start, length) in plainSlices)
            {
                var slice = span.Slice(start, length);
                ReadOnlySpan<char> nameSpan;
                if (slice.IsEmpty)
                {
                    nameSpan = [];
                }
                else
                {
                    var maxChars = Encoding.UTF8.GetMaxCharCount(slice.Length);
                    if (maxChars > charScratch.Length)
                    {
                        charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];
                    }

                    var charLen = Encoding.UTF8.GetChars(slice, charScratch);
                    nameSpan = charScratch.AsSpan(0, charLen);
                }

                if (ignoreSentinels && !CreditNames.IsPerson(nameSpan))
                {
                    continue;
                }

                if (!lookup.TryGetValue(nameSpan, out var id))
                {
                    id = vocab.Count;
                    vocab[nameSpan.IsEmpty ? string.Empty : new string(nameSpan)] = id;
                }

                result.Add(id);
            }

            return;
        }

        escapedNames.Clear();
        if (!TryParseEscapedStringArrayUtf8(span, ref charScratch, escapedNames, ignoreSentinels))
        {
            return;
        }

        foreach (var name in escapedNames)
        {
            if (!vocab.TryGetValue(name, out var id))
            {
                id = vocab.Count;
                vocab[name] = id;
            }

            result.Add(id);
        }
    }

    private static void ShiftStreamLeft(Stream stream, long srcOffset, long dstOffset, long length)
    {
        var buffer = new byte[65_536];
        var remaining = length;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            stream.Position = srcOffset;
            stream.ReadExactly(buffer, 0, chunk);
            stream.Position = dstOffset;
            stream.Write(buffer, 0, chunk);
            srcOffset += chunk;
            dstOffset += chunk;
            remaining -= chunk;
        }
    }

    private static void ParseAuthorNamesUtf8(
        ReadOnlySpan<byte> utf8,
        Catalogue.ShardedStringMap<int> vocab,
        Catalogue.PagedList<string> byId,
        PagedBuffer<int> result,
        ref char[] charScratch,
        List<(int Start, int Length)> plainSlices,
        List<string> escapedNames)
    {
        if (utf8.Length <= 2)
        {
            return;
        }

        var span = TrimJsonWhiteSpaceUtf8(utf8);
        if (span.Length < 2 || span[0] != (byte)'[' || span[^1] != (byte)']')
        {
            return;
        }

        if (span.IndexOf((byte)'\\') < 0)
        {
            plainSlices.Clear();
            if (!TryParsePlainStringArrayUtf8(span, plainSlices, ignoreSentinels: true))
            {
                return;
            }

            foreach (var (start, length) in plainSlices)
            {
                var slice = span.Slice(start, length);
                ReadOnlySpan<char> nameSpan;
                if (slice.IsEmpty)
                {
                    nameSpan = [];
                }
                else
                {
                    var maxChars = Encoding.UTF8.GetMaxCharCount(slice.Length);
                    if (maxChars > charScratch.Length)
                    {
                        charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];
                    }

                    var charLen = Encoding.UTF8.GetChars(slice, charScratch);
                    nameSpan = charScratch.AsSpan(0, charLen);
                }

                if (!CreditNames.IsPerson(nameSpan))
                {
                    continue;
                }

                var shard = vocab.GetOrCreateShard(nameSpan);
                var lookup = shard.GetAlternateLookup<ReadOnlySpan<char>>();
                if (!lookup.TryGetValue(nameSpan, out var id))
                {
                    id = byId.Count;
                    var str = nameSpan.IsEmpty ? string.Empty : new string(nameSpan);
                    byId.Add(str);
                    shard[str] = id;
                }

                result.Add(id);
            }

            return;
        }

        escapedNames.Clear();
        if (!TryParseEscapedStringArrayUtf8(span, ref charScratch, escapedNames, ignoreSentinels: true))
        {
            return;
        }

        foreach (var name in escapedNames)
        {
            if (!vocab.TryGetValue(name, out var id))
            {
                id = byId.Count;
                byId.Add(name);
                vocab.Set(name, id);
            }

            result.Add(id);
        }
    }

    private static bool TryParsePlainStringArrayUtf8(
        ReadOnlySpan<byte> span,
        List<(int Start, int Length)> slices,
        bool ignoreSentinels)
    {
        var i = 1;
        var end = span.Length - 1;
        while (i < end && IsJsonWhiteSpaceByte(span[i]))
        {
            i++;
        }

        if (i == end)
        {
            return true;
        }

        while (true)
        {
            if (i >= end)
            {
                return false;
            }

            if (span[i] == (byte)'"')
            {
                var start = ++i;
                var relEnd = span[start..end].IndexOf((byte)'"');
                if (relEnd < 0)
                {
                    return false;
                }

                var slice = span.Slice(start, relEnd);
                for (var c = 0; c < slice.Length; c++)
                {
                    if (slice[c] < 0x20)
                    {
                        return false;
                    }
                }

                i = start + relEnd + 1;
                slices.Add((start, relEnd));
            }
            else if (i + 4 <= end && span.Slice(i, 4).SequenceEqual("null"u8))
            {
                if (!ignoreSentinels)
                {
                    return false;
                }

                i += 4;
            }
            else
            {
                return false;
            }

            while (i < end && IsJsonWhiteSpaceByte(span[i]))
            {
                i++;
            }

            if (i == end)
            {
                return true;
            }

            if (span[i] != (byte)',')
            {
                return false;
            }

            i++;
            while (i < end && IsJsonWhiteSpaceByte(span[i]))
            {
                i++;
            }
        }
    }

    private static bool TryParseEscapedStringArrayUtf8(
        ReadOnlySpan<byte> utf8,
        ref char[] charScratch,
        List<string> names,
        bool ignoreSentinels)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return !reader.Read();
                }

                if (reader.TokenType == JsonTokenType.Null)
                {
                    if (ignoreSentinels)
                    {
                        continue;
                    }

                    return false;
                }

                if (reader.TokenType != JsonTokenType.String)
                {
                    return false;
                }

                var valueLen = reader.ValueSpan.Length;
                if (valueLen > charScratch.Length)
                {
                    charScratch = new char[Math.Max(valueLen, charScratch.Length * 2)];
                }

                var charLen = reader.CopyString(charScratch);
                var nameSpan = charScratch.AsSpan(0, charLen);
                if (ignoreSentinels && !CreditNames.IsPerson(nameSpan))
                {
                    continue;
                }

                names.Add(new string(nameSpan));
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            if (Utf8.IsValid(utf8))
            {
                return false;
            }

            names.Clear();
            return TryParseStringArrayFallback(Encoding.UTF8.GetString(utf8), names, ignoreSentinels);
        }
    }

    private static bool TryParseStringArrayFallback(string json, List<string> names, bool ignoreSentinels)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null)
                {
                    if (ignoreSentinels)
                    {
                        continue;
                    }

                    return false;
                }

                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name)
                {
                    return false;
                }

                if (ignoreSentinels && !CreditNames.IsPerson(name))
                {
                    continue;
                }

                names.Add(name);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// <c>published_start_date</c> as a day number. The dump writes <c>yyyy-MM-dd</c>, but a partial
    /// <c>yyyy-MM</c> or <c>yyyy</c> reads as the start of that month or year rather than as unknown.
    /// </summary>
    internal static int? ParseStartDayUtf8(ReadOnlySpan<byte> value)
    {
        var span = TrimJsonWhiteSpaceUtf8(value);
        if (span.Length < 4)
        {
            return null;
        }

        if (span.Length > 10)
        {
            span = span[..10];
        }

        if (!TryParseDigits(span, 0, 4, out var year) || year < 1 || year > 9999)
        {
            return null;
        }

        var month = 1;
        var day = 1;
        if (span.Length == 4)
        {
            return new DateOnly(year, month, day).DayNumber;
        }

        if (span.Length == 7 && span[4] == (byte)'-')
        {
            if (!TryParseDigits(span, 5, 2, out month) || month < 1 || month > 12)
            {
                return null;
            }

            return new DateOnly(year, month, day).DayNumber;
        }

        if (span.Length == 10 && span[4] == (byte)'-' && span[7] == (byte)'-')
        {
            if (!TryParseDigits(span, 5, 2, out month) || month < 1 || month > 12)
            {
                return null;
            }

            if (!TryParseDigits(span, 8, 2, out day) || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return null;
            }

            return new DateOnly(year, month, day).DayNumber;
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseDigits(ReadOnlySpan<byte> span, int offset, int count, out int value)
    {
        value = 0;
        for (var i = 0; i < count; i++)
        {
            var d = span[offset + i] - (byte)'0';
            if ((uint)d > 9)
            {
                return false;
            }

            value = (value * 10) + d;
        }

        return true;
    }

    internal static int? ParseCountUtf8(ReadOnlySpan<byte> value)
    {
        var span = TrimJsonWhiteSpaceUtf8(value);
        if (span.IsEmpty)
        {
            return null;
        }

        if (Utf8Parser.TryParse(span, out int whole, out var consumed) && consumed == span.Length)
        {
            return whole;
        }

        if (Utf8Parser.TryParse(span, out double frac, out consumed) && consumed == span.Length)
        {
            return (int)frac;
        }

        return null;
    }

    /// <summary>
    /// Append-only buffer of unmanaged values stored in 64 KB small-object-heap chunks, avoiding
    /// LOH allocations and doubling copies during a cold index build.
    /// </summary>
    private sealed class PagedBuffer<T> where T : unmanaged
    {
        private static readonly int ChunkLength = Math.Max(1, (64 * 1024) / Unsafe.SizeOf<T>());
        private readonly List<T[]> _chunks = [];
        private T[]? _current;
        private int _offset;

        public int Count { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T value)
        {
            if (_current is null || _offset == _current.Length)
            {
                _current = new T[ChunkLength];
                _chunks.Add(_current);
                _offset = 0;
            }

            _current[_offset++] = value;
            Count++;
        }

        public void AddRange(ReadOnlySpan<T> values)
        {
            while (values.Length > 0)
            {
                if (_current is null || _offset == _current.Length)
                {
                    _current = new T[ChunkLength];
                    _chunks.Add(_current);
                    _offset = 0;
                }

                var take = Math.Min(values.Length, _current.Length - _offset);
                values[..take].CopyTo(_current.AsSpan(_offset, take));
                _offset += take;
                Count += take;
                values = values[take..];
            }
        }

        public void WriteTo(BinaryWriter writer)
        {
            SnapshotFile.WriteArrayHeader(writer, Count);
            var stream = writer.BaseStream;
            for (var i = 0; i < _chunks.Count; i++)
            {
                var len = i == _chunks.Count - 1 ? _offset : _chunks[i].Length;
                if (len > 0)
                {
                    stream.Write(MemoryMarshal.AsBytes(_chunks[i].AsSpan(0, len)));
                }
            }
        }

        public T[] ToArray()
        {
            var result = new T[Count];
            var dst = 0;
            for (var i = 0; i < _chunks.Count; i++)
            {
                var len = i == _chunks.Count - 1 ? _offset : _chunks[i].Length;
                if (len > 0)
                {
                    _chunks[i].AsSpan(0, len).CopyTo(result.AsSpan(dst, len));
                    dst += len;
                }
            }

            return result;
        }

        public void Clear()
        {
            _chunks.Clear();
            _current = null;
            _offset = 0;
            Count = 0;
        }
    }

    private sealed unsafe class NativeBuffer : IDisposable
    {
        private void* _ptr;

        private NativeBuffer(void* ptr) => _ptr = ptr;

        public static NativeBuffer Alloc(long byteCount) =>
            byteCount <= 0 ? new(null) : new(NativeMemory.Alloc((nuint)byteCount));

        public Span<T> AsSpan<T>(long count) where T : unmanaged =>
            _ptr is null || count <= 0 ? [] : new Span<T>(_ptr, checked((int)count));

        public void Dispose()
        {
            if (_ptr is not null)
            {
                NativeMemory.Free(_ptr);
                _ptr = null;
            }
        }
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>total_chapters is TEXT and may be fractional (see the dump notes).</summary>
    private static bool HasDumpColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA dump.table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
