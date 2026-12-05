using Maki.Core.Io;
using Maki.Core;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Catalogue;

/// <summary>The pair of in-memory catalogue indexes, always built and replaced together.</summary>
public sealed record CatalogueIndexes(CreditIndex Credits, FuzzyTermIndex Terms);

/// <summary>
/// Owns the process-wide <see cref="CreditIndex"/> and <see cref="FuzzyTermIndex"/>: builds both
/// from the dump on first use and hands the same instances to every search. Modelled on
/// <c>VectorIndexCache</c>, for the same reason, and the indexes are immutable once built so
/// readers need no lock.
///
/// <para>
/// Staleness is the dump file's write time and length rather than an explicit invalidation call.
/// <c>MangaBakaDumpService.SwapIntoPlaceAsync</c> moves a freshly written staging file over the old
/// one, so both genuinely change, and a <c>FileInfo</c> per search costs nothing next to the search
/// itself. That keeps the dump service from having to know this cache exists.
/// </para>
///
/// <para>
/// A cold build is about 3.5 s of the two scans combined, which is why
/// <c>DiscoverCacheWarmJob</c> builds it after a new dump installs (and on the first run after a
/// startup that found new source files), rather than letting it land on whichever keystroke
/// happens to arrive first. Its other scheduled runs only refresh it while it is loaded.
/// </para>
/// </summary>
public sealed class CatalogueIndexCache(
    MangaBakaDumpOptions dumpOptions, ILogger<CatalogueIndexCache> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    // Publish the indexes, their file stamp, and invalidation generation together so readers cannot mix generations.
    private sealed record CacheEntry(CatalogueIndexes Indexes, long StampTicks, long StampLength, long Generation);
    private volatile CacheEntry? _entry;
    private readonly object _publish = new();
    private long _generation;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();
    private readonly SharedBuild<CacheEntry> _builds = new();

    /// <summary>Test hook: runs inside a build once the credit index is read, before the term index.</summary>
    internal Action? AfterCreditsBuiltForTest { get; set; }

    /// <summary>Test hook: runs on the concurrent fuzzy worker right before it opens the dump.</summary>
    internal Action? BeforeFuzzyOpenForTest { get; set; }

    /// <summary>Test hook: runs right before the credits connection opens on a streamed/in-memory build.</summary>
    internal Action? BeforeCreditsScanForTest { get; set; }

    /// <summary>Whether the artifact is currently in memory, for the memory diagnostics.</summary>
    public bool IsLoaded => _entry is not null;

    /// <summary>Whether the indexes are in memory and were built from the dump on disk now.</summary>
    public bool IsCurrent => _entry is { } entry && DumpInfo() is { } info && Matches(entry, info);

    private FileInfo? DumpInfo() => File.Exists(dumpOptions.DatabasePath) ? new FileInfo(dumpOptions.DatabasePath) : null;

    /// <summary>How long since anything last read it. Meaningless while unloaded.</summary>
    public TimeSpan IdleFor => _idle.Idle;

    /// <summary>Whether anything read it within <paramref name="window"/>, loaded now or not.</summary>
    public bool UsedWithin(TimeSpan window) => _idle.UsedWithin(window);

    /// <summary>
    /// Where the built indexes are kept between unloads (<see cref="SnapshotFile"/>), beside the dump
    /// they are built from and keyed by its write time and length, like the in-memory copy. A shared
    /// dump keeps it in this instance's own folder, since each build writes its own layout.
    /// </summary>
    internal string SnapshotPath =>
        Path.Combine(dumpOptions.SnapshotDirectory ?? Path.GetDirectoryName(dumpOptions.DatabasePath) ?? ".",
            Path.GetFileNameWithoutExtension(dumpOptions.DatabasePath) + ".catalogue");

    internal const ulong SnapshotMagic = 0x3254414345494B4D; // "MKIECAT2"

    /// <summary>Test hook: the latest background snapshot write.</summary>
    internal Task SnapshotSavedForTest { get; private set; } = Task.CompletedTask;

    /// <summary>Drops the cached indexes so the next read rebuilds. Cheap; safe any time.</summary>
    public void Invalidate()
    {
        lock (_publish)
        {
            _generation++;
            _entry = null;
            _failed.Clear();
            SnapshotFile.TryDelete(SnapshotPath);
        }

        logger.LogDebug("Catalogue indexes invalidated");
    }

    /// <summary>
    /// Drops the built indexes when nothing has read them for <paramref name="idleFor"/>, and
    /// reports whether it did.
    ///
    /// <para>
    /// The largest of the unloadable artifacts at ~52 MB, and also the slowest to rebuild - about
    /// nine seconds of scanning the dump - so the idle window wants to be long enough that a person
    /// browsing never meets it. No lock, for the reason given on <see cref="Invalidate"/>'s
    /// neighbours: what is handed out is immutable and a reader holds its own reference.
    /// </para>
    /// </summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var idle = _idle.Idle;
        if (_entry is null || idle < idleFor)
        {
            return false;
        }

        _entry = null;
        logger.LogInformation(
            "Unloaded the catalogue indexes after {Minutes:F0} idle minute(s); they rebuild on next use",
            idle.TotalMinutes);
        return true;
    }

    private int _warming;

    /// <summary>
    /// The indexes when they are built and current, without waiting. Otherwise null, after starting
    /// a build on the thread pool, for a caller that only uses them to improve an answer it can give
    /// without them.
    /// </summary>
    public CatalogueIndexes? GetIfReady()
    {
        if (!File.Exists(dumpOptions.DatabasePath))
        {
            return null;
        }

        var info = new FileInfo(dumpOptions.DatabasePath);
        if (_entry is { } cached && info.LastWriteTimeUtc.Ticks == cached.StampTicks && info.Length == cached.StampLength)
        {
            _idle.Touch();
            return cached.Indexes;
        }

        if (!_builds.IsRunning && !_failed.ShouldSkip(dumpOptions.DatabasePath)
            && Interlocked.CompareExchange(ref _warming, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetAsync();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Background build of the catalogue indexes failed");
                }
                finally
                {
                    Volatile.Write(ref _warming, 0);
                }
            });
        }

        return null;
    }

    /// <summary>
    /// The indexes, building them if needed. Null when there is no dump to read, or when reading it
    /// failed: every caller treats that as "this feature is off", never as an error.
    /// </summary>
    public async Task<CatalogueIndexes?> GetAsync(CancellationToken ct = default)
    {
        var info = new FileInfo(dumpOptions.DatabasePath);
        if (!info.Exists)
        {
            return null;
        }

        var ticks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        if (_entry is { } cached && ticks == cached.StampTicks && length == cached.StampLength)
        {
            _idle.Touch();
            return cached.Indexes;
        }

        while (true)
        {
            Task<CacheEntry?> build;
            bool started;
            await _lock.WaitAsync(ct);
            try
            {
                // Another caller may have rebuilt against a newer dump while this one waited. Read
                // the stamp again so an old observation cannot trigger a redundant rebuild.
                info.Refresh();
                if (!info.Exists)
                {
                    return null;
                }

                if (_entry is { } raced && Matches(raced, info))
                {
                    _idle.Touch();
                    return raced.Indexes;
                }

                if (_failed.ShouldSkip(dumpOptions.DatabasePath))
                {
                    return null;
                }

                if (_entry is not null && !_builds.IsRunning)
                {
                    logger.LogInformation("Rebuilding catalogue indexes because the dump file changed");
                }

                build = _builds.Join(BuildAndPublish, out started);
            }
            finally
            {
                _lock.Release();
            }

            var entry = await build.WaitAsync(ct);
            if (entry is null)
            {
                return null;
            }

            // A build this caller joined part way through may have read an older dump than the one
            // on disk now, or started before an invalidation; go round again rather than hand that out.
            info.Refresh();
            if (started || !info.Exists
                || (Matches(entry, info) && entry.Generation == Interlocked.Read(ref _generation)))
            {
                return entry.Indexes;
            }
        }
    }

    private static bool Matches(CacheEntry entry, FileInfo info) =>
        info.LastWriteTimeUtc.Ticks == entry.StampTicks && info.Length == entry.StampLength;

    private CacheEntry? BuildAndPublish()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var info = new FileInfo(dumpOptions.DatabasePath);
            if (!info.Exists)
            {
                return null;
            }

            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            long generation;
            lock (_publish)
            {
                generation = _generation;
            }

            var observed = new LoadFailureMemo.Stamp(ticks, length);
            CatalogueIndexes? built;
            string? unsavedKey;
            bool dumpChanged;
            try
            {
                // First attempt overlaps CreditIndex and FuzzyTermIndex on multi-core hosts. If the
                // dump swaps between the two opens, retry once on a single connection so both parts
                // come from the exact same file inode.
                var allowConcurrent = attempt == 0 && AfterCreditsBuiltForTest is null && Environment.ProcessorCount > 1;
                (built, unsavedKey, dumpChanged) = Build(ticks, length, generation, allowConcurrent, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Logged here because every caller may have stopped waiting by now.
                logger.LogWarning(ex, "Building the catalogue indexes failed");
                lock (_publish)
                {
                    if (generation == _generation)
                    {
                        _failed.Record(observed);
                    }
                }

                throw;
            }

            if (dumpChanged)
            {
                logger.LogInformation("Dump file changed during concurrent catalogue build; retrying on one connection");
                continue;
            }

            if (built is null)
            {
                lock (_publish)
                {
                    if (generation == _generation)
                    {
                        _failed.Record(observed);
                    }
                }

                return null;
            }

            var entry = new CacheEntry(built, ticks, length, generation);
            var current = false;
            lock (_publish)
            {
                if (generation == _generation)
                {
                    _failed.Clear();
                    _entry = entry;
                    current = true;
                }
            }

            _idle.Touch();
            if (current && unsavedKey is not null)
            {
                SaveSnapshot(entry, unsavedKey);
            }

            return entry;
        }

        return null;
    }

    private bool StampChanged(long ticks, long length)
    {
        var info = new FileInfo(dumpOptions.DatabasePath);
        return !info.Exists || info.LastWriteTimeUtc.Ticks != ticks || info.Length != length;
    }

    /// <summary>The indexes, the snapshot key to save them under when built in memory, and whether a concurrent dump swap requires retry.</summary>
    private (CatalogueIndexes? Indexes, string? UnsavedKey, bool DumpChanged) Build(
        long ticks, long length, long generation, bool allowConcurrent, CancellationToken ct)
    {
        var key = $"{SnapshotFile.BuildIdentity}|{ticks}:{length}";
        var started = DateTime.UtcNow;
        if (TryReadSnapshot(SnapshotPath, key) is { } saved)
        {
            logger.LogInformation(
                "Loaded the catalogue indexes from their snapshot in {Elapsed:F2}s",
                (DateTime.UtcNow - started).TotalSeconds);
            return (saved, null, false);
        }

        using var fuzzyCts = allowConcurrent ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var fuzzyTask = allowConcurrent
            ? Task.Factory.StartNew(
                () =>
                {
                    BeforeFuzzyOpenForTest?.Invoke();
                    return FuzzyTermIndex.ScanAndSortFromPath(
                        dumpOptions.DatabasePath, MangaBakaDumpService.SearchTableName, logger, fuzzyCts!.Token);
                },
                fuzzyCts!.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            : null;
        try
        {
            if (SnapshotFile.IsMappingEnabled)
            {
                try
                {
                    var streamed = BuildStreamed(key, ticks, length, generation, ref fuzzyTask, ct);
                    if (streamed.DumpChanged)
                    {
                        return (null, null, true);
                    }

                    if (streamed.Handled)
                    {
                        return (streamed.Indexes, null, false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    logger.LogInformation(ex, "Could not stream the catalogue snapshot; falling back to an in-memory build");
                }
            }

            var (built, dumpChanged) = BuildFromDump(ticks, length, ref fuzzyTask, ct);
            if (dumpChanged)
            {
                return (null, null, true);
            }

            return (built, built is null ? null : key, false);
        }
        finally
        {
            if (fuzzyTask is not null)
            {
                fuzzyCts?.Cancel();
                DrainScannedTask(fuzzyTask);
            }

            // Two full scans of a multi-gigabyte dump, and nothing reads those pages again until
            // the next rebuild. Ordinary searches re-cache the handful of pages they touch.
            PageCache.DropAfterScan(dumpOptions.DatabasePath);
        }
    }

    private CatalogueIndexes? TryReadSnapshot(string path, string key)
    {
        try
        {
            return SnapshotFile.Load(path, SnapshotMagic, key, ReadSnapshot);
        }
        catch (Exception ex)
        {
            // A damaged or half-written file only costs this load its shortcut.
            logger.LogInformation(ex, "Ignoring an unreadable catalogue snapshot; rebuilding");
            return null;
        }
    }

    private static CatalogueIndexes? ReadSnapshot(BinaryReader reader) =>
        CreditIndex.ReadFrom(reader) is { } credits && FuzzyTermIndex.ReadFrom(reader) is { } terms
            ? new CatalogueIndexes(credits, terms)
            : null;

    /// <summary>
    /// Streams a cold build directly into a temporary snapshot file section by section (overlapping
    /// the fuzzy term scan on multi-core hosts), then commits and maps the finished file.
    /// </summary>
    private (bool Handled, CatalogueIndexes? Indexes, bool DumpChanged) BuildStreamed(
        string key,
        long ticks,
        long length,
        long generation,
        ref Task<FuzzyTermIndex.ScannedTerms?>? fuzzyTask,
        CancellationToken ct)
    {
        try
        {
            var usedConcurrentFuzzy = fuzzyTask is not null;
            BeforeCreditsScanForTest?.Invoke();
            // Pooling=False for the same reason every other reader here uses it: the nightly swap
            // has to be able to replace the file.
            using var conn = new SqliteConnection(
                $"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
            CreditIndex.StreamBuildTo(conn, temp.Writer, logger, ct);
            AfterCreditsBuiltForTest?.Invoke();
            if (fuzzyTask is not null)
            {
                var scannedTask = fuzzyTask;
                fuzzyTask = null;
                using var scanned = scannedTask.GetAwaiter().GetResult();
                if (StampChanged(ticks, length))
                {
                    return (false, null, true);
                }

                FuzzyTermIndex.WriteScannedTo(scanned, temp.Writer, logger);
            }
            else
            {
                FuzzyTermIndex.StreamBuildTo(conn, MangaBakaDumpService.SearchTableName, temp.Writer, logger, ct);
            }

            if (usedConcurrentFuzzy && StampChanged(ticks, length))
            {
                return (false, null, true);
            }

            temp.Finish();

            CatalogueIndexes? loaded = null;
            bool readFromTemp;
            lock (_publish)
            {
                if (generation != _generation)
                {
                    readFromTemp = true;
                }
                else if (usedConcurrentFuzzy && StampChanged(ticks, length))
                {
                    return (false, null, true);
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
                        logger.LogInformation(ex, "Could not commit the catalogue snapshot; reading the completed temp copy");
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

            return loaded is not null ? (true, loaded, false) : (false, null, false);
        }
        catch (SqliteException ex)
        {
            // An older or half-written dump missing a column this needs. Creator search and typo
            // tolerance go quiet; ordinary search carries on.
            logger.LogWarning(ex, "Could not build the catalogue indexes from the dump");
            return (true, null, false);
        }
    }

    private static void DrainScannedTask(Task<FuzzyTermIndex.ScannedTerms?>? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            task.GetAwaiter().GetResult()?.Dispose();
        }
        catch
        {
            // Original build failure or cancellation is already propagating.
        }
    }

    /// <summary>
    /// Fallback save for when streaming was disabled or could not write: persists off the request path
    /// and swaps the published entry for a mapped copy if mapping is available.
    /// </summary>
    private void SaveSnapshot(CacheEntry entry, string key)
    {
        SnapshotSavedForTest = Task.Run(() =>
        {
            try
            {
                using var temp = SnapshotFile.BeginSave(SnapshotPath, SnapshotMagic, key);
                entry.Indexes.Credits.WriteTo(temp.Writer);
                entry.Indexes.Terms.WriteTo(temp.Writer);
                temp.Finish();

                lock (_publish)
                {
                    if (entry.Generation != _generation)
                    {
                        return;
                    }

                    temp.Commit(SnapshotPath);
                    // A heap reread (mapping off or unavailable) would only be a second copy.
                    // CAS preserves any concurrent ReleaseIfIdle() unload instead of resurrecting _entry.
                    if (ReferenceEquals(_entry, entry)
                        && SnapshotFile.IsMappingEnabled
                        && TryReadSnapshot(SnapshotPath, key) is { Credits.IsMapped: true } mapped)
                    {
                        Interlocked.CompareExchange(ref _entry, entry with { Indexes = mapped }, entry);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation(ex, "Could not save the catalogue snapshot");
            }
        });
    }

    private (CatalogueIndexes? Indexes, bool DumpChanged) BuildFromDump(
        long ticks, long length, ref Task<FuzzyTermIndex.ScannedTerms?>? fuzzyTask, CancellationToken ct)
    {
        try
        {
            BeforeCreditsScanForTest?.Invoke();
            // Pooling=False for the same reason every other reader here uses it: the nightly swap
            // has to be able to replace the file.
            using var conn = new SqliteConnection(
                $"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();

            var credits = CreditIndex.Build(conn, logger, ct);
            AfterCreditsBuiltForTest?.Invoke();
            FuzzyTermIndex terms;
            if (fuzzyTask is not null)
            {
                var scannedTask = fuzzyTask;
                fuzzyTask = null;
                using var scanned = scannedTask.GetAwaiter().GetResult();
                if (StampChanged(ticks, length))
                {
                    return (null, true);
                }

                terms = FuzzyTermIndex.BuildFromScanned(scanned, logger);
            }
            else
            {
                terms = FuzzyTermIndex.Build(conn, MangaBakaDumpService.SearchTableName, logger, ct);
            }

            return (new CatalogueIndexes(credits, terms), false);
        }
        catch (SqliteException ex)
        {
            // An older or half-written dump missing a column this needs. Creator search and typo
            // tolerance go quiet; ordinary search carries on.
            logger.LogWarning(ex, "Could not build the catalogue indexes from the dump");
            return (null, false);
        }
    }
}
