using System.Collections.Concurrent;
using Maki.Api.Configuration;
using Maki.Core.Io;
using Maki.Core.Reading;

namespace Maki.Api.Services;

/// <summary>
/// The disk cache for full-size PDF page renders, shared by the reader and OPDS page endpoints so a
/// PDF volume streamed to a reading app is rendered once, not on every fetch.
/// </summary>
public static class ReaderPageCache
{
    private static readonly ConcurrentDictionary<string, Task<string?>> Flights = new(StringComparer.Ordinal);

    /// <summary>Renders in flight, keyed by the cache file they write. For tests.</summary>
    internal static int InFlight => Flights.Count;

    /// <summary>
    /// Runs <paramref name="render"/> once per <paramref name="key"/> at a time: a reader's strip prefetch, a
    /// second tab or an OPDS client asking for the same uncached page wait for the one render already
    /// running and get its file. The render runs on the first caller's token; when that caller gives up,
    /// a waiter whose own request is still live starts it again rather than failing with it.
    /// </summary>
    internal static async Task<string?> SingleFlightAsync(string key, Func<CancellationToken, Task<string?>> render,
        CancellationToken ct)
    {
        while (true)
        {
            var mine = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = Flights.GetOrAdd(key, mine.Task);
            if (running != mine.Task)
            {
                try
                {
                    return await running.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // The caller that ran it gave up. Its entry may still be there for a moment.
                    Flights.TryRemove(new KeyValuePair<string, Task<string?>>(key, running));
                    continue;
                }
            }

            try
            {
                var result = await render(ct);
                mine.SetResult(result);
                return result;
            }
            catch (OperationCanceledException e)
            {
                mine.SetCanceled(e.CancellationToken);
                throw;
            }
            catch (Exception e)
            {
                mine.SetException(e);
                _ = mine.Task.Exception;
                throw;
            }
            finally
            {
                Flights.TryRemove(new KeyValuePair<string, Task<string?>>(key, mine.Task));
            }
        }
    }
    /// <summary>
    /// Deletes the cached page renders and thumbnails of these chapter files. Best effort: a folder
    /// that cannot be deleted now is left for the housekeeping sweep.
    /// </summary>
    public static void Evict(AppPaths paths, IEnumerable<int> chapterFileIds)
    {
        foreach (var id in chapterFileIds)
        {
            var dir = Path.Combine(paths.ReaderCacheDir, id.ToString());
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// One page's bytes, read the way the reader's page endpoint serves them: a PDF page from its
    /// cached full render, anything else out of the archive. Null when the page cannot be read.
    /// </summary>
    public static async Task<byte[]?> ReadPageBytesAsync(
        AppPaths paths, ReaderArchiveCache archives, ReaderService.PageSlice slice, int absoluteIndex, CancellationToken ct)
    {
        var entry = slice.Pages[absoluteIndex];
        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            var cached = await GetOrRenderFullPageAsync(paths, slice, absoluteIndex, entry, ct);
            return cached is null ? null : await File.ReadAllBytesAsync(cached, ct);
        }

        await using var stream = await archives.OpenPageAsync(slice.ArchivePath, entry, ct, forReader: false);
        if (stream is null)
        {
            return null;
        }

        return await PooledStreams.ReadAllBytesAsync(stream, "reader-page", ct);
    }

    /// <summary>
    /// Full-size PDF page render, disk-cached alongside the thumbnail cache for the same chapter
    /// file so a page opened twice (once by the reader, once to build its thumbnail) is only ever
    /// rendered once. Named <c>{ArchiveVersion}-{index}.full.jpg</c> so it shares the thumbnail
    /// cache's per-directory eviction (missing ChapterFile row, stale archive size) without
    /// colliding with the thumbnail's own <c>{ArchiveVersion}-{index}.jpg</c> name.
    /// </summary>
    public static async Task<string?> GetOrRenderFullPageAsync(
        AppPaths paths, ReaderService.PageSlice slice, int absoluteIndex, string entry, CancellationToken ct)
    {
        var dir = Path.Combine(paths.ReaderCacheDir, slice.ChapterFileId.ToString());
        var cached = Path.Combine(dir, $"{slice.ArchiveVersion}-{absoluteIndex}.full.jpg");
        if (Hit(cached))
        {
            return cached;
        }

        var made = await SingleFlightAsync(cached, token => RenderFullPageAsync(dir, cached, slice, entry, token), ct);
        if (made is not null && Interlocked.Increment(ref _renders) % RendersPerTrim == 0)
        {
            _ = Task.Run(() => Trim(paths.ReaderCacheDir), CancellationToken.None);
        }

        return made;
    }

    /// <summary>What page renders and thumbnails may take together before the ones served longest ago go.</summary>
    internal const long MaxBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// How many full renders pass between two trims, besides the housekeeping one: an app downloading PDF
    /// volumes page by page can write tens of gigabytes in a day.
    /// </summary>
    private const int RendersPerTrim = 200;

    /// <summary>A file used this recently may still be being sent, so <see cref="Trim"/> leaves it.</summary>
    private static readonly TimeSpan InUse = TimeSpan.FromMinutes(10);

    private static int _renders;
    private static int _trimming;

    /// <summary>Whether a render is on disk. It is marked as used, which is what <see cref="Trim"/> goes by.</summary>
    internal static bool Hit(string cached)
    {
        var file = new FileInfo(cached);
        if (!file.Exists)
        {
            return false;
        }

        if (DateTime.UtcNow - file.LastWriteTimeUtc > InUse / 2)
        {
            try
            {
                file.LastWriteTimeUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return true;
    }

    /// <summary>
    /// Deletes the renders and thumbnails served longest ago until the cache is a tenth under
    /// <paramref name="maxBytes"/>. Best effort, and one at a time.
    /// </summary>
    internal static void Trim(string root, long maxBytes = MaxBytes)
    {
        if (Interlocked.Exchange(ref _trimming, 1) == 1)
        {
            return;
        }

        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            var files = new List<(string Path, long Size, DateTime Used)>();
            var total = 0L;
            var everything = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.None };
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", everything))
            {
                if (file.Extension is not (".jpg" or ".webp"))
                {
                    continue;
                }

                try
                {
                    files.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
                    total += file.Length;
                }
                catch (IOException)
                {
                    // Gone since it was listed. The rest still counts.
                }
            }

            if (total <= maxBytes)
            {
                return;
            }

            var idle = DateTime.UtcNow - InUse;
            foreach (var (path, size, _) in files.Where(f => f.Used < idle).OrderBy(f => f.Used))
            {
                if (total <= maxBytes - maxBytes / 10)
                {
                    break;
                }

                try
                {
                    File.Delete(path);
                    total -= size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _trimming, 0);
        }
    }

    private static async Task<string?> RenderFullPageAsync(
        string dir, string cached, ReaderService.PageSlice slice, string entry, CancellationToken ct)
    {
        if (File.Exists(cached))
        {
            return cached;
        }

        await using var source = await CbzReader.OpenPageAsync(slice.ArchivePath, entry, ct);
        if (source is null)
        {
            return null;
        }

        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = File.Create(tmp))
            {
                await source.CopyToAsync(file, ct);
            }

            try
            {
                File.Move(tmp, cached, overwrite: true);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException &&
                                              File.Exists(cached))
            {
                // Another request already finished rendering the same page and has it open for
                // reading (Windows refuses to replace an open file); the bytes are deterministic,
                // so the loser can just use what is there.
                File.Delete(tmp);
            }
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }

        return cached;
    }
}
