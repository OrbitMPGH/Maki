using System.Buffers;

namespace Maki.Api.Services;

public sealed class ReaderPageSizes(ReaderArchiveCache archives, ILogger<ReaderPageSizes> logger, TimeProvider? time = null) {
    internal const int Capacity = 256;
    internal const int MaxConcurrentFills = 4;
    private const int Batch = 16;
    internal TimeSpan Budget { get; init; } = TimeSpan.FromMilliseconds(500);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, FileSizes> _files = new();
    private readonly SemaphoreSlim _fillGate = new(MaxConcurrentFills, MaxConcurrentFills);
    private long _clock;
    private int _reads;
    internal int Reads => Volatile.Read(ref _reads);
    public async Task<int[]?[]?> ForSliceAsync(ReaderService.ChapterSlice slice, CancellationToken ct) {
        if (ComicFile.IsPdf(slice.ArchivePath) || slice.PageCount <= 0) return null;
        var file = FileFor(slice);
        var fill = file.EnsureQueued(slice.StartPage, slice.PageCount, () => FillAsync(file, slice.ArchivePath, slice.Pages));
        if (fill is not null)
            try { await fill.WaitAsync(Budget, _time, ct); } catch (TimeoutException) {
                logger.LogDebug("Page sizes for chapter {ChapterId} took longer than {Budget} ms; sent the pages read so far",
                    slice.Chapter.Id, Budget.TotalMilliseconds);
            }
        var sizes = new int[]?[slice.PageCount];
        for (var i = 0; i < slice.PageCount; i++) sizes[i] = file.Get(slice.StartPage + i);
        return sizes;
    }

    private FileSizes FileFor(ReaderService.ChapterSlice slice) {
        var version = slice.ArchiveVersion;
        var file = _files.AddOrUpdate(
            slice.ChapterFileId, _ => new FileSizes(version, slice.Pages.Count),
            (_, existing) => existing.Version == version && existing.Count == slice.Pages.Count ? existing : new FileSizes(version, slice.Pages.Count));
        file.LastUsed = Interlocked.Increment(ref _clock);
        Trim();
        return file;
    }

    private Task FillAsync(FileSizes file, string path, IReadOnlyList<string> names) => Task.Run(async () => {
        var started = Stopwatch.GetTimestamp();
        var totalRead = 0;
        var batch = new List<int>(Batch);
        try {
            while (file.TryTakeBatch(Batch, batch)) {
                int? readCount;
                await _fillGate.WaitAsync();
                try {
                    var buffer = ArrayPool<byte>.Shared.Rent(PageSizeReader.MaxBytes);
                    try {
                        var count = 0;
                        var read = await archives.Handles.ReadArchiveAsync(path, archive => {
                            foreach (var index in batch) {
                                if (file.Known(index)) continue;
                                file.Set(index, PageSizeReader.Read(archive, names[index], buffer));
                                count++;
                            }
                            return batch;
                        }, CancellationToken.None);
                        readCount = read is null ? null : count;
                    } finally { ArrayPool<byte>.Shared.Return(buffer); }
                } finally { _fillGate.Release(); }
                if (readCount is null) {
                    // Not a readable zip any more (replaced or held mid-read): the pages left stay unknown.
                    file.AbortFill();
                    return;
                }
                file.CompleteBatch(batch);
                totalRead += readCount.Value;
                Interlocked.Add(ref _reads, readCount.Value);
            }
            if (totalRead > 0)
                logger.LogDebug("Read {Count} page sizes of {Path} in {Elapsed} ms",
                    totalRead, path, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        } catch (Exception e) {
            // A share dropping mid-read, or a page the header reader trips on: the pages left stay unknown.
            file.AbortFill();
            logger.LogDebug(e, "Could not read page sizes of {Path}", path);
        }
    });
    private void Trim() {
        var excess = _files.Count - Capacity;
        if (excess <= 0) return;
        foreach (var entry in _files.ToArray().OrderBy(kv => kv.Value.LastUsed).Take(excess)) _files.TryRemove(entry);
    }

    private sealed class FileSizes(string version, int count) {
        private readonly int[] _values = Enumerable.Repeat(-1, count * 2).ToArray();
        private readonly object _gate = new();
        private readonly Queue<int> _pending = new();
        private readonly HashSet<int> _queued = [];
        private Task? _running;
        public string Version { get; } = version;
        public int Count { get; } = count;
        public long LastUsed { get; set; }
        public bool Known(int page) => Volatile.Read(ref _values[page * 2]) >= 0;
        public int[]? Get(int page) {
            var width = Volatile.Read(ref _values[page * 2]);
            return width > 0 ? [width, Volatile.Read(ref _values[page * 2 + 1])] : null;
        }
        public void Set(int page, (int Width, int Height)? size) {
            Volatile.Write(ref _values[page * 2 + 1], size?.Height ?? 0);
            Volatile.Write(ref _values[page * 2], size?.Width ?? 0);
        }
        public Task? EnsureQueued(int startPage, int pageCount, Func<Task> startRunner) {
            lock (_gate) {
                var anyUnread = false;
                var end = startPage + pageCount;
                for (var i = startPage; i < end; i++) {
                    if (Known(i)) continue;
                    anyUnread = true;
                    if (_queued.Add(i)) _pending.Enqueue(i);
                }
                if (!anyUnread) return null;
                return _running ??= startRunner();
            }
        }
        public bool TryTakeBatch(int max, List<int> batch) {
            batch.Clear();
            lock (_gate) {
                while (batch.Count < max && _pending.Count > 0) {
                    var page = _pending.Dequeue();
                    if (!Known(page)) batch.Add(page);
                    else _queued.Remove(page);
                }
                if (batch.Count > 0) return true;
                _queued.Clear();
                _running = null;
                return false;
            }
        }
        public void CompleteBatch(List<int> batch) {
            lock (_gate)
                foreach (var page in batch) _queued.Remove(page);
        }
        public void AbortFill() {
            lock (_gate) {
                _pending.Clear();
                _queued.Clear();
                _running = null;
            }
        }
    }
}
