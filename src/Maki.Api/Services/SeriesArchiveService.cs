using System.Data;
using System.Globalization;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Notifications;
using Maki.Core.Paths;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum SeriesArchiveStatus { Ok, NotFound, Conflict, Invalid, BinRefused }

public sealed record SeriesArchiveResult(SeriesArchiveStatus Status, string? ErrorKey = null)
{
    public int FilesDeleted { get; init; }
    public int FilesFailed { get; init; }
    public int Queued { get; init; }
    public string? QueueError { get; init; }
    public Task? Refresh { get; init; }

    public bool Succeeded => Status == SeriesArchiveStatus.Ok;

    internal static readonly SeriesArchiveResult NotFound = new(SeriesArchiveStatus.NotFound);
    internal static SeriesArchiveResult Conflict(string key) => new(SeriesArchiveStatus.Conflict, key);
    internal static SeriesArchiveResult Invalid(string key) => new(SeriesArchiveStatus.Invalid, key);
    internal static SeriesArchiveResult BinRefused(string key) => new(SeriesArchiveStatus.BinRefused, key);
}

public class SeriesArchiveService(MakiDbContext db, ChapterFileDeletion deletion, DownloadQueueService queue,
    DownloadBatchNotifier batches, ReaderArchiveCache archives, CoverService covers, NotificationService notifications,
    IMessageCatalog catalog, IUserLocaleResolver locales, ICurrentUser currentUser, AppPaths paths, TimeProvider time,
    IServiceScopeFactory scopeFactory, ILogger<SeriesArchiveService> logger,
    IHostApplicationLifetime? lifetime = null)
{
    public async Task<SeriesArchiveResult> ArchiveAsync(
        int seriesId, bool removeFiles, bool permanent, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return SeriesArchiveResult.NotFound;

        Series series;
        SeriesArchiveResult result;
        using (await SeriesLocks.SeriesAsync(seriesId, ct))
        {
            var loaded = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
            if (loaded is null) return SeriesArchiveResult.NotFound;

            series = loaded;
            if (series.ArchivedAt is not null) return SeriesArchiveResult.Conflict("error.series.archived");

            // A worker, an automatic torrent import, a running source match or a pending import link
            // would write into the series after it is archived.
            if (series.SourceMatchPending || series.PendingImportLink != PendingImportLink.None ||
                await SeriesLocks.InFlight(db.DownloadQueue).AnyAsync(q => q.SeriesId == seriesId, ct))
                return SeriesArchiveResult.Conflict("error.series.activeDownloadArchive");

            var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync(ct);

            // Probed before anything changes, so a refusal leaves the series in the library and the
            // client can ask again with permanent set.
            if (removeFiles && RemovalRefusal(series, files, permanent) is { } refused) return refused;

            // From here the request no longer decides: a drop between the queue sweep and the save
            // below would fire the batch summary and leave the rows Queued.
            ct.ThrowIfCancellationRequested();

            foreach (var (id, rowSeriesId) in await ClearQueueAndFlagAsync(series))
            {
                queue.CancelWork(id);
                await batches.DiscardAsync(rowSeriesId, id);
            }

            // The series is archived from here on, so a dropped request must not stop halfway.
            result = new SeriesArchiveResult(SeriesArchiveStatus.Ok);
            if (removeFiles)
            {
                var removed = await RemoveFilesLockedAsync(series, files, permanent, CancellationToken.None);
                result = result with { FilesDeleted = removed.Deleted + removed.Kept, FilesFailed = removed.Failed };
            }

            EvictCaches(files);
        }

        await NotifyArchivedAsync(series, removeFiles, permanent);
        return result;
    }

    private async Task<IReadOnlyList<(int Id, int SeriesId)>> ClearQueueAndFlagAsync(Series series)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, CancellationToken.None);

        // A health repair of a kept file stays allowed, and its operation only settles once its
        // rows do, so those rows are left to finish.
        var seriesId = series.Id;
        var cancelled = await QueueItemCancellation.CancelAsync(db,
            q => q.SeriesId == seriesId && q.HealthOperationId == null, CancellationToken.None);

        var now = time.GetUtcNow().UtcDateTime;
        int? userId = currentUser.UserId > 0 ? currentUser.UserId : null;
        var proposals = await db.TorrentProposals
            .Where(p => p.SeriesId == seriesId && p.Status == TorrentProposalStatus.Pending)
            .ToListAsync(CancellationToken.None);
        foreach (var proposal in proposals)
        {
            proposal.Status = TorrentProposalStatus.Dismissed;
            proposal.ResolvedByUserId = userId;
            proposal.ResolvedAtUtc = now;
        }

        series.ArchivedAt = now;
        series.ArchivedByUserId = userId;
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return cancelled;
    }

    public async Task<IReadOnlyList<(int SeriesId, SeriesArchiveResult Result)>> ArchiveManyAsync(
        IEnumerable<int> seriesIds, bool removeFiles, bool permanent, CancellationToken ct)
    {
        var results = new List<(int, SeriesArchiveResult)>();
        foreach (var id in seriesIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            results.Add((id, await ArchiveAsync(id, removeFiles, permanent, ct)));

            // Each series loads its chapters and files; a long list must not drag them all along.
            db.ChangeTracker.Clear();
        }

        return results;
    }

    public async Task<SeriesArchiveResult> RemoveFilesAsync(int seriesId, bool permanent, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return SeriesArchiveResult.NotFound;

        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return SeriesArchiveResult.NotFound;

        if (series.ArchivedAt is null) return SeriesArchiveResult.Conflict("error.series.notArchived");

        // Only a running worker or import is refused here. A queued health repair stages its copy
        // under .maki/health and puts nothing in the series folder until an admin applies it.
        if (await SeriesLocks.InFlight(db.DownloadQueue).AnyAsync(q => q.SeriesId == seriesId, ct))
            return SeriesArchiveResult.Conflict("error.series.activeDownloadDelete");

        var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync(ct);
        if (RemovalRefusal(series, files, permanent) is { } refused) return refused;

        var removed = await RemoveFilesLockedAsync(series, files, permanent, ct);
        EvictCaches(files);
        return new SeriesArchiveResult(SeriesArchiveStatus.Ok)
        {
            FilesDeleted = removed.Deleted + removed.Kept,
            FilesFailed = removed.Failed
        };
    }

    public async Task<SeriesArchiveResult> RestoreAsync(int seriesId, bool redownloadRemoved, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return SeriesArchiveResult.NotFound;

        SeriesArchiveResult result;
        using (await SeriesLocks.SeriesAsync(seriesId, ct))
        {
            var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
            if (series is null) return SeriesArchiveResult.NotFound;

            result = await RestoreUnderLockAsync(series, redownloadRemoved, ct);
        }

        return result.Succeeded ? result with { Refresh = StartRestoreRefresh(seriesId) } : result;
    }

    public async Task<SeriesArchiveResult> RestoreUnderLockAsync(
        Series series, bool redownloadRemoved, CancellationToken ct)
    {
        if (series.ArchivedAt is null) return SeriesArchiveResult.Conflict("error.series.notArchived");

        var result = new SeriesArchiveResult(SeriesArchiveStatus.Ok);
        ClearArchive(series);
        await db.SaveChangesAsync(ct);

        if (redownloadRemoved)
        {
            // Clearing the stamp is what makes them missing again; SetWantedBulk only does that on
            // a false to true flip, and these are already wanted.
            var removed = await db.Chapters
                .Where(c => c.SeriesId == series.Id && c.ChapterFileId == null && c.FileRemovedAt != null && c.Wanted)
                .ToListAsync(CancellationToken.None);
            foreach (var chapter in removed)
                chapter.FileRemovedAt = null;

            await db.SaveChangesAsync(CancellationToken.None);

            var chapterIds = removed
                .OrderBy(c => c.Number ?? decimal.MaxValue).ThenBy(c => c.Id).Select(c => c.Id).ToList();
            if (chapterIds.Count > 0)
            {
                var enqueued = await queue.EnqueueChaptersAsync(
                    chapterIds, DownloadOrigin.Manual, currentUser.UserId > 0 ? currentUser.UserId : null,
                    CancellationToken.None);
                var itemIds = enqueued.Queued.Select(item => item.Id).ToList();
                await batches.QueuedAsync(series.Id, series.Title, itemIds);
                result = result with { Queued = itemIds.Count, QueueError = enqueued.Error };
            }
        }

        return result;
    }

    public void ClearArchive(Series series)
    {
        series.ArchivedAt = null;
        series.ArchivedByUserId = null;
        series.NextCheckAt = null;
        series.RestoredAt = time.GetUtcNow().UtcDateTime;
    }

    public static readonly TimeSpan ActiveReaderWindow = TimeSpan.FromDays(30);

    public static async Task<long> FreeableBytesAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        if (series.RootFolder is null) return 0;

        var files = await db.ChapterFiles.AsNoTracking()
            .Where(f => f.SeriesId == series.Id)
            .Select(f => new { f.RelativePath, f.Size })
            .ToListAsync(ct);
        return files.Sum(f =>
            LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath) is { } path && HardLinks.IsShared(path)
                ? 0
                : f.Size);
    }

    public static Task<int> OtherActiveReadersAsync(
        MakiDbContext db, int seriesId, int userId, DateTime nowUtc, CancellationToken ct)
    {
        var since = nowUtc - ActiveReaderWindow;
        var finished = db.ReadingStates.IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId && r.Finished).Select(r => r.UserId);
        return db.ChapterProgress.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.SeriesId == seriesId && p.UserId != userId && p.UpdatedAt >= since &&
                        !finished.Contains(p.UserId))
            .Select(p => p.UserId).Distinct().CountAsync(ct);
    }

    public static async Task<bool> FinishedHintAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        if (series.Status != SeriesStatus.Completed || series.ArchivedAt != null) return false;

        var dismissed = await db.UserSeriesStates.AsNoTracking()
            .Where(s => s.SeriesId == series.Id).Select(s => s.ArchiveHintDismissedAt).FirstOrDefaultAsync(ct);
        if (dismissed != null) return false;

        if (!await db.ReadingStates.AsNoTracking().AnyAsync(r => r.SeriesId == series.Id && r.Finished, ct))
            return false;

        var readers = db.ReadingStates.IgnoreQueryFilters().AsNoTracking().Where(r => r.SeriesId == series.Id);
        if (await readers.AnyAsync(r => !r.Finished, ct)) return false;

        // Finished only means the high-water mark reached the last chapter, so check every kept chapter too.
        var kept = db.Chapters.IgnoreQueryFilters()
            .Where(c => c.SeriesId == series.Id && (c.ChapterFileId != null || c.FileRemovedAt != null));
        return !await readers.Select(r => r.UserId).Distinct().AnyAsync(userId =>
            kept.Any(c => !db.ChapterProgress.IgnoreQueryFilters()
                .Any(p => p.UserId == userId && p.ChapterId == c.Id && p.Completed)), ct);
    }

    public static Task<int> RedownloadableChaptersAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        db.Chapters.AsNoTracking()
            .CountAsync(c => c.SeriesId == seriesId && c.ChapterFileId == null && c.FileRemovedAt != null && c.Wanted, ct);

    private SeriesArchiveResult? RemovalRefusal(Series series, IReadOnlyList<ChapterFile> files, bool permanent)
    {
        if (files.Count == 0) return null;

        if (series.RootFolder is null) return SeriesArchiveResult.Invalid("error.series.noRootFolder");

        if (permanent) return null;

        var targets = files
            .Select(f => LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath)).OfType<string>();
        return deletion.Bin.Refusal(series.RootFolder.Path, targets) is { } key
            ? SeriesArchiveResult.BinRefused(key)
            : null;
    }

    private async Task<ChapterFileDeletion.Result> RemoveFilesLockedAsync(
        Series series, IReadOnlyList<ChapterFile> files, bool permanent, CancellationToken ct)
    {
        if (files.Count == 0 || series.RootFolder is null) return new ChapterFileDeletion.Result(0, 0, 0, 0);

        // Read while the rows that name the folders still exist.
        var shared = await SeriesFolders.SharedAsync(db, series, ct);
        var extraFolders = (await SeriesFolders.ForAsync(db, series, ct)).Skip(1).ToList();

        var removed = await deletion.DeleteAsync(
            series, files, ct, binReason: permanent ? null : RecycleReason.SeriesArchive, automatic: false);

        PruneFolders(series, shared, extraFolders);
        return removed;
    }

    private void PruneFolders(Series series, bool shared, IReadOnlyList<string> extraFolders)
    {
        var rootPath = series.RootFolder!.Path;
        void Attempt(string path, Action prune)
        {
            try { prune(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not prune {Path} for archived series {SeriesId}", path, series.Id);
            }
        }

        if (LibraryPaths.ResolveNoLinks(rootPath, series.FolderName) is { } folder && Directory.Exists(folder))
        {
            if (shared) Attempt(folder, () => SeriesFolders.RemoveIfEmpty(folder));
            else
            {
                Attempt(folder, () =>
                {
                    var cover = Path.Combine(folder, "cover.jpg");
                    var makiCover = covers.IsMakiLibraryCover(series.Id, cover) ? cover : null;
                    if (SeriesFolders.PruneTree(folder, makiCover) is var left and > 0)
                    {
                        logger.LogInformation("Kept {Folder} for archived series {SeriesId}: {Count} entries are still in it",
                            folder, series.Id, left);
                    }
                });
            }
        }

        foreach (var extra in extraFolders)
        {
            if (LibraryPaths.ResolveNoLinks(rootPath, extra) is { } dir)
                Attempt(dir, () => SeriesFolders.RemoveIfEmpty(dir));
        }
    }

    private void EvictCaches(IReadOnlyList<ChapterFile> files)
    {
        foreach (var file in files)
            archives.Invalidate(file.Id);

        ReaderPageCache.Evict(paths, files.Select(f => f.Id));
    }

    private async Task NotifyArchivedAsync(Series series, bool removeFiles, bool permanent)
    {
        try
        {
            var locale = await locales.DefaultAsync(CancellationToken.None);
            notifications.Dispatch(NotificationEventType.SeriesArchived, new NotificationMessage(
                NotificationEventType.SeriesArchived,
                Title: catalog.GetFor(locale, "notify.series.archived.title"),
                Body: catalog.GetFor(locale, "notify.series.archived.body", new
                {
                    series = series.Title,
                    files = !removeFiles ? "kept" : permanent ? "deleted" : "binned",
                }),
                SeriesTitle: series.Title,
                SeriesId: series.Id,
                Url: $"/series/{series.Id}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not send the archived notification for series {SeriesId}", series.Id);
        }
    }

    public Task StartRestoreRefresh(int seriesId)
    {
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        return Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var refresh = ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(scope.ServiceProvider);
                await refresh.RefreshSeriesAsync(seriesId, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Refresh after restoring series {SeriesId} failed", seriesId);
            }
        }, CancellationToken.None);
    }
}

internal static class SeriesRemovalRecord
{
    public static async Task<string> PayloadAsync(
        Series series, MangaBakaLocalStore store, ILogger logger, CancellationToken ct)
    {
        string? coverUrl = null;
        if (series.MangaBakaId is int mangaBakaId && await store.IsAvailableAsync(ct))
        {
            try { coverUrl = (await store.GetDetailAsync(mangaBakaId, ct))?.CoverUrl; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not snapshot the provider cover for removed series {SeriesId}", series.Id);
            }
        }

        return JsonSerializer.Serialize(new
        {
            genres = series.Genres,
            tags = series.Tags,
            providerId = series.MangaBakaId?.ToString(CultureInfo.InvariantCulture),
            coverUrl,
            rootFolderId = series.RootFolderId
        });
    }

    public static async Task BumpRecommendationOwnersAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var owners = await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(x => x.SeriesId == seriesId && x.AddedToLibraryAtUtc != null)
            .Select(x => x.UserId).Distinct().ToListAsync(ct);
        foreach (var owner in owners)
            await RecommendationFeedbackService.BumpAsync(db, owner, feedback: false, signal: true, ct);
    }
}
