namespace Maki.Api.Services;

public static class ReaderPageCache {
    private static readonly ConcurrentDictionary<string, Task<string?>> Flights = new(StringComparer.Ordinal);
    internal static int InFlight => Flights.Count;
    internal static async Task<string?> SingleFlightAsync(string key, Func<CancellationToken, Task<string?>> render, CancellationToken ct) {
        while (true) {
            var mine = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = Flights.GetOrAdd(key, mine.Task);
            if (running != mine.Task)
                try { return await running.WaitAsync(ct); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                    // The caller that ran it gave up. Its entry may still be there for a moment.
                    Flights.TryRemove(new KeyValuePair<string, Task<string?>>(key, running));
                    continue;
                }
            try {
                var result = await render(ct);
                mine.SetResult(result);
                return result;
            } catch (OperationCanceledException e) {
                mine.SetCanceled(e.CancellationToken);
                throw;
            } catch (Exception e) {
                mine.SetException(e);
                _ = mine.Task.Exception;
                throw;
            } finally { Flights.TryRemove(new KeyValuePair<string, Task<string?>>(key, mine.Task)); }
        }
    }
    public static void Evict(AppPaths paths, IEnumerable<int> chapterFileIds) {
        foreach (var id in chapterFileIds) {
            var dir = Path.Combine(paths.ReaderCacheDir, id.ToString());
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static async Task<byte[]?> ReadPageBytesAsync(AppPaths paths, ReaderArchiveCache archives, ReaderService.PageSlice slice, int absoluteIndex, CancellationToken ct) {
        var entry = slice.Pages[absoluteIndex];
        if (ComicFile.IsPdf(slice.ArchivePath)) {
            var cached = await GetOrRenderFullPageAsync(paths, slice, absoluteIndex, entry, ct);
            return cached is null ? null : await File.ReadAllBytesAsync(cached, ct);
        }
        await using var stream = await archives.OpenPageAsync(slice.ArchivePath, entry, ct, forReader: false);
        if (stream is null) return null;
        return await PooledStreams.ReadAllBytesAsync(stream, "reader-page", ct);
    }

    public static async Task<string?> GetOrRenderFullPageAsync(AppPaths paths, ReaderService.PageSlice slice, int absoluteIndex, string entry, CancellationToken ct) {
        var dir = Path.Combine(paths.ReaderCacheDir, slice.ChapterFileId.ToString());
        var cached = Path.Combine(dir, $"{slice.ArchiveVersion}-{absoluteIndex}.full.jpg");
        if (File.Exists(cached)) return cached;
        return await SingleFlightAsync(cached, token => RenderFullPageAsync(dir, cached, slice, entry, token), ct);
    }

    private static async Task<string?> RenderFullPageAsync(string dir, string cached, ReaderService.PageSlice slice, string entry, CancellationToken ct) {
        if (File.Exists(cached)) return cached;
        await using var source = await CbzReader.OpenPageAsync(slice.ArchivePath, entry, ct);
        if (source is null) return null;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try {
            await using (var file = File.Create(tmp)) await source.CopyToAsync(file, ct);
            try { File.Move(tmp, cached, overwrite: true); } catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException && File.Exists(cached)) {
                // Another request already finished rendering the same page and has it open for
                // reading (Windows refuses to replace an open file); the bytes are deterministic,
                // so the loser can just use what is there.
                File.Delete(tmp);
            }
        } catch {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
        return cached;
    }
}
