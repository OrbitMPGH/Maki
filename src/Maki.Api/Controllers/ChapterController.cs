namespace Maki.Api.Controllers;

public record LinkChaptersRequest(int[] ChapterIds, string RelativePath);
public record SetChaptersWantedRequest(int[] ChapterIds, bool Wanted);
public record ClearDelistedRequest(int[] ChapterIds);
public record DownloadChaptersRequest(int[] ChapterIds);
public record DownloadChapterFromRequest(int SourceMappingId);
public record RedownloadRequest(int SeriesId, string SourceName);
public record AddChapterRequest(int SeriesId, decimal? Number, int? Volume, string? Title, string? RelativePath);
public record EditChapterRequest(decimal? Number, int? Volume, string? Title);
public record RenumberChaptersRequest(int[] ChapterIds, decimal? Shift, bool SetVolume, int? Volume);

[ApiController, Route("api/v1/chapter")]
public class ChapterController(
    ILocalizer localizer, MakiDbContext db, DownloadQueueService queue, ReaderArchiveCache archives,
    SourceRegistry sourceRegistry, SourceAvailability sourceAvailability, SourceChapterListCache chapterLists,
    DownloadBatchNotifier downloadBatches, ICurrentUser currentUser, ILogger<ChapterController> logger) : MakiControllerBase(localizer) {
    [HttpGet]
    public async Task<IActionResult> List(
        int seriesId, [FromServices] UpgradeEvaluationService upgrades,
        [FromServices] IAppSettings settings, CancellationToken ct) {
        var rows = await db.Chapters.Where(c => c.SeriesId == seriesId)
            .Select(c => new {
                c.Id,
                c.SeriesId,
                c.Number,
                c.NumberRaw,
                c.Volume,
                c.Title,
                c.IsOneShot,
                c.Language,
                c.ReleaseDate,
                c.Wanted,
                HasFile = c.ChapterFileId != null,
                FileRemovedAt = c.ChapterFileId == null ? c.FileRemovedAt : null,
                FileAutoRemoved = c.ChapterFileId == null && c.FileRemovedAt != null && c.FileAutoRemoved,
                c.DelistedAt,
                c.EditedAt,
                FilePath = c.ChapterFile != null ? c.ChapterFile.RelativePath : null,

                FileSourceName = c.ChapterFile != null ? c.ChapterFile.SourceName : null,
                FileReleaseName = c.ChapterFile != null ? c.ChapterFile.ReleaseName : null,

                File = c.ChapterFile == null ? null : new ChapterFile {
            Id = c.ChapterFile.Id, RelativePath = c.ChapterFile.RelativePath, Size = c.ChapterFile.Size,
            SourceName = c.ChapterFile.SourceName, ReleaseName = c.ChapterFile.ReleaseName, Tier = c.ChapterFile.Tier,
            Group = c.ChapterFile.Group, PageCount = c.ChapterFile.PageCount, MedianWidth = c.ChapterFile.MedianWidth,
            MedianHeight = c.ChapterFile.MedianHeight, UpscaleFactor = c.ChapterFile.UpscaleFactor,
            ImageFormat = c.ChapterFile.ImageFormat, OriginalImageFormat = c.ChapterFile.OriginalImageFormat,
            ConversionSavedBytes = c.ChapterFile.ConversionSavedBytes,
            ConversionCheckedAtUtc = c.ChapterFile.ConversionCheckedAtUtc, CheckedWith = c.ChapterFile.CheckedWith,
            SplitPageCount = c.ChapterFile.SplitPageCount, MeasuredAtUtc = c.ChapterFile.MeasuredAtUtc,
            Trusted = c.ChapterFile.Trusted}
            })
            .ToListAsync(ct);
        var evaluator = await upgrades.ForSeriesAsync(seriesId, ct);

        var deleteDue = rows.Count > 0 ? await ReadFileCleanupService.PendingAsync(db, settings, seriesId, ct) : [];
        var missingFiles = rows.Any(r => r.File != null) ? await HealthInventory.MissingChapterFilesAsync(db, seriesId, ct) : [];

        Dictionary<(int FileId, string Language), (string? VolumeLabel, ChapterFileQualityDto Quality)>? fileMeta = null;
        (string? VolumeLabel, ChapterFileQualityDto Quality) MetaFor(ChapterFile file, string language) {
            fileMeta ??= new Dictionary<(int, string), (string?, ChapterFileQualityDto)>();
            var key = (file.Id, language);
            if (!fileMeta.TryGetValue(key, out var meta)) {
                meta = (VolumeFileLabel(file.RelativePath), evaluator?.Quality(file, language) ?? ChapterFileQualityDto.From(file));
                fileMeta[key] = meta;
            }
            return meta;
        }
        var chapters = ChapterOrder.Sort(rows, c => c.Number, c => c.Volume, c => c.Id).Select(c => {
            var meta = c.File is null ? null : ((string? VolumeLabel, ChapterFileQualityDto Quality)?)MetaFor(c.File, c.Language);
            return new ChapterRowDto(
                c.Id, c.SeriesId, c.Number, c.NumberRaw, c.Volume, c.Title, c.IsOneShot, c.Language, c.ReleaseDate, c.Wanted,
                c.HasFile, c.FileRemovedAt, c.FileAutoRemoved, c.DelistedAt, c.EditedAt,
                c.File != null && missingFiles.Contains(c.File.Id), deleteDue.TryGetValue(c.Id, out var dueAt) ? dueAt : null,
                c.FilePath, c.FileSourceName, c.FileReleaseName, meta?.VolumeLabel, meta?.Quality);
        });
        return Ok(chapters);
    }

    record ChapterRowDto(
        int Id, int SeriesId, decimal? Number, string? NumberRaw, int? Volume, string? Title, bool IsOneShot, string? Language,
        DateTime? ReleaseDate, bool Wanted, bool HasFile, DateTime? FileRemovedAt, bool FileAutoRemoved, DateTime? DelistedAt,
        DateTime? EditedAt, bool FileMissing, DateTime? FileDeleteDueAt, string? FilePath, string? FileSourceName,
        string? FileReleaseName, string? FileVolume, ChapterFileQualityDto? FileQuality);
    public static string? VolumeFileLabel(string? relativePath) {
        if (relativePath is null) return null;
        var parsed = ReleaseNameParser.ParseFileName(relativePath);
        if (!parsed.IsVolume) return null;
        return parsed.VolumeEnd is { } end && end != parsed.Volume ? $"{parsed.Volume}-{end}" : parsed.Volume!.Value.ToString();
    }

    [Authorize(EditMetadata), HttpPut("{id:int}/wanted")]
    public async Task<IActionResult> SetWanted(int id, bool wanted, CancellationToken ct) {
        var chapter = await db.Chapters.FindAsync([id], ct);
        if (chapter is null) return NotFound();
        if (wanted && !chapter.Wanted && chapter.ChapterFileId == null) chapter.FileRemovedAt = null;
        chapter.Wanted = wanted;
        await db.SaveChangesAsync(ct);
        return Ok(new { chapter.Id, chapter.Wanted });
    }

    [Authorize(EditMetadata), HttpPut("wanted")]
    public async Task<IActionResult> SetWantedBulk(SetChaptersWantedRequest request, CancellationToken ct) {
        if (request.ChapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var updated = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id))
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.FileRemovedAt, c => request.Wanted && !c.Wanted && c.ChapterFileId == null ? null : c.FileRemovedAt)
                .SetProperty(c => c.Wanted, request.Wanted), ct);
        return Ok(new { updated });
    }

    [Authorize(EditMetadata), HttpPost("delisted/clear")]
    public async Task<IActionResult> ClearDelisted(ClearDelistedRequest request, CancellationToken ct) {
        if (request.ChapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var cleared = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id) && c.DelistedAt != null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DelistedAt, (DateTime?)null), ct);
        return Ok(new { cleared });
    }

    [Authorize(DownloadChapters), HttpPost("download")]
    public async Task<IActionResult> DownloadBulk(DownloadChaptersRequest request, CancellationToken ct) {
        if (request.ChapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var chapters = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id) && c.ChapterFileId == null)
            .Select(c => new { c.Id, c.SeriesId, c.Number, SeriesTitle = c.Series!.Title, Archived = c.Series.ArchivedAt != null })
            .ToListAsync(ct);

        if (chapters.Count > 0 && chapters.All(c => c.Archived)) return ConflictMsg("error.series.archived");

        var ordered = chapters.OrderBy(c => c.Number ?? decimal.MaxValue).ThenBy(c => c.Id).ToList();
        var result = await queue.EnqueueChaptersAsync(ordered.Select(c => c.Id).ToList(), DownloadOrigin.Manual, currentUser.UserId, ct);
        var titles = ordered.GroupBy(c => c.SeriesId).ToDictionary(g => g.Key, g => g.First().SeriesTitle);
        foreach (var batch in result.Queued.GroupBy(item => item.SeriesId))
            await downloadBatches.QueuedAsync(batch.Key, titles[batch.Key], batch.Select(item => item.Id).ToList());
        return Ok(new { queued = result.Queued.Count, error = result.Error is null ? null : Localizer.Get(result.Error) });
    }

    [Authorize(EditMetadata), HttpPut("link")]
    public async Task<IActionResult> Link(LinkChaptersRequest request, CancellationToken ct) {
        if (request.ChapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var chapters = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id)).ToListAsync(ct);
        if (chapters.Count != request.ChapterIds.Length) return NotFound();
        var seriesId = chapters[0].SeriesId;
        if (chapters.Any(c => c.SeriesId != seriesId)) return Fail("error.chapter.differentSeries");

        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);

        var (file, failure) = await LinkableFileAsync(seriesId, request.RelativePath, ct);
        if (file is null) return failure!;
        foreach (var chapter in chapters) chapter.ChapterFileId = file.Id;
        await db.SaveChangesAsync(ct);
        archives.InvalidateSeriesPageSlices(seriesId);
        return Ok(new { fileId = file.Id, linked = chapters.Count });
    }

    async Task<(ChapterFile? File, IActionResult? Failure)> LinkableFileAsync(int seriesId, string requestedPath, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series?.RootFolder is null) return (null, Fail("error.chapter.noRootFolder"));

        var absPath = LibraryPaths.ResolveNoLinks(series.RootFolder.Path, requestedPath);
        if (absPath is null) return (null, Fail("error.chapter.pathOutsideRoot"));

        var relativePath = Path.GetRelativePath(series.RootFolder.Path, absPath);
        if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
            relativePath.StartsWith(".." + Path.DirectorySeparatorChar, Ordinal) ||
            LibraryPaths.TopFolder(relativePath) is "" or "." or "..")
            return (null, Fail("error.chapter.pathOutsideRoot"));

        if (LibraryPaths.TopFolder(relativePath) is { } topFolder &&
            !LibraryPaths.FolderComparer.Equals(topFolder, series.FolderName)) {
            var otherFolders = (await db.Series.Where(s => s.RootFolderId == series.RootFolderId && s.Id != series.Id).Select(s => s.FolderName)
                    .ToListAsync(ct))
                .ToHashSet(LibraryPaths.FolderComparer);
            if (otherFolders.Contains(topFolder)) return (null, Fail("error.chapter.pathInOtherSeries"));
        }
        if (!System.IO.File.Exists(absPath)) return (null, Fail("error.chapter.fileNotFound"));
        var file = await db.ChapterFiles.FirstOrDefaultAsync(f => f.SeriesId == seriesId && f.RelativePath == relativePath, ct);
        if (file is null) {
            file = new ChapterFile {
                SeriesId = seriesId, RelativePath = relativePath, Size = new FileInfo(absPath).Length, SourceName = "Manual",
                DateAdded = UtcNow};
            ChapterFileQualityService.StampTierOnly(file, sourceRegistry.Find(file.SourceName)?.Kind, null);
            db.ChapterFiles.Add(file);
            await db.SaveChangesAsync(ct);
        }
        return (file, null);
    }

    [Authorize(EditMetadata), HttpPut("unlink")]
    public async Task<IActionResult> Unlink([FromBody] int[] chapterIds, CancellationToken ct) {
        var chapters = await db.Chapters.Where(c => chapterIds.Contains(c.Id)).ToListAsync(ct);
        List<IDisposable> locks = [];
        try {
            foreach (var seriesId in chapters.Select(c => c.SeriesId).Distinct().Order())
                locks.Add(await SeriesLocks.SeriesAsync(seriesId, ct));
            foreach (var chapter in chapters) chapter.ChapterFileId = null;
            await db.SaveChangesAsync(ct);
            foreach (var seriesId in chapters.Select(c => c.SeriesId).Distinct())
                archives.InvalidateSeriesPageSlices(seriesId);
        } finally { locks.ForEach(l => l.Dispose()); }
        return Ok(new { unlinked = chapters.Count });
    }

    [Authorize(EditMetadata), HttpPost]
    public async Task<IActionResult> Add(AddChapterRequest request, [FromServices] IAppSettings settings, CancellationToken ct) {
        var title = Blank(request.Title) ? null : request.Title.Trim();
        if (ChapterEditFailure(request.Number, request.Volume, title) is { } invalid) return Fail(invalid);
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == request.SeriesId, ct);
        if (series is null) return NotFound();
        Chapter chapter;
        using (await SeriesLocks.SeriesAsync(series.Id, ct)) {
            var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct);
            var language = ChapterFileLanguage.SeriesLanguages(chapters).Order(Ord).FirstOrDefault()
                           ?? FileNameBuilder.DefaultLanguage;
            chapter = new Chapter {
                SeriesId = series.Id, Number = request.Number, NumberRaw = NumberRawOf(request.Number), Volume = request.Volume,
                Title = title, IsOneShot = IsOneShotFor(request.Number, request.Volume, title), Language = language};
            if (chapters.FirstOrDefault(c => SameIdentity(c, chapter)) is { } taken)
                return ConflictMsg("error.chapter.numberTaken", new { label = ChapterLabel.For(taken) });
            ChapterFile? file = null;
            if (!Blank(request.RelativePath)) {
                (file, var failure) = await LinkableFileAsync(series.Id, request.RelativePath, ct);
                if (file is null) return failure!;
            }
            var skipSpecials = await settings.GetAsync(MonitoringUnmonitorSpecials, ct) == "true";
            chapter.Wanted = !Chapter.IsVolumeEntry(chapter) &&
                             Chapter.WantedUnder(series.MonitorNewItems, chapter.Number, skipSpecials);
            chapter.ChapterFileId = file?.Id;
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
            if (file is not null) archives.InvalidateSeriesPageSlices(series.Id);
        }
        return Ok(new { id = chapter.Id });
    }

    [Authorize(EditMetadata), HttpPut("{id:int}")]
    public async Task<IActionResult> Edit(
        int id, EditChapterRequest request, [FromServices] ChapterSyncService sync,
        [FromServices] CbzLinkService links, CancellationToken ct) {
        var title = Blank(request.Title) ? null : request.Title.Trim();
        if (ChapterEditFailure(request.Number, request.Volume, title) is { } invalid) return Fail(invalid);
        var seriesId = await db.Chapters.Where(c => c.Id == id).Select(c => (int?)c.SeriesId).FirstOrDefaultAsync(ct);
        if (seriesId is null) return NotFound();
        return await RenumberAsync(seriesId.Value, [id], _ => (request.Number, request.Volume, title), sync, links, ct);
    }

    [Authorize(EditMetadata), HttpPut("renumber")]
    public async Task<IActionResult> Renumber(
        RenumberChaptersRequest request, [FromServices] ChapterSyncService sync,
        [FromServices] CbzLinkService links, CancellationToken ct) {
        if (request.ChapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        if (request.Shift is null or 0 && !request.SetVolume) return Fail("error.chapter.nothingToChange");
        if (request.SetVolume && request.Volume is < 0) return Fail("error.chapter.volumeInvalid");
        var seriesIds = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id)).Select(c => c.SeriesId).Distinct().ToListAsync(ct);
        if (seriesIds.Count > 1) return Fail("error.chapter.differentSeries");
        if (seriesIds.Count == 0) return NotFound();
        return await RenumberAsync(
            seriesIds[0], request.ChapterIds,
            c => (c.Number is { } n && request.Shift is { } shift ? n + shift : c.Number, request.SetVolume ? request.Volume : c.Volume, c.Title),
            sync, links, ct);
    }

    async Task<IActionResult> RenumberAsync(
        int seriesId, IReadOnlyCollection<int> ids, Func<Chapter, (decimal? Number, int? Volume, string? Title)> target,
        ChapterSyncService sync, CbzLinkService links, CancellationToken ct) {
        var changedCount = 0;
        using (await SeriesLocks.SeriesAsync(seriesId, ct)) {
            var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId).Include(c => c.SourceLinks).ToListAsync(ct);
            var wanted = ids.ToHashSet();
            var selected = chapters.Where(c => wanted.Contains(c.Id)).ToList();
            if (selected.Count != wanted.Count) return NotFound();

            List<Chapter> edited = [];
            var now = UtcNow;
            foreach (var chapter in selected) {
                var (number, volume, title) = target(chapter);
                if (number is < 0) return Fail("error.chapter.numberInvalid");
                if (number is null && volume is null && title is null)
                    return Fail("error.chapter.oneShotNeedsTitle");
                if (number == chapter.Number && volume == chapter.Volume && title == chapter.Title) continue;

                chapter.NumberRaw = number == chapter.Number ? chapter.NumberRaw : NumberRawOf(number);
                chapter.Number = number;
                chapter.Volume = volume;
                chapter.Title = title;
                chapter.IsOneShot = IsOneShotFor(number, volume, title);
                chapter.EditedAt = now;
                edited.Add(chapter);
            }
            foreach (var chapter in edited) {

                var clash = chapters.FirstOrDefault(
                    other => !ReferenceEquals(other, chapter) && SameIdentity(other, chapter) && (other.EditedAt is not null || chapter.Number is null || (other.ChapterFileId is not null && chapter.ChapterFileId is not null && other.ChapterFileId != chapter.ChapterFileId) || other.SourceLinks.Any(l => chapter.SourceLinks.Any(m => m.SourceMappingId == l.SourceMappingId))));
                if (clash is not null)
                    return ConflictMsg("error.chapter.numberTaken", new { label = ChapterLabel.For(chapter) });
            }
            if (edited.Count == 0) return Ok(new { edited = 0 });

            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await db.SaveChangesAsync(ct);
            if (await sync.HealDuplicatesUnderLockAsync(seriesId, [.. edited.Select(c => c.Id)], ct) is { } unmerged) {
                await transaction.RollbackAsync(ct);
                return ConflictMsg("error.chapter.cannotMerge", new { label = unmerged });
            }
            await transaction.CommitAsync(ct);
            changedCount = edited.Count;
        }

        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series?.RootFolder is not null)
            try { await links.RescanSeriesAsync(series, ct); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning(ex, "Rescan after renumbering chapters of '{Title}' failed", series.Title);
            }
        archives.InvalidateSeriesPageSlices(seriesId);
        return Ok(new { edited = changedCount });
    }

    static string? ChapterEditFailure(decimal? number, int? volume, string? title) =>
        number is < 0 ? "error.chapter.numberInvalid"
        : volume is < 0 ? "error.chapter.volumeInvalid"
        : number is null && volume is null && title is null ? "error.chapter.oneShotNeedsTitle" : null;
    static bool IsOneShotFor(decimal? number, int? volume, string? title) =>
        number is null && (volume is null || title is not null);
    static string? NumberRawOf(decimal? number) =>
        number?.ToString("0.###", Inv);
    static bool SameIdentity(Chapter a, Chapter b) {
        if (!SourceLanguages.Same(a.Language, b.Language)) return false;
        if (a.Number is not null || b.Number is not null)
            return a.Number == b.Number && (a.Volume is null || b.Volume is null || a.Volume == b.Volume);
        if (Chapter.IsVolumeEntry(a) || Chapter.IsVolumeEntry(b))
            return Chapter.IsVolumeEntry(a) && Chapter.IsVolumeEntry(b) && a.Volume == b.Volume;
        return EqI(a.Title, b.Title);
    }

    [Authorize(DeleteSeries), HttpDelete]
    public async Task<IActionResult> Delete(
        [FromBody] int[] chapterIds, [FromServices] ChapterFileDeletion deletion, [FromServices] ReadingProgressService progress,
        CancellationToken ct, bool permanent = false) {
        if (chapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var seriesIds = await db.Chapters.Where(c => chapterIds.Contains(c.Id)).Select(c => c.SeriesId).Distinct().ToListAsync(ct);
        if (seriesIds.Count == 0) return Ok(new { deleted = 0 });

        if (seriesIds.Count > 1) return Fail("error.chapter.differentSeries");
        var seriesId = seriesIds[0];

        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        var chapters = await db.Chapters.Where(c => chapterIds.Contains(c.Id) && c.SeriesId == seriesId).ToListAsync(ct);
        if (chapters.Count == 0) return Ok(new { deleted = 0 });
        var deletingIds = chapters.Select(c => c.Id).ToList();

        if (await SeriesLocks.InFlight(db.DownloadQueue)
                .AnyAsync(q => q.ChapterId != null && deletingIds.Contains(q.ChapterId.Value), ct))
            return ConflictMsg("error.chapter.activeDownloadDelete");
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        var fileIds = chapters.Where(c => c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value).ToHashSet();
        var fileIdList = fileIds.ToList();
        var stillReferenced = (await db.Chapters
                .Where(c => c.ChapterFileId != null && fileIdList.Contains(c.ChapterFileId.Value) && !deletingIds.Contains(c.Id))
                .Select(c => c.ChapterFileId!.Value)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var batchFiles = await db.ChapterFiles.Where(f => fileIdList.Contains(f.Id)).ToListAsync(ct);

        var resolved = batchFiles.ToDictionary(f => f.Id, f => series?.RootFolder is null ? null : LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath));
        var claimedPaths = await deletion.ClaimedAsync(resolved.Values.OfType<string>().ToList(), fileIds.Where(id => !stillReferenced.Contains(id)).ToHashSet(), ct);

        var toBin = new List<(ChapterFile File, string AbsPath, List<Chapter> Chapters)>();

        var onFile = chapters.Where(c => c.ChapterFileId != null).ToLookup(c => c.ChapterFileId!.Value);
        foreach (var file in batchFiles) {
            if (stillReferenced.Contains(file.Id)) continue;

            var absPath = resolved[file.Id];
            if (absPath is null || !claimedPaths.Contains(absPath)) {
                if (series?.RootFolder is not null && absPath is null)
                    logger.LogWarning("Refusing to delete {File}: resolves outside {Root} or through a linked folder",
                        file.RelativePath, series.RootFolder.Path);
                if (absPath is not null && (System.IO.File.Exists(absPath) || new FileInfo(absPath).LinkTarget is not null))
                    toBin.Add((file, absPath, onFile[file.Id].ToList()));
            }
            archives.Invalidate(file.Id);
            db.ChapterFiles.Remove(file);
        }
        if (!permanent && toBin.Count > 0 &&
            deletion.Bin.Refusal(series!.RootFolder!.Path, toBin.Select(f => f.AbsPath)) is { } refusal)
            return BinRefusedMsg(refusal);
        var entries = (permanent ? [] : toBin)
            .Select(f => deletion.Bin.Record(series!, series!.RootFolder!.Path, f.File.RelativePath, f.AbsPath, f.File, f.Chapters, RecycleReason.RemoveChapter))
            .ToList();
        var finished = await progress.FinishedAmongAsync(deletingIds, ct);
        db.Chapters.RemoveRange(chapters);
        await db.SaveChangesAsync(ct);
        archives.InvalidateSeriesPageSlices(seriesId);
        await progress.WithdrawMarksAsync(seriesId, finished, CancellationToken.None);

        List<RecycleBinEntry> stuck = [];
        foreach (var entry in entries)
            if (!await deletion.Bin.MoveInAsync(entry, CancellationToken.None)) stuck.Add(entry);
        await deletion.Bin.ForgetAsync(stuck);
        if (permanent) foreach (var (_, absPath, _) in toBin) deletion.DeleteFromDisk(absPath);
        return Ok(new { deleted = chapters.Count });
    }

    [Authorize(DeleteSeries), HttpPost("deletefiles")]
    public async Task<IActionResult> DeleteFiles(
        [FromBody] int[] chapterIds, [FromServices] ChapterFileDeletion deletion, CancellationToken ct,
        bool permanent = false) {
        if (chapterIds.Length == 0) return Fail("error.chapter.noChaptersSelected");
        var seriesIds = await db.Chapters.Where(c => chapterIds.Contains(c.Id)).Select(c => c.SeriesId).Distinct().ToListAsync(ct);
        if (seriesIds.Count == 0) return Ok(new ChapterFileDeletion.Result(0, 0, 0, 0));
        if (seriesIds.Count > 1) return Fail("error.chapter.differentSeries");
        var seriesId = seriesIds[0];
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        var fileIds = await db.Chapters.Where(c => chapterIds.Contains(c.Id) && c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => c.ChapterFileId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (fileIds.Count == 0) return Ok(new ChapterFileDeletion.Result(0, 0, 0, 0));

        if (await SeriesLocks.InFlight(db.DownloadQueue)
                .AnyAsync(q => q.ChapterId != null &&
                               db.Chapters.Any(c => c.Id == q.ChapterId && c.ChapterFileId != null && fileIds.Contains(c.ChapterFileId.Value)), ct))
            return ConflictMsg("error.chapter.activeDownloadDelete");
        var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId, ct);
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");
        var files = await db.ChapterFiles.Where(f => fileIds.Contains(f.Id)).ToListAsync(ct);
        if (permanent) return Ok(await deletion.DeleteAsync(series, files, ct));
        var paths = files.Select(f => LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath)).OfType<string>();
        if (deletion.Bin.Refusal(series.RootFolder.Path, paths) is { } refusal) return BinRefusedMsg(refusal);
        return Ok(await deletion.DeleteAsync(series, files, ct, RecycleReason.DeleteFile));
    }

    [Authorize(DownloadChapters), HttpPost("{id:int}/search")]
    public async Task<IActionResult> Search(int id, CancellationToken ct) {

        if (await db.Chapters.AnyAsync(c => c.Id == id && c.Series!.ArchivedAt != null, ct))
            return ConflictMsg("error.series.archived");
        try {
            var item = await queue.EnqueueChapterAsync(id, ct, DownloadOrigin.Manual, currentUser.UserId);
            return item is null ? ConflictMsg("error.chapter.alreadyQueued") : Ok(new { queueItemId = item.Id });
        } catch (EnqueueRefusedException ex) { return Fail(ex.Key); } catch (ChapterUnavailableException ex) { return Fail(ex.Key); } catch (InvalidOperationException ex) {
            logger.LogWarning(ex, "Could not queue chapter {ChapterId}", id);
            return Fail("error.chapter.enqueueFailed");
        }
    }

    [Authorize(DownloadChapters), HttpPost("{id:int}/download-from")]
    public async Task<IActionResult> DownloadFrom(
        int id, DownloadChapterFromRequest request, [FromServices] UpgradeEvaluationService upgrades,
        CancellationToken ct) {
        var chapter = await db.Chapters.FindAsync([id], ct);
        if (chapter is null) return NotFound();
        if (await db.Series.AnyAsync(s => s.Id == chapter.SeriesId && s.ArchivedAt != null, ct))
            return ConflictMsg("error.series.archived");
        var mapping = await db.SourceMappings.FindAsync([request.SourceMappingId], ct);
        if (mapping is null) return Fail("error.chapter.mappingNotFound");
        if (mapping.SeriesId != chapter.SeriesId) return Fail("error.chapter.mappingWrongSeries");
        if (!mapping.Enabled) return Fail("error.chapter.mappingDisabled");
        if (!await sourceAvailability.IsEnabledAsync(mapping.SourceName, ct))
            return Fail("error.sourceMapping.sourceDisabled", new { name = mapping.SourceName });
        try {
            var replaceInfo = await ReplaceInfoAsync(id, mapping.SourceName, await upgrades.ForSeriesAsync(chapter.SeriesId, ct), ct);
            var item = await queue.EnqueueChapterAsync(id, ct, DownloadOrigin.Manual, currentUser.UserId, request.SourceMappingId, replaceInfo);
            if (item is null) return ConflictMsg("error.chapter.alreadyQueued");

            return item.PreferredMappingId == request.SourceMappingId
                ? Ok(new { queueItemId = item.Id })
                : ConflictMsg("error.chapter.alreadyDownloading");
        } catch (EnqueueRefusedException ex) { return Fail(ex.Key); } catch (ChapterUnavailableException ex) { return Fail(ex.Key); } catch (InvalidOperationException ex) {
            logger.LogWarning(ex, "Could not queue chapter {ChapterId}", id);
            return Fail("error.chapter.enqueueFailed");
        }
    }

    [Authorize(DownloadChapters), HttpPost("redownload")]
    public async Task<IActionResult> Redownload(RedownloadRequest request, [FromServices] UpgradeEvaluationService upgrades, CancellationToken ct) {

        if (await db.Series.AnyAsync(s => s.Id == request.SeriesId && s.ArchivedAt != null, ct))
            return ConflictMsg("error.series.archived");
        var mapping = await db.SourceMappings
            .FirstOrDefaultAsync(m => m.SeriesId == request.SeriesId && m.SourceName == request.SourceName, ct);
        if (mapping is null || sourceRegistry.Find(request.SourceName) is not { } source) return NotFound();
        if (!mapping.Enabled) return Fail("error.chapter.mappingDisabled");
        if (!await sourceAvailability.IsEnabledAsync(source.Name, ct))
            return Fail("error.sourceMapping.sourceDisabled", new { name = source.Name });
        var candidates = (await db.Chapters
                .Where(c => c.SeriesId == request.SeriesId && c.ChapterFile != null && c.ChapterFile.SourceName != request.SourceName)
                .Select(c => new { c.Id, c.Number, From = c.ChapterFile!.SourceName })
                .ToListAsync(ct))

            .Where(c => sourceRegistry.Find(c.From) is not null)
            .ToList();
        if (candidates.Count == 0) return Ok(new { queued = 0, unavailable = 0 });

        var listed = (await chapterLists.GetAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct))
            .Where(c => c.Number is not null)
            .Select(c => c.Number!.Value)
            .ToHashSet();
        var evaluator = await upgrades.ForSeriesAsync(request.SeriesId, ct);
        var queued = 0;
        var unavailable = 0;
        List<int> queuedItemIds = [];
        foreach (var chapter in candidates) {
            if (chapter.Number is null || !listed.Contains(chapter.Number.Value)) {
                unavailable++;
                continue;
            }
            try {
                var replaceInfo = await ReplaceInfoAsync(chapter.Id, request.SourceName, evaluator, ct);
                if (await queue.EnqueueChapterAsync(chapter.Id, ct, DownloadOrigin.Manual, currentUser.UserId,
                        replaceInfo: replaceInfo, priority: QueuePriorities.For(DownloadOrigin.Manual, candidates.Count > 1)) is { } item) {
                    queued++;
                    queuedItemIds.Add(item.Id);
                }
            } catch (InvalidOperationException ex) {
                logger.LogWarning(ex, "Could not queue chapter {ChapterId} for re-download", chapter.Id);
            }
        }

        var seriesTitle = await db.Series.Where(s => s.Id == request.SeriesId).Select(s => s.Title).FirstOrDefaultAsync(ct);
        await downloadBatches.QueuedAsync(request.SeriesId, seriesTitle ?? "", queuedItemIds, DownloadOrigin.Manual);
        return Ok(new { queued, unavailable });
    }

    async Task<UpgradeInfo?> ReplaceInfoAsync(int chapterId, string sourceName, UpgradeEvaluator? evaluator, CancellationToken ct) {
        var row = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => new { c.Language, File = c.ChapterFile!, Shared = db.Chapters.Count(o => o.ChapterFileId == c.ChapterFileId) > 1 })
            .FirstOrDefaultAsync(ct);
        if (row is null || row.Shared || !UpgradeTrash.IsReplaceable(row.File.RelativePath)) return null;
        var tier = QualityTierResolver.Resolve(sourceRegistry.Find(sourceName)?.Kind, null, Path.GetFileName(row.File.RelativePath), isVolume: false);
        return new UpgradeInfo {
            ChapterFileId = row.File.Id, Force = true,
            IgnoreGuards = currentUser.Permissions.Grants(MakiPermission.ManageDownloadQueue),
            ProfileId = evaluator?.Profile.Id ?? 0, ProfileVersion = evaluator?.Profile.Version ?? 0,
            Before = UpgradeEvaluator.Snapshot(row.File, evaluator?.Evaluate(row.File, row.Language)?.Score.Score ?? 0),
            Predicted = new QualitySnapshot { Tier = QualitySnapshot.TierName(tier), SourceName = sourceName }};
    }
}
