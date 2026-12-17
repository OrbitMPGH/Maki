using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Maki.Core.Reading;

namespace Maki.Api.Services;

/// <summary>
/// Each page's width and height for the reader's manifest, so every reader view holds a page's exact
/// box before its image arrives and the strip does not reflow as pages decode.
/// <para>
/// Read from the first bytes of each page (<see cref="PageSizeReader"/>, no decode) and kept in memory
/// per file version (<see cref="ReaderService.ChapterSlice.ArchiveVersion"/>, the key page URLs and
/// ETags use), so a replaced, converted or split file is read again. Only the chapter's own pages of a
/// volume file are read. Nothing is stored: a cold read of a chapter is a few milliseconds a page off a
/// local disk, the next chapter's manifest is prefetched while the current one is read, and the bytes it
/// touches are the ones the page requests read next.
/// </para>
/// <para>
/// The size is the stored file's, which is what the page URL serves: JPEG XL and AVIF conversions on
/// the way out and watermark cleaning keep the size, server upscales draw over the page in its own box,
/// and credit cuts, splits, rotation and border crop are drawn by the client from the page it has. A PDF
/// is rendered at a size chosen per request, so it gets none and the client keeps its estimate.
/// </para>
/// </summary>
public sealed class ReaderPageSizes(ReaderArchiveCache archives, ILogger<ReaderPageSizes> logger, TimeProvider? time = null)
{
    /// <summary>How many files are kept. A page costs eight bytes, so a full cache of volumes is about a megabyte.</summary>
    internal const int Capacity = 256;

    /// <summary>Pages read per hold of the archive's lock, so a page request that needs the lock waits at most this many header reads.</summary>
    private const int Batch = 16;

    /// <summary>
    /// How long a manifest waits for sizes not read yet. A slow share answers with the pages read by then
    /// (the client estimates the rest, as before sizes existed) and the read finishes for the next ask.
    /// </summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, FileSizes> _files = new();
    private long _clock;
    private int _reads;

    /// <summary>How many pages had their header read. For tests.</summary>
    internal int Reads => Volatile.Read(ref _reads);

    /// <summary>
    /// <c>[width, height]</c> for each page of the slice in order, null for a page whose size is unknown;
    /// null for the whole slice when it is a PDF.
    /// </summary>
    public async Task<int[]?[]?> ForSliceAsync(ReaderService.ChapterSlice slice, CancellationToken ct)
    {
        if (ComicFile.IsPdf(slice.ArchivePath) || slice.PageCount <= 0)
        {
            return null;
        }

        var file = FileFor(slice);
        var missing = Enumerable.Range(slice.StartPage, slice.PageCount).Where(i => !file.Known(i)).ToList();
        if (missing.Count > 0)
        {
            var fill = FillAsync(file, slice.ArchivePath, slice.Pages, missing);
            try
            {
                await fill.WaitAsync(Budget, _time, ct);
            }
            catch (TimeoutException)
            {
                logger.LogDebug("Page sizes for chapter {ChapterId} took longer than {Budget} ms; sent the pages read so far",
                    slice.Chapter.Id, Budget.TotalMilliseconds);
            }
        }

        var sizes = new int[]?[slice.PageCount];
        for (var i = 0; i < slice.PageCount; i++)
        {
            sizes[i] = file.Get(slice.StartPage + i);
        }

        return sizes;
    }

    private FileSizes FileFor(ReaderService.ChapterSlice slice)
    {
        var version = slice.ArchiveVersion;
        var file = _files.AddOrUpdate(
            slice.ChapterFileId,
            _ => new FileSizes(version, slice.Pages.Count),
            (_, existing) => existing.Version == version && existing.Count == slice.Pages.Count
                ? existing
                : new FileSizes(version, slice.Pages.Count));
        file.LastUsed = Interlocked.Increment(ref _clock);
        Trim();
        return file;
    }

    /// <summary>
    /// Reads the missing pages in batches. Not tied to the request: a manifest that stops waiting leaves
    /// the read to finish, so the next ask for the chapter has every size.
    /// </summary>
    private Task FillAsync(FileSizes file, string path, IReadOnlyList<string> names, List<int> missing) => Task.Run(async () =>
    {
        var started = Stopwatch.GetTimestamp();
        var buffer = ArrayPool<byte>.Shared.Rent(PageSizeReader.MaxBytes);
        try
        {
            foreach (var batch in missing.Chunk(Batch))
            {
                var read = await archives.Handles.ReadArchiveAsync(path, archive =>
                {
                    foreach (var index in batch)
                    {
                        file.Set(index, PageSizeReader.Read(archive, names[index], buffer));
                    }

                    return batch;
                }, CancellationToken.None);
                if (read is null)
                {
                    // Not a readable zip any more (replaced or held mid-read): the pages stay unknown.
                    return;
                }

                Interlocked.Add(ref _reads, batch.Length);
            }

            logger.LogDebug("Read {Count} page sizes of {Path} in {Elapsed} ms",
                missing.Count, path, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception e)
        {
            // A share dropping mid-read, or a page the header reader trips on: the pages left stay unknown.
            logger.LogDebug(e, "Could not read page sizes of {Path}", path);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    });

    private void Trim()
    {
        var excess = _files.Count - Capacity;
        if (excess <= 0) return;
        foreach (var entry in _files.ToArray().OrderBy(kv => kv.Value.LastUsed).Take(excess))
        {
            _files.TryRemove(entry);
        }
    }

    /// <summary>
    /// Sizes of one file version's pages. A page is unread (-1), unknown (0) or its size. The height is
    /// written before the width and the width read first, so a reader racing the fill never pairs a
    /// width with a height not written yet.
    /// </summary>
    private sealed class FileSizes(string version, int count)
    {
        private readonly int[] _values = Enumerable.Repeat(-1, count * 2).ToArray();

        public string Version { get; } = version;
        public int Count { get; } = count;
        public long LastUsed { get; set; }

        public bool Known(int page) => Volatile.Read(ref _values[page * 2]) >= 0;

        public int[]? Get(int page)
        {
            var width = Volatile.Read(ref _values[page * 2]);
            return width > 0 ? [width, Volatile.Read(ref _values[page * 2 + 1])] : null;
        }

        public void Set(int page, (int Width, int Height)? size)
        {
            Volatile.Write(ref _values[page * 2 + 1], size?.Height ?? 0);
            Volatile.Write(ref _values[page * 2], size?.Width ?? 0);
        }
    }
}
