using System.Data;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record MissingChapterSnapshot(int MappingId, string SourceName);

public sealed class MissingChapterSnapshotsException(IReadOnlyList<MissingChapterSnapshot> mappings)
    : Exception("Refresh chapters once before removing this source")
{
    public IReadOnlyList<MissingChapterSnapshot> Mappings { get; } = mappings;
}

/// <summary>The files could not go to the recycle bin, so nothing was removed. <see cref="Key"/> says why.</summary>
public sealed class RecycleBinRefusedException(string key) : Exception(key)
{
    public string Key { get; } = key;
}

/// <param name="DeletedFiles">Files that left the library, to the recycle bin or for good.</param>
public record SourceMappingRemovalResult(
    int RemovedChapters,
    int RetainedChapters,
    int DetachedFiles,
    int DeletedFiles,
    int FailedFileDeletions,
    IReadOnlyList<string> FailedFileDeletionPaths);

/// <summary>
/// What removing the mapping would do right now. <c>RemovedWithProgress</c> (chapters that go with progress
/// or a bookmark on them) and <c>RemovedNotes</c> count only what the caller can see; the removal takes
/// every reader's.
/// </summary>
public record SourceMappingRemovalPreview(
    int RemovedChapters,
    int RemovedWithProgress,
    int RemovedNotes,
    int RetainedChapters,
    int DetachedFiles);

