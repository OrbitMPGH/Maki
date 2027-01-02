using Maki.Api.Configuration;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Security;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum SeriesMoveFailure
{
    None,
    NotFound,
    BadRequest,
    Conflict,
    ServerError,
}

/// <summary>What a series move did, or why it refused. <c>ErrorKey</c> and <c>Args</c> name a server catalogue message.</summary>
public sealed record SeriesMoveResult(
    SeriesMoveFailure Failure,
    string? ErrorKey = null,
    object? Args = null,
    Series? Series = null,
    string? FromPath = null,
    string? ToPath = null)
{
    public static readonly SeriesMoveResult NotFound = new(SeriesMoveFailure.NotFound);

    public bool Succeeded => Failure == SeriesMoveFailure.None;

    public static SeriesMoveResult Fail(string key, object? args = null) => new(SeriesMoveFailure.BadRequest, key, args);

    public static SeriesMoveResult Conflict(string key, object? args = null) => new(SeriesMoveFailure.Conflict, key, args);

    public static SeriesMoveResult ServerError(string key, object? args = null) => new(SeriesMoveFailure.ServerError, key, args);
}

/// <summary>
/// Relocates a series to a different root folder: repoints <see cref="Series.RootFolderId"/> and,
/// when <c>moveFiles</c> is true, moves the on-disk folder too (same <see cref="Series.FolderName"/>,
/// so every <see cref="ChapterFile.RelativePath"/> stays valid unchanged). Either way, re-triggers a
/// Kavita scan of both the old location (so Kavita notices the files are gone) and the new one (so
/// it picks them back up). A file move is refused while a download for this series is in flight,
/// since it writes into the old folder mid-move otherwise; a DB-only repoint isn't, since nothing on
/// disk is touched.
/// <para>
/// Shared by <c>POST series/{id}/move</c> and the queued bulk move, so both refuse and roll back the
/// same way. The destination must be one of the caller's root folders (<see cref="ICurrentUser"/>).
/// </para>
/// </summary>
public class SeriesMoveService(
    MakiDbContext db,
    ICurrentUser currentUser,
    KavitaScanService kavitaScans,
    ILogger logger,
    ReaderArchiveCache? archives = null,
    AppPaths? paths = null)
{
    internal Action<string, string> MoveFolder { get; init; } = Directory.Move;

    internal Action<string> DeleteFolder { get; init; } = ForceDelete.Folder;

    public async Task<SeriesMoveResult> MoveAsync(int id, int rootFolderId, bool moveFiles, CancellationToken ct)
    {
        // Read under the lock: a move or rename that held it first may have changed the root or the
        // folder, or a delete removed the series, and acting on the old values moves the wrong place.
        // The caller's context may already track the series (the bulk worker loads it first), and a
        // query hands back that instance as it was, so it is reloaded.
        using var seriesLock = await SeriesLocks.SeriesAsync(id, ct);

        // A move or rename that was cut off left files the rows do not point at yet. Its note says where from and to,
        // and would take them back out of the place this move puts them.
        if (paths is not null && !await MoveJournal.RecoverSeriesAsync(db, paths, id, logger, ct))
        {
            return SeriesMoveResult.Conflict("error.series.rootUnavailable");
        }

        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is not null)
        {
            var entry = db.Entry(series);
            await entry.ReloadAsync(ct);
            if (entry.State == EntityState.Detached)
            {
                series = null;
            }
            else
            {
                await entry.Reference(s => s.RootFolder).LoadAsync(ct);
            }
        }

        if (series is null)
        {
            return SeriesMoveResult.NotFound;
        }

        if (series.RootFolder is null)
        {
            return SeriesMoveResult.Fail("error.series.noRootFolder");
        }

        if (rootFolderId == series.RootFolderId)
        {
            return SeriesMoveResult.Fail("error.series.alreadyInRootFolder");
        }

        var destination = await db.RootFolders.FindAsync([rootFolderId], ct);
        if (destination is null)
        {
            return SeriesMoveResult.Fail("error.series.rootFolderNotFound");
        }

        if (!currentUser.AllRootFolders && !currentUser.RootFolderIds.Contains(rootFolderId))
        {
            return SeriesMoveResult.Fail("error.series.rootFolderNotFound");
        }

        // Every folder the series has files in moves with it, or the stored paths of a
        // keep-new-standard import's original folder would point into the old root.
        var folders = await SeriesFolders.ForAsync(db, series, ct);
        var newFolder = Path.Combine(destination.Path, series.FolderName);

        // Add and import never give two series of one root the same folder, so a move must not
        // either. Checked again under the folder-name lock just before the save, once the files
        // have moved and a racing add could have claimed the name.
        if ((await SeriesCreationService.SeriesFoldersInRootAsync(db, destination.Id, id, ct))
            .Contains(series.FolderName))
        {
            return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = newFolder });
        }

        // A failure part way through puts back whatever already moved, since RootFolderId is
        // not updated and would otherwise resolve it under the old root. The series' own folder
        // moves whole; a folder it only has some files in gives up just those files, the same
        // line Delete draws, so anything else living there stays put.
        using var journal = MoveJournal.Begin(paths, MoveCommit.SeriesInRoot, id, [series.RootFolder, destination], logger, destination.Id);
        var emptiedFolders = new List<string>();

        if (moveFiles)
        {
            if (await HasActiveDownloadAsync(id, ct))
            {
                return SeriesMoveResult.Conflict("error.series.activeDownloadMove");
            }

            var trackedPaths = await db.ChapterFiles.Where(f => f.SeriesId == id)
                .Select(f => f.RelativePath).ToListAsync(ct);
            var sourceRoot = series.RootFolder.Path;

            // A share that is not there reads as a series without files, and the move would then only
            // point the series at the other root and leave its files behind.
            if (!await RootAvailability.IsOnlineAsync(sourceRoot, trackedPaths.Count > 0, ct))
            {
                return SeriesMoveResult.Conflict("error.series.rootUnavailable");
            }

            if (!await RootAvailability.IsOnlineAsync(destination.Path,
                    await db.ChapterFiles.IgnoreQueryFilters().AnyAsync(
                        f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.RootFolderId == destination.Id), ct), ct))
            {
                return SeriesMoveResult.Conflict("error.series.destinationUnavailable", new { folder = destination.Path });
            }

            bool TrackedPathTraversesLink(string folder) => trackedPaths
                .Where(p => LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(p), folder))
                .Any(p => LibraryPaths.Resolve(sourceRoot, LibraryPaths.ComparisonKey(p)) is { } path
                    && LibraryPaths.TraversesLink(sourceRoot, path));

            foreach (var (folder, index) in folders.Select((f, i) => (f, i)))
            {
                var target = Path.Combine(destination.Path, folder);
                if (Directory.Exists(target))
                {
                    return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = target });
                }

                // The cross-volume fallback copies and then deletes the source, so a link anywhere in
                // the tree would either pull outside files into the library or be dropped along with
                // whatever rows reach through it.
                if (Directory.Exists(Path.Combine(series.RootFolder.Path, folder))
                    && (LibraryPaths.ResolveNoLinks(series.RootFolder.Path, folder) is not { } sourceFolder
                        || (index == 0 ? LibraryPaths.ContainsLink(sourceFolder) : TrackedPathTraversesLink(folder))))
                {
                    return SeriesMoveResult.Fail("error.series.folderContainsLinks", new { folder });
                }
            }

            foreach (var (folder, index) in folders.Select((f, i) => (f, i)))
            {
                var source = Path.Combine(series.RootFolder.Path, folder);
                if (!Directory.Exists(source))
                {
                    continue;
                }

                try
                {
                    if (index == 0)
                    {
                        var target = Path.Combine(destination.Path, folder);
                        if (Directory.Exists(FolderMover.AsideName(source)))
                        {
                            // Refused before the note: putting a move back would merge that folder into this one.
                            throw new IOException($"{FolderMover.AsideName(source)} is still there from a move that did not finish");
                        }

                        journal.Moving(source, target, folder: true, copies: true);
                        FolderMover.Move(source, target, MoveFolder, DeleteFolder);
                        journal.Moved();
                        continue;
                    }

                    foreach (var path in trackedPaths.Where(p => LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(p), folder)))
                    {
                        var key = LibraryPaths.ComparisonKey(path);
                        if (LibraryPaths.ResolveNoLinks(series.RootFolder.Path, key) is not { } from
                            || LibraryPaths.ResolveNoLinks(destination.Path, key) is not { } to
                            || !System.IO.File.Exists(from))
                        {
                            continue;
                        }

                        journal.Moving(from, to);
                        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                        UpgradeTrash.PlaceFile(from, to);
                    }

                    emptiedFolders.Add(source);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not move series folder for {Title} to {Destination}", series.Title, destination.Path);
                    await journal.PutBackAsync();

                    return SeriesMoveResult.ServerError("error.series.moveFailed");
                }
            }
        }
        else
        {
            if (!folders.Any(f => Directory.Exists(Path.Combine(destination.Path, f))))
            {
                return SeriesMoveResult.Fail("error.series.filesNotMoved", new { folder = newFolder });
            }

            // A series can span several folders. Repointing it while one is still under the old root
            // strands those chapters, so every tracked file still sitting there must also be present
            // at the destination. A file missing from both was already gone and does not block.
            var trackedPaths = await db.ChapterFiles.Where(f => f.SeriesId == id)
                .Select(f => f.RelativePath).ToListAsync(ct);
            foreach (var path in trackedPaths)
            {
                var key = LibraryPaths.ComparisonKey(path);
                if (LibraryPaths.Resolve(series.RootFolder.Path, key) is { } from && System.IO.File.Exists(from)
                    && LibraryPaths.Resolve(destination.Path, key) is var to
                    && (to is null || !System.IO.File.Exists(to)))
                {
                    return SeriesMoveResult.Fail("error.series.filesNotMoved",
                        new { folder = to ?? Path.Combine(destination.Path, key) });
                }
            }
        }

        var oldRootFolderPath = series.RootFolder.Path;
        var oldRootFolderId = series.RootFolderId;
        using (await SeriesLocks.FolderNamesAsync(CancellationToken.None))
        {
            var healthRows = new List<object>();
            try
            {
                if ((await SeriesCreationService.SeriesFoldersInRootAsync(db, destination.Id, id, CancellationToken.None))
                    .Contains(series.FolderName))
                {
                    await journal.PutBackAsync();
                    return SeriesMoveResult.Conflict("error.series.destinationExists", new { folder = newFolder });
                }

                series.RootFolderId = destination.Id;
                // Cancellation must not be observed here: every file has already moved, so a
                // cancelled save would leave the DB pointing at the old root while the files sit
                // in the new one. CancellationToken.None keeps this write unconditional.
                await HealthInventory.MoveSeriesAsync(db, id, destination.Id, healthRows, CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
                journal.Settled();
                archives?.InvalidateSeriesPageSlices(id);
                ReleaseOutlookService.Invalidate();
                ChapterFoldPreviewService.Invalidate();
                SeriesPageSharedCache.InvalidateScopeDependent();
            }
            catch (Exception ex)
            {
                series.RootFolderId = oldRootFolderId;
                foreach (var row in healthRows)
                {
                    db.Entry(row).State = EntityState.Detached;
                }

                logger.LogError(ex, "Could not save the series move for {Title} to {Destination}", series.Title, destination.Path);
                await journal.SettleAsync(db);

                return SeriesMoveResult.ServerError("error.series.moveSaveFailed", new { message = ex.Message });
            }
        }

        // Best-effort only: the move and the DB save both already succeeded, so a stray empty
        // source folder left behind is cosmetic and must not fail the request.
        foreach (var emptied in emptiedFolders)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(emptied).Any())
                {
                    Directory.Delete(emptied, recursive: false);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove emptied folder {Folder} after moving series {Title}", emptied, series.Title);
            }
        }

        foreach (var folder in folders)
        {
            kavitaScans.QueueScan(Path.Combine(oldRootFolderPath, folder), series.Id);
            kavitaScans.QueueScan(Path.Combine(destination.Path, folder), series.Id);
        }

        return new SeriesMoveResult(SeriesMoveFailure.None, Series: series,
            FromPath: oldRootFolderPath, ToPath: destination.Path);
    }

    private Task<bool> HasActiveDownloadAsync(int seriesId, CancellationToken ct) =>
        db.DownloadQueue.AnyAsync(q => q.SeriesId == seriesId &&
            q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
            q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting, ct);
}
