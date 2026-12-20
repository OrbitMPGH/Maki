namespace Maki.Api.Services;

public record ImportBatchFolderDto(int Id, string OriginalFolderName, string FolderName, int? SeriesId,
    string SeriesTitle, bool CreatedSeries, string FolderAction, int FileCount, int BuiltCount, DateTime? UndoneAt,
    bool LinkPending, bool SeriesGone, bool DiskPending);

public record ImportBatchDto(string BatchId, int RootFolderId, DateTime CreatedAt, IReadOnlyList<ImportBatchFolderDto> Folders);
public record ImportUndoOutcome(int Id, string FolderName, bool Undone, string? Error, IReadOnlyList<string>? Warnings = null);

public class LibraryImportUndoService(MakiDbContext db, SourceMatchQueue matchQueue, CoverService coverService,
    StatsEventService stats, ReaderArchiveCache archives, MangaBakaLocalStore mangaBakaStore, ILocalizer localizer,
    ICurrentUser currentUser, ILogger<LibraryImportUndoService> logger) {
    public const int RetentionDays = 30;
    internal static TimeSpan MatchWait { get; set; } = Secs(30);
    const int MaxBatches = 20;
    public async Task<List<ImportBatchDto>> RecentAsync(int? rootFolderId, CancellationToken ct) {
        var since = UtcNow.AddDays(-RetentionDays);
        var rows = (await db.ImportBatchFolders.AsNoTracking()
                .Where(r => r.CreatedAt >= since && (rootFolderId == null || r.RootFolderId == rootFolderId))
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .ToListAsync(ct))
            .Where(r => CanSeeRoot(r.RootFolderId)).ToList();
        var seriesIds = rows.Select(r => r.SeriesId).OfType<int>().Distinct().ToList();
        var series = await db.Series.IgnoreQueryFilters().Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, Pending = s.SourceMatchPending || s.PendingImportLink != PendingImportLink.None })
            .ToDictionaryAsync(s => s.Id, s => s.Pending, ct);
        return rows.GroupBy(r => r.BatchId).Take(MaxBatches)
            .Select(g => new ImportBatchDto(
                g.Key,
                g.First().RootFolderId,
                g.Min(r => r.CreatedAt),
                g.OrderBy(r => r.OriginalFolderName, OrdIgnoreCase)
                    .Select(r => {
                        var operations = ImportOperations.Parse(r.OperationsJson);
                        var exists = r.SeriesId is { } id && series.ContainsKey(id);
                        return new ImportBatchFolderDto(
                            r.Id, r.OriginalFolderName, r.FolderName, r.SeriesId, r.SeriesTitle, r.CreatedSeries,
                            operations.FolderAction, operations.RegisteredFileIds.Count, operations.Built.Count,
                            r.UndoneAt, exists && series[r.SeriesId!.Value], !exists && r.UndoneAt is null,
                            r.UndoneAt is not null && operations.DiskPending);
                    })
                    .ToList()))
            .ToList();
    }

    public async Task<List<ImportUndoOutcome>?> UndoBatchAsync(string batchId, CancellationToken ct) {
        var rows = (await db.ImportBatchFolders.AsNoTracking().Where(r => r.BatchId == batchId)
                .Select(r => new { r.Id, r.RootFolderId, r.SeriesId, r.UndoneAt, r.OriginalFolderName, r.OperationsJson })
                .ToListAsync(ct))
            .Where(r => CanSeeRoot(r.RootFolderId)).ToList();
        if (rows.Count == 0) return null;
        var seriesIds = rows.Select(r => r.SeriesId).OfType<int>().Distinct().ToList();
        var existing = (await db.Series.IgnoreQueryFilters().Where(s => seriesIds.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct))
            .ToHashSet();
        List<ImportUndoOutcome> outcomes = [];
        foreach (var row in rows.Where(
            r => r.UndoneAt is null ? r.SeriesId is { } id && existing.Contains(id) : ImportOperations.Parse(r.OperationsJson).DiskPending))
            try {
                outcomes.Add(await UndoFolderAsync(row.Id, ct)
                    ?? new ImportUndoOutcome(row.Id, row.OriginalFolderName, false, localizer.Get("error.libraryImport.undoFailed")));
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogWarning(ex, "Undoing the import of '{Folder}' failed", row.OriginalFolderName);
                db.ChangeTracker.Clear();
                outcomes.Add(new ImportUndoOutcome(row.Id, row.OriginalFolderName, false, localizer.Get("error.libraryImport.undoFailed")));
            }
        return outcomes;
    }

    public async Task<ImportUndoOutcome?> UndoFolderAsync(int id, CancellationToken ct) {
        var row = await db.ImportBatchFolders.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (row is null || !CanSeeRoot(row.RootFolderId)) return null;
        try { return await UndoAsync(row, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Undoing the import of '{Folder}' failed", row.OriginalFolderName);

            db.ChangeTracker.Clear();
            return Refused(row, "error.libraryImport.undoFailed");
        }
    }

    async Task<ImportUndoOutcome> UndoAsync(ImportBatchFolder row, CancellationToken ct) {
        var operations = ImportOperations.Parse(row.OperationsJson);
        if (row.UndoneAt is not null)
            return operations.DiskPending
                ? await RetryDiskAsync(row, operations, ct)
                : Refused(row, "error.libraryImport.undoAlreadyDone");
        var root = await db.RootFolders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == row.RootFolderId, ct);
        if (root is null || !Directory.Exists(root.Path)) return Refused(row, "error.libraryImport.rootUnavailable");
        var series = row.SeriesId is { } seriesId
            ? await db.Series.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct)
            : null;
        if (series is null) return Refused(row, "error.libraryImport.undoSeriesGone");

        if (row.CreatedSeries && !currentUser.Has(MakiPermission.DeleteSeries) &&
            (row.UserId is null || row.UserId != currentUser.UserId))
            return Refused(row, "error.libraryImport.undoNeedsDeleteSeries");

        if (!row.CreatedSeries && operations.PreviousArchivedAt is not null && series.ArchivedAt is null &&
            !currentUser.Has(MakiPermission.ArchiveSeries))
            return Refused(row, "error.libraryImport.undoNeedsArchiveSeries");
        var registered = operations.RegisteredFileIds.ToHashSet();
        if (await RefusalAsync(row, series.Id, registered, ct) is { } early) return Refused(row, early);

        var before = (series.SourceMatchPending, series.PendingImportLink);
        var matchMayHaveRun = false;
        var committed = false;
        try {
            before = await StopPendingAsync(series.Id, row.CreatedSeries, ct);

            matchMayHaveRun = !matchQueue.MatchInProgress(series.Id).IsCompleted;
            try { await matchQueue.MatchInProgress(series.Id).WaitAsync(MatchWait, ct); } catch (TimeoutException) {
                await RestorePendingAsync(series.Id, before, matchRunning: true);
                return Refused(row, "error.libraryImport.undoMatchRunning");
            }

            using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

            if (await db.ImportBatchFolders.AsNoTracking().Where(r => r.Id == row.Id).Select(r => r.UndoneAt).FirstOrDefaultAsync(ct) is not null)
                return Refused(row, "error.libraryImport.undoAlreadyDone");
            if (!await db.Series.IgnoreQueryFilters().AnyAsync(s => s.Id == series.Id, ct))
                return Refused(row, "error.libraryImport.undoSeriesGone");
            if (await RefusalAsync(row, series.Id, registered, ct) is { } late) {
                await RestorePendingAsync(series.Id, before, matchRunning: false, matchMayHaveRun);
                return Refused(row, late);
            }
            using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
            var targetDir = LibraryPaths.ResolveNoLinks(root.Path, row.FolderName);
            var sourceDir = LibraryPaths.ResolveNoLinks(root.Path, row.OriginalFolderName);
            if (await FolderProblemAsync(row, operations, series.Id, registered, targetDir, sourceDir, ct) is { } problem) {
                await RestorePendingAsync(series.Id, before, matchRunning: false, matchMayHaveRun);
                return Refused(row, problem, new { name = row.OriginalFolderName, folder = row.FolderName });
            }

            var tracked = await db.Series.IgnoreQueryFilters().FirstAsync(s => s.Id == series.Id, ct);
            var linked = await db.Chapters
                .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null && registered.Contains(c.ChapterFileId.Value))
                .ToListAsync(ct);

            var builtFromFiles = row.CreatedSeries || operations.ChapterIdFloor is not { } floor
                ? []
                : await BuiltFromFilesAsync(linked.Where(c => c.Id > floor && (operations.ChapterIdCeiling is not { } ceiling || c.Id <= ceiling)).ToList(), ct);
            foreach (var chapter in linked) {
                if (builtFromFiles.Contains(chapter.Id)) {
                    db.Chapters.Remove(chapter);
                    continue;
                }
                chapter.ChapterFileId = null;
                if (operations.PreviousFileRemovedAt.TryGetValue(chapter.Id, out var removedAt))
                    chapter.FileRemovedAt = removedAt;
            }
            var files = await db.ChapterFiles.Where(f => f.SeriesId == series.Id && registered.Contains(f.Id)).ToListAsync(ct);
            db.ChapterFiles.RemoveRange(files);
            var seriesKey = SeriesIdentity.For(tracked);
            string? removedPayload = null;
            if (row.CreatedSeries) {

                removedPayload = await SeriesRemovalRecord.PayloadAsync(tracked, mangaBakaStore, logger, ct);
                await SeriesRemovalRecord.BumpRecommendationOwnersAsync(db, series.Id, ct);
                db.Series.Remove(tracked);
            } else {
                tracked.PendingImportLink = PendingImportLink.None;
                if (operations.PreviousSeriesFolderName is { } previousFolder) tracked.FolderName = previousFolder;
                if (operations.PreviousRootFolderId is { } previousRoot) {
                    if (tracked.RootFolderId != previousRoot)
                        await HealthInventory.MoveSeriesAsync(db, series.Id, previousRoot, [], ct);
                    tracked.RootFolderId = previousRoot;
                }

                if (operations.PreviousArchivedAt is { } archivedAt && tracked.ArchivedAt is null) {
                    tracked.ArchivedAt = archivedAt;
                    tracked.ArchivedByUserId = operations.PreviousArchivedByUserId;
                    tracked.NextCheckAt = null;
                    var archivedId = series.Id;
                    await QueueItemCancellation.CancelAsync(db, q => q.SeriesId == archivedId && q.HealthOperationId == null, ct);
                }
            }

            if (operations.WroteCover && coverService.LibraryCoverHash(series.Id) is { } coverHash &&
                !operations.CoverHashes.Contains(coverHash, OrdIgnoreCase))
                operations.CoverHashes.Add(coverHash);
            row.UndoneAt = UtcNow;
            operations.DiskPending = true;
            row.OperationsJson = operations.Serialize();
            await db.SaveChangesAsync(CancellationToken.None);
            committed = true;
            foreach (var file in files) archives.Invalidate(file.Id);
            if (row.CreatedSeries) {
                coverService.DeleteCover(series.Id);
                await stats.RecordAsync(StatsEventType.SeriesRemoved, null, series.Title,
                    payloadJson: removedPayload, seriesKey: seriesKey,
                    hiddenAfterRemoval: tracked.Incognito == IncognitoMode.Full, ct: CancellationToken.None);
            }
            List<string> warnings = [];

            var complete = RestoreDisk(row, operations, root.Path, targetDir!, sourceDir!, oldNameOwned: false, warnings);
            await SaveDiskOutcomeAsync(row, operations, complete, warnings);
            logger.LogInformation("Undid the import of '{Folder}' into series {SeriesId}", row.OriginalFolderName, series.Id);
            return new ImportUndoOutcome(row.Id, row.OriginalFolderName, true, null, warnings.Count > 0 ? warnings : null);
        } catch (Exception ex) when (!committed) {

            logger.LogWarning(ex, "Undoing the import of '{Folder}' failed before anything changed", row.OriginalFolderName);
            db.ChangeTracker.Clear();
            try { await RestorePendingAsync(series.Id, before, matchRunning: false, matchMayHaveRun); } catch (Exception restoreEx) {
                logger.LogError(restoreEx, "Could not restore the pending match and link of series {SeriesId}", series.Id);
            }
            if (ex is OperationCanceledException) throw;
            return Refused(row, "error.libraryImport.undoFailed");
        }
    }

    async Task<ImportUndoOutcome> RetryDiskAsync(ImportBatchFolder row, ImportOperations operations, CancellationToken ct) {
        var root = await db.RootFolders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == row.RootFolderId, ct);
        if (root is null || !Directory.Exists(root.Path)) return Refused(row, "error.libraryImport.rootUnavailable");
        using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
        var targetDir = LibraryPaths.ResolveNoLinks(root.Path, row.FolderName);
        var sourceDir = LibraryPaths.ResolveNoLinks(root.Path, row.OriginalFolderName);
        if (targetDir is null || sourceDir is null)
            return Refused(row, "error.libraryImport.undoFolderGone", new { folder = row.FolderName });

        var oldNameOwned = operations.FolderAction is ImportFolderAction.Rename or ImportFolderAction.Merge &&
                           (await SeriesCreationService.SeriesFoldersInRootAsync(db, row.RootFolderId, row.SeriesId, ct))
                           .Contains(row.OriginalFolderName);
        List<string> warnings = [];
        var complete = RestoreDisk(row, operations, root.Path, targetDir, sourceDir, oldNameOwned, warnings);
        await SaveDiskOutcomeAsync(row, operations, complete, warnings);
        return new ImportUndoOutcome(row.Id, row.OriginalFolderName, true, null, warnings.Count > 0 ? warnings : null);
    }

    bool ReturnGathered(ImportBatchFolder row, ImportOperations operations, string rootPath, string sourceDir, List<string> warnings) {
        var complete = true;
        var linkFallback = operations.Gathered.Count > 0 && UpgradeTrash.HardlinksHoldUpCached(rootPath, logger);
        foreach (var file in operations.Gathered.ToList()) {
            var from = LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(row.OriginalFolderName, file));
            var to = LibraryPaths.ResolveNoLinks(rootPath, file);
            if (to is not null && File.Exists(to) && (from is null || !File.Exists(from))) {
                operations.Gathered.Remove(file);
                continue;
            }
            if (from is null || to is null || !File.Exists(from) ||
                SameVolumeMove.Move(from, to, linkFallback).Result != MoveResult.Moved) {
                warnings.Add(localizer.Get("error.libraryImport.undoFileNotMoved", new { name = file, folder = row.OriginalFolderName }));
                complete = false;
                continue;
            }
            operations.Gathered.Remove(file);
        }
        try {
            if (complete && Directory.Exists(sourceDir) && !Directory.EnumerateFileSystemEntries(sourceDir).Any())
                Directory.Delete(sourceDir, recursive: false);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Could not remove {Folder} after putting its loose files back", sourceDir);
        }
        return complete;
    }

    async Task SaveDiskOutcomeAsync(ImportBatchFolder row, ImportOperations operations, bool complete, List<string> warnings) {
        operations.DiskPending = !complete;
        row.OperationsJson = operations.Serialize();
        await db.SaveChangesAsync(CancellationToken.None);
        if (!complete) warnings.Add(localizer.Get("error.libraryImport.undoDiskPending", new { folder = row.FolderName }));
    }

    async Task<string?> FolderProblemAsync(
        ImportBatchFolder row, ImportOperations operations, int seriesId, IReadOnlySet<int> registered,
        string? targetDir, string? sourceDir, CancellationToken ct) {
        if (targetDir is null || sourceDir is null || !Directory.Exists(targetDir)) return "error.libraryImport.undoFolderGone";
        var moves = operations.FolderAction is ImportFolderAction.Rename or ImportFolderAction.Merge;
        if (operations.FolderAction == ImportFolderAction.Rename &&
            !LibraryPaths.IsSameDirectory(sourceDir, targetDir) && Directory.Exists(sourceDir))
            return "error.libraryImport.undoFolderTaken";
        if (moves && (await SeriesCreationService.SeriesFoldersInRootAsync(db, row.RootFolderId, seriesId, ct))
                .Contains(row.OriginalFolderName))
            return "error.libraryImport.folderOwnedByOtherSeries";
        var current = await db.ChapterFiles.Where(f => registered.Contains(f.Id)).Select(f => new { f.Id, f.RelativePath })
            .ToListAsync(ct);
        var renamed = current.Any(
        f => operations.RegisteredPaths.TryGetValue(f.Id, out var recorded) && !string.Equals(LibraryPaths.ComparisonKey(recorded), LibraryPaths.ComparisonKey(f.RelativePath), OrdinalIgnoreCase));
        return renamed ? "error.libraryImport.undoFilesRenamed" : null;
    }

    async Task<string?> RefusalAsync(ImportBatchFolder row, int seriesId, IReadOnlySet<int> registered, CancellationToken ct) {
        if (await SeriesLocks.InFlight(db.DownloadQueue).AnyAsync(q => q.SeriesId == seriesId, ct))
            return "error.libraryImport.undoDownloading";
        var fileIds = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).Select(f => f.Id).ToListAsync(ct);
        if (fileIds.Any(id => !registered.Contains(id))) return "error.libraryImport.undoDownloadedSince";
        if (row.CreatedSeries && await db.ChapterProgress.IgnoreQueryFilters().AnyAsync(p => p.SeriesId == seriesId, ct))
            return "error.libraryImport.undoHasProgress";
        return null;
    }

    async Task<(bool MatchPending, PendingImportLink Link)> StopPendingAsync(int seriesId, bool created, CancellationToken ct) {
        var query = db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId);
        var matchPending = created && await query.Where(s => s.SourceMatchPending)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceMatchPending, false), ct) > 0;
        var link = PendingImportLink.None;
        foreach (var owed in new[] { PendingImportLink.LinkAndComicInfo, PendingImportLink.Link })
            if (await query.Where(s => s.PendingImportLink == owed)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.PendingImportLink, PendingImportLink.None), ct) > 0)
                link = owed;
        return (matchPending, link);
    }

    async Task RestorePendingAsync(int seriesId, (bool MatchPending, PendingImportLink Link) before, bool matchRunning, bool matchMayHaveRun = false) {
        if (before is (false, PendingImportLink.None)) return;
        var none = CancellationToken.None;
        var query = db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId);

        if (before.Link != PendingImportLink.None)
            await query.ExecuteUpdateAsync(u => u.SetProperty(s => s.PendingImportLink, before.Link), none);
        if (matchRunning) {

            if (before.MatchPending) await query.ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceMatchPending, true), none);
            matchQueue.Enqueue(seriesId, SourceMatchLane.Background);
            return;
        }
        if (before.MatchPending &&
            (!matchMayHaveRun ||
             !await db.SourceMappings.IgnoreQueryFilters().AnyAsync(m => m.SeriesId == seriesId, none))) {
            await query.ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceMatchPending, true), none);
            matchQueue.Enqueue(seriesId, SourceMatchLane.Background);
        }

        if (before.Link != PendingImportLink.None && !await query.Select(s => s.SourceMatchPending).FirstOrDefaultAsync(none))
            matchQueue.EnqueueLink(seriesId);
    }

    internal static bool OriginalIntact(ImportBuiltFile built, string originalPath) {
        if (built.Kind is null || built.Pages is null) return false;
        if (built.Kind == "looseImages") {

            return built.Pages.Count > 0 && Directory.Exists(originalPath) &&
                   built.Pages.All(page => File.Exists(Path.Combine(originalPath, page)));
        }
        if (!File.Exists(originalPath)) return false;
        var found = ComicSourceScanner.Scan(originalPath);
        if (built.Entry is not null) return found.Any(s => Eq(s.Entry, built.Entry));
        return built.Pages.Count > 0 && found.Any(s => s.Entry is null && built.Pages.All(s.Pages.ToHashSet(Ord).Contains));
    }

    bool RestoreDisk(
        ImportBatchFolder row, ImportOperations operations, string rootPath, string targetDir, string sourceDir,
        bool oldNameOwned, List<string> warnings) {
        var complete = true;
        var movedBack = operations.FolderAction == ImportFolderAction.Rename &&
                        !LibraryPaths.IsSameDirectory(sourceDir, targetDir) &&
                        !Directory.Exists(targetDir) && Directory.Exists(sourceDir);
        var folderName = movedBack ? row.OriginalFolderName : row.FolderName;
        var folderDir = movedBack ? sourceDir : targetDir;

        List<ImportBuiltFile> remaining = [];
        foreach (var built in operations.Built) {
            var target = LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(folderName, built.Name));
            var rebuilt = built.Action == ImportFileAction.RebuildInPlace;
            var original = rebuilt
                ? built.Aside is null ? null : LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(folderName, built.Aside))
                : LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(folderName, built.Source));
            if (target is null) continue;
            if (!File.Exists(target)) {

                if (rebuilt && original is not null && File.Exists(original) && !TryMove(original, target, built)) {
                    remaining.Add(built);
                    complete = false;
                }
                continue;
            }
            if (original is null || ComicSourceConverter.IsSameFile(target, original) || !OriginalIntact(built, original)) {
                warnings.Add(localizer.Get("error.libraryImport.undoKeptBuilt", new { name = built.Name }));
                remaining.Add(built);
                continue;
            }
            if (built.Digest is not null &&
                !string.Equals(built.Digest, ImportBuiltFile.DigestOf(target), OrdinalIgnoreCase)) {

                warnings.Add(localizer.Get("error.libraryImport.undoKeptReplaced", new { name = built.Name }));
                continue;
            }
            try {
                if (rebuilt) {

                    File.Move(original, target, overwrite: true);
                } else File.Delete(target);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning(ex, "Could not remove {File}, which the undone import built", target);
                warnings.Add(localizer.Get("error.libraryImport.undoKeptBuilt", new { name = built.Name }));
                remaining.Add(built);
                complete = false;
            }
        }
        operations.Built = remaining;
        if (operations.WroteCover) {
            var cover = Path.Combine(folderDir, LibraryImportService.LibraryCoverFileName);
            try {
                if (File.Exists(cover))
                    if (operations.CoverHashes.Contains(CoverService.Sha256Of(cover), OrdIgnoreCase))
                        File.Delete(cover);
                    else warnings.Add(localizer.Get("error.libraryImport.undoKeptCover"));
                operations.WroteCover = false;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning(ex, "Could not remove {File}, which the undone import wrote", cover);
                complete = false;
            }
        }
        var folderNotMoved = localizer.Get("error.libraryImport.undoFolderNotMoved", new { name = row.OriginalFolderName, folder = row.FolderName });
        if (!complete) {

            if (operations.FolderAction is ImportFolderAction.Rename or ImportFolderAction.Merge && !movedBack)
                warnings.Add(folderNotMoved);
            return false;
        }
        if (oldNameOwned && !movedBack) {

            warnings.Add(folderNotMoved);
            return false;
        }
        try {
            if (operations.FolderAction == ImportFolderAction.Rename && !movedBack && Directory.Exists(targetDir))
                if (LibraryPaths.IsSameDirectory(sourceDir, targetDir) || !Directory.Exists(sourceDir)) {

                    Directory.CreateDirectory(Path.GetDirectoryName(sourceDir)!);
                    SeriesRenameService.MovePath(targetDir, sourceDir, Directory.Move);
                } else {

                    warnings.Add(folderNotMoved);
                    complete = false;
                } else if (operations.FolderAction == ImportFolderAction.Merge)
                foreach (var moved in operations.Moved) {
                    var from = LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(row.FolderName, moved));
                    var to = LibraryPaths.ResolveNoLinks(rootPath, Path.Combine(row.OriginalFolderName, moved));
                    if (to is not null && File.Exists(to) && (from is null || !File.Exists(from))) continue;
                    if (from is null || to is null || !File.Exists(from) || File.Exists(to)) {
                        warnings.Add(localizer.Get("error.libraryImport.undoFileNotMoved", new { name = moved, folder = row.FolderName }));
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(from, to);
                }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Could not move '{Folder}' back to '{Original}'", row.FolderName, row.OriginalFolderName);
            warnings.Add(folderNotMoved);
            complete = false;
        }
        if (complete && operations.Gathered.Count > 0) complete = ReturnGathered(row, operations, rootPath, sourceDir, warnings);
        return complete;
        bool TryMove(string from, string to, ImportBuiltFile built) {
            try {
                File.Move(from, to);
                return true;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning(ex, "Could not put {File} back under its own name", from);
                warnings.Add(localizer.Get("error.libraryImport.undoKeptBuilt", new { name = built.Name }));
                return false;
            }
        }
    }

    ImportUndoOutcome Refused(ImportBatchFolder row, string key, object? args = null) =>
        new(row.Id, row.OriginalFolderName, false, localizer.Get(key, args));
    bool CanSeeRoot(int rootFolderId) => currentUser.AllRootFolders || currentUser.RootFolderIds.Contains(rootFolderId);
    async Task<HashSet<int>> BuiltFromFilesAsync(List<Chapter> linked, CancellationToken ct) {
        var ids = linked.Select(c => c.Id).ToList();
        if (ids.Count == 0) return [];
        return (await db.Chapters.IgnoreQueryFilters()
                .Where(
        c => ids.Contains(c.Id) && c.EditedAt == null && !db.ChapterSourceLinks.Any(l => l.ChapterId == c.Id) && !db.ChapterProgress.IgnoreQueryFilters().Any(p => p.ChapterId == c.Id) && !db.ReaderBookmarks.IgnoreQueryFilters().Any(b => b.ChapterId == c.Id) && !db.ChapterNotes.IgnoreQueryFilters().Any(n => n.ChapterId == c.Id))
                .Select(c => c.Id)
                .ToListAsync(ct))
            .ToHashSet();
    }
}
