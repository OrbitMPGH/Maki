using System.Collections.Concurrent;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Backs the built-in reader: resolves a chapter to its slice of pages inside a CBZ, and
/// records reading progress into <see cref="ChapterProgress"/> and, through
/// <see cref="ReadingProgressService"/>, into the shared <see cref="ReadingState"/> aggregate.
/// </summary>
public class ReaderService(
    MakiDbContext db,
    ReaderArchiveCache archives,
    ReadingProgressService progress,
    KavitaProgressPusher kavitaPush,
    ReadingSessionService sessions,
    ILogger<ReaderService> logger,
    ReadingAwareQueueBump? queueBump = null,
    Upscaling.UpscalePrepareService? prepareAhead = null,
    ICurrentUser? currentUser = null)
{
    /// <summary>Where a chapter lives inside its backing archive.</summary>
    public record ChapterSlice(
        Chapter Chapter,
        Series Series,
        int ChapterFileId,
        string ArchivePath,
        long ArchiveSize,
        IReadOnlyList<string> Pages,
        int StartPage,
        int PageCount,
        long ArchiveStamp = 0,
        string? EdgeKey = null,
        IReadOnlyList<Maki.Core.Reading.PageEntry>? Entries = null,
        QualityTier FileTier = QualityTier.Unknown,
        string MarksTag = "")
    {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);

        public bool IsWholeFile => StartPage == 0 && PageCount == Pages.Count;
    }

    /// <summary>
    /// What the credit page search's answer for a slice is keyed on: the page count and the checksum and
    /// size of every page an edge strip can take (<see cref="Maki.Core.Images.CreditDetector.EdgePages"/>
    /// from each end), as the zip directory records them. Unlike <see cref="ChapterSlice.ArchiveVersion"/>
    /// it survives a ComicInfo rewrite, which copies every page unchanged. Null for a PDF.
    /// </summary>
    internal static string? EdgeKeyOf(ReaderArchiveCache.ArchiveInfo info, int start, int count)
    {
        if (info.Entries is not { } entries || count <= 0 || start < 0 || start + count > entries.Count)
        {
            return null;
        }

        var edge = Math.Min(Maki.Core.Images.CreditDetector.EdgePages, count);
        var text = new System.Text.StringBuilder().Append(count);
        foreach (var index in Enumerable.Range(0, edge).Concat(Enumerable.Range(count - edge, edge)).Distinct())
        {
            var entry = entries[start + index];
            text.Append('|').Append(entry.Crc.ToString("x8")).Append(':').Append(entry.Length);
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 10));
    }

    /// <summary>
    /// What a page URL, ETag or cached render is keyed on. The size alone cannot tell a same-size
    /// replacement from the original, so the write time rides along.
    /// </summary>
    internal static string ArchiveVersionOf(long size, long stamp) => $"{size}-{stamp}";

    /// <summary>
    /// Resolves the chapter's pages. Returns null when the chapter is unknown, has no file, or
    /// the file is missing/unreadable on disk.
    /// <para>
    /// Every page and thumbnail request resolves a slice, so this is the hottest path the reader
    /// has — a 200-page chapter with prefetch runs it hundreds of times for one sitting. It is
    /// deliberately <b>one</b> round-trip: chapter, file, series, root folder and the
    /// shares-an-archive test all come back in a single projection. It used to be three separate
    /// queries, which multiplied straight through by the page count.
    /// </para>
    /// </summary>
    public async Task<ChapterSlice?> SliceAsync(int chapterId, CancellationToken ct)
    {
        var generation = archives.InvalidationGeneration;
        var row = await db.Chapters
            .AsNoTracking()
            .Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => new
            {
                Chapter = c,
                File = c.ChapterFile!,
                Series = c.Series,
                RootPath = c.Series!.RootFolder!.Path,
                // A volume/compilation archive backs more than one chapter, which is what makes
                // this chapter a slice rather than the whole file.
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .FirstOrDefaultAsync(ct);

        if (row?.Series is null || string.IsNullOrEmpty(row.RootPath))
        {
            return null;
        }

        var file = row.File;
        var absolute = LibraryPaths.Resolve(row.RootPath, file.RelativePath);
        if (absolute is null || StampAndSizeOf(absolute) is not var (stamp, size))
        {
            logger.LogWarning("Chapter {ChapterId} file is missing: {Path}", chapterId, file.RelativePath);
            return null;
        }

        var info = (await archives.GetAsync(file.Id, size, stamp, absolute, ct)).WithMarks(file.ChapterMarks);
        if (info.Pages.Count == 0)
        {
            return null;
        }

        var (start, count) = SliceBounds(info, row.Chapter.Number, row.SharesFile);

        var marksTag = ChapterMarks.TagOf(file.ChapterMarks);
        var pageSlice = new PageSlice(chapterId, file.Id, absolute, size, info.Pages, start, count, stamp, marksTag);
        archives.SetPageSlice(chapterId, pageSlice, row.Series.Id, row.Series.RootFolderId, generation);

        return new ChapterSlice(
            row.Chapter, row.Series, file.Id, absolute, size, info.Pages, start, count, stamp, EdgeKeyOf(info, start, count),
            info.Entries, file.Tier, marksTag);
    }

    /// <summary>Just what serving one page or thumbnail needs: no Chapter or Series entity.</summary>
    public record PageSlice(
        int ChapterId,
        int ChapterFileId,
        string ArchivePath,
        long ArchiveSize,
        IReadOnlyList<string> Pages,
        int StartPage,
        int PageCount,
        long ArchiveStamp = 0,
        string MarksTag = "")
    {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);
    }

    /// <inheritdoc cref="ReaderArchiveCache.EnhancedPageServed"/>
    public void EnhancedPageServed(PageSlice slice) => archives.EnhancedPageServed(slice.ArchivePath);

    /// <summary>
    /// <see cref="SliceAsync"/> for the page, thumbnail and OPDS page endpoints, which run hundreds
    /// of times per chapter and read nothing off the chapter or series. Projects the few columns
    /// those need instead of materialising every Series column and its JSON converters per page.
    /// Same null cases as <see cref="SliceAsync"/>.
    /// </summary>
    public async Task<PageSlice?> PageSliceAsync(int chapterId, CancellationToken ct)
    {
        var scope = db.Scope;
        var allFolders = scope.Unrestricted || scope.AllRootFolders;
        var canCheckCache = allFolders || (currentUser is { IsAuthenticated: true } && currentUser.UserId == scope.UserId);

        if (canCheckCache && archives.TryGetPageSlice(chapterId, out var cached))
        {
            if (!allFolders && !(currentUser!.AllRootFolders || currentUser.RootFolderIds.Contains(cached.RootFolderId)))
            {
                return null;
            }

            if (StampAndSizeOf(cached.Slice.ArchivePath) is { } current &&
                current.Stamp == cached.Slice.ArchiveStamp &&
                current.Size == cached.Slice.ArchiveSize)
            {
                return cached.Slice;
            }

            archives.InvalidatePageSlice(chapterId);
        }

        var generation = archives.InvalidationGeneration;
        var row = await db.Chapters
            .AsNoTracking()
            .Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => new
            {
                c.SeriesId,
                c.Number,
                File = c.ChapterFile == null
                    ? null
                    : new { c.ChapterFile.Id, c.ChapterFile.RelativePath, c.ChapterFile.Size, c.ChapterFile.ChapterMarks },
                RootFolderId = c.Series!.RootFolderId,
                RootPath = c.Series!.RootFolder!.Path,
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .FirstOrDefaultAsync(ct);

        if (row?.File is not { } file || string.IsNullOrEmpty(row.RootPath))
        {
            return null;
        }

        var absolute = LibraryPaths.Resolve(row.RootPath, file.RelativePath);
        if (absolute is null || StampAndSizeOf(absolute) is not var (stamp, size))
        {
            logger.LogWarning("Chapter {ChapterId} file is missing: {Path}", chapterId, file.RelativePath);
            return null;
        }

        var info = (await archives.GetAsync(file.Id, size, stamp, absolute, ct)).WithMarks(file.ChapterMarks);
        if (info.Pages.Count == 0)
        {
            return null;
        }

        var (start, count) = SliceBounds(info, row.Number, row.SharesFile);
        var slice = new PageSlice(chapterId, file.Id, absolute, size, info.Pages, start, count, stamp,
            ChapterMarks.TagOf(file.ChapterMarks));
        archives.SetPageSlice(chapterId, slice, row.SeriesId, row.RootFolderId, generation);
        return slice;
    }

    /// <summary>The size comes from the disk, not the row, which is behind until a rescan when the file was replaced outside Maki.</summary>
    private static (long Stamp, long Size)? StampAndSizeOf(string absolutePath)
    {
        var info = new FileInfo(absolutePath);
        return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    /// <summary>
    /// The same resolution for a whole set of chapters, in one query.
    /// <para>
    /// The OPDS feed needs a page count for every chapter it lists — OPDS-PSE has no way to
    /// express a chapter of unknown length — and calling <see cref="SliceAsync"/> per row would be
    /// one database round-trip per entry on a feed page. Archive reads still happen per chapter,
    /// but those go through <see cref="ReaderArchiveCache"/> and are warm after the first render.
    /// </para>
    /// <para>
    /// Chapters with no file, a file missing from disk, or an unreadable archive are absent from
    /// the result rather than present with a zero count: the feed drops them instead of offering a
    /// stream that would 404 on page 0.
    /// </para>
    /// </summary>
    public async Task<Dictionary<int, ChapterSlice>> SlicesAsync(
        IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        if (chapterIds.Count == 0)
        {
            return [];
        }

        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => EF.Parameter(chapterIds).Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => new
            {
                Chapter = c,
                File = c.ChapterFile!,
                Series = c.Series,
                RootPath = c.Series!.RootFolder!.Path,
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .ToListAsync(ct);

        var slices = new Dictionary<int, ChapterSlice>();
        foreach (var row in rows)
        {
            if (row.Series is null || string.IsNullOrEmpty(row.RootPath))
            {
                continue;
            }

            var absolute = LibraryPaths.Resolve(row.RootPath, row.File.RelativePath);
            if (absolute is null || StampAndSizeOf(absolute) is not var (stamp, size))
            {
                continue;
            }

            var info = (await archives.GetAsync(row.File.Id, size, stamp, absolute, ct)).WithMarks(row.File.ChapterMarks);
            if (info.Pages.Count == 0)
            {
                continue;
            }

            var (start, count) = SliceBounds(info, row.Chapter.Number, row.SharesFile);
            slices[row.Chapter.Id] = new ChapterSlice(
                row.Chapter, row.Series, row.File.Id, absolute, size, info.Pages, start, count, stamp,
                EdgeKeyOf(info, start, count), info.Entries, MarksTag: ChapterMarks.TagOf(row.File.ChapterMarks));
        }

        return slices;
    }

    /// <summary>What a feed entry needs of a chapter's slice: its file, version and page range.</summary>
    public sealed record FeedSlice(int ChapterFileId, string ArchivePath, long ArchiveSize, int StartPage, int PageCount, long ArchiveStamp)
    {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);
    }

    /// <summary>How many archives <see cref="FeedSlicesAsync"/> opens at once.</summary>
    internal const int FeedReadParallelism = 4;

    /// <summary>Coarse filesystems (FAT, SMB) round write times to two seconds.</summary>
    private static readonly TimeSpan FileTimeSlack = TimeSpan.FromSeconds(2);

    private static DateTime Latest(DateTime added, DateTime? measured, DateTime? converted, DateTime? replaced)
    {
        var latest = DateTime.SpecifyKind(added, DateTimeKind.Utc);
        foreach (var at in (ReadOnlySpan<DateTime?>)[measured, converted, replaced])
        {
            if (at is { } value && value > latest)
            {
                latest = DateTime.SpecifyKind(value, DateTimeKind.Utc);
            }
        }

        return latest;
    }

    /// <summary>
    /// <see cref="SlicesAsync"/> for an OPDS feed, which needs only each chapter's file, version and page
    /// range. A file backing one chapter is read whole, so its stored page count
    /// (<see cref="ChapterFile.SplitPageCount"/> or <see cref="ChapterFile.PageCount"/>) answers without
    /// opening it, as Komga's book list does, while the file on disk still has the size its row records and was not written after Maki last recorded it; a
    /// cold feed of a long series otherwise opened every archive on it one after another. The rest (a volume's chapters, a file never measured) are read through
    /// <see cref="ReaderArchiveCache"/>, a few at a time. Same drops as <see cref="SlicesAsync"/>, except
    /// that a file with a stored count is not opened to see whether it reads.
    /// </summary>
    public async Task<Dictionary<int, FeedSlice>> FeedSlicesAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        if (chapterIds.Count == 0)
        {
            return [];
        }

        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => new
            {
                c.Id,
                c.Number,
                FileId = c.ChapterFile!.Id,
                c.ChapterFile.RelativePath,
                c.ChapterFile.Size,
                Pages = c.ChapterFile.SplitPageCount ?? c.ChapterFile.PageCount,
                c.ChapterFile.DateAdded,
                c.ChapterFile.MeasuredAtUtc,
                // A check that skipped the file wrote nothing, so only a conversion vouches for the count.
                ConvertedAtUtc = c.ChapterFile.OriginalImageFormat != null ? c.ChapterFile.ConversionCheckedAtUtc : null,
                c.ChapterFile.ReplacedAtUtc,
                c.ChapterFile.ChapterMarks,
                RootPath = c.Series!.RootFolder!.Path,
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .ToListAsync(ct);

        var slices = new Dictionary<int, FeedSlice>();
        var misses = new List<(int Id, decimal? Number, int FileId, long Size, bool SharesFile, string Path, long Stamp, string? Marks)>();
        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.RootPath) ||
                LibraryPaths.Resolve(row.RootPath, row.RelativePath) is not { } absolute ||
                new FileInfo(absolute) is not { Exists: true } info)
            {
                continue;
            }

            // The stored count describes the file Maki last wrote or measured; one of another size, or
            // written since, is read.
            var stamp = info.LastWriteTimeUtc.Ticks;
            var recorded = Latest(row.DateAdded, row.MeasuredAtUtc, row.ConvertedAtUtc, row.ReplacedAtUtc);
            if (!row.SharesFile && row.ChapterMarks is null && row.Pages is > 0 and var pages && info.Length == row.Size &&
                info.LastWriteTimeUtc <= recorded + FileTimeSlack)
            {
                slices[row.Id] = new FeedSlice(row.FileId, absolute, row.Size, 0, pages, stamp);
            }
            else
            {
                misses.Add((row.Id, row.Number, row.FileId, info.Length, row.SharesFile, absolute, stamp, row.ChapterMarks));
            }
        }

        var read = new ConcurrentDictionary<int, FeedSlice>();
        await Parallel.ForEachAsync(misses,
            new ParallelOptions { MaxDegreeOfParallelism = FeedReadParallelism, CancellationToken = ct },
            async (miss, token) =>
            {
                var info = (await archives.GetAsync(miss.FileId, miss.Size, miss.Stamp, miss.Path, token)).WithMarks(miss.Marks);
                if (info.Pages.Count > 0)
                {
                    var (start, count) = SliceBounds(info, miss.Number, miss.SharesFile);
                    read[miss.Id] = new FeedSlice(miss.FileId, miss.Path, miss.Size, start, count, miss.Stamp);
                }
            });

        foreach (var (id, slice) in read)
        {
            slices[id] = slice;
        }

        return slices;
    }

    /// <summary>
    /// The archive version behind each chapter the caller can see that has a file record, for a
    /// device checking whether the chapters it saved offline are still current. Same filters and
    /// same version as <see cref="SliceAsync"/>, but one query and one stat per file: the archive
    /// itself is not opened. A null version means the file cannot be read right now (an unmounted
    /// root, a failed stat): the chapter is still the caller's, so the device must keep its copy.
    /// </summary>
    public async Task<List<(int ChapterId, int ChapterFileId, string? ArchiveVersion, string MarksTag)>> ArchiveVersionsAsync(
        IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        if (chapterIds.Count == 0)
        {
            return [];
        }

        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => new
            {
                c.Id,
                FileId = c.ChapterFile!.Id,
                c.ChapterFile.RelativePath,
                c.ChapterFile.Size,
                c.ChapterFile.ChapterMarks,
                RootPath = c.Series!.RootFolder!.Path,
            })
            .ToListAsync(ct);

        var stamps = new Dictionary<int, long?>();
        var versions = new List<(int, int, string?, string)>();
        foreach (var row in rows)
        {
            if (!stamps.TryGetValue(row.FileId, out var stamp))
            {
                stamp = !string.IsNullOrEmpty(row.RootPath) && LibraryPaths.Resolve(row.RootPath, row.RelativePath) is { } absolute
                    ? StampOf(absolute)
                    : null;
                stamps[row.FileId] = stamp;
            }

            versions.Add((row.Id, row.FileId, stamp is { } known ? ArchiveVersionOf(row.Size, known) : null, ChapterMarks.TagOf(row.ChapterMarks)));
        }

        return versions;
    }

    /// <summary>The file's write time in ticks, or null when it is not on disk. One stat, shared with the existence check.</summary>
    private static long? StampOf(string absolute)
    {
        var info = new FileInfo(absolute);
        return info.Exists ? info.LastWriteTimeUtc.Ticks : null;
    }

    /// <summary>One page of a resolved slice, or null when it cannot be read. See <see cref="ReaderArchiveCache.OpenPageAsync"/>.</summary>
    public Task<Stream?> OpenPageAsync(ChapterSlice slice, string entryName, CancellationToken ct) =>
        archives.OpenPageAsync(slice.ArchivePath, entryName, ct);

    /// <inheritdoc cref="OpenPageAsync(ChapterSlice, string, CancellationToken)"/>
    public Task<Stream?> OpenPageAsync(PageSlice slice, string entryName, CancellationToken ct) =>
        archives.OpenPageAsync(slice.ArchivePath, entryName, ct);

    /// <summary>
    /// The page range a chapter occupies. A volume/compilation CBZ backs several chapters, and
    /// the only ground truth for where each begins is the chapter markers embedded in the page
    /// names, or the marks somebody set by hand, which hold even when one chapter is left on the file. When those markers don't name this chapter the whole archive is served rather than
    /// a guessed range — showing extra pages is recoverable, silently skipping them is not.
    /// </summary>
    internal static (int Start, int Count) SliceBounds(
        ReaderArchiveCache.ArchiveInfo info, decimal? chapterNumber, bool sharesFile)
    {
        if ((!sharesFile && !info.Marked) || chapterNumber is not { } number || info.Boundaries.Count == 0)
        {
            return (0, info.Pages.Count);
        }

        var index = -1;
        for (var i = 0; i < info.Boundaries.Count; i++)
        {
            if (info.Boundaries[i].Chapter != number)
            {
                continue;
            }

            if (index >= 0)
            {
                // The chapter's markers are not contiguous — its pages appear in two or more runs
                // (interleaved or out-of-order scanlation names). Any single range would silently
                // drop the other runs, which is the one failure this whole method exists to avoid,
                // so fall back to serving the archive whole.
                return (0, info.Pages.Count);
            }

            index = i;
        }

        if (index < 0)
        {
            return (0, info.Pages.Count);
        }

        var start = info.Boundaries[index].PageIndex;
        var end = index + 1 < info.Boundaries.Count ? info.Boundaries[index + 1].PageIndex : info.Pages.Count;
        return (start, Math.Max(0, end - start));
    }

    /// <summary>
    /// The previous/next downloaded chapter of the same series and language, skipping chapters with
    /// Wanted off (a special that came inside a volume file) the way Continue reading does; on a None
    /// series every switch is off, so there they all count, and so does a whole volume, whose switch is
    /// always off. The open chapter always keeps its place, with or without a file. Chapters that open
    /// the same whole file as this one are passed over: Next would show the same pages from the start.
    /// </summary>
    public async Task<(int? Previous, int? Next)> NeighboursAsync(Chapter chapter, CancellationToken ct)
    {
        var unmonitored = await db.Series
            .AsNoTracking()
            .Where(s => s.Id == chapter.SeriesId)
            .Select(s => s.MonitorNewItems == NewChapterMonitorMode.None)
            .FirstOrDefaultAsync(ct);
        var siblings = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == chapter.SeriesId && c.Language == chapter.Language
                && (c.Id == chapter.Id || (c.ChapterFileId != null &&
                    (unmonitored || c.Wanted || (c.Number == null && !c.IsOneShot && c.Volume != null)))))
            .Select(c => new { c.Id, c.Number, c.Volume, c.IsOneShot, c.ChapterFileId })
            .ToListAsync(ct);
        var sharing = siblings
            .Where(c => c.Id != chapter.Id && c.ChapterFileId is not null && c.ChapterFileId == chapter.ChapterFileId)
            .Select(c => c.Id)
            .ToList();
        var samePages = await SamePagesAsync(chapter.Id, sharing, ct);
        var ordered = ChapterOrder.Sort(
                siblings.Where(c => !samePages.Contains(c.Id)), c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id,
                await SeriesFinishRule.NumbersRestartAsync(db, chapter.SeriesId, ct))
            .Select(c => c.Id)
            .ToList();
        var at = ordered.IndexOf(chapter.Id);
        return at < 0
            ? (null, null)
            : (at > 0 ? ordered[at - 1] : null,
                at + 1 < ordered.Count ? ordered[at + 1] : null);
    }

    /// <summary>
    /// Which of <paramref name="sharing"/>, chapters on the same file as <paramref name="chapterId"/>, open
    /// the whole file as it does: a volume whose page names don't say where each chapter starts.
    /// </summary>
    private async Task<HashSet<int>> SamePagesAsync(int chapterId, IReadOnlyCollection<int> sharing, CancellationToken ct)
    {
        if (sharing.Count == 0)
        {
            return [];
        }

        var slices = await SlicesAsync([chapterId, .. sharing], ct);
        return slices.TryGetValue(chapterId, out var own) && own.IsWholeFile
            ? [.. sharing.Where(id => slices.TryGetValue(id, out var other) && other.IsWholeFile)]
            : [];
    }

    /// <summary>
    /// Up to <paramref name="each"/> readable chapters on each side of <paramref name="chapter"/> in
    /// reading order, nearest first, leaving out any <paramref name="usable"/> turns down. The nearest
    /// candidates on both sides resolve in one <see cref="SlicesAsync"/>; a side only asks again when
    /// some of them could not be read or used. Only the nearest <see cref="NearbyScanFactor"/> times
    /// <paramref name="each"/> chapters on a side are tried, so a series whose older files are gone
    /// does not cost a query and an archive open per chapter.
    /// </summary>
    private const int NearbyScanFactor = 4;

    public async Task<(List<ChapterSlice> Before, List<ChapterSlice> After)> NearbySlicesAsync(
        Chapter chapter, int each, Func<ChapterSlice, bool> usable, CancellationToken ct)
    {
        var ordered = await ReadingOrderAsync(chapter, ct);
        var at = ordered.IndexOf(chapter.Id);
        if (at < 0)
        {
            return ([], []);
        }

        var reach = each * NearbyScanFactor;
        var before = ordered[Math.Max(0, at - reach)..at];
        before.Reverse();
        var after = ordered[(at + 1)..Math.Min(ordered.Count, at + 1 + reach)];
        var found = (Before: new List<ChapterSlice>(), After: new List<ChapterSlice>());
        var (b, a) = (0, 0);
        while ((found.Before.Count < each && b < before.Count) || (found.After.Count < each && a < after.Count))
        {
            var askBefore = before.Skip(b).Take(each - found.Before.Count).ToList();
            var askAfter = after.Skip(a).Take(each - found.After.Count).ToList();
            b += askBefore.Count;
            a += askAfter.Count;
            var slices = await SlicesAsync([.. askBefore, .. askAfter], ct);
            found.Before.AddRange(askBefore.Select(slices.GetValueOrDefault).OfType<ChapterSlice>().Where(usable));
            found.After.AddRange(askAfter.Select(slices.GetValueOrDefault).OfType<ChapterSlice>().Where(usable));
        }

        return found;
    }

    /// <summary>
    /// What <see cref="NearbySlicesAsync"/> answers, worked out over slices already resolved in reading
    /// order (null where a chapter cannot be read), for a caller that holds a whole series. The two
    /// must agree, or the background credit scan and the reader compare against different chapters.
    /// </summary>
    internal static (List<ChapterSlice> Before, List<ChapterSlice> After) NearbyOf(
        IReadOnlyList<ChapterSlice?> ordered, int at, int each, Func<ChapterSlice, bool> usable)
    {
        var reach = each * NearbyScanFactor;
        var before = new List<ChapterSlice>();
        for (var i = at - 1; i >= Math.Max(0, at - reach) && before.Count < each; i--)
        {
            if (ordered[i] is { } slice && usable(slice))
            {
                before.Add(slice);
            }
        }

        var after = new List<ChapterSlice>();
        for (var i = at + 1; i < Math.Min(ordered.Count, at + 1 + reach) && after.Count < each; i++)
        {
            if (ordered[i] is { } slice && usable(slice))
            {
                after.Add(slice);
            }
        }

        return (before, after);
    }

    /// <summary>The downloaded chapters of the chapter's series and language, in reading order.</summary>
    private Task<List<int>> ReadingOrderAsync(Chapter chapter, CancellationToken ct) =>
        ReadingOrderAsync(chapter.SeriesId, chapter.Language, ct);

    /// <summary>The downloaded chapters of a series in one language, in reading order.</summary>
    public async Task<List<int>> ReadingOrderAsync(int seriesId, string language, CancellationToken ct)
    {
        var siblings = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.Language == language && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume, c.IsOneShot })
            .ToListAsync(ct);

        var byVolume = await SeriesFinishRule.NumbersRestartAsync(db, seriesId, ct);
        return [.. ChapterOrder.Sort(siblings, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume).Select(c => c.Id)];
    }

    /// <summary>
    /// Whose reading this service is recording, taken from the context's own <see cref="DataScope"/> —
    /// deliberately the same object the global query filters read, so the rows this writes and the rows
    /// it can see can never disagree about who owns them. Set by <c>CurrentUserMiddleware</c> for a
    /// normal request and by <c>OpdsController</c> after it resolves a feed token, which is why this
    /// works for both the built-in reader and OPDS page streaming.
    /// </summary>
    private int UserId => db.Scope.UserId;

    public async Task<ChapterProgress?> ProgressAsync(int chapterId, CancellationToken ct) =>
        await db.ChapterProgress.AsNoTracking().FirstOrDefaultAsync(p => p.ChapterId == chapterId, ct);

    /// <summary>
    /// Where the reader opens: the saved page, or the start for a finished chapter. A position past
    /// the end belongs to an earlier, longer file that was since replaced; handing it back would
    /// open on page one while the write-back clamps it to the last page and marks the chapter read.
    /// A finished chapter left partway in the pass that began at <paramref name="reread"/> resumes too.
    /// </summary>
    public static int ResumePageFor(ChapterProgress? saved, int pageCount, DateTime? reread = null) =>
        saved is null || (saved.Completed && !RereadPass.IsPartRead(saved, reread)) || !IsPageInRange(saved.PageIndex, pageCount)
            ? 0
            : saved.PageIndex;

    /// <summary>How far down the resume page the strip opens, only where <see cref="ResumePageFor"/> keeps the saved page.</summary>
    public static double ResumeOffsetFor(ChapterProgress? saved, int pageCount, DateTime? reread = null) =>
        saved is not null && (!saved.Completed || RereadPass.IsPartRead(saved, reread)) && IsPageInRange(saved.PageIndex, pageCount)
            ? ClampOffset(saved.PageOffset)
            : 0;

    /// <summary>A reported offset within a page, as stored: a share from 0 to 1, and 0 for anything unusable.</summary>
    public static double ClampOffset(double? offset) =>
        offset is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    public static bool IsPageInRange(int pageIndex, int pageCount) => pageIndex >= 0 && pageIndex < pageCount;

    /// <summary>
    /// A single report may not carry more reading time than this, however long the client says it
    /// was away. The built-in reader heartbeats every minute, so anything near this is already a
    /// client that lost connectivity mid-chapter; past it, it is a broken or hostile one, and an
    /// unbounded number here would let one request write an arbitrary figure into Rewind.
    /// </summary>
    private const int MaxSecondsPerReport = 900;

    /// <summary>
    /// How many unreported seconds a chapter may bank before they are appended to the stats log.
    /// Trades row count against how precisely the reading is dated: at five minutes a long sitting
    /// costs a dozen rows an hour and nothing lands in the wrong day.
    /// </summary>
    private const int ReadingTimeFlushSeconds = 300;

    /// <summary>
    /// A client's reading-time report: a <em>delta</em> of active seconds since its last one (never
    /// a total, which is why it is clamped rather than trusted), and whether the sitting just ended.
    /// <para>
    /// <see cref="Final"/> is what keeps an abandoned chapter honest. The banking threshold assumes
    /// another report is coming; when the reader closes the tab or walks away from a chapter it
    /// never finishes, none is, and the remainder would sit unreported until the chapter was
    /// completed — possibly never. A sitting ending is rare enough that flushing it unconditionally
    /// costs nothing in rows.
    /// </para>
    /// </summary>
    public readonly record struct TimeReport(int Seconds, bool Final)
    {
        /// <summary>No time observed: what every path that is not the built-in reader reports.</summary>
        public static TimeReport None => new(0, false);
    }

    /// <summary>
    /// Records the reader's position. <paramref name="pageIndex"/> is absolute (never a delta),
    /// so a debounced client may retry or reorder writes freely. Returns true when the chapter
    /// crossed into completion on this call.
    /// <para>
    /// Only the built-in reader reports a non-empty <paramref name="time"/> — see
    /// <see cref="ChapterProgress.ReadSeconds"/> for why OPDS cannot.
    /// </para>
    /// <para>
    /// Retries once on a lost insert race. The built-in reader debounces to a single writer, but
    /// OPDS page streaming does not: a reading app that prefetches several pages at once fires
    /// several of these concurrently for a chapter with no row yet, they all miss the read below,
    /// and they all insert. One wins on the unique index over <c>ChapterId</c> and the rest would
    /// otherwise throw away the position they were recording. The retry re-reads and updates the
    /// row the winner created.
    /// </para>
    /// <para>
    /// <paramref name="clientTime"/> and <paramref name="opId"/> come from a write that may have been
    /// queued offline and replayed. A known <paramref name="opId"/> is acknowledged without changing
    /// anything. A <paramref name="clientTime"/> older than the row's last change adds its time and
    /// its completion but leaves the position alone; otherwise it dates the write.
    /// </para>
    /// </summary>
    public async Task<bool> SaveProgressAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, CancellationToken ct, DateTime? clientTime = null, string? opId = null, double? pageOffset = null)
    {
        try
        {
            return await SaveProgressCoreAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            logger.LogDebug("Progress insert for chapter {ChapterId} lost a race, retrying",
                slice.Chapter.Id);
            db.ChangeTracker.Clear();
            return await SaveProgressCoreAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct);
        }
    }

    /// <summary>How many applied op ids a progress row remembers. See <see cref="ChapterProgress.RecentOpIds"/>.</summary>
    internal const int RecentOpIdLimit = 32;

    internal const int MaxOpIdLength = 64;

    /// <summary>How far back a queued write may date itself. Older claims are pinned to this.</summary>
    internal static readonly TimeSpan MaxClientTimeAge = TimeSpan.FromDays(30);

    public static bool IsValidOpId(string? opId) =>
        opId is null || (opId.Length is > 0 and <= MaxOpIdLength && !opId.Any(char.IsWhiteSpace));

    /// <summary>A client's claim of when a write happened, in UTC and inside the accepted window.</summary>
    internal static DateTime ClampClientTime(DateTime clientTime, DateTime now)
    {
        var utc = clientTime.Kind switch
        {
            DateTimeKind.Local => clientTime.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(clientTime, DateTimeKind.Utc),
            _ => clientTime
        };
        var floor = now - MaxClientTimeAge;
        return utc < floor ? floor : utc > now ? now : utc;
    }

    private static bool HasOpId(ChapterProgress row, string opId) =>
        row.RecentOpIds is { } ids && ids.Split(' ').Contains(opId, StringComparer.Ordinal);

    private static void RememberOpId(ChapterProgress row, string? opId)
    {
        if (opId is null)
        {
            return;
        }

        var ids = (row.RecentOpIds ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        ids.Add(opId);
        row.RecentOpIds = string.Join(' ', ids.Skip(Math.Max(0, ids.Count - RecentOpIdLimit)));
    }

    /// <summary>The page that is actually stored for a reported one: inside the chapter's own slice.</summary>
    public static int ClampPage(int pageIndex, int pageCount) =>
        Math.Clamp(pageIndex, 0, Math.Max(0, pageCount - 1));

    private async Task<bool> SaveProgressCoreAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, DateTime? clientTime, string? opId, double? pageOffset, CancellationToken ct)
    {
        if (await WriteProgressAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct)
            is not { } written)
        {
            return false;
        }

        var chapter = slice.Chapter;
        if (!written.Stale)
        {
            queueBump?.Notify(chapter.SeriesId, chapter.Id);
        }

        // Only the save that flipped the row gets here, and only once its write has committed.
        if (written.JustCompleted)
        {
            var last = await CompleteSamePagesAsync(slice, written.At, written.Reread, CancellationToken.None);
            await OnChapterCompletedAsync(slice.Series, last, written.At, CancellationToken.None);
            await ArmRatingCheckpointAsync(slice.Series, last);
            prepareAhead?.Nudge();
        }
        else if (written.ReadAgain)
        {
            var last = await CompleteSamePagesAsync(slice, written.At, written.Reread, CancellationToken.None);
            await OnChapterReadAgainAsync(slice.Series, last, written.At, CancellationToken.None);
            prepareAhead?.Nudge();
        }

        if (written is { Reread: { } start } && (written.JustCompleted || written.ReadAgain))
        {
            await EndRereadAsync(chapter.SeriesId, start, CancellationToken.None);
        }

        return written.JustCompleted;
    }

    /// <summary>
    /// Reading a volume whose page names don't say where each chapter starts reads every chapter on it,
    /// so the others are finished with the one that was open. They are ticked off in bulk: one sitting,
    /// one read counted. In a pass begun at <paramref name="reread"/> the ones read before it are read
    /// again with it and only their date moves. Returns the furthest chapter read. A failure costs the
    /// others their tick and nothing else.
    /// </summary>
    private async Task<Chapter> CompleteSamePagesAsync(ChapterSlice slice, DateTime at, DateTime? reread, CancellationToken ct)
    {
        var chapter = slice.Chapter;
        if (!slice.IsWholeFile)
        {
            return chapter;
        }

        try
        {
            var sharing = await db.Chapters.AsNoTracking()
                .Where(c => c.ChapterFileId == slice.ChapterFileId && c.Id != chapter.Id && c.Language == chapter.Language)
                .ToListAsync(ct);
            var same = await SamePagesAsync(chapter.Id, sharing.Select(c => c.Id).ToList(), ct);
            if (same.Count == 0)
            {
                return chapter;
            }

            var rows = await db.ChapterProgress.Where(p => same.Contains(p.ChapterId)).ToDictionaryAsync(p => p.ChapterId, ct);
            foreach (var other in sharing.Where(c => same.Contains(c.Id)))
            {
                if (!rows.TryGetValue(other.Id, out var row))
                {
                    row = new ChapterProgress { SeriesId = other.SeriesId, ChapterId = other.Id, StartedAt = at };
                    db.ChapterProgress.Add(row);
                }
                else if (row is { Completed: true, Watched: false } && reread is not null && at > reread &&
                         !RereadPass.Counts(row.CompletedAt, reread))
                {
                    row.CompletedAt = at;
                    continue;
                }
                else if (row is { Completed: true, Watched: false } || row.UpdatedAt > at)
                {
                    continue;
                }

                row.PageIndex = slice.PageCount - 1;
                row.PageCount = slice.PageCount;
                row.Completed = true;
                row.CompletedAt = at;
                row.BulkMarked = true;
                row.Watched = false;
                row.External = false;
                row.UnreadAt = null;
                row.UpdatedAt = at;
            }

            await db.SaveChangesAsync(ct);
            var byVolume = await SeriesFinishRule.NumbersRestartAsync(db, chapter.SeriesId, ct);
            return sharing.Where(c => same.Contains(c.Id)).Append(chapter)
                .MaxBy(c => (VolumeNumbering.PartOf(c.Number, c.Volume, byVolume), c.Number ?? decimal.MinValue, c.Volume ?? int.MinValue))!;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Finishing the other chapters on file {FileId} failed", slice.ChapterFileId);
            db.ChangeTracker.Clear();
            return chapter;
        }
    }

    /// <param name="Reread">When the pass this finish belongs to began, or null outside one.</param>
    /// <param name="ReadAgain">A chapter finished before that pass was finished again in it.</param>
    private readonly record struct WrittenProgress(DateTime At, bool Stale, bool JustCompleted, DateTime? Reread, bool ReadAgain);

    /// <summary>
    /// Reads, changes and commits the progress row in one write transaction. Null when the op id was
    /// already applied, or the chapter starts moved under the slice.
    /// <para>
    /// BEGIN IMMEDIATE takes SQLite's write lock before the read, so two saves of one chapter (the
    /// reader's tab-hide flush next to a write still in flight) run one after the other: the second
    /// reads what the first committed, and only one of them sees the chapter complete. A deferred
    /// transaction would fail the read-to-write upgrade with SQLITE_BUSY instead of waiting.
    /// </para>
    /// </summary>
    private async Task<WrittenProgress?> WriteProgressAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, DateTime? clientTime, string? opId, double? pageOffset, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
            : null;

        var chapter = slice.Chapter;
        // Marked again since the slice was read: the page number belongs to the old cut.
        var marks = await db.Chapters.Where(c => c.Id == chapter.Id).Select(c => c.ChapterFile!.ChapterMarks).FirstOrDefaultAsync(ct);
        if (ChapterMarks.TagOf(marks) != slice.MarksTag)
        {
            return null;
        }

        var row = await db.ChapterProgress.FirstOrDefaultAsync(p => p.ChapterId == chapter.Id, ct);
        if (row is not null && opId is not null && HasOpId(row, opId))
        {
            return null;
        }

        var at = clientTime is { } claimed ? ClampClientTime(claimed, DateTime.UtcNow) : DateTime.UtcNow;
        // Made offline before the row's latest change: read further elsewhere, or marked unread since.
        var stale = clientTime is not null && row is not null && at < row.UpdatedAt;
        // A watched row is deliberately not "already completed" here: it was ticked off without
        // being read, so finishing it must fire the completion branch below and become a genuine
        // read. Once Watched clears, the flag is sticky again and a re-read emits nothing.
        var wasCompleted = row is { Completed: true, Watched: false };
        var wasUnread = row?.UnreadAt is not null;

        if (row is null)
        {
            row = new ChapterProgress
            {
                SeriesId = chapter.SeriesId,
                ChapterId = chapter.Id,
                StartedAt = at
            };
            db.ChapterProgress.Add(row);
        }

        // A watched row stays ticked off while it is merely opened: a reader that
        // saves a position without finishing and an OPDS app that prefetches pages are not reads. Only a
        // save that completes the chapter (last page or an explicit completed) turns it into one.
        var finishing = completed ?? ClampPage(pageIndex, slice.PageCount) >= slice.PageCount - 1;
        var stillWatched = row.Watched && !finishing;

        // A stale write keeps only its time and its completion, and not a completion that a
        // mark-unread made after it has taken back. Its position is older than the stored one.
        var applies = !stillWatched && (!stale || (finishing && !(row.UnreadAt > at)));
        if (!stale)
        {
            // The resume position is free to move backwards; completion is not.
            row.PageIndex = ClampPage(pageIndex, slice.PageCount);
            row.PageOffset = ClampOffset(pageOffset);
            row.UpdatedAt = at;
        }

        if (!stale || applies)
        {
            row.PageCount = slice.PageCount;
        }

        if (applies)
        {
            // A watched tick is not a start: the first genuine read dates the series, not the tick.
            if (row.Watched)
            {
                row.StartedAt = at;
            }

            // An explicit false never un-completes a finished row; only marking unread does that.
            row.Completed = row.Completed || finishing;
            // Read here, so it is no longer external, deliberately un-read, or merely watched.
            row.External = false;
            row.UnreadAt = null;
            row.Watched = false;
        }

        var justCompleted = applies && row.Completed && !wasCompleted;
        if (applies && row.Completed && finishing)
        {
            row.BulkMarked = false;
        }

        // Set here rather than left to MakiDbContext: a queued write dates the read to when it
        // happened, and a watched row's Completed never went false for the context to notice.
        var reread = applies && finishing ? await RereadPass.StartAsync(db, chapter.SeriesId, ct) : null;
        var readAgain = wasCompleted && reread is not null && at > reread && !RereadPass.Counts(row.CompletedAt, reread);
        if (justCompleted || readAgain)
        {
            row.CompletedAt = at;
        }

        // A one-shot has no number to raise the high-water mark to, so nothing absorbs a second
        // completion: CountedAt is the never-cleared token that it was counted once, and it commits
        // with its event so no later completion (after a mark-unread) can count it again. The same goes for a
        // chapter whose number comes back in the next volume, where the mark stands still.
        if (justCompleted && row.CountedAt is null && (chapter.Number is null || await CountsAloneAsync(chapter, wasUnread, ct)))
        {
            db.StatsEvents.Add(await progress.UnnumberedReadEventAsync(UserId, slice.Series.Id, slice.Series.Title, at, ct,
                Chapter.IsVolumeEntry(chapter) ? StatsEventType.VolumesRead : StatsEventType.ChaptersRead));
            row.CountedAt = DateTime.UtcNow;
        }

        var reportedSeconds = Math.Clamp(time.Seconds, 0, MaxSecondsPerReport);
        row.ReadSeconds += reportedSeconds;
        RememberOpId(row, opId);

        // Flush on completion too: the leftover under the threshold is time spent on this chapter,
        // and waiting for a threshold that will never be crossed again would lose it for good. The
        // threshold assumes another report is coming. On the write that says the sitting is over,
        // none is: a chapter left unfinished would otherwise hold its last few minutes until it
        // was completed, which for an abandoned one is never.
        if (justCompleted || readAgain || time.Final || row.ReadSeconds - row.ReportedSeconds >= ReadingTimeFlushSeconds)
        {
            // A replay dates only its own seconds: whatever else is banked was read live, after `at`.
            StageReadingTime(row, slice.Series, at, clientTime is null ? null : reportedSeconds);
        }

        var sessionStaged = await StageSessionAsync(slice.Series, reportedSeconds, justCompleted, at, ct);
        await SaveWithSessionAsync(sessionStaged, ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }

        return new WrittenProgress(at, stale, justCompleted, reread, readAgain);
    }

    /// <summary>
    /// Whether a numbered chapter just finished is counted on its own: the numbers start over in each volume, and
    /// it was not read in another language before.
    /// </summary>
    /// <param name="wasUnread">
    /// It had been marked unread. In the first volume the mark may have counted it then, before a second volume was
    /// listed or before chapters were counted this way, which left no <see cref="ChapterProgress.CountedAt"/>.
    /// </param>
    private async Task<bool> CountsAloneAsync(Chapter chapter, bool wasUnread, CancellationToken ct)
    {
        if (!await SeriesFinishRule.NumbersRestartAsync(db, chapter.SeriesId, ct) ||
            await db.ChapterProgress.AnyAsync(p => p.SeriesId == chapter.SeriesId && p.ChapterId != chapter.Id &&
                ((p.Completed && !p.Watched) || p.CountedAt != null) &&
                db.Chapters.Any(c => c.Id == p.ChapterId && c.Number == chapter.Number && c.Volume == chapter.Volume), ct))
        {
            return false;
        }

        if (!wasUnread ||
            chapter.Volume != await db.Chapters.Where(c => c.SeriesId == chapter.SeriesId && c.Number != null).MinAsync(c => c.Volume, ct))
        {
            return true;
        }

        var mark = await db.ReadingStates.Where(s => s.SeriesId == chapter.SeriesId).MaxAsync(s => (double?)s.MaxChapter, ct);
        return (double)chapter.Number!.Value > (mark ?? 0);
    }

    // Never fatal: a sitting is a side stat, so a failure here must not cost the progress write
    // or the completion events.
    private async Task<bool> StageSessionAsync(Series series, int seconds, bool completedChapter,
        DateTime now, CancellationToken ct)
    {
        if (seconds <= 0 && !completedChapter)
        {
            return false;
        }

        try
        {
            return await sessions.StageAsync(UserId, series, seconds, completedChapter, now, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Recording reading session for user {UserId} failed", UserId);
            DetachSessions();
            return false;
        }
    }

    /// <summary>
    /// One commit for the progress row, its reading time and the sitting. When the sitting was part
    /// of it and the save fails for any reason other than the insert race the caller retries, the
    /// sitting is dropped and the rest saved again.
    /// </summary>
    private async Task SaveWithSessionAsync(bool sessionStaged, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (sessionStaged && e is not OperationCanceledException &&
                                  !(e is DbUpdateException u && DbErrors.IsUniqueViolation(u)))
        {
            logger.LogWarning(e, "Recording reading session for user {UserId} failed", UserId);
            DetachSessions();
            await db.SaveChangesAsync(ct);
        }
    }

    private void DetachSessions()
    {
        foreach (var entry in db.ChangeTracker.Entries<ReadingSession>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Stages the chapter's unreported reading time for the stats log and marks it reported. The
    /// caller saves.
    /// </summary>
    private void StageReadingTime(ChapterProgress row, Series series, DateTime at, int? onlySeconds = null)
    {
        var unreported = row.ReadSeconds - row.ReportedSeconds;
        if (onlySeconds is { } own)
        {
            unreported = Math.Min(unreported, own);
        }

        if (unreported <= 0)
        {
            return;
        }

        row.ReportedSeconds += unreported;

        // KavitaSeriesId stays null: this event only ever comes from the built-in reader, so
        // the local series is always known and there is no unmatched row to aggregate under.
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ReadingTime,
            UserId = UserId,
            Timestamp = at,
            SeriesId = series.Id,
            SeriesKey = SeriesIdentity.For(series),
            SeriesTitle = series.Title,
            Value = unreported
        });
    }

    /// <summary>
    /// Marks chapters watched: ticked off without being read, for a run whose story the user
    /// already knows from the anime.
    /// <para>
    /// The row is <see cref="ChapterProgress.Completed"/> like any read, so every read count the UI
    /// shows stops calling these chapters unread. What it deliberately skips is
    /// <c>OnChapterCompletedAsync</c>: no <c>ChaptersRead</c> event, no reading time, no Kavita
    /// push. Those chapters were not read, and dating hundreds of them to the day the button was
    /// clicked is exactly the Rewind damage the Kavita read import already avoids.
    /// </para>
    /// <para>
    /// The high-water mark still has to rise, through
    /// <see cref="ReadingProgressService.ImportSilentAsync"/> — it is the baseline the next genuine
    /// read's delta is measured against, so leaving it at zero would make the first chapter read
    /// after a watched season emit a delta of hundreds.
    /// </para>
    /// <para>
    /// Rows already carrying real progress are left alone rather than downgraded: reading something
    /// is strictly more than having watched it, and a bulk tick over a range must not throw away a
    /// resume position inside it.
    /// </para>
    /// </summary>
    /// <param name="before">Takes what each changed row held, for <see cref="RestoreMarksAsync"/>.</param>
    public async Task<int> MarkWatchedAsync(IReadOnlyList<int> chapterIds, CancellationToken ct,
        List<ReadMark>? before = null)
    {
        if (chapterIds.Count == 0)
        {
            return 0;
        }

        var chapters = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id))
            .Select(c => new { c.Id, c.SeriesId, c.Number })
            .ToListAsync(ct);
        if (chapters.Count == 0)
        {
            return 0;
        }

        var ids = chapters.Select(c => c.Id).ToList();
        var existing = await db.ChapterProgress
            .Where(p => ids.Contains(p.ChapterId))
            .ToDictionaryAsync(p => p.ChapterId, ct);

        var now = DateTime.UtcNow;
        var updated = 0;
        var tickedTop = new Dictionary<int, double>();
        foreach (var chapter in chapters)
        {
            if (existing.TryGetValue(chapter.Id, out var row))
            {
                // Genuinely read already, and not merely watched: nothing to do. Re-flagging it
                // would move a real read out of the stats it has already been counted in.
                if (row is { Completed: true, Watched: false })
                {
                    continue;
                }

                before?.Add(ReadMark.Of(chapter.Id, now, row));
            }
            else
            {
                before?.Add(ReadMark.Of(chapter.Id, now, null));
                row = new ChapterProgress
                {
                    SeriesId = chapter.SeriesId,
                    ChapterId = chapter.Id,
                    StartedAt = now
                };
                db.ChapterProgress.Add(row);
            }

            row.Completed = true;
            row.Watched = true;
            // No page position was ever taken, matching the shape the Kavita import writes.
            row.PageIndex = 0;
            row.External = false;
            row.UnreadAt = null;
            row.UpdatedAt = now;
            updated++;
            if (chapter.Number is { } number &&
                (!tickedTop.TryGetValue(chapter.SeriesId, out var top) || (double)number > top))
            {
                tickedTop[chapter.SeriesId] = (double)number;
            }
        }

        if (updated == 0)
        {
            return 0;
        }

        await db.SaveChangesAsync(ct);

        // Once per series, not once per chapter: the recompute is a full pass over the series.
        var seriesIds = chapters.Select(c => c.SeriesId).Distinct().ToList();
        var titles = await db.Series
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title })
            .ToDictionaryAsync(s => s.Id, s => s.Title, ct);

        foreach (var seriesId in seriesIds)
        {
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(seriesId, ct);
            // Ticked chapters are usually not downloaded, and the recompute only sees file-backed
            // ones, so the mark would stay put and the next real read would absorb the season.
            maxChapter = Math.Max(maxChapter, tickedTop.GetValueOrDefault(seriesId));
            await progress.ImportSilentAsync(UserId, seriesId, kavitaSeriesId: null,
                titles.GetValueOrDefault(seriesId, string.Empty), maxChapter, maxVolume, ct);
        }

        return updated;
    }

    /// <summary>
    /// Bulk "mark read" from the chapter table. Silent, the same way <see cref="MarkWatchedAsync"/>
    /// is: ticking chapters off a table is not reading them today, so there is no
    /// <c>ChaptersRead</c> event and no reading time, and the mark rises through
    /// <see cref="ReadingProgressService.ImportSilentAsync"/> so the next genuine read counts one.
    /// Kavita still hears about it, with one push per series: it does not fill in the chapters before the one
    /// it is told about.
    /// <para>
    /// Page counts come from the file's measured count when the file backs only this chapter, and
    /// from the archive slice otherwise. A chapter with neither is skipped, like the reader would.
    /// </para>
    /// </summary>
    /// <param name="before">Takes what each changed row held, for <see cref="RestoreMarksAsync"/>.</param>
    public async Task<int> MarkReadAsync(IReadOnlyList<int> chapterIds, CancellationToken ct,
        List<ReadMark>? before = null)
    {
        if (chapterIds.Count == 0)
        {
            return 0;
        }

        var chapters = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => new
            {
                c.Id,
                c.SeriesId,
                c.Number,
                MeasuredPages = c.ChapterFile!.SplitPageCount ?? c.ChapterFile.PageCount,
                IsSlice = c.ChapterFile.ChapterMarks != null ||
                          db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .ToListAsync(ct);
        if (chapters.Count == 0)
        {
            return 0;
        }

        var ids = chapters.Select(c => c.Id).ToList();
        var existing = await db.ChapterProgress
            .Where(p => ids.Contains(p.ChapterId))
            .ToDictionaryAsync(p => p.ChapterId, ct);

        var needSlices = chapters
            .Where(c => !(existing.TryGetValue(c.Id, out var known) && known is { Completed: true, Watched: false }) &&
                        (c.IsSlice || c.MeasuredPages is not > 0))
            .Select(c => c.Id)
            .ToList();
        var slices = await SlicesAsync(needSlices, ct);
        foreach (var missing in needSlices.Where(id => !slices.ContainsKey(id)))
        {
            logger.LogWarning("Chapter {ChapterId} file is missing or unreadable, so it was not marked read", missing);
        }

        var now = DateTime.UtcNow;
        var read = 0;
        var changed = new HashSet<int>();
        var pushTo = new Dictionary<int, List<int>>();
        foreach (var chapter in chapters)
        {
            existing.TryGetValue(chapter.Id, out var row);
            if (row is { Completed: true, Watched: false })
            {
                read++;
                continue;
            }

            var pageCount = !chapter.IsSlice && chapter.MeasuredPages is > 0 and var measured
                ? measured
                : slices.GetValueOrDefault(chapter.Id)?.PageCount;
            if (pageCount is not > 0)
            {
                continue;
            }

            before?.Add(ReadMark.Of(chapter.Id, now, row));
            if (row is null)
            {
                row = new ChapterProgress
                {
                    SeriesId = chapter.SeriesId,
                    ChapterId = chapter.Id,
                    StartedAt = now
                };
                db.ChapterProgress.Add(row);
            }

            row.PageIndex = pageCount.Value - 1;
            row.PageCount = pageCount.Value;
            row.Completed = true;
            row.BulkMarked = true;
            row.Watched = false;
            row.External = false;
            row.UnreadAt = null;
            row.UpdatedAt = now;
            changed.Add(chapter.SeriesId);
            if (!pushTo.TryGetValue(chapter.SeriesId, out var toPush))
            {
                pushTo[chapter.SeriesId] = toPush = [];
            }

            toPush.Add(chapter.Id);

            read++;
        }

        if (changed.Count == 0)
        {
            return read;
        }

        await db.SaveChangesAsync(ct);

        var seriesRows = await db.Series
            .Where(s => changed.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.Incognito })
            .ToListAsync(ct);
        var titles = seriesRows.ToDictionary(s => s.Id, s => s.Title);

        foreach (var (seriesId, marked) in pushTo)
        {
            if (seriesRows.Any(s => s.Id == seriesId && s.Incognito == IncognitoMode.Full))
            {
                continue;
            }

            // Only a caller that takes what was there before can undo the mark.
            if (before is null)
            {
                kavitaPush.QueuePush(UserId, seriesId, marked);
            }
            else
            {
                kavitaPush.QueuePushAfterUndo(UserId, seriesId, marked);
            }
        }

        foreach (var seriesId in changed)
        {
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(seriesId, ct);
            await progress.ImportSilentAsync(UserId, seriesId, kavitaSeriesId: null,
                titles.GetValueOrDefault(seriesId, string.Empty), maxChapter, maxVolume, ct);
        }

        return read;
    }

    /// <summary>
    /// Marks a chapter unread: clears the position and completion, and leaves a
    /// <see cref="ChapterProgress.UnreadAt"/> tombstone behind rather than deleting the row.
    /// <para>
    /// The tombstone is what makes the action stick for a Kavita-tracked series. Kavita goes on
    /// reporting the chapter as read, and the scrobble tick marks what Kavita reports, so a deleted
    /// row would simply be recreated within the hour.
    /// </para>
    /// <para>
    /// Deliberately does not lower <see cref="ReadingState"/>: that mark is forward-only, and
    /// un-reading one chapter is not evidence the rest were un-read. Nothing user-visible reads it
    /// any more — read counts come from this table — so it can stay put.
    /// </para>
    /// <para>
    /// <see cref="ChapterProgress.ReadSeconds"/> stays put too, and so does its reported marker.
    /// The time was spent and Rewind has already logged it; zeroing the pair would make the next
    /// read report negative time, and zeroing only the total would re-emit the whole chapter.
    /// </para>
    /// </summary>
    public async Task ClearProgressAsync(int chapterId, CancellationToken ct)
    {
        // Tracked update, not ExecuteUpdate: that bypasses the change tracker, so a context which
        // had already loaded this row would keep serving the pre-clear values — and the next
        // SaveProgressAsync on it would see "no changes" and never write the re-read.
        var row = await db.ChapterProgress.FirstOrDefaultAsync(p => p.ChapterId == chapterId, ct);
        if (row is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        row.Completed = false;
        row.BulkMarked = false;
        row.Watched = false;
        row.PageIndex = 0;
        row.PageOffset = 0;
        row.UnreadAt = now;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// <see cref="ClearProgressAsync(int, CancellationToken)"/> over a set, in one tracked batch and
    /// one commit. Tracked for the same reason the single version is.
    /// </summary>
    /// <param name="before">Takes what each changed row held, for <see cref="RestoreMarksAsync"/>.</param>
    public async Task ClearProgressAsync(IReadOnlyList<int> chapterIds, CancellationToken ct,
        List<ReadMark>? before = null)
    {
        var rows = await db.ChapterProgress.Where(p => chapterIds.Contains(p.ChapterId)).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            before?.Add(ReadMark.Of(row.ChapterId, now, row));
            row.Completed = false;
            row.BulkMarked = false;
            row.Watched = false;
            row.PageIndex = 0;
            row.PageOffset = 0;
            row.UnreadAt = now;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Puts back what a bulk mark changed: the row as it was, or no row where there was none. A row
    /// written since, by reading the chapter for example, is left alone. So is one finished by a write
    /// made offline before the mark and sent after it, which keeps <see cref="ChapterProgress.UpdatedAt"/>
    /// as it was; time read that way stays when the rest is put back.
    /// <para>
    /// Not a read, so no event and no status change. The forward-only mark
    /// (<see cref="ReadingState"/>) and what trackers were told stay, as with mark-unread. Kavita is not told of
    /// a mark until its Undo has gone (<see cref="KavitaProgressPusher.QueuePushAfterUndo"/>).
    /// </para>
    /// </summary>
    /// <returns>How many chapters were put back.</returns>
    public async Task<int> RestoreMarksAsync(IReadOnlyList<ReadMark> marks, CancellationToken ct)
    {
        var ids = marks.Select(m => m.ChapterId).ToList();
        // One write transaction, so a save landing in between can't be written over.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var rows = await db.ChapterProgress
            .Where(p => ids.Contains(p.ChapterId) && db.Chapters.Any(c => c.Id == p.ChapterId))
            .ToDictionaryAsync(p => p.ChapterId, ct);

        var restored = 0;
        foreach (var mark in marks)
        {
            // Completed, but neither ticked off in bulk nor watched: no mark leaves a row like that,
            // only finishing the chapter does.
            if (!rows.TryGetValue(mark.ChapterId, out var row) || row.UpdatedAt.Ticks != mark.MarkedAt.Ticks ||
                row is { Completed: true, BulkMarked: false, Watched: false })
            {
                continue;
            }

            if (mark.Row is null && row.ReadSeconds == 0)
            {
                db.ChapterProgress.Remove(row);
            }
            else
            {
                var was = mark.Row ?? new ReadMark.State(0, 0, row.PageCount, Completed: false, External: false,
                    Watched: false, BulkMarked: false, CompletedAt: null, UnreadAt: null, mark.MarkedAt);
                row.PageIndex = Math.Max(0, was.PageIndex);
                row.PageOffset = Math.Clamp(was.PageOffset, 0, 1);
                row.PageCount = Math.Max(0, was.PageCount);
                row.Completed = was.Completed;
                row.External = was.External;
                row.Watched = was.Watched;
                row.BulkMarked = was.BulkMarked;
                row.CompletedAt = was.CompletedAt;
                row.UnreadAt = was.UnreadAt;
                row.UpdatedAt = was.UpdatedAt;
            }

            restored++;
        }

        using (db.MovingReads())
        {
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return restored;
    }

    // The completion is already committed by the time this runs, so a failure here (the progress
    // gate timing out under a long Kavita pass, say) must not turn a saved read into an error, and
    // a client that hangs up mid-wait must not lose the event.
    private async Task OnChapterCompletedAsync(Series series, Chapter chapter, DateTime at, CancellationToken ct)
    {
        try
        {
            if (series.Incognito != IncognitoMode.Full)
            {
                kavitaPush.QueuePush(UserId, series.Id, [chapter.Id]);
            }

            // A one-shot's read was counted with the progress write; see ReadingProgressService.
            // RecordUnnumberedReadAsync for why it never moves the mark.
            if (chapter.Number is null && !Chapter.IsVolumeEntry(chapter))
            {
                return;
            }

            var (maxChapter, maxVolume) = await RecomputeMarksAsync(series.Id, ct);
            if (chapter.Number is null)
            {
                // A whole volume was counted the same way, but its volume does move the mark, which is
                // what the trackers are sent.
                await progress.ImportSilentAsync(UserId, series.Id, kavitaSeriesId: null, series.Title,
                    maxChapter, maxVolume, ct, readAt: at);
                return;
            }

            await progress.TrackNativeAsync(UserId, series.Id, series.Title, maxChapter, maxVolume, ct, at,
                counted: await SeriesFinishRule.NumbersRestartAsync(db, series.Id, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Completion side effects failed for chapter {ChapterId}", chapter.Id);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// A chapter read before was finished again in a running pass. It was counted and pushed the first
    /// time, so all that is left to ask is whether it closes the pass.
    /// </summary>
    private async Task OnChapterReadAgainAsync(Series series, Chapter chapter, DateTime at, CancellationToken ct)
    {
        if (chapter.Number is null)
        {
            return;
        }

        try
        {
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(series.Id, ct);
            await progress.TrackNativeAsync(UserId, series.Id, series.Title, maxChapter, maxVolume, ct, at,
                counted: await SeriesFinishRule.NumbersRestartAsync(db, series.Id, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not check whether chapter {ChapterId} closes a reread", chapter.Id);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>A failure leaves the pass running, and the next chapter finished asks again.</summary>
    private async Task EndRereadAsync(int seriesId, DateTime start, CancellationToken ct)
    {
        try
        {
            await RereadPass.EndIfReadAsync(db, seriesId, start, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not check whether series {SeriesId} is read again to its end", seriesId);
        }
    }

    /// <summary>A failure here costs a prompt and nothing else, so it never reaches the progress write.</summary>
    private async Task ArmRatingCheckpointAsync(Series series, Chapter chapter)
    {
        try
        {
            await RatingCheckpointService.ArmAsync(db, UserId, series, DateTime.UtcNow, CancellationToken.None, chapter);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Arming a rating checkpoint failed for series {SeriesId}", series.Id);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Derives the series' high-water marks from scratch out of <see cref="ChapterProgress"/>.
    /// Recomputing rather than incrementing is self-healing and immune to the duplicate chapter
    /// rows a multi-language series carries. A volume only counts once <em>every</em> downloaded
    /// chapter in it is complete, matching how Kavita computes a fully-read volume — a naive
    /// max() would report volume 4 read after a single chapter of it.
    /// </summary>
    private async Task<(double MaxChapter, double MaxVolume)> RecomputeMarksAsync(int seriesId, CancellationToken ct)
    {
        var chapters = await db.Chapters
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume })
            .ToListAsync(ct);

        var completed = (await db.ChapterProgress
                .Where(p => p.SeriesId == seriesId && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();

        var maxChapter = chapters
            .Where(c => completed.Contains(c.Id) && c.Number is not null)
            .Select(c => (double)c.Number!.Value)
            .DefaultIfEmpty(0)
            .Max();

        var maxVolume = chapters
            .Where(c => c.Volume is not null)
            .GroupBy(c => c.Volume!.Value)
            .Where(g => g.All(c => completed.Contains(c.Id)))
            .Select(g => (double)g.Key)
            .DefaultIfEmpty(0)
            .Max();

        return (maxChapter, maxVolume);
    }
}
