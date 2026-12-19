using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Taste;
using SQLitePCL;

namespace Maki.Metadata.Embedding;

public sealed class VectorIndexCache(
    EmbeddingOptions options,
    MangaBakaDumpOptions dumpOptions,
    ILogger<VectorIndexCache> logger,
    TasteVectorOptions? tasteOptions = null,
    FeelVectorOptions? feelOptions = null)
{
    private const string CandidateWhere =
        "d.state = 'active' AND d.rating IS NOT NULL AND d.type != 'novel'";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private sealed record Loaded(VectorIndex Index, long DumpTicks, long DumpLength, long Generation);
    private volatile Loaded? _loaded;
    private sealed record EmptyBuild(long DumpTicks, long DumpLength, long Generation, string Vectors);
    private volatile EmptyBuild? _empty;
    private readonly IdleStamp _idle = new();

    // Bumped by every invalidation, so a build that was already reading when one landed cannot
    // publish what it read.
    private readonly object _publish = new();
    private long _generation;
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    internal Action? AfterBuildForTest { get; set; }
    internal Action<string>? DuringLayerReadForTest { get; set; }
    private readonly SharedBuild<Loaded> _builds = new();
    private int _warming;
    private volatile bool _scanning;
    public bool IsLoaded => _loaded is not null;
    public string? Stamp => _loaded is { } loaded ? $"{loaded.DumpTicks}:{loaded.DumpLength}:{loaded.Generation}" : null;
    public bool HasSnapshot => File.Exists(SnapshotPath);
    public bool IsBuildingFromScratch => _scanning;
    public bool IsCurrent => _loaded is { } loaded && MatchesDump(loaded);
    public VectorIndex? TryGetLoaded() => _loaded is { } loaded && MatchesDump(loaded) ? loaded.Index : null;

    public void WarmInBackground()
    {
        if (IsCurrent || _builds.IsRunning || KnownEmpty() || Interlocked.CompareExchange(ref _warming, 1, 0) != 0) return;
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
            finally { Volatile.Write(ref _warming, 0); }
        });
    }

    private bool KnownEmpty() =>
        _empty is { } empty && DumpInfo() is { } info
        && info.LastWriteTimeUtc.Ticks == empty.DumpTicks && info.Length == empty.DumpLength
        && empty.Generation == Interlocked.Read(ref _generation) && empty.Vectors == VectorFileStamp();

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
        if (!File.Exists(dumpOptions.DatabasePath)) return null;
        var info = new FileInfo(dumpOptions.DatabasePath);
        return info.Exists ? info : null;
    }

    public TimeSpan IdleFor => _idle.Idle;
    public bool UsedWithin(TimeSpan window) => _idle.UsedWithin(window);

    public bool ReleaseIfStale()
    {
        var loaded = _loaded;
        return loaded is not null && !MatchesDump(loaded)
            && ReferenceEquals(Interlocked.CompareExchange(ref _loaded, null, loaded), loaded);
    }

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var idle = _idle.Idle;
        if (_loaded is null || idle < idleFor) return false;
        _loaded = null;
        SohPools.Reset();
        logger.LogInformation(
            "Unloaded the search vectors after {Minutes:F0} idle minute(s); they rebuild on next use",
            idle.TotalMinutes);
        return true;
    }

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

    public long Generation => Interlocked.Read(ref _generation);

    public async Task ReplaceLayerAsync(string stagedPath, string livePath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await _builds.DrainAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
            SqliteConnection.ClearAllPools();
            foreach (var sidecar in new[] { livePath + "-wal", livePath + "-shm" }) File.Delete(sidecar);

            File.Move(stagedPath, livePath, overwrite: true);
            lock (_publish)
            {
                _generation++;
                _loaded = null;
                DeleteSnapshot();
            }
        }
        finally { _lock.Release(); }

        logger.LogDebug("Replaced {Path} and invalidated the search vector index", livePath);
    }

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
                    if (File.Exists(sidecar)) File.Delete(sidecar);
                }

                File.Move(stagedPath, options.VectorDbPath, overwrite: true);
            }

            logger.LogInformation("Swapped in a new vector database at {Path}", options.VectorDbPath);
            return true;
        }
        finally { _lock.Release(); }
    }

    internal int SwapBusyTimeoutMs { get; set; } = 5000;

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
                setup.CommandText = $"PRAGMA busy_timeout={SwapBusyTimeoutMs}; PRAGMA journal_size_limit=8388608;";
                setup.ExecuteNonQuery();
            }

            source.BackupDatabase(live);

            // The copy went through the WAL whole; give the space back.
            using var truncate = live.CreateCommand();
            truncate.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var result = truncate.ExecuteReader();
            if (result.Read() && result.GetInt32(0) != 0)
                logger.LogInformation("The new vector database is in place, but a reader kept its WAL from being truncated");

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

                if (!File.Exists(options.VectorDbPath) || DumpInfo() is null || KnownEmpty()) return null;
                if (_loaded is not null && !_builds.IsRunning)
                {
                    logger.LogInformation("Rebuilding the search vectors because the dump file changed");
                    _loaded = null;
                }

                build = _builds.Join(BuildAndPublish, out started);
            }
            finally { _lock.Release(); }

            var loaded = await build.WaitAsync(ct);
            // A build this caller joined part way through may have read an older dump than the one
            // on disk now, or started before an invalidation; go round again rather than hand that out.
            if (loaded is null || started || DumpInfo() is null || MatchesDump(loaded) && loaded.Generation == Interlocked.Read(ref _generation))
                return loaded?.Index;
        }
    }

    private Loaded? BuildAndPublish()
    {
        if (DumpInfo() is not { } dump) return null;

        // Stamped before the build, so a dump swapped in while it runs reads as stale next time.
        var ticks = dump.LastWriteTimeUtc.Ticks;
        var length = dump.Length;
        long generation;
        lock (_publish) generation = _generation;

        try
        {
            var (built, fresh, key, vectors) = Build(ticks, length, generation, CancellationToken.None);
            if (built is not null) built.DumpStamp = (ticks, length);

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
            if (current && fresh is not null && built is not null) SaveSnapshot(built, fresh, key, generation);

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
                if (k == EmbeddingStore.ContentVersionKey) contentVersion = v;
                else if (k == EmbeddingStore.VectorCountKey) storedCountRaw = v;
                else if (k == "model_version") modelVersion = v;
            }
        }
        catch (SqliteException) { }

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
        if (meta.StoredCount is { } storedCount) total = storedCount;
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
                if (streamed.Handled) return (streamed.Index, null, key, meta.ContentStamp);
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
            if (streamed) nativeIds = NativeBuffer.Alloc((long)total * sizeof(long));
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
            raw.sqlite3_busy_timeout(conn.Handle, RawSql.DumpScanBusyTimeoutMs);
            using (var query = RawSql.Prepare(conn.Handle, sql))
            {
                var stmt = query.Handle;
                var idSpan = streamed ? nativeIds!.AsSpan<long>(total) : managedIds.AsSpan();
                var dataSpan = streamed ? Span<byte>.Empty : managedData.AsSpan();
                var tick = 0;
                while (query.Step())
                {
                    if ((++tick & 1023) == 0) ct.ThrowIfCancellationRequested();

                    if (rows >= total || raw.sqlite3_column_type(stmt, 1) == raw.SQLITE_NULL || raw.sqlite3_column_type(stmt, 2) != raw.SQLITE_BLOB)
                        continue;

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
                        if (!tags.IsEmpty) tagBytes.AddRange(tags);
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
            if (newDataPayloadPos < dataPayloadPos) ShiftStreamLeft(stream, dataPayloadPos, newDataPayloadPos, dataBytes);
            else stream.Position = newDataPayloadPos + dataBytes;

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
            VectorIndexSnapshot.WriteTagVocab(writer, tagVocabulary.Tags, tagVocabulary.Subtrees);

        var loaded = SnapshotFile.PublishAndLoad(
            temp, SnapshotPath, _publish, () => generation == _generation, path => TryReadSnapshot(path, key),
            logger, "search vector");
        if (loaded is null) return (false, null);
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
    private const double FeelCoverageWarning = 0.98;

    private string? FeelDatabasePath()
    {
        if (!string.IsNullOrWhiteSpace(feelOptions?.DatabasePath)) return feelOptions.DatabasePath;
        var dir = Path.GetDirectoryName(options.VectorDbPath);
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, "feel-vectors.db");
    }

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
            catch (SqliteException) { }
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
                    if (generation != _generation || _loaded is not { } current || !ReferenceEquals(current.Index, built)) return;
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
            for (var i = 0; i < ids.Length; i++) rowById[ids[i]] = i;
        }

        raw.sqlite3_busy_timeout(conn.Handle, RawSql.LayerScanBusyTimeoutMs);
        using (var query = RawSql.Prepare(conn.Handle, $"SELECT id, component FROM {schema}.{FranchiseGraph.TableName}"))
        {
            var stmt = query.Handle;
            var covered = 0;
            var idCursor = 0;
            var lastId = long.MinValue;
            var ordered = true;
            while (query.Step())
            {
                var id = raw.sqlite3_column_int64(stmt, 0);
                int row;
                if (rowById is null)
                {
                    if (ordered && id > lastId)
                    {
                        while (idCursor < ids.Length && ids[idCursor] < id) idCursor++;

                        row = idCursor < ids.Length && ids[idCursor] == id ? idCursor++ : -1;
                        lastId = id;
                    }
                    else
                    {
                        ordered = false;
                        row = ids.BinarySearch(id);
                    }

                    if (row < 0) continue;
                }
                else if (!rowById.TryGetValue(id, out row)) continue;

                franchise[row] = raw.sqlite3_column_int(stmt, 1);
                covered++;
            }

            return covered;
        }
    }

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
            if (check.ExecuteScalar() is not null) covered = FillFranchisesFromTable(conn, "main", ids.Span, franchise);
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
            if (scannedSeries) PageCache.DropAfterScan(dumpOptions.DatabasePath);
        }

        return franchise;
    }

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
                for (var i = 0; i < ids.Length; i++) rowById[ids[i]] = i;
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

            raw.sqlite3_busy_timeout(conn.Handle, RawSql.LayerScanBusyTimeoutMs);
            using (var query = RawSql.Prepare(conn.Handle, "SELECT id, scale, vec FROM item_vectors"))
            {
                var stmt = query.Handle;
                var writeBuf = new byte[Math.Max(65_536, dimensions)];
                var writePos = 0;
                var idCursor = 0;
                var lastId = long.MinValue;
                var ordered = true;
                while (query.Step())
                {
                    var id = raw.sqlite3_column_int64(stmt, 0);
                    int row;
                    if (rowById is null)
                    {
                        if (ordered && id > lastId)
                        {
                            while (idCursor < ids.Length && ids[idCursor] < id) idCursor++;

                            row = idCursor < ids.Length && ids[idCursor] == id ? idCursor++ : -1;
                            lastId = id;
                        }
                        else
                        {
                            ordered = false;
                            row = ids.BinarySearch(id);
                        }

                        if (row < 0) continue;
                    }
                    else if (!rowById.TryGetValue(id, out row)) continue;

                    if (raw.sqlite3_column_type(stmt, 2) != raw.SQLITE_BLOB) continue;
                    var blob = raw.sqlite3_column_blob(stmt, 2);
                    if (blob.Length != dimensions) continue;
                    var scale = (float)raw.sqlite3_column_double(stmt, 1);
                    if (!float.IsFinite(scale) || scale <= 0 || slots[row] >= 0) continue;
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

                if (writePos > 0) stream.Write(writeBuf, 0, writePos);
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
        finally { PageCache.DropAfterScan(path); }
    }

    private TasteLayer? LoadLayer(Column<long> ids, string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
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
                for (var i = 0; i < ids.Length; i++) rowById[ids[i]] = i;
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
                    if (row < 0) continue;
                }
                else if (!rowById.TryGetValue(id, out row)) continue;

                if (reader.GetValue(2) is not byte[] blob || blob.Length != dimensions) continue;
                var scale = (float)reader.GetDouble(1);
                if (!float.IsFinite(scale) || scale <= 0 || slots[row] >= 0 || covered >= artifactRows) continue;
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
        finally { PageCache.DropAfterScan(path); }
    }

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
        if (raw.sqlite3_column_type(stmt, col) == raw.SQLITE_NULL) return default;
        var text = raw.sqlite3_column_text(stmt, col);
        var len = raw.sqlite3_column_bytes(stmt, col);
        if (len <= 0) return default;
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
        if (utf8.IsEmpty) keySpan = [];
        else
        {
            var maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            if (maxChars > charScratch.Length) charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];

            var len = Encoding.UTF8.GetChars(utf8, charScratch);
            keySpan = charScratch.AsSpan(0, len);
        }

        if (lookup.TryGetValue(keySpan, out var id)) return id;
        if (vocab.Count >= byte.MaxValue) return byte.MaxValue;
        id = (byte)vocab.Count;
        vocab[keySpan.IsEmpty ? string.Empty : new string(keySpan)] = id;
        return id;
    }

    private static bool IsJsonWhiteSpaceByte(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static ReadOnlySpan<byte> TrimJsonWhiteSpaceUtf8(ReadOnlySpan<byte> span)
    {
        var start = 0;
        while (start < span.Length && IsJsonWhiteSpaceByte(span[start])) start++;

        var end = span.Length;
        while (end > start && IsJsonWhiteSpaceByte(span[end - 1])) end--;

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
        if (utf8.Length <= 2) return;
        var span = TrimJsonWhiteSpaceUtf8(utf8);
        if (span.Length < 2 || span[0] != (byte)'[' || span[^1] != (byte)']') return;
        if (span.IndexOf((byte)'\\') < 0)
        {
            plainSlices.Clear();
            if (!TryParsePlainStringArrayUtf8(span, plainSlices, ignoreSentinels)) return;
            foreach (var (start, length) in plainSlices)
            {
                var slice = span.Slice(start, length);
                ReadOnlySpan<char> nameSpan;
                if (slice.IsEmpty) nameSpan = [];
                else
                {
                    var maxChars = Encoding.UTF8.GetMaxCharCount(slice.Length);
                    if (maxChars > charScratch.Length) charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];

                    var charLen = Encoding.UTF8.GetChars(slice, charScratch);
                    nameSpan = charScratch.AsSpan(0, charLen);
                }

                if (ignoreSentinels && !CreditNames.IsPerson(nameSpan)) continue;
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
        if (!TryParseEscapedStringArrayUtf8(span, ref charScratch, escapedNames, ignoreSentinels)) return;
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
        if (utf8.Length <= 2) return;
        var span = TrimJsonWhiteSpaceUtf8(utf8);
        if (span.Length < 2 || span[0] != (byte)'[' || span[^1] != (byte)']') return;
        if (span.IndexOf((byte)'\\') < 0)
        {
            plainSlices.Clear();
            if (!TryParsePlainStringArrayUtf8(span, plainSlices, ignoreSentinels: true)) return;
            foreach (var (start, length) in plainSlices)
            {
                var slice = span.Slice(start, length);
                ReadOnlySpan<char> nameSpan;
                if (slice.IsEmpty) nameSpan = [];
                else
                {
                    var maxChars = Encoding.UTF8.GetMaxCharCount(slice.Length);
                    if (maxChars > charScratch.Length) charScratch = new char[Math.Max(maxChars, charScratch.Length * 2)];

                    var charLen = Encoding.UTF8.GetChars(slice, charScratch);
                    nameSpan = charScratch.AsSpan(0, charLen);
                }

                if (!CreditNames.IsPerson(nameSpan)) continue;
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
        if (!TryParseEscapedStringArrayUtf8(span, ref charScratch, escapedNames, ignoreSentinels: true)) return;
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
        while (i < end && IsJsonWhiteSpaceByte(span[i])) i++;

        if (i == end) return true;
        while (true)
        {
            if (i >= end) return false;
            if (span[i] == (byte)'"')
            {
                var start = ++i;
                var relEnd = span[start..end].IndexOf((byte)'"');
                if (relEnd < 0) return false;
                var slice = span.Slice(start, relEnd);
                for (var c = 0; c < slice.Length; c++)
                {
                    if (slice[c] < 0x20) return false;
                }

                i = start + relEnd + 1;
                slices.Add((start, relEnd));
            }
            else if (i + 4 <= end && span.Slice(i, 4).SequenceEqual("null"u8))
            {
                if (!ignoreSentinels) return false;
                i += 4;
            }
            else return false;

            while (i < end && IsJsonWhiteSpaceByte(span[i])) i++;

            if (i == end) return true;
            if (span[i] != (byte)',') return false;
            i++;
            while (i < end && IsJsonWhiteSpaceByte(span[i])) i++;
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
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray) return !reader.Read();
                if (reader.TokenType == JsonTokenType.Null)
                {
                    if (ignoreSentinels) continue;
                    return false;
                }

                if (reader.TokenType != JsonTokenType.String) return false;
                var valueLen = reader.ValueSpan.Length;
                if (valueLen > charScratch.Length) charScratch = new char[Math.Max(valueLen, charScratch.Length * 2)];

                var charLen = reader.CopyString(charScratch);
                var nameSpan = charScratch.AsSpan(0, charLen);
                if (ignoreSentinels && !CreditNames.IsPerson(nameSpan)) continue;
                names.Add(new string(nameSpan));
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            if (Utf8.IsValid(utf8)) return false;
            names.Clear();
            return TryParseStringArrayFallback(Encoding.UTF8.GetString(utf8), names, ignoreSentinels);
        }
    }

    private static bool TryParseStringArrayFallback(string json, List<string> names, bool ignoreSentinels)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null)
                {
                    if (ignoreSentinels) continue;
                    return false;
                }

                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name) return false;
                if (ignoreSentinels && !CreditNames.IsPerson(name)) continue;
                names.Add(name);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static int? ParseStartDayUtf8(ReadOnlySpan<byte> value)
    {
        var span = TrimJsonWhiteSpaceUtf8(value);
        if (span.Length < 4) return null;
        if (span.Length > 10) span = span[..10];

        if (!TryParseDigits(span, 0, 4, out var year) || year < 1 || year > 9999) return null;
        var month = 1;
        var day = 1;
        if (span.Length == 4) return new DateOnly(year, month, day).DayNumber;
        if (span.Length == 7 && span[4] == (byte)'-')
        {
            if (!TryParseDigits(span, 5, 2, out month) || month < 1 || month > 12) return null;
            return new DateOnly(year, month, day).DayNumber;
        }

        if (span.Length == 10 && span[4] == (byte)'-' && span[7] == (byte)'-')
        {
            if (!TryParseDigits(span, 5, 2, out month) || month < 1 || month > 12) return null;
            if (!TryParseDigits(span, 8, 2, out day) || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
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
            if ((uint)d > 9) return false;
            value = (value * 10) + d;
        }

        return true;
    }

    internal static int? ParseCountUtf8(ReadOnlySpan<byte> value)
    {
        var span = TrimJsonWhiteSpaceUtf8(value);
        if (span.IsEmpty) return null;
        if (Utf8Parser.TryParse(span, out int whole, out var consumed) && consumed == span.Length) return whole;
        if (Utf8Parser.TryParse(span, out double frac, out consumed) && consumed == span.Length) return (int)frac;
        return null;
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static bool HasDumpColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA dump.table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
