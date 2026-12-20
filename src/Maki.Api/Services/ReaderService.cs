namespace Maki.Api.Services;

public class ReaderService(
    MakiDbContext db, ReaderArchiveCache archives, ReadingProgressService progress, KavitaProgressPusher kavitaPush,
    ReadingSessionService sessions, ILogger<ReaderService> logger, ReadingAwareQueueBump? queueBump = null,
    Upscaling.UpscalePrepareService? prepareAhead = null, ICurrentUser? currentUser = null) {
    public record ChapterSlice(
        Chapter Chapter, Series Series, int ChapterFileId, string ArchivePath, long ArchiveSize, IReadOnlyList<string> Pages,
        int StartPage, int PageCount, long ArchiveStamp = 0, string? EdgeKey = null,
        IReadOnlyList<Maki.Core.Reading.PageEntry>? Entries = null, QualityTier FileTier = QualityTier.Unknown) {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);
    }

    internal static string? EdgeKeyOf(ReaderArchiveCache.ArchiveInfo info, int start, int count) {
        if (info.Entries is not { } entries || count <= 0 || start < 0 || start + count > entries.Count) return null;
        var edge = Math.Min(Maki.Core.Images.CreditDetector.EdgePages, count);
        var text = new System.Text.StringBuilder().Append(count);
        foreach (var index in Enumerable.Range(0, edge).Concat(Enumerable.Range(count - edge, edge)).Distinct()) {
            var entry = entries[start + index];
            text.Append('|').Append(entry.Crc.ToString("x8")).Append(':').Append(entry.Length);
        }
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 10));
    }

    internal static string ArchiveVersionOf(long size, long stamp) => $"{size}-{stamp}";
    public async Task<ChapterSlice?> SliceAsync(int chapterId, CancellationToken ct) {
        var generation = archives.InvalidationGeneration;
        var row = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => new {
                Chapter = c,
                File = c.ChapterFile!,
                Series = c.Series,
                RootPath = c.Series!.RootFolder!.Path,
                // A volume/compilation archive backs more than one chapter, which is what makes
                // this chapter a slice rather than the whole file.
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .FirstOrDefaultAsync(ct);
        if (row?.Series is null || string.IsNullOrEmpty(row.RootPath)) return null;
        var file = row.File;
        var absolute = LibraryPaths.Resolve(row.RootPath, file.RelativePath);
        if (absolute is null || StampOf(absolute) is not { } stamp) {
            logger.LogWarning("Chapter {ChapterId} file is missing: {Path}", chapterId, file.RelativePath);
            return null;
        }
        var info = await archives.GetAsync(file.Id, file.Size, absolute, ct);
        if (info.Pages.Count == 0) return null;
        var (start, count) = SliceBounds(info, row.Chapter.Number, row.SharesFile);
        var pageSlice = new PageSlice(chapterId, file.Id, absolute, file.Size, info.Pages, start, count, stamp);
        archives.SetPageSlice(chapterId, pageSlice, row.Series.Id, row.Series.RootFolderId, generation);
        return new ChapterSlice(
            row.Chapter, row.Series, file.Id, absolute, file.Size, info.Pages, start, count, stamp, EdgeKeyOf(info, start, count),
            info.Entries, file.Tier);
    }

    public record PageSlice(
        int ChapterId, int ChapterFileId, string ArchivePath, long ArchiveSize, IReadOnlyList<string> Pages, int StartPage,
        int PageCount, long ArchiveStamp = 0) {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);
    }

    public async Task<PageSlice?> PageSliceAsync(int chapterId, CancellationToken ct) {
        var scope = db.Scope;
        var allFolders = scope.Unrestricted || scope.AllRootFolders;
        var canCheckCache = allFolders || (currentUser is { IsAuthenticated: true } && currentUser.UserId == scope.UserId);
        if (canCheckCache && archives.TryGetPageSlice(chapterId, out var cached)) {
            if (!allFolders && !(currentUser!.AllRootFolders || currentUser.RootFolderIds.Contains(cached.RootFolderId)))
                return null;
            if (StampAndSizeOf(cached.Slice.ArchivePath) is { } current && current.Stamp == cached.Slice.ArchiveStamp &&
                current.Size == cached.Slice.ArchiveSize)
                return cached.Slice;
            archives.InvalidatePageSlice(chapterId);
        }
        var generation = archives.InvalidationGeneration;
        var row = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(
        c => new { c.SeriesId, c.Number, File = c.ChapterFile == null ? null : new { c.ChapterFile.Id, c.ChapterFile.RelativePath, c.ChapterFile.Size }, RootFolderId = c.Series!.RootFolderId, RootPath = c.Series!.RootFolder!.Path, SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id)})
            .FirstOrDefaultAsync(ct);
        if (row?.File is not { } file || string.IsNullOrEmpty(row.RootPath)) return null;
        var absolute = LibraryPaths.Resolve(row.RootPath, file.RelativePath);
        if (absolute is null || StampOf(absolute) is not { } stamp) {
            logger.LogWarning("Chapter {ChapterId} file is missing: {Path}", chapterId, file.RelativePath);
            return null;
        }
        var info = await archives.GetAsync(file.Id, file.Size, absolute, ct);
        if (info.Pages.Count == 0) return null;
        var (start, count) = SliceBounds(info, row.Number, row.SharesFile);
        var slice = new PageSlice(chapterId, file.Id, absolute, file.Size, info.Pages, start, count, stamp);
        archives.SetPageSlice(chapterId, slice, row.SeriesId, row.RootFolderId, generation);
        return slice;
    }

    private static (long Stamp, long Size)? StampAndSizeOf(string absolutePath) {
        var info = new FileInfo(absolutePath);
        return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    public async Task<Dictionary<int, ChapterSlice>> SlicesAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct) {
        if (chapterIds.Count == 0) return [];
        var rows = await db.Chapters.AsNoTracking().Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(
        c => new { Chapter = c, File = c.ChapterFile!, Series = c.Series, RootPath = c.Series!.RootFolder!.Path, SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id)})
            .ToListAsync(ct);
        var slices = new Dictionary<int, ChapterSlice>();
        foreach (var row in rows) {
            if (row.Series is null || string.IsNullOrEmpty(row.RootPath)) continue;
            var absolute = LibraryPaths.Resolve(row.RootPath, row.File.RelativePath);
            if (absolute is null || StampOf(absolute) is not { } stamp) continue;
            var info = await archives.GetAsync(row.File.Id, row.File.Size, absolute, ct);
            if (info.Pages.Count == 0) continue;
            var (start, count) = SliceBounds(info, row.Chapter.Number, row.SharesFile);
            slices[row.Chapter.Id] = new ChapterSlice(
                row.Chapter, row.Series, row.File.Id, absolute, row.File.Size, info.Pages, start, count, stamp,
                EdgeKeyOf(info, start, count), info.Entries);
        }
        return slices;
    }

    public sealed record FeedSlice(int ChapterFileId, string ArchivePath, long ArchiveSize, int StartPage, int PageCount, long ArchiveStamp) {
        public string ArchiveVersion => ArchiveVersionOf(ArchiveSize, ArchiveStamp);
    }

    internal const int FeedReadParallelism = 4;
    private static readonly TimeSpan FileTimeSlack = TimeSpan.FromSeconds(2);
    private static DateTime Latest(DateTime added, DateTime? measured, DateTime? converted, DateTime? replaced) {
        var latest = DateTime.SpecifyKind(added, DateTimeKind.Utc);
        foreach (var at in (ReadOnlySpan<DateTime?>)[measured, converted, replaced])
            if (at is { } value && value > latest) latest = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return latest;
    }

    public async Task<Dictionary<int, FeedSlice>> FeedSlicesAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct) {
        if (chapterIds.Count == 0) return [];
        var rows = await db.Chapters.AsNoTracking().Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => new {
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
                RootPath = c.Series!.RootFolder!.Path,
                SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            })
            .ToListAsync(ct);
        var slices = new Dictionary<int, FeedSlice>();
        var misses = new List<(int Id, decimal? Number, int FileId, long Size, bool SharesFile, string Path, long Stamp)>();
        foreach (var row in rows) {
            if (string.IsNullOrEmpty(row.RootPath) ||
                LibraryPaths.Resolve(row.RootPath, row.RelativePath) is not { } absolute ||
                new FileInfo(absolute) is not { Exists: true } info)
                continue;
            // The stored count describes the file Maki last wrote or measured; one of another size, or
            // written since, is read.
            var stamp = info.LastWriteTimeUtc.Ticks;
            var recorded = Latest(row.DateAdded, row.MeasuredAtUtc, row.ConvertedAtUtc, row.ReplacedAtUtc);
            if (!row.SharesFile && row.Pages is > 0 and var pages && info.Length == row.Size &&
                info.LastWriteTimeUtc <= recorded + FileTimeSlack)
                slices[row.Id] = new FeedSlice(row.FileId, absolute, row.Size, 0, pages, stamp);
            else misses.Add((row.Id, row.Number, row.FileId, row.Size, row.SharesFile, absolute, stamp));
        }
        var read = new ConcurrentDictionary<int, FeedSlice>();
        await Parallel.ForEachAsync(misses,
            new ParallelOptions { MaxDegreeOfParallelism = FeedReadParallelism, CancellationToken = ct },
            async (miss, token) => {
                var info = await archives.GetAsync(miss.FileId, miss.Size, miss.Path, token);
                if (info.Pages.Count > 0) {
                    var (start, count) = SliceBounds(info, miss.Number, miss.SharesFile);
                    read[miss.Id] = new FeedSlice(miss.FileId, miss.Path, miss.Size, start, count, miss.Stamp);
                }
            });
        foreach (var (id, slice) in read)
            slices[id] = slice;
        return slices;
    }

    public async Task<List<(int ChapterId, int ChapterFileId, string? ArchiveVersion)>> ArchiveVersionsAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct) {
        if (chapterIds.Count == 0) return [];
        var rows = await db.Chapters.AsNoTracking().Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(
        c => new { c.Id, FileId = c.ChapterFile!.Id, c.ChapterFile.RelativePath, c.ChapterFile.Size, RootPath = c.Series!.RootFolder!.Path})
            .ToListAsync(ct);
        var stamps = new Dictionary<int, long?>();
        var versions = new List<(int, int, string?)>();
        foreach (var row in rows) {
            if (!stamps.TryGetValue(row.FileId, out var stamp)) {
                stamp = !string.IsNullOrEmpty(row.RootPath) && LibraryPaths.Resolve(row.RootPath, row.RelativePath) is { } absolute
                    ? StampOf(absolute)
                    : null;
                stamps[row.FileId] = stamp;
            }
            versions.Add((row.Id, row.FileId, stamp is { } known ? ArchiveVersionOf(row.Size, known) : null));
        }
        return versions;
    }

    private static long? StampOf(string absolute) {
        var info = new FileInfo(absolute);
        return info.Exists ? info.LastWriteTimeUtc.Ticks : null;
    }

    public Task<Stream?> OpenPageAsync(ChapterSlice slice, string entryName, CancellationToken ct) =>
        archives.OpenPageAsync(slice.ArchivePath, entryName, ct);
    public Task<Stream?> OpenPageAsync(PageSlice slice, string entryName, CancellationToken ct) =>
        archives.OpenPageAsync(slice.ArchivePath, entryName, ct);
    internal static (int Start, int Count) SliceBounds(ReaderArchiveCache.ArchiveInfo info, decimal? chapterNumber, bool sharesFile) {
        if (!sharesFile || chapterNumber is not { } number || info.Boundaries.Count == 0) return (0, info.Pages.Count);
        var index = -1;
        for (var i = 0; i < info.Boundaries.Count; i++) {
            if (info.Boundaries[i].Chapter != number) continue;
            if (index >= 0) {
                // The chapter's markers are not contiguous — its pages appear in two or more runs
                // (interleaved or out-of-order scanlation names). Any single range would silently
                // drop the other runs, which is the one failure this whole method exists to avoid,
                // so fall back to serving the archive whole.
                return (0, info.Pages.Count);
            }
            index = i;
        }
        if (index < 0) return (0, info.Pages.Count);
        var start = info.Boundaries[index].PageIndex;
        var end = index + 1 < info.Boundaries.Count ? info.Boundaries[index + 1].PageIndex : info.Pages.Count;
        return (start, Math.Max(0, end - start));
    }

    public async Task<(int? Previous, int? Next)> NeighboursAsync(Chapter chapter, CancellationToken ct) {
        var unmonitored = await db.Series.AsNoTracking().Where(s => s.Id == chapter.SeriesId)
            .Select(s => s.MonitorNewItems == NewChapterMonitorMode.None)
            .FirstOrDefaultAsync(ct);
        var siblings = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == chapter.SeriesId && c.Language == chapter.Language && c.ChapterFileId != null
                && (unmonitored || c.Wanted || c.Id == chapter.Id))
            .Select(c => new { c.Id, c.Number, c.Volume })
            .ToListAsync(ct);
        var ordered = ChapterOrder.Sort(siblings, c => c.Number, c => c.Volume, c => c.Id).Select(c => c.Id).ToList();
        var at = ordered.IndexOf(chapter.Id);
        return at < 0 ? (null, null) : (at > 0 ? ordered[at - 1] : null, at + 1 < ordered.Count ? ordered[at + 1] : null);
    }

    private const int NearbyScanFactor = 4;
    public async Task<(List<ChapterSlice> Before, List<ChapterSlice> After)> NearbySlicesAsync(Chapter chapter, int each, Func<ChapterSlice, bool> usable, CancellationToken ct) {
        var ordered = await ReadingOrderAsync(chapter, ct);
        var at = ordered.IndexOf(chapter.Id);
        if (at < 0) return ([], []);
        var reach = each * NearbyScanFactor;
        var before = ordered[Math.Max(0, at - reach)..at];
        before.Reverse();
        var after = ordered[(at + 1)..Math.Min(ordered.Count, at + 1 + reach)];
        var found = (Before: new List<ChapterSlice>(), After: new List<ChapterSlice>());
        var (b, a) = (0, 0);
        while ((found.Before.Count < each && b < before.Count) || (found.After.Count < each && a < after.Count)) {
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

    internal static (List<ChapterSlice> Before, List<ChapterSlice> After) NearbyOf(IReadOnlyList<ChapterSlice?> ordered, int at, int each, Func<ChapterSlice, bool> usable) {
        var reach = each * NearbyScanFactor;
        var before = new List<ChapterSlice>();
        for (var i = at - 1; i >= Math.Max(0, at - reach) && before.Count < each; i--)
            if (ordered[i] is { } slice && usable(slice)) before.Add(slice);
        var after = new List<ChapterSlice>();
        for (var i = at + 1; i < Math.Min(ordered.Count, at + 1 + reach) && after.Count < each; i++)
            if (ordered[i] is { } slice && usable(slice)) after.Add(slice);
        return (before, after);
    }

    private Task<List<int>> ReadingOrderAsync(Chapter chapter, CancellationToken ct) =>
        ReadingOrderAsync(chapter.SeriesId, chapter.Language, ct);
    public async Task<List<int>> ReadingOrderAsync(int seriesId, string language, CancellationToken ct) {
        var siblings = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.Language == language && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume })
            .ToListAsync(ct);
        return [.. ChapterOrder.Sort(siblings, c => c.Number, c => c.Volume, c => c.Id).Select(c => c.Id)];
    }

    private int UserId => db.Scope.UserId;
    public async Task<ChapterProgress?> ProgressAsync(int chapterId, CancellationToken ct) =>
        await db.ChapterProgress.AsNoTracking().FirstOrDefaultAsync(p => p.ChapterId == chapterId, ct);
    public static int ResumePageFor(ChapterProgress? saved, int pageCount) =>
        saved is null || saved.Completed || saved.PageIndex < 0 || saved.PageIndex >= pageCount ? 0 : saved.PageIndex;
    public static double ResumeOffsetFor(ChapterProgress? saved, int pageCount) =>
        saved is { Completed: false } && IsPageInRange(saved.PageIndex, pageCount) ? ClampOffset(saved.PageOffset) : 0;
    public static double ClampOffset(double? offset) =>
        offset is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
    public static bool IsPageInRange(int pageIndex, int pageCount) => pageIndex >= 0 && pageIndex < pageCount;
    private const int MaxSecondsPerReport = 900;
    private const int ReadingTimeFlushSeconds = 300;
    public readonly record struct TimeReport(int Seconds, bool Final) {
        public static TimeReport None => new(0, false);
    }

    public async Task<bool> SaveProgressAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, CancellationToken ct, DateTime? clientTime = null, string? opId = null, double? pageOffset = null) {
        try { return await SaveProgressCoreAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct); } catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e)) {
            logger.LogDebug("Progress insert for chapter {ChapterId} lost a race, retrying", slice.Chapter.Id);
            db.ChangeTracker.Clear();
            return await SaveProgressCoreAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct);
        }
    }

    internal const int RecentOpIdLimit = 32;
    internal const int MaxOpIdLength = 64;
    internal static readonly TimeSpan MaxClientTimeAge = TimeSpan.FromDays(30);
    public static bool IsValidOpId(string? opId) =>
        opId is null || (opId.Length is > 0 and <= MaxOpIdLength && !opId.Any(char.IsWhiteSpace));
    internal static DateTime ClampClientTime(DateTime clientTime, DateTime now) {
        var utc = clientTime.Kind switch {
            DateTimeKind.Local => clientTime.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(clientTime, DateTimeKind.Utc),
            _ => clientTime
        };
        var floor = now - MaxClientTimeAge;
        return utc < floor ? floor : utc > now ? now : utc;
    }

    private static bool HasOpId(ChapterProgress row, string opId) =>
        row.RecentOpIds is { } ids && ids.Split(' ').Contains(opId, StringComparer.Ordinal);
    private static void RememberOpId(ChapterProgress row, string? opId) {
        if (opId is null) return;
        var ids = (row.RecentOpIds ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        ids.Add(opId);
        row.RecentOpIds = string.Join(' ', ids.Skip(Math.Max(0, ids.Count - RecentOpIdLimit)));
    }

    public static int ClampPage(int pageIndex, int pageCount) => Math.Clamp(pageIndex, 0, Math.Max(0, pageCount - 1));
    private async Task<bool> SaveProgressCoreAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, DateTime? clientTime, string? opId, double? pageOffset, CancellationToken ct) {
        if (await WriteProgressAsync(slice, pageIndex, completed, time, clientTime, opId, pageOffset, ct) is not { } written)
            return false;
        var chapter = slice.Chapter;
        if (!written.Stale) queueBump?.Notify(chapter.SeriesId, chapter.Id);
        // Only the save that flipped the row gets here, and only once its write has committed.
        if (written.JustCompleted) {
            await OnChapterCompletedAsync(slice.Series, chapter, written.At, CancellationToken.None);
            await ArmRatingCheckpointAsync(slice.Series, chapter);
            prepareAhead?.Nudge();
        }
        return written.JustCompleted;
    }

    private readonly record struct WrittenProgress(DateTime At, bool Stale, bool JustCompleted);
    private async Task<WrittenProgress?> WriteProgressAsync(ChapterSlice slice, int pageIndex, bool? completed,
        TimeReport time, DateTime? clientTime, string? opId, double? pageOffset, CancellationToken ct) {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
            : null;
        var chapter = slice.Chapter;
        var row = await db.ChapterProgress.FirstOrDefaultAsync(p => p.ChapterId == chapter.Id, ct);
        if (row is not null && opId is not null && HasOpId(row, opId)) return null;
        var at = clientTime is { } claimed ? ClampClientTime(claimed, DateTime.UtcNow) : DateTime.UtcNow;
        // Made offline before the row's latest change: read further elsewhere, or marked unread since.
        var stale = clientTime is not null && row is not null && at < row.UpdatedAt;
        // A watched row is deliberately not "already completed" here: it was ticked off without
        // being read, so finishing it must fire the completion branch below and become a genuine
        // read. Once Watched clears, the flag is sticky again and a re-read emits nothing.
        var wasCompleted = row is { Completed: true, Watched: false };
        if (row is null) {
            row = new ChapterProgress { SeriesId = chapter.SeriesId, ChapterId = chapter.Id, StartedAt = at };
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
        if (!stale) {
            // The resume position is free to move backwards; completion is not.
            row.PageIndex = ClampPage(pageIndex, slice.PageCount);
            row.PageOffset = ClampOffset(pageOffset);
            row.UpdatedAt = at;
        }
        if (!stale || applies) row.PageCount = slice.PageCount;
        if (applies) {
            // A watched tick is not a start: the first genuine read dates the series, not the tick.
            if (row.Watched) row.StartedAt = at;
            // An explicit false never un-completes a finished row; only marking unread does that.
            row.Completed = row.Completed || finishing;
            // Read here, so it is no longer external, deliberately un-read, or merely watched.
            row.External = false;
            row.UnreadAt = null;
            row.Watched = false;
        }
        var justCompleted = applies && row.Completed && !wasCompleted;
        if (applies && row.Completed && finishing) row.BulkMarked = false;
        // Set here rather than left to MakiDbContext: a queued write dates the read to when it
        // happened, and a watched row's Completed never went false for the context to notice.
        if (justCompleted) row.CompletedAt = at;
        // A one-shot has no number to raise the high-water mark to, so nothing absorbs a second
        // completion: CountedAt is the never-cleared token that it was counted once, and it commits
        // with its event so no later completion (after a mark-unread) can count it again.
        if (justCompleted && chapter.Number is null && row.CountedAt is null) {
            db.StatsEvents.Add(await progress.UnnumberedReadEventAsync(UserId, slice.Series.Id, slice.Series.Title, at, ct));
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
        if (justCompleted || time.Final || row.ReadSeconds - row.ReportedSeconds >= ReadingTimeFlushSeconds) {
            // A replay dates only its own seconds: whatever else is banked was read live, after `at`.
            StageReadingTime(row, slice.Series, at, clientTime is null ? null : reportedSeconds);
        }
        var sessionStaged = await StageSessionAsync(slice.Series, reportedSeconds, justCompleted, at, ct);
        await SaveWithSessionAsync(sessionStaged, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new WrittenProgress(at, stale, justCompleted);
    }

    // Never fatal: a sitting is a side stat, so a failure here must not cost the progress write
    // or the completion events.
    private async Task<bool> StageSessionAsync(Series series, int seconds, bool completedChapter, DateTime now, CancellationToken ct) {
        if (seconds <= 0 && !completedChapter) return false;
        try { return await sessions.StageAsync(UserId, series, seconds, completedChapter, now, ct); } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Recording reading session for user {UserId} failed", UserId);
            DetachSessions();
            return false;
        }
    }

    private async Task SaveWithSessionAsync(bool sessionStaged, CancellationToken ct) {
        try { await db.SaveChangesAsync(ct); } catch (Exception e) when (sessionStaged && e is not OperationCanceledException &&
                                  !(e is DbUpdateException u && DbErrors.IsUniqueViolation(u))) {
            logger.LogWarning(e, "Recording reading session for user {UserId} failed", UserId);
            DetachSessions();
            await db.SaveChangesAsync(ct);
        }
    }

    private void DetachSessions() {
        foreach (var entry in db.ChangeTracker.Entries<ReadingSession>().ToList()) entry.State = EntityState.Detached;
    }

    private void StageReadingTime(ChapterProgress row, Series series, DateTime at, int? onlySeconds = null) {
        var unreported = row.ReadSeconds - row.ReportedSeconds;
        if (onlySeconds is { } own) unreported = Math.Min(unreported, own);
        if (unreported <= 0) return;
        row.ReportedSeconds += unreported;
        // KavitaSeriesId stays null: this event only ever comes from the built-in reader, so
        // the local series is always known and there is no unmatched row to aggregate under.
        db.StatsEvents.Add(
        new StatsEvent {
            Type = StatsEventType.ReadingTime, UserId = UserId, Timestamp = at, SeriesId = series.Id,
            SeriesKey = SeriesIdentity.For(series), SeriesTitle = series.Title, Value = unreported});
    }

    public async Task<int> MarkWatchedAsync(IReadOnlyList<int> chapterIds, CancellationToken ct) {
        if (chapterIds.Count == 0) return 0;
        var chapters = await db.Chapters.Where(c => chapterIds.Contains(c.Id)).Select(c => new { c.Id, c.SeriesId, c.Number })
            .ToListAsync(ct);
        if (chapters.Count == 0) return 0;
        var ids = chapters.Select(c => c.Id).ToList();
        var existing = await db.ChapterProgress.Where(p => ids.Contains(p.ChapterId)).ToDictionaryAsync(p => p.ChapterId, ct);
        var now = DateTime.UtcNow;
        var updated = 0;
        var tickedTop = new Dictionary<int, double>();
        foreach (var chapter in chapters) {
            if (existing.TryGetValue(chapter.Id, out var row)) {
                // Genuinely read already, and not merely watched: nothing to do. Re-flagging it
                // would move a real read out of the stats it has already been counted in.
                if (row is { Completed: true, Watched: false }) continue;
            } else {
                row = new ChapterProgress { SeriesId = chapter.SeriesId, ChapterId = chapter.Id, StartedAt = now };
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
            if (chapter.Number is { } number && (!tickedTop.TryGetValue(chapter.SeriesId, out var top) || (double)number > top))
                tickedTop[chapter.SeriesId] = (double)number;
        }
        if (updated == 0) return 0;
        await db.SaveChangesAsync(ct);
        // Once per series, not once per chapter: the recompute is a full pass over the series.
        var seriesIds = chapters.Select(c => c.SeriesId).Distinct().ToList();
        var titles = await db.Series.Where(s => seriesIds.Contains(s.Id)).Select(s => new { s.Id, s.Title })
            .ToDictionaryAsync(s => s.Id, s => s.Title, ct);
        foreach (var seriesId in seriesIds) {
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(seriesId, ct);
            // Ticked chapters are usually not downloaded, and the recompute only sees file-backed
            // ones, so the mark would stay put and the next real read would absorb the season.
            maxChapter = Math.Max(maxChapter, tickedTop.GetValueOrDefault(seriesId));
            await progress.ImportSilentAsync(UserId, seriesId, kavitaSeriesId: null,
                titles.GetValueOrDefault(seriesId, string.Empty), maxChapter, maxVolume, ct);
        }
        return updated;
    }

    public async Task<int> MarkReadAsync(IReadOnlyList<int> chapterIds, CancellationToken ct) {
        if (chapterIds.Count == 0) return 0;
        var chapters = await db.Chapters.Where(c => chapterIds.Contains(c.Id) && c.ChapterFileId != null)
            .Select(
        c => new { c.Id, c.SeriesId, c.Number, MeasuredPages = c.ChapterFile!.SplitPageCount ?? c.ChapterFile.PageCount, SharesFile = db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id)})
            .ToListAsync(ct);
        if (chapters.Count == 0) return 0;
        var ids = chapters.Select(c => c.Id).ToList();
        var existing = await db.ChapterProgress.Where(p => ids.Contains(p.ChapterId)).ToDictionaryAsync(p => p.ChapterId, ct);
        var needSlices = chapters
            .Where(c => !(existing.TryGetValue(c.Id, out var known) && known is { Completed: true, Watched: false }) &&
                        (c.SharesFile || c.MeasuredPages is not > 0))
            .Select(c => c.Id)
            .ToList();
        var slices = await SlicesAsync(needSlices, ct);
        foreach (var missing in needSlices.Where(id => !slices.ContainsKey(id)))
            logger.LogWarning("Chapter {ChapterId} file is missing or unreadable, so it was not marked read", missing);
        var now = DateTime.UtcNow;
        var read = 0;
        var changed = new HashSet<int>();
        var pushTo = new Dictionary<int, decimal>();
        foreach (var chapter in chapters) {
            existing.TryGetValue(chapter.Id, out var row);
            if (row is { Completed: true, Watched: false }) {
                read++;
                continue;
            }
            var pageCount = !chapter.SharesFile && chapter.MeasuredPages is > 0 and var measured
                ? measured
                : slices.GetValueOrDefault(chapter.Id)?.PageCount;
            if (pageCount is not > 0) continue;
            if (row is null) {
                row = new ChapterProgress { SeriesId = chapter.SeriesId, ChapterId = chapter.Id, StartedAt = now };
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
            if (chapter.Number is { } number && (!pushTo.TryGetValue(chapter.SeriesId, out var top) || number > top))
                pushTo[chapter.SeriesId] = number;
            read++;
        }
        if (changed.Count == 0) return read;
        await db.SaveChangesAsync(ct);
        var seriesRows = await db.Series.Where(s => changed.Contains(s.Id)).Select(s => new { s.Id, s.Title, s.Incognito }).ToListAsync(ct);
        var titles = seriesRows.ToDictionary(s => s.Id, s => s.Title);
        foreach (var (seriesId, number) in pushTo) {
            if (seriesRows.Any(s => s.Id == seriesId && s.Incognito == IncognitoMode.Full)) continue;
            kavitaPush.QueuePush(UserId, seriesId, number);
        }
        foreach (var seriesId in changed) {
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(seriesId, ct);
            await progress.ImportSilentAsync(UserId, seriesId, kavitaSeriesId: null,
                titles.GetValueOrDefault(seriesId, string.Empty), maxChapter, maxVolume, ct);
        }
        return read;
    }

    public async Task ClearProgressAsync(int chapterId, CancellationToken ct) {
        // Tracked update, not ExecuteUpdate: that bypasses the change tracker, so a context which
        // had already loaded this row would keep serving the pre-clear values — and the next
        // SaveProgressAsync on it would see "no changes" and never write the re-read.
        var row = await db.ChapterProgress.FirstOrDefaultAsync(p => p.ChapterId == chapterId, ct);
        if (row is null) return;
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

    public async Task ClearProgressAsync(IReadOnlyList<int> chapterIds, CancellationToken ct) {
        var rows = await db.ChapterProgress.Where(p => chapterIds.Contains(p.ChapterId)).ToListAsync(ct);
        if (rows.Count == 0) return;
        var now = DateTime.UtcNow;
        foreach (var row in rows) {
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

    // The completion is already committed by the time this runs, so a failure here (the progress
    // gate timing out under a long Kavita pass, say) must not turn a saved read into an error, and
    // a client that hangs up mid-wait must not lose the event.
    private async Task OnChapterCompletedAsync(Series series, Chapter chapter, DateTime at, CancellationToken ct) {
        try {
            if (series.Incognito != IncognitoMode.Full) kavitaPush.QueuePush(UserId, series.Id, chapter.Number);
            // A one-shot's read was counted with the progress write; see ReadingProgressService.
            // RecordUnnumberedReadAsync for why it never moves the mark.
            if (chapter.Number is null) return;
            var (maxChapter, maxVolume) = await RecomputeMarksAsync(series.Id, ct);
            await progress.TrackNativeAsync(UserId, series.Id, series.Title, maxChapter, maxVolume, ct, at);
        } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Completion side effects failed for chapter {ChapterId}", chapter.Id);
            db.ChangeTracker.Clear();
        }
    }

    private async Task ArmRatingCheckpointAsync(Series series, Chapter chapter) {
        try { await RatingCheckpointService.ArmAsync(db, UserId, series, DateTime.UtcNow, CancellationToken.None, chapter); } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Arming a rating checkpoint failed for series {SeriesId}", series.Id);
            db.ChangeTracker.Clear();
        }
    }

    private async Task<(double MaxChapter, double MaxVolume)> RecomputeMarksAsync(int seriesId, CancellationToken ct) {
        var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.Volume })
            .ToListAsync(ct);
        var completed = (await db.ChapterProgress.Where(p => p.SeriesId == seriesId && p.Completed).Select(p => p.ChapterId).ToListAsync(ct))
            .ToHashSet();
        var maxChapter = chapters.Where(c => completed.Contains(c.Id) && c.Number is not null).Select(c => (double)c.Number!.Value)
            .DefaultIfEmpty(0)
            .Max();
        var maxVolume = chapters.Where(c => c.Volume is not null).GroupBy(c => c.Volume!.Value)
            .Where(g => g.All(c => completed.Contains(c.Id)))
            .Select(g => (double)g.Key)
            .DefaultIfEmpty(0)
            .Max();
        return (maxChapter, maxVolume);
    }
}
