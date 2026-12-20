namespace Maki.Api.Services;

public enum SeriesMoveFailure { None, NotFound, BadRequest, Conflict, ServerError }
public sealed record SeriesMoveResult(SeriesMoveFailure Failure, string? ErrorKey = null, object? Args = null,
    Series? Series = null, string? FromPath = null, string? ToPath = null) {
    public static readonly SeriesMoveResult NotFound = new(SeriesMoveFailure.NotFound);
    public bool Succeeded => Failure == SeriesMoveFailure.None;
    public static SeriesMoveResult Fail(string key, object? args = null) => new(SeriesMoveFailure.BadRequest, key, args);
    public static SeriesMoveResult Conflict(string key, object? args = null) => new(SeriesMoveFailure.Conflict, key, args);
    public static SeriesMoveResult ServerError(string key, object? args = null) => new(SeriesMoveFailure.ServerError, key, args);
}

public class SeriesMoveService(MakiDbContext db, ICurrentUser currentUser, KavitaScanService kavitaScans,
    ILogger logger, ReaderArchiveCache? archives = null) {
    public async Task<SeriesMoveResult> MoveAsync(int id, int rootFolderId, bool moveFiles, CancellationToken ct) {

        using var seriesLock = await SeriesLocks.SeriesAsync(id, ct);
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is not null) {
            var entry = db.Entry(series);
            await entry.ReloadAsync(ct);
            if (entry.State == EntityState.Detached) series = null;
            else await entry.Reference(s => s.RootFolder).LoadAsync(ct);
        }
        if (series is null) return SeriesMoveResult.NotFound;
        if (series.RootFolder is null) return SeriesMoveResult.Fail("error.series.noRootFolder");
        if (rootFolderId == series.RootFolderId) return SeriesMoveResult.Fail("error.series.alreadyInRootFolder");
        var destination = await db.RootFolders.FindAsync([rootFolderId], ct);
        if (destination is null) return SeriesMoveResult.Fail("error.series.rootFolderNotFound");
        if (!currentUser.AllRootFolders && !currentUser.RootFolderIds.Contains(rootFolderId))
            return SeriesMoveResult.Fail("error.series.rootFolderNotFound");

        var folders = await SeriesFolders.ForAsync(db, series, ct);
        var newFolder = Path.Combine(destination.Path, series.FolderName);

        if ((await SeriesCreationService.SeriesFoldersInRootAsync(db, destination.Id, id, ct)).Contains(series.FolderName))
            return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = newFolder });

        var undo = new List<(string From, string To, bool IsDirectory)>();
        List<string> emptiedFolders = [];

        List<string> createdDirs = [];
        void CreateDirectoryTracked(string path) {
            var dir = path;
            while (!Directory.Exists(dir)) {
                createdDirs.Add(dir);
                var parent = Path.GetDirectoryName(dir);
                if (Empty(parent) || parent == dir) break;
                dir = parent;
            }
            Directory.CreateDirectory(path);
        }
        void RollbackMoves() {
            for (var i = undo.Count - 1; i >= 0; i--) {
                var (from, to, isDirectory) = undo[i];
                try { if (isDirectory) MoveDirectory(to, from); else System.IO.File.Move(to, from); } catch (Exception rollbackEx) {
                    logger.LogError(rollbackEx, "Could not move {Path} back to {Root} after a failed series move",
                        from, series.RootFolder.Path);
                }
            }
            foreach (var dir in createdDirs)
                try {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                } catch (Exception rollbackEx) {
                    logger.LogError(rollbackEx, "Could not remove {Path} after a failed series move", dir);
                }
        }
        if (moveFiles) {
            if (await HasActiveDownloadAsync(id, ct)) return SeriesMoveResult.Conflict("error.series.activeDownloadMove");
            var trackedPaths = await db.ChapterFiles.Where(f => f.SeriesId == id).Select(f => f.RelativePath).ToListAsync(ct);
            var sourceRoot = series.RootFolder.Path;
            bool TrackedPathTraversesLink(string folder) => trackedPaths.Where(p => LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(p), folder))
                .Any(p => LibraryPaths.Resolve(sourceRoot, LibraryPaths.ComparisonKey(p)) is { } path
                    && LibraryPaths.TraversesLink(sourceRoot, path));
            foreach (var (folder, index) in folders.Select((f, i) => (f, i))) {
                var target = Path.Combine(destination.Path, folder);
                if (Directory.Exists(target))
                    return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = target });

                if (Directory.Exists(Path.Combine(series.RootFolder.Path, folder))
                    && (LibraryPaths.ResolveNoLinks(series.RootFolder.Path, folder) is not { } sourceFolder
                        || (index == 0 ? LibraryPaths.ContainsLink(sourceFolder) : TrackedPathTraversesLink(folder))))
                    return SeriesMoveResult.Fail("error.series.folderContainsLinks", new { folder });
            }
            foreach (var (folder, index) in folders.Select((f, i) => (f, i))) {
                var source = Path.Combine(series.RootFolder.Path, folder);
                if (!Directory.Exists(source)) continue;
                try {
                    if (index == 0) {
                        var target = Path.Combine(destination.Path, folder);
                        MoveDirectory(source, target);
                        undo.Add((source, target, true));
                        continue;
                    }
                    foreach (var path in trackedPaths.Where(p => LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(p), folder))) {
                        var key = LibraryPaths.ComparisonKey(path);
                        if (LibraryPaths.ResolveNoLinks(series.RootFolder.Path, key) is not { } from
                            || LibraryPaths.ResolveNoLinks(destination.Path, key) is not { } to
                            || !System.IO.File.Exists(from))
                            continue;
                        CreateDirectoryTracked(Path.GetDirectoryName(to)!);
                        System.IO.File.Move(from, to);
                        undo.Add((from, to, false));
                    }
                    emptiedFolders.Add(source);
                } catch (Exception ex) {
                    logger.LogWarning(ex, "Could not move series folder for {Title} to {Destination}", series.Title, destination.Path);
                    RollbackMoves();
                    return SeriesMoveResult.ServerError("error.series.moveFailed");
                }
            }
        } else {
            if (!folders.Any(f => Directory.Exists(Path.Combine(destination.Path, f))))
                return SeriesMoveResult.Fail("error.series.filesNotMoved", new { folder = newFolder });

            var trackedPaths = await db.ChapterFiles.Where(f => f.SeriesId == id).Select(f => f.RelativePath).ToListAsync(ct);
            foreach (var path in trackedPaths) {
                var key = LibraryPaths.ComparisonKey(path);
                if (LibraryPaths.Resolve(series.RootFolder.Path, key) is { } from && System.IO.File.Exists(from)
                    && LibraryPaths.Resolve(destination.Path, key) is var to
                    && (to is null || !System.IO.File.Exists(to)))
                    return SeriesMoveResult.Fail("error.series.filesNotMoved", new { folder = to ?? Path.Combine(destination.Path, key) });
            }
        }
        var oldRootFolderPath = series.RootFolder.Path;
        var oldRootFolderId = series.RootFolderId;
        using (await SeriesLocks.FolderNamesAsync(CancellationToken.None)) {
            if ((await SeriesCreationService.SeriesFoldersInRootAsync(db, destination.Id, id, CancellationToken.None))
                .Contains(series.FolderName)) {
                RollbackMoves();
                return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = newFolder });
            }
            series.RootFolderId = destination.Id;
            List<object> healthRows = [];
            try {

                await HealthInventory.MoveSeriesAsync(db, id, destination.Id, healthRows, CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
                archives?.InvalidateSeriesPageSlices(id);
            } catch (Exception ex) {
                series.RootFolderId = oldRootFolderId;
                foreach (var row in healthRows) db.Entry(row).State = EntityState.Detached;
                logger.LogError(ex, "Could not save the series move for {Title} to {Destination}", series.Title, destination.Path);
                RollbackMoves();
                return SeriesMoveResult.ServerError("error.series.moveSaveFailed", new { message = ex.Message });
            }
        }

        foreach (var emptied in emptiedFolders)
            try { if (!Directory.EnumerateFileSystemEntries(emptied).Any()) Directory.Delete(emptied, recursive: false); } catch (Exception ex) {
                logger.LogWarning(ex, "Could not remove emptied folder {Folder} after moving series {Title}", emptied, series.Title);
            }
        foreach (var folder in folders) {
            kavitaScans.QueueScan(Path.Combine(oldRootFolderPath, folder), series.Id);
            kavitaScans.QueueScan(Path.Combine(destination.Path, folder), series.Id);
        }
        return new SeriesMoveResult(SeriesMoveFailure.None, Series: series, FromPath: oldRootFolderPath, ToPath: destination.Path);
    }

    Task<bool> HasActiveDownloadAsync(int seriesId, CancellationToken ct) =>
        db.DownloadQueue.AnyAsync(q => q.SeriesId == seriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
            q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting, ct);
    static void MoveDirectory(string source, string destination) {
        try {
            Directory.Move(source, destination);
            return;
        } catch (IOException) {

        }
        try { CopyDirectory(source, destination); } catch {

            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            throw;
        }
        try { Directory.Delete(source, recursive: true); } catch {

            RestoreMissing(destination, source);
            Directory.Delete(destination, recursive: true);
            throw;
        }
    }

    static void RestoreMissing(string copy, string original) {
        Directory.CreateDirectory(original);
        foreach (var file in Directory.GetFiles(copy)) {
            var target = Path.Combine(original, Path.GetFileName(file));
            if (!System.IO.File.Exists(target)) System.IO.File.Copy(file, target);
        }
        foreach (var dir in Directory.GetDirectories(copy))
            RestoreMissing(dir, Path.Combine(original, Path.GetFileName(dir)));
    }

    static void RefuseLink(string path) {
        if (LibraryPaths.IsLink(path)) throw new IOException($"Refusing to copy the symbolic link or junction {path}");
    }

    static void CopyDirectory(string source, string destination) {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source)) {
            RefuseLink(file);
            System.IO.File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (var dir in Directory.GetDirectories(source)) {
            RefuseLink(dir);
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}
