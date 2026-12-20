using Maki.Core;

namespace Maki.Api.Services;

public sealed class ReaderRecapCache(ReaderArchiveCache archives, ILogger<ReaderRecapCache> logger) {
    private const int MaxEntries = 512;
    private readonly ConcurrentDictionary<string, Lazy<Task<RecapEnd?>>> _results = new();
    private readonly IdleStamp _idle = new();
    public async Task<RecapEnd?> FindAsync(ReaderService.ChapterSlice chapter, ReaderService.ChapterSlice previous, CancellationToken ct) {
        _idle.Touch();
        if (ComicFile.IsPdf(chapter.ArchivePath) || ComicFile.IsPdf(previous.ArchivePath)) return null;
        var key = $"{Key(chapter)}|{Key(previous)}";
        if (_results.Count >= MaxEntries) _results.Clear();
        var run = _results.GetOrAdd(key, _ => new Lazy<Task<RecapEnd?>>(() => RunAsync(chapter, previous)));
        try { return await run.Value.WaitAsync(ct); } catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) {
            _results.TryRemove(new KeyValuePair<string, Lazy<Task<RecapEnd?>>>(key, run));
            logger.LogDebug(e, "Recap search failed for chapter {ChapterId}", chapter.Chapter.Id);
            return null;
        }
    }

    internal static string Key(ReaderService.ChapterSlice slice) =>
        $"{slice.ChapterFileId}-{slice.ArchiveVersion}-{slice.StartPage}-{slice.PageCount}";
    private async Task<RecapEnd?> RunAsync(ReaderService.ChapterSlice chapter, ReaderService.ChapterSlice previous) {
        var watch = Stopwatch.StartNew();
        var head = await ShrinkAsync(chapter, 0, Math.Min(RecapDetector.HeadPages, chapter.PageCount));
        var tailCount = Math.Min(RecapDetector.TailPages, previous.PageCount);
        var tail = await ShrinkAsync(previous, previous.PageCount - tailCount, tailCount);
        var end = RecapDetector.Find(head, tail);
        logger.LogDebug("Recap search for chapter {ChapterId} took {Ms} ms: {End}",
            chapter.Chapter.Id, watch.ElapsedMilliseconds, end?.ToString() ?? "none");
        return end;
    }

    private async Task<GreyPage?[]> ShrinkAsync(ReaderService.ChapterSlice slice, int from, int count) {
        var pages = new GreyPage?[count];
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = ImageWorkGate.Parallelism },
            async (index, token) => {
                var entry = slice.Pages[slice.StartPage + from + index];
                pages[index] = await ImageWorkGate.RunAsync<GreyPage?>(async () => {
                    await using var source = await archives.OpenPageAsync(slice.ArchivePath, entry, token, forReader: false);
                    if (source is null) return null;
                    try { return RecapDetector.Shrink(source); } catch (Exception e) when (e is not OperationCanceledException) { return null; }
                }, token);
            });
        return pages;
    }

    internal int Count => _results.Count;
    public bool ReleaseIfIdle(TimeSpan idleFor) {
        if (_results.IsEmpty || _idle.Idle < idleFor) return false;
        var removed = false;
        foreach (var pair in _results)
            if ((!pair.Value.IsValueCreated || pair.Value.Value.IsCompleted) && _results.TryRemove(pair)) removed = true;
        return removed;
    }
}
