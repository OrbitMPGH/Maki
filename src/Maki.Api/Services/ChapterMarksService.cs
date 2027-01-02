using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Data;
using Maki.Api.Services.Ocr;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Reads, suggests and saves where the chapters of a volume file start (<see cref="ChapterMarks"/>).
/// </summary>
public class ChapterMarksService(
    MakiDbContext db, ReaderArchiveCache archives, IPageTextReader text, ReadingProgressService progress,
    ILogger<ChapterMarksService> logger)
{
    public enum Origin
    {
        None,
        PageNames,
        Marked
    }

    /// <param name="Page">Zero-based first page in the file; null when nothing says where the chapter starts.</param>
    public sealed record MarkedChapter(int Id, decimal Number, int? Volume, string? Title, int? Page);

    public sealed record FileMarks(
        ChapterFile File, string Path, long Size, long Stamp, IReadOnlyList<string> Pages, IReadOnlyList<MarkedChapter> Chapters, Origin From);

    /// <summary>Null when the file is unknown to the caller or cannot be read.</summary>
    public async Task<FileMarks?> GetAsync(int fileId, CancellationToken ct)
    {
        if (await OpenAsync(fileId, ct) is not var (file, path, size, stamp, info))
        {
            return null;
        }

        var cut = info.WithMarks(file.ChapterMarks);
        // As marked, not as cut: the first chapter's pages reach back to the cover.
        var starts = (cut.Marked ? ChapterMarks.Parse(file.ChapterMarks)!.Starts : cut.Boundaries)
            .GroupBy(s => s.Item1)
            .ToDictionary(g => g.Key, g => g.First().Item2);
        var chapters = (await db.Chapters.AsNoTracking()
                .Where(c => c.ChapterFileId == fileId && c.Number != null)
                .Select(c => new { c.Id, c.Number, c.Volume, c.Title })
                .ToListAsync(ct))
            .OrderBy(c => c.Number)
            .DistinctBy(c => c.Number)
            .Select(c => new MarkedChapter(c.Id, c.Number!.Value, c.Volume, c.Title,
                starts.TryGetValue(c.Number.Value, out var page) ? page : null))
            .ToList();
        var from = cut.Marked ? Origin.Marked : chapters.Any(c => c.Page != null) ? Origin.PageNames : Origin.None;
        return new FileMarks(file, path, size, stamp, info.Pages, chapters, from);
    }

    /// <summary>The file as one slice, for serving its pages by their position in it.</summary>
    public async Task<ReaderService.PageSlice?> WholeFileAsync(int fileId, CancellationToken ct) =>
        await OpenAsync(fileId, ct) is var (file, path, size, stamp, info)
            ? new ReaderService.PageSlice(0, file.Id, path, size, info.Pages, 0, info.Pages.Count, stamp)
            : null;

    private async Task<(ChapterFile File, string Path, long Size, long Stamp, ReaderArchiveCache.ArchiveInfo Info)?> OpenAsync(
        int fileId, CancellationToken ct)
    {
        var row = await db.ChapterFiles.AsNoTracking()
            .Where(f => f.Id == fileId)
            .Join(db.Series, f => f.SeriesId, s => s.Id, (f, s) => new { File = f, Root = s.RootFolder!.Path })
            .FirstOrDefaultAsync(ct);
        if (row is null || string.IsNullOrEmpty(row.Root) ||
            LibraryPaths.Resolve(row.Root, row.File.RelativePath) is not { } path ||
            new FileInfo(path) is not { Exists: true } disk)
        {
            return null;
        }

        var (size, stamp) = (disk.Length, disk.LastWriteTimeUtc.Ticks);
        var info = await archives.GetAsync(fileId, size, stamp, path, ct);
        return info.Pages.Count == 0 ? null : (row.File, path, size, stamp, info);
    }

    public enum SaveResult
    {
        Saved,
        NotFound,
        Invalid,

        /// <summary>The file has other pages than the ones the starts were picked on.</summary>
        FileChanged,

        /// <summary>Somebody saved other starts since these were picked.</summary>
        MarksChanged
    }

    /// <summary>
    /// Sets the file's marks, or with no starts leaves it to the page names again, and moves every
    /// reader's place to the chapter its page now belongs to.
    /// </summary>
    /// <param name="pageCount">The page count the starts were picked on.</param>
    /// <param name="seen">The <see cref="ChapterMarks.TagOf"/> they were picked over; null saves over any.</param>
    public async Task<SaveResult> SaveAsync(
        int fileId, int pageCount, IReadOnlyList<(decimal Chapter, int Page)> starts, string? seen, CancellationToken ct)
    {
        var seriesId = await db.ChapterFiles.Where(f => f.Id == fileId).Select(f => (int?)f.SeriesId).FirstOrDefaultAsync(ct);
        if (seriesId is null)
        {
            return SaveResult.NotFound;
        }

        // A rescan, conversion or renumber of the series would be working on the same rows.
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId.Value, ct);
        if (await OpenAsync(fileId, ct) is not { } open)
        {
            return SaveResult.NotFound;
        }

        if (open.Info.Pages.Count != pageCount)
        {
            return SaveResult.FileChanged;
        }

        var chapters = await db.Chapters.Where(c => c.ChapterFileId == fileId).ToListAsync(ct);
        var numbers = chapters.Select(c => c.Number).ToHashSet();
        var marks = starts.Count == 0 ? null : ChapterMarks.Create(pageCount, starts);
        if (starts.Count > 0 && (marks is null || starts.Any(s => !numbers.Contains(s.Chapter))))
        {
            return SaveResult.Invalid;
        }

        var file = await db.ChapterFiles.FirstAsync(f => f.Id == fileId, ct);
        var stored = marks?.ToString();
        if (stored == file.ChapterMarks)
        {
            return SaveResult.Saved;
        }

        if (seen is not null && seen != ChapterMarks.TagOf(file.ChapterMarks))
        {
            return SaveResult.MarksChanged;
        }

        var (before, after) = (open.Info.WithMarks(file.ChapterMarks), open.Info.WithMarks(stored));
        ChapterMarksRemap.Range Cut(ReaderArchiveCache.ArchiveInfo info, Chapter chapter)
        {
            var (start, count) = ReaderService.SliceBounds(info, chapter.Number, chapters.Count > 1);
            return new ChapterMarksRemap.Range(start, count);
        }

        Dictionary<int, decimal> read;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            using (db.MovingReads())
            {
                read = await ChapterMarksRemap.MoveAsync(db, [.. chapters.Select(c => (c, Cut(before, c), Cut(after, c)))], ct);
                file.ChapterMarks = stored;
                await db.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        archives.InvalidateSeriesPageSlices(seriesId.Value);
        if (read.Count > 0)
        {
            var title = await db.Series.Where(s => s.Id == seriesId).Select(s => s.Title).FirstAsync(CancellationToken.None);
            foreach (var (userId, highest) in read)
            {
                // The marks are saved, so one reader's failure must not fail the request or skip the others.
                try
                {
                    await progress.ImportSilentAsync(userId, seriesId.Value, null, title, (double)highest, 0, CancellationToken.None);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Could not raise the reading mark of series {SeriesId} for user {UserId}", seriesId, userId);
                    db.ChangeTracker.Clear();
                }
            }
        }

        logger.LogInformation("{Action} the chapter starts of {File}", marks is null ? "Cleared" : "Saved", Path.GetFileName(open.Path));
        return SaveResult.Saved;
    }

    /// <summary>Whether <see cref="SuggestAsync"/> can read a contents page here.</summary>
    public bool CanReadPages => text.Available;

    /// <summary>Null when the file is unknown to the caller or cannot be read.</summary>
    public async Task<ChapterStartSuggester.Suggestion?> SuggestAsync(int fileId, CancellationToken ct)
    {
        if (await OpenAsync(fileId, ct) is not var (_, path, _, _, info))
        {
            return null;
        }

        var chapters = (await db.Chapters.AsNoTracking()
                .Where(c => c.ChapterFileId == fileId && c.Number != null).Select(c => c.Number!.Value).ToListAsync(ct))
            .Distinct().ToList();
        return chapters.Count < 2
            ? ChapterStartSuggester.Suggestion.Nothing
            : await ChapterStartSuggester.SuggestAsync(info.Pages, chapters, ReadAsync, ct);

        async Task<IReadOnlyList<TextLine>?> ReadAsync(int page, CancellationToken token)
        {
            if (!text.Available)
            {
                return null;
            }

            await using var stream = await archives.OpenPageUnmarkedAsync(path, info.Pages[page], token);
            return stream is null
                ? null
                : await text.ReadLinesAsync(await PooledStreams.ReadAllBytesAsync(stream, "chapter-marks", token), token);
        }
    }

    /// <summary>Keeps the marks on chapters whose number the user changed. Tracked changes only.</summary>
    public static async Task RenumberAsync(MakiDbContext db, IReadOnlyCollection<(int FileId, decimal From, decimal To)> moved, CancellationToken ct)
    {
        if (moved.Count == 0)
        {
            return;
        }

        var ids = moved.Select(m => m.FileId).Distinct().ToList();
        foreach (var file in await db.ChapterFiles.Where(f => ids.Contains(f.Id) && f.ChapterMarks != null).ToListAsync(ct))
        {
            var numbers = moved.Where(m => m.FileId == file.Id).DistinctBy(m => m.From).ToDictionary(m => m.From, m => m.To);
            file.ChapterMarks = ChapterMarks.Parse(file.ChapterMarks)?.Renumbered(numbers)?.ToString();
        }
    }
}
