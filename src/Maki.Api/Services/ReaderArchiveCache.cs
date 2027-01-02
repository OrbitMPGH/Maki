using Maki.Core.Import;
using System.Collections.Concurrent;
using Maki.Core.Parsing;
using Maki.Core.Reading;

namespace Maki.Api.Services;

/// <summary>
/// Caches the page list and embedded chapter boundaries of each library archive, so paging
/// through a chapter does not reopen and re-enumerate the zip on every image request.
/// Keyed by ChapterFile id, and read again when the file's size or write time changes, so a file
/// replaced outside Maki shows its new pages without a rescan.
/// <para>
/// Bounded, because this is a singleton and the entries are not small: a volume CBZ contributes
/// several hundred page-name strings, and an unbounded dictionary would keep every archive ever
/// opened for the lifetime of the process. Eviction is approximate LRU — good enough for a cache
/// whose miss cost is one zip directory read.
/// </para>
/// <para>
/// A miss is computed once per key: a thumbnail strip prefetch arrives as dozens of concurrent
/// requests for the same uncached chapter, and they all await the first one's read. That read
/// runs inline on the first caller rather than through <c>Task.Run</c>: a central directory is one
/// small read at the end of the file, and a hop would only move the blocking to another pool
/// thread. It goes through <see cref="ReaderArchiveHandles"/>, so the page requests that follow
/// reuse the directory it parsed.
/// </para>
/// </summary>
public class ReaderArchiveCache(ILogger<ReaderArchiveCache> logger, TimeProvider? time = null)
{
    /// <summary>
    /// How many archives to keep. A reader session touches one archive at a time, so this only
    /// has to cover casual jumping between series; it is a memory ceiling, not a working set.
    /// </summary>
    private const int Capacity = 256;
    private const int PageSliceCapacity = 64;

    /// <summary>
    /// Short-lived cache for <see cref="ReaderService.PageSliceAsync"/> metadata so a 200-page
    /// chapter read burst does not repeat the same 3-table SQLite join on every page image.
    /// </summary>
    internal static readonly TimeSpan PageSliceLifetime = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a page list with no pages is kept. Usually a share hiccup or a file held open by a
    /// scanner rather than a broken archive, so it is read again soon instead of until eviction.
    /// </summary>
    internal static readonly TimeSpan EmptyEntryLifetime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Page names in reading order plus, in that same order, the zero-based page index at
    /// which each embedded chapter marker first appears. <c>Entries</c> carries each page's checksum
    /// and size in the same order; null for a PDF, whose pages are rendered rather than stored.
    /// </summary>
    public record ArchiveInfo(
        IReadOnlyList<string> Pages,
        IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries,
        IReadOnlyList<PageEntry>? Entries = null)
    {
        /// <summary>Whether <c>Boundaries</c> were marked by hand rather than read from the page names.</summary>
        public bool Marked { get; private init; }

        /// <summary>
        /// The archive cut where <c>ChapterFile.ChapterMarks</c> says. Not kept in the cache, which is
        /// keyed on the file: marks change without it.
        /// </summary>
        public ArchiveInfo WithMarks(string? stored) =>
            ChapterMarks.Parse(stored) is { } marks && marks.PageCount == Pages.Count
                ? this with { Boundaries = marks.Boundaries, Marked = true }
                : this;
    }

    private sealed record Entry((long Size, long Stamp) Version, string Path, ArchiveInfo Info, long StoredAt)
    {
        /// <summary>Monotonic tick of the last read, for the eviction sweep.</summary>
        public long LastUsed { get; set; }
    }

    internal sealed record CachedPageSlice(ReaderService.PageSlice Slice, int SeriesId, int RootFolderId, long StoredAt)
    {
        public long LastUsed { get; set; }
    }

    private readonly ConcurrentDictionary<int, Entry> _cache = new();
    private readonly ConcurrentDictionary<int, CachedPageSlice> _pageSlices = new();
    private readonly object _pageSliceLock = new();
    private readonly ConcurrentDictionary<(int Id, (long Size, long Stamp) Version), Task<ArchiveInfo>> _loading = new();
    private readonly ReaderArchiveHandles _handles = new(time);
    private readonly ConcurrentDictionary<string, long> _lastRead = new(StringComparer.Ordinal);
    private long _clock;
    private long _invalidations;
    private int _loads;

    /// <summary>How many misses actually read an archive. For tests.</summary>
    internal int Loads => Volatile.Read(ref _loads);

    internal long InvalidationGeneration => Interlocked.Read(ref _invalidations);

    internal ReaderArchiveHandles Handles => _handles;

