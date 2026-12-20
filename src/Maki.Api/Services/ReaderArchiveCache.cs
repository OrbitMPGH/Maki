namespace Maki.Api.Services;

public class ReaderArchiveCache(ILogger<ReaderArchiveCache> logger, TimeProvider? time = null) {
    const int Capacity = 256;
    const int PageSliceCapacity = 64;
    internal static readonly TimeSpan PageSliceLifetime = Secs(15);
    internal static readonly TimeSpan EmptyEntryLifetime = Secs(30);
    public record ArchiveInfo(
        IReadOnlyList<string> Pages, IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries,
        IReadOnlyList<PageEntry>? Entries = null);
    record Entry(long Size, string Path, ArchiveInfo Info, long StoredAt) {
        public long LastUsed { get; set; }
    }

    internal record CachedPageSlice(ReaderService.PageSlice Slice, int SeriesId, int RootFolderId, long StoredAt) {
        public long LastUsed { get; set; }
    }

    readonly ConcurrentDictionary<int, Entry> _cache = new();
    readonly ConcurrentDictionary<int, CachedPageSlice> _pageSlices = new();
    readonly object _pageSliceLock = new();
    readonly ConcurrentDictionary<(int Id, long Size), Task<ArchiveInfo>> _loading = new();
    readonly ReaderArchiveHandles _handles = new(time);
    readonly ConcurrentDictionary<string, long> _lastRead = new(Ord);
    long _clock;
    long _invalidations;
    int _loads;
    internal int Loads => Volatile.Read(ref _loads);
    internal long InvalidationGeneration => Interlocked.Read(ref _invalidations);
    internal ReaderArchiveHandles Handles => _handles;
    internal bool TryGetPageSlice(int chapterId, out CachedPageSlice entry) {
        if (_pageSlices.TryGetValue(chapterId, out var cached)) {
            if (Clock.GetElapsedTime(cached.StoredAt) < PageSliceLifetime) {
                cached.LastUsed = Interlocked.Increment(ref _clock);
                entry = cached;
                return true;
            }
            _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, cached));
        }
        entry = null!;
        return false;
    }

    internal void SetPageSlice(int chapterId, ReaderService.PageSlice slice, int seriesId, int rootFolderId, long generation) {
        lock (_pageSliceLock) {
            if (Interlocked.Read(ref _invalidations) != generation) return;
            _pageSlices[chapterId] = new CachedPageSlice(slice, seriesId, rootFolderId, Clock.GetTimestamp()) { LastUsed = Interlocked.Increment(ref _clock), };
            TrimPageSlices();
        }
    }

    internal void InvalidatePageSlice(int chapterId) {
        lock (_pageSliceLock) {
            Interlocked.Increment(ref _invalidations);
            _pageSlices.TryRemove(chapterId, out _);
        }
    }

    public void InvalidateSeriesPageSlices(int seriesId) {
        lock (_pageSliceLock) {
            Interlocked.Increment(ref _invalidations);
            foreach (var (chapterId, slice) in _pageSlices)
                if (slice.SeriesId == seriesId) _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, slice));
        }
    }

    public async Task<ArchiveInfo> GetAsync(int chapterFileId, long size, string absolutePath, CancellationToken ct = default) {
        if (TryGetCached(chapterFileId, size, out var hit)) return hit;
        var key = (chapterFileId, size);
        var load = new TaskCompletionSource<ArchiveInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _loading.GetOrAdd(key, load.Task);
        if (pending != load.Task) return await pending.WaitAsync(ct);
        try {
            if (!TryGetCached(chapterFileId, size, out var info)) {

                var generation = Interlocked.Read(ref _invalidations);
                info = await LoadAsync(absolutePath);
                if (Interlocked.Read(ref _invalidations) == generation) {
                    _cache[chapterFileId] = new Entry(size, absolutePath, info, Clock.GetTimestamp()) { LastUsed = Interlocked.Increment(ref _clock) };
                    Trim();
                }
            }
            load.SetResult(info);
            return info;
        } catch (Exception e) {
            load.SetException(e);
            _ = load.Task.Exception;
            throw;
        } finally { _loading.TryRemove(new KeyValuePair<(int, long), Task<ArchiveInfo>>(key, load.Task)); }
    }

    public async Task<Stream?> OpenPageAsync(string absolutePath, string entryName, CancellationToken ct, bool forReader = true) {
        MarkRead(absolutePath, forReader);
        return await OpenPageUnmarkedAsync(absolutePath, entryName, ct);
    }

    public async Task<Stream?> OpenPageUnmarkedAsync(string absolutePath, string entryName, CancellationToken ct) {
        if (ComicFile.IsPdf(absolutePath)) return await CbzReader.OpenPageAsync(absolutePath, entryName, ct);
        return await _handles.ReadPageAsync(absolutePath, entryName, ct);
    }

    public bool ReadWithin(string absolutePath, TimeSpan window) =>
        _lastRead.TryGetValue(Path.GetFullPath(absolutePath), out var at) && Clock.GetElapsedTime(at) < window;
    public TimeSpan SinceLastServed =>
        Interlocked.Read(ref _lastServed) is var at and > 0 ? Clock.GetElapsedTime(at) : TimeSpan.MaxValue;
    long _lastServed;
    const int MaxReadMarks = 512;
    static readonly TimeSpan ReadMarkLifetime = Hours(1);
    void MarkRead(string absolutePath, bool forReader) {
        var now = Clock.GetTimestamp();
        if (forReader) Interlocked.Exchange(ref _lastServed, now);
        _lastRead[Path.GetFullPath(absolutePath)] = now;
        if (_lastRead.Count <= MaxReadMarks) return;
        foreach (var (path, at) in _lastRead)
            if (Clock.GetElapsedTime(at) > ReadMarkLifetime) _lastRead.TryRemove(new KeyValuePair<string, long>(path, at));
    }

    public void Invalidate(int chapterFileId) {
        lock (_pageSliceLock) {
            Interlocked.Increment(ref _invalidations);
            foreach (var (chapterId, slice) in _pageSlices)
                if (slice.Slice.ChapterFileId == chapterFileId)
                    _pageSlices.TryRemove(new KeyValuePair<int, CachedPageSlice>(chapterId, slice));
        }
        foreach (var key in _loading.Keys.Where(k => k.Id == chapterFileId)) _loading.TryRemove(key, out _);
        if (_cache.TryRemove(chapterFileId, out var entry))
            if (ComicFile.IsPdf(entry.Path)) PdfReader.Evict(entry.Path);
            else _handles.Invalidate(entry.Path);
    }

    bool TryGetCached(int chapterFileId, long size, out ArchiveInfo info) {
        if (_cache.TryGetValue(chapterFileId, out var cached) && cached.Size == size &&
            (cached.Info.Pages.Count > 0 || Clock.GetElapsedTime(cached.StoredAt) < EmptyEntryLifetime)) {
            cached.LastUsed = Interlocked.Increment(ref _clock);
            info = cached.Info;
            return true;
        }
        info = null!;
        return false;
    }

    TimeProvider Clock => time ?? TimeProvider.System;
    async Task<ArchiveInfo> LoadAsync(string absolutePath) {
        Interlocked.Increment(ref _loads);
        List<string> pages;
        List<PageEntry>? entries = null;
        if (ComicFile.IsPdf(absolutePath)) pages = CbzReader.PageNames(absolutePath);
        else
            try {
                entries = await _handles.PageEntriesAsync(absolutePath, CancellationToken.None) ?? [];
                pages = entries.Select(e => e.Name).ToList();
            } catch (Exception e) {
                logger.LogDebug(e, "Could not read {Path}", absolutePath);
                pages = [];
            }
        if (pages.Count == 0) {
            var format = ComicFile.IsPdf(absolutePath) ? ArchiveSignature.Format.Unknown : ArchiveSignature.Detect(absolutePath);
            if (ArchiveSignature.ComicExtension(format) is not null)
                logger.LogWarning(
                    "No readable pages in {Path}: it is a {Format} archive under a .cbz name. A rescan of the series rebuilds it as a CBZ",
                    absolutePath, format);
            else logger.LogWarning("No readable pages in {Path}", absolutePath);
        }
        return new ArchiveInfo(pages, VolumeChapterScanner.BoundariesInNames(pages), entries);
    }

    void Trim() {
        if (_cache.Count <= Capacity) return;

        foreach (var key in _cache.ToArray().OrderBy(kv => kv.Value.LastUsed).Take(_cache.Count - Capacity).Select(kv => kv.Key).ToList())
            _cache.TryRemove(key, out _);
    }

    void TrimPageSlices() {
        if (_pageSlices.Count <= PageSliceCapacity) return;
        foreach (var key in _pageSlices.ToArray().OrderBy(kv => kv.Value.LastUsed).Take(_pageSlices.Count - PageSliceCapacity)
                     .Select(kv => kv.Key)
                     .ToList())
            _pageSlices.TryRemove(key, out _);
    }
}