/// <summary>
/// Removes a mapping and reconciles the series exclusively from stored, last-successful source
/// snapshots. No source request is made here, so several mappings can be removed consecutively
/// without repeatedly listing the same sites.
/// </summary>
public class SourceMappingRemovalService(
    MakiDbContext db,
    SourceAvailability sourceAvailability,
    DownloadQueueService queue,
    DownloadBatchNotifier batches,
    ReaderArchiveCache archives,
    ChapterFileDeletion deletion,
    ILogger<SourceMappingRemovalService> logger,
    ReadingProgressService? progress = null,
    SourceRegistry? sourceRegistry = null)
{
    /// <summary>
    /// What <see cref="RemoveAsync"/> would do, from the same plan. Writes nothing and asks no source.
    /// Waits for the series lock as the removal does, so a refresh in progress is counted once it is
    /// done, and holds it only for the reads.
    /// </summary>
    public async Task<SourceMappingRemovalPreview?> PreviewAsync(int mappingId, CancellationToken ct = default)
    {
        if (await SeriesIdAsync(mappingId, ct) is not { } seriesId)
        {
            return null;
        }

        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        if (await PlanAsync(mappingId, tracked: false, ct) is not { } plan)
        {
            return null;
        }

        var removedIds = plan.Removed.Select(c => c.Id).ToHashSet();
        var withProgress = (await db.ChapterProgress.OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && (p.Completed || (p.UnreadAt == null && p.PageIndex > 0)))
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .Concat(await db.ReaderBookmarks.OwnedByScopeUser(db)
                .Where(b => b.SeriesId == seriesId)
                .Select(b => b.ChapterId)
                .ToListAsync(ct))
            .Distinct()
            .Count(removedIds.Contains);
        var notes = (await db.ChapterNotes
                .Where(n => n.SeriesId == seriesId && n.DeletedAt == null)
                .Select(n => n.ChapterId)
                .ToListAsync(ct))
            .Count(removedIds.Contains);

        return new SourceMappingRemovalPreview(
            plan.Removed.Count, withProgress, notes, plan.Retained.Count, plan.DetachedFileIds.Count);
    }

    private Task<int?> SeriesIdAsync(int mappingId, CancellationToken ct) =>
        db.SourceMappings
            .Where(m => m.Id == mappingId)
            .Select(m => (int?)m.SeriesId)
            .FirstOrDefaultAsync(ct);

    private sealed record RemovalPlan(
        SourceMapping Mapping,
        List<int> RemainingIds,
        HashSet<int> SupportedIds,
        HashSet<int> WrongSourceFileIds,
        List<Chapter> Removed,
        List<Chapter> Retained,
        List<int> DetachedFileIds);

    /// <summary>
    /// Decides what goes and what stays, for the preview and the removal alike. Changes nothing. Call it
    /// under the series lock.
    /// </summary>
    private async Task<RemovalPlan?> PlanAsync(int mappingId, bool tracked, CancellationToken ct)
    {
        var tracking = tracked ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;
        var mapping = await db.SourceMappings
            .AsTracking(tracking)
            .Include(m => m.Series!)
            .ThenInclude(s => s.RootFolder)
            .FirstOrDefaultAsync(m => m.Id == mappingId, ct);
        if (mapping?.Series is null)
        {
            return null;
        }

        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var remaining = await db.SourceMappings
            .AsTracking(tracking)
            .Where(m => m.SeriesId == mapping.SeriesId && m.Id != mappingId && m.Enabled &&
                        !disabledSources.Contains(m.SourceName))
            .OrderBy(m => m.Priority)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);

        var missing = remaining
            .Where(m => m.ChapterSnapshotAt is null)
            .Select(m => new MissingChapterSnapshot(m.Id, m.SourceName))
            .ToList();
        if (missing.Count > 0)
        {
            throw new MissingChapterSnapshotsException(missing);
        }

        var remainingIds = remaining.Select(m => m.Id).ToList();
        var supportedIds = remainingIds.Count == 0
            ? []
            : (await db.ChapterSourceLinks
                .Where(l => remainingIds.Contains(l.SourceMappingId))
                .Select(l => l.ChapterId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var chapters = await db.Chapters
            .AsTracking(tracking)
            .Where(c => c.SeriesId == mapping.SeriesId)
            .Include(c => c.ChapterFile)
            .ToListAsync(ct);
        // A chapter number can be valid on both the wrong and correct series. Its row survives,
        // but a CBZ acquired through the mapping being removed must not remain readable as if it
        // were the correct content.
        var wrongSourceFileIds = chapters
            .Where(c => c.ChapterFile is not null &&
                        string.Equals(c.ChapterFile.SourceName, mapping.SourceName,
                            StringComparison.OrdinalIgnoreCase))
            .Select(c => c.ChapterFileId!.Value)
            .ToHashSet();
        var keptIds = await KeptWithoutSupportAsync(
            mapping.SeriesId, mappingId, chapters, supportedIds, wrongSourceFileIds, ct);
        var removed = chapters.Where(c => !supportedIds.Contains(c.Id) && !keptIds.Contains(c.Id)).ToList();
        var retained = chapters.Where(c => supportedIds.Contains(c.Id) || keptIds.Contains(c.Id)).ToList();

        var affectedFileIds = removed
            .Where(c => c.ChapterFileId is not null)
            .Select(c => c.ChapterFileId!.Value)
            .Concat(wrongSourceFileIds)
            .ToHashSet();
        var stillReferencedFileIds = retained
            .Where(c => c.ChapterFileId is { } fileId && !wrongSourceFileIds.Contains(fileId))
            .Select(c => c.ChapterFileId!.Value)
            .ToHashSet();
        var detachedFileIds = affectedFileIds.Except(stillReferencedFileIds).ToList();

        return new RemovalPlan(
            mapping, remainingIds, supportedIds, wrongSourceFileIds, removed, retained, detachedFileIds);
    }

    /// <summary>
    /// Removes the mapping, the chapters only it lists and, with <paramref name="deleteFiles"/>, the files
    /// it leaves without a chapter. Those go to the recycle bin, or for good with
    /// <paramref name="permanent"/>. A file that will not move keeps its record and stays unlinked.
    /// </summary>
    /// <exception cref="RecycleBinRefusedException">The bin cannot take the files. Nothing was changed.</exception>
    public async Task<SourceMappingRemovalResult?> RemoveAsync(
        int mappingId, bool deleteFiles, bool permanent = false, CancellationToken ct = default)
    {
        if (await SeriesIdAsync(mappingId, ct) is not { } seriesId)
        {
            return null;
        }

        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        if (await PlanAsync(mappingId, tracked: true, ct) is not { } plan)
        {
            return null;
        }

        var (mapping, remainingIds, supportedIds, wrongSourceFileIds, removed, retained, detachedFileIds) = plan;
        await RebuildMetadataAsync(retained.Where(c => supportedIds.Contains(c.Id)).ToList(), remainingIds, ct);

        // Before the files come off their chapters: the bin names the chapters each one backed.
        var onFile = removed.Concat(retained).Where(c => c.ChapterFileId != null).ToLookup(c => c.ChapterFileId!.Value);
        foreach (var chapter in retained.Where(c => c.ChapterFileId is { } fileId && wrongSourceFileIds.Contains(fileId)))
        {
            chapter.ChapterFileId = null;
        }

        var deletedFiles = 0;
        var failedFileDeletions = new List<string>();
        var toDelete = new List<ChapterFileDeletion.DiskTarget>();
        var toBin = new List<(ChapterFile File, string AbsolutePath)>();
        if (deleteFiles && detachedFileIds.Count > 0)
        {
            var files = await db.ChapterFiles
                .Where(f => detachedFileIds.Contains(f.Id))
                .ToListAsync(ct);
            var rootPath = mapping.Series!.RootFolder?.Path;
            var targets = rootPath is null
                ? files.Select(f => new ChapterFileDeletion.DiskTarget(f.RelativePath, null, false)).ToList()
                : await deletion.TargetsAsync(
                    rootPath, files.Select(f => f.RelativePath), detachedFileIds.ToHashSet(), ct);
            foreach (var (file, target) in files.Zip(targets))
            {
                if (target.AbsolutePath is null)
                {
                    logger.LogWarning("Refusing to delete {File}: resolves outside the root or through a linked folder",
                        file.RelativePath);
                    failedFileDeletions.Add(file.RelativePath);
                    continue;
                }

                if (!target.Deletable)
                {
                    logger.LogInformation("Kept {File} on disk: another record still points at it", target.AbsolutePath);
                }
                else if (!SameVolumeMove.Occupied(target.AbsolutePath))
                {
                    // A share that dropped looks like a missing folder, so the file may well still be there.
                    if (!Directory.Exists(Path.GetDirectoryName(target.AbsolutePath)))
                    {
                        logger.LogWarning("Not letting go of {File}: its folder is not there", target.AbsolutePath);
                        failedFileDeletions.Add(file.RelativePath);
                        continue;
                    }

                    deletedFiles++;
                }
                else if (permanent)
                {
                    toDelete.Add(target);
                }
                else
                {
                    // Its record goes once the file is in the bin.
                    toBin.Add((file, target.AbsolutePath));
                    continue;
                }

                archives.Invalidate(file.Id);
                db.ChapterFiles.Remove(file);
            }

            if (toBin.Count > 0 && deletion.Bin.Refusal(rootPath!, toBin.Select(f => f.AbsolutePath)) is { } refusal)
            {
                throw new RecycleBinRefusedException(refusal);
            }
        }

        var finished = progress is null
            ? new Dictionary<int, double>()
            : await progress.FinishedAmongAsync(removed.Select(c => c.Id).ToList(), ct);
        // The request decides up to here. Past this point a dropped request must not roll the sweep back after
        // the workers were told, so the transaction runs to its end.
        ct.ThrowIfCancellationRequested();
        var binning = toBin
            .Select(f => (f.File, Entry: deletion.Bin.Record(
                mapping.Series!, mapping.Series!.RootFolder!.Path, f.File.RelativePath, f.AbsolutePath, f.File,
                onFile[f.File.Id], RecycleReason.SourceRemoval)))
            .ToList();
        IReadOnlyList<(int Id, int SeriesId)> cancelled;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, CancellationToken.None))
        {
            // Under the write lock up to the commit, so a worker cannot claim a row between the sweep and the save.
            cancelled = await CancelAffectedQueueItemsAsync(mapping, removed, CancellationToken.None);
            db.Chapters.RemoveRange(removed);
            db.SourceMappings.Remove(mapping);
            // In the same save, so automatic matching can never write the entry back.
            await SourceMappingRejections.RejectAsync(db, sourceRegistry, mapping, CancellationToken.None);
            mapping.Series!.NumberingClash = NumberingClashDetector.WithoutSource(mapping.Series.NumberingClash, mapping.SourceName);
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }

        foreach (var (id, seriesIdOfRow) in cancelled)
        {
            queue.CancelWork(id);
            await batches.DiscardAsync(seriesIdOfRow, id);
        }

        if (progress is not null)
        {
            await progress.WithdrawMarksAsync(mapping.SeriesId, finished, CancellationToken.None);
        }

        // Rows are committed first, so a failure here orphans a file for Health to find rather than
        // leaving a row behind for a file that is gone.
        foreach (var target in toDelete)
        {
            if (deletion.DeleteFromDisk(target.AbsolutePath!))
            {
                deletedFiles++;
            }
            else
            {
                failedFileDeletions.Add(target.RelativePath);
            }
        }

        if (binning.Count > 0)
        {
            var stuck = new List<RecycleBinEntry>();
            foreach (var (file, entry) in binning)
            {
                if (await deletion.Bin.MoveInAsync(entry, CancellationToken.None))
                {
                    deletedFiles++;
                    archives.Invalidate(file.Id);
                    db.ChapterFiles.Remove(file);
                }
                else
                {
                    failedFileDeletions.Add(file.RelativePath);
                    stuck.Add(entry);
                }
            }

            await deletion.Bin.ForgetAsync(stuck);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return new SourceMappingRemovalResult(
            removed.Count,
            retained.Count,
            detachedFileIds.Count,
            deletedFiles,
            failedFileDeletions.Count,
            failedFileDeletions);
    }

    /// <summary>
    /// Chapters no remaining mapping supports that this removal still has no business deleting: ones
    /// the removed mapping never listed (a source delisted them, they were adopted from disk, or only
    /// a disabled mapping lists them) that hold a file from a source other than the removed one, or
    /// somebody's reading state or notes. The row going takes every user's progress, bookmarks and notes with it.
    /// A chapter the removed mapping did list is its own to remove, as before.
    /// </summary>
    private async Task<HashSet<int>> KeptWithoutSupportAsync(
        int seriesId, int mappingId, IReadOnlyCollection<Chapter> chapters,
        IReadOnlySet<int> supportedIds, IReadOnlySet<int> wrongSourceFileIds, CancellationToken ct)
    {
        var listedByRemoved = (await db.ChapterSourceLinks
                .Where(l => l.SourceMappingId == mappingId)
                .Select(l => l.ChapterId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var read = (await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => p.SeriesId == seriesId)
                .Select(p => p.ChapterId)
                .Distinct()
                .ToListAsync(ct))
            .Concat(await db.ReaderBookmarks.IgnoreQueryFilters()
                .Where(b => b.SeriesId == seriesId)
                .Select(b => b.ChapterId)
                .Distinct()
                .ToListAsync(ct))
            .Concat(await db.ChapterNotes.IgnoreQueryFilters()
                .Where(n => n.SeriesId == seriesId)
                .Select(n => n.ChapterId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        return chapters
            .Where(c => !supportedIds.Contains(c.Id) && !listedByRemoved.Contains(c.Id) &&
                        (read.Contains(c.Id) ||
                         (c.ChapterFileId is { } fileId && !wrongSourceFileIds.Contains(fileId))))
            .Select(c => c.Id)
            .ToHashSet();
    }

    private async Task RebuildMetadataAsync(
        IReadOnlyCollection<Chapter> chapters,
        IReadOnlyCollection<int> remainingMappingIds,
        CancellationToken ct)
    {
        if (chapters.Count == 0)
        {
            return;
        }

        var chapterIds = chapters.Select(c => c.Id).ToList();
        var links = await db.ChapterSourceLinks
            .AsNoTracking()
            .Where(l => chapterIds.Contains(l.ChapterId) && remainingMappingIds.Contains(l.SourceMappingId))
            .Include(l => l.SourceMapping)
            .ToListAsync(ct);
        var byChapter = links.ToLookup(l => l.ChapterId);

        // A chapter the user numbered by hand keeps what they set; only its release date follows the sources.
        foreach (var chapter in chapters)
        {
            var preferred = byChapter[chapter.Id]
                .OrderBy(l => l.SourceMapping!.Priority)
                .ThenBy(l => l.SourceMappingId)
                .ToList();
            if (chapter.EditedAt is not null)
            {
                chapter.ReleaseDate = preferred.Select(l => l.ReleaseDate).FirstOrDefault(v => v is not null);
                continue;
            }

            preferred = byChapter[chapter.Id]
                .OrderBy(l => l.SourceMapping!.Priority)
                .ThenBy(l => l.SourceMappingId)
                .ToList();

            chapter.NumberRaw = preferred.Select(l => l.NumberRaw).FirstOrDefault(v => v is not null);
            chapter.Volume = preferred.Select(l => l.Volume).FirstOrDefault(v => v is not null);
            chapter.Title = preferred
                .Select(l => ChapterTitles.CleanSourceTitle(chapter.Number, l.Title))
                .FirstOrDefault(v => v is not null);
            chapter.ReleaseDate = preferred.Select(l => l.ReleaseDate).FirstOrDefault(v => v is not null);
        }
    }

    private async Task<IReadOnlyList<(int Id, int SeriesId)>> CancelAffectedQueueItemsAsync(
        SourceMapping mapping,
        IReadOnlyCollection<Chapter> removedChapters,
        CancellationToken ct)
    {
        var mappingId = mapping.Id;
        var removedIds = removedChapters.Select(c => c.Id).ToList();
        return await QueueItemCancellation.CancelAsync(db,
            q => q.SourceMappingId == mappingId ||
                 (q.ChapterId != null && removedIds.Contains(q.ChapterId.Value)),
            ct);
    }
}