    internal bool TryGetPageSlice(int chapterId, out CachedPageSlice entry)
    {
        if (_pageSlices.TryGetValue(chapterId, out var cached))
        {
            if (Clock.GetElapsedTime(cached.StoredAt) < PageSliceLifetime)
            {
                cached.LastUsed = Interlocked.Increment(ref _clock);
                entry = cached;
                return true;
            }

            _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, cached));
        }

        entry = null!;
        return false;
    }

    internal void SetPageSlice(int chapterId, ReaderService.PageSlice slice, int seriesId, int rootFolderId, long generation)
    {
        lock (_pageSliceLock)
        {
            if (Interlocked.Read(ref _invalidations) != generation)
            {
                return;
            }

            _pageSlices[chapterId] = new CachedPageSlice(slice, seriesId, rootFolderId, Clock.GetTimestamp())
            {
                LastUsed = Interlocked.Increment(ref _clock),
            };
            TrimPageSlices();
        }
    }

    internal void InvalidatePageSlice(int chapterId)
    {
        lock (_pageSliceLock)
        {
            Interlocked.Increment(ref _invalidations);
            _pageSlices.TryRemove(chapterId, out _);
        }
    }

    /// <summary>
    /// Drops cached page slices for every chapter of <paramref name="seriesId"/> (after a series
    /// move, delete, chapter link/unlink, or renumber that changed DB metadata without touching
    /// archive bytes on disk).
    /// </summary>
    public void InvalidateSeriesPageSlices(int seriesId)
    {
        lock (_pageSliceLock)
        {
            Interlocked.Increment(ref _invalidations);
            foreach (var (chapterId, slice) in _pageSlices)
            {
                if (slice.SeriesId == seriesId)
                {
                    _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, slice));
                }
            }
        }
    }

    /// <param name="stamp">The file's write time on disk, in ticks.</param>
    public async Task<ArchiveInfo> GetAsync(int chapterFileId, long size, long stamp, string absolutePath, CancellationToken ct = default)
    {
        var version = (size, stamp);
        if (TryGetCached(chapterFileId, version, out var hit))
        {
            return hit;
        }

        var key = (chapterFileId, version);
        var load = new TaskCompletionSource<ArchiveInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _loading.GetOrAdd(key, load.Task);
        if (pending != load.Task)
        {
            return await pending.WaitAsync(ct);
        }

        try
        {
            if (!TryGetCached(chapterFileId, version, out var info))
            {
                // A load that an Invalidate overtook may have read the old file, so it answers
                // the callers already waiting on it but is not kept.
                var generation = Interlocked.Read(ref _invalidations);
                info = await LoadAsync(absolutePath);
                if (Interlocked.Read(ref _invalidations) == generation)
                {
                    _cache[chapterFileId] = new Entry(version, absolutePath, info, Clock.GetTimestamp())
                    {
                        LastUsed = Interlocked.Increment(ref _clock)
                    };
                    Trim();
                }
            }

            load.SetResult(info);
            return info;
        }
        catch (Exception e)
        {
            load.SetException(e);
            _ = load.Task.Exception; // observed, so an unawaited faulted load doesn't raise UnobservedTaskException
            throw;
        }
        finally
        {
            _loading.TryRemove(new KeyValuePair<(int, (long, long)), Task<ArchiveInfo>>(key, load.Task));
        }
    }

    /// <summary>
    /// One page of a library archive, read out of memory so the response can stream it after the
    /// archive's lock is released. A PDF page is rendered exactly as <see cref="CbzReader"/> does.
    /// </summary>
    /// <param name="forReader">
    /// False for work done ahead of a reader (prepare-ahead upscales, the recap search): the file still
    /// counts as read for <see cref="ReadWithin"/>, but not for <see cref="SinceLastServed"/>, which
    /// background work uses to keep out of a reader's way and would otherwise wait on other background work.
    /// </param>
    public async Task<Stream?> OpenPageAsync(string absolutePath, string entryName, CancellationToken ct, bool forReader = true)
    {
        MarkRead(absolutePath, forReader);
        return await OpenPageUnmarkedAsync(absolutePath, entryName, ct);
    }

    /// <summary>
    /// <see cref="OpenPageAsync"/> for work no reader is waiting on (the credit page search), so the
    /// file is not taken for one being read: that would hold its page conversion for
    /// <see cref="PageConversionService.ReadingQuiet"/> and make background work pause for itself.
    /// </summary>
    public async Task<Stream?> OpenPageUnmarkedAsync(string absolutePath, string entryName, CancellationToken ct)
    {
        if (ComicFile.IsPdf(absolutePath))
        {
            return await CbzReader.OpenPageAsync(absolutePath, entryName, ct);
        }

        return await _handles.ReadPageAsync(absolutePath, entryName, ct);
    }

    /// <summary>
    /// Counts the file as read for <see cref="ReadWithin"/> when a reader got one of its enhanced pages,
    /// which come from the upscale cache without opening it.
    /// </summary>
    public void EnhancedPageServed(string absolutePath) => MarkRead(absolutePath, forReader: false);

    /// <summary>
    /// Whether any reader (the web reader, OPDS, Komga, the upscale queue) was served a page of the file
    /// within <paramref name="window"/>. Page requests are the only reading signal every client sends.
    /// </summary>
    public bool ReadWithin(string absolutePath, TimeSpan window) =>
        _lastRead.TryGetValue(Path.GetFullPath(absolutePath), out var at) && Clock.GetElapsedTime(at) < window;

    /// <summary>How long since any reader (the web reader, OPDS, Komga, reader thumbnails) was served a page, so background work can keep out of the way.</summary>
    public TimeSpan SinceLastServed =>
        Interlocked.Read(ref _lastServed) is var at and > 0 ? Clock.GetElapsedTime(at) : TimeSpan.MaxValue;

    private long _lastServed;

    private const int MaxReadMarks = 512;
    private static readonly TimeSpan ReadMarkLifetime = TimeSpan.FromHours(1);

    private void MarkRead(string absolutePath, bool forReader)
    {
        var now = Clock.GetTimestamp();
        if (forReader)
        {
            Interlocked.Exchange(ref _lastServed, now);
        }

        _lastRead[Path.GetFullPath(absolutePath)] = now;
        if (_lastRead.Count <= MaxReadMarks)
        {
            return;
        }

        foreach (var (path, at) in _lastRead)
        {
            if (Clock.GetElapsedTime(at) > ReadMarkLifetime)
            {
                _lastRead.TryRemove(new KeyValuePair<string, long>(path, at));
            }
        }
    }

    /// <summary>
    /// Drops a file's cached page list and parsed directory. Needed because the guard above cannot
    /// catch a replacement with the same byte count within one tick of a coarse file system's write
    /// time, and stale page names mean the reader serves the wrong images.
    /// </summary>
    public void Invalidate(int chapterFileId)
    {
        lock (_pageSliceLock)
        {
            Interlocked.Increment(ref _invalidations);
            foreach (var (chapterId, slice) in _pageSlices)
            {
                if (slice.Slice.ChapterFileId == chapterFileId)
                {
                    _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, slice));
                }
            }
        }

        foreach (var key in _loading.Keys.Where(k => k.Id == chapterFileId))
        {
            _loading.TryRemove(key, out _);
        }

        if (_cache.TryRemove(chapterFileId, out var entry))
        {
            if (ComicFile.IsPdf(entry.Path))
            {
                PdfReader.Evict(entry.Path);
            }
            else
            {
                _handles.Invalidate(entry.Path);
            }
        }
    }

    private bool TryGetCached(int chapterFileId, (long Size, long Stamp) version, out ArchiveInfo info)
    {
        if (_cache.TryGetValue(chapterFileId, out var cached) && cached.Version == version &&
            (cached.Info.Pages.Count > 0 || Clock.GetElapsedTime(cached.StoredAt) < EmptyEntryLifetime))
        {
            cached.LastUsed = Interlocked.Increment(ref _clock);
            info = cached.Info;
            return true;
        }

        info = null!;
        return false;
    }

    private TimeProvider Clock => time ?? TimeProvider.System;

    private async Task<ArchiveInfo> LoadAsync(string absolutePath)
    {
        Interlocked.Increment(ref _loads);
        List<string> pages;
        List<PageEntry>? entries = null;
        if (ComicFile.IsPdf(absolutePath))
        {
            pages = CbzReader.PageNames(absolutePath);
        }
        else
        {
            try
            {
                entries = await _handles.PageEntriesAsync(absolutePath, CancellationToken.None) ?? [];
                pages = entries.Select(e => e.Name).ToList();
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Could not read {Path}", absolutePath);
                pages = [];
            }
        }

        if (pages.Count == 0)
        {
            var format = ComicFile.IsPdf(absolutePath) ? ArchiveSignature.Format.Unknown : ArchiveSignature.Detect(absolutePath);
            if (ArchiveSignature.ComicExtension(format) is not null)
            {
                logger.LogWarning(
                    "No readable pages in {Path}: it is a {Format} archive under a .cbz name. A rescan of the series rebuilds it as a CBZ",
                    absolutePath, format);
            }
            else
            {
                logger.LogWarning("No readable pages in {Path}", absolutePath);
            }
        }

        return new ArchiveInfo(pages, VolumeChapterScanner.BoundariesInNames(pages), entries);
    }

    /// <summary>Evicts the least recently used entries once over capacity.</summary>
    private void Trim()
    {
        if (_cache.Count <= Capacity)
        {
            return;
        }

        // ToArray copies under the dictionary's locks. Sorting the live dictionary sized its buffer from
        // one Count and filled it later, so a concurrent add or remove threw out of a page request.
        foreach (var key in _cache.ToArray()
                     .OrderBy(kv => kv.Value.LastUsed)
                     .Take(_cache.Count - Capacity)
                     .Select(kv => kv.Key)
                     .ToList())
        {
            _cache.TryRemove(key, out _);
        }
    }

    private void TrimPageSlices()
    {
        if (_pageSlices.Count <= PageSliceCapacity)
        {
            return;
        }

        foreach (var key in _pageSlices.ToArray()
                     .OrderBy(kv => kv.Value.LastUsed)
                     .Take(_pageSlices.Count - PageSliceCapacity)
                     .Select(kv => kv.Key)
                     .ToList())
        {
            _pageSlices.TryRemove(key, out _);
        }
    }
}
