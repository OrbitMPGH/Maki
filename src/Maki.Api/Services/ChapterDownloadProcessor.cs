using System.Globalization;
using System.Net;
using Maki.Api.Configuration;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.ComicInfo;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Inbox;
using Maki.Core.Naming;
using Maki.Core.Notifications;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>What the worker should do with a queue item once processing returns.</summary>
public enum DownloadOutcome
{
    /// <summary>Item reached a terminal state (imported, failed, cancelled) — move on.</summary>
    Settled,

    /// <summary>Source rate-limited us. The item is parked and the caller owns the retry.</summary>
    RateLimited
}

/// <summary>
/// Runs one queue item through the full pipeline:
/// fetch page URLs → download pages → validate → ComicInfo → CBZ → atomic import.
/// </summary>
public class ChapterDownloadProcessor(
    MakiDbContext db,
    SourceRegistry sourceRegistry,
    ChapterSourceResolver sourceResolver,
    PageDownloader pageDownloader,
    EventBroadcaster events,
    AppPaths paths,
    KavitaScanService kavitaScans,
    DownloadQueueService queue,
    InboxService inbox,
    StatsEventService stats,
    NotificationService notifications,
    DownloadBatchNotifier batches,
    SourceAvailability sourceAvailability,
    ReaderArchiveCache archives,
    NamingService naming,
    ChapterFileQualityService quality,
    ILocalizer localizer,
    IUserLocaleResolver locales,
    IAppSettings settings,
    ILogger<ChapterDownloadProcessor> logger)
{
    /// <summary>A RateLimited row parked for a missing root folder, which no source's cooldown is about.</summary>
    public const string RootFolderUnavailableKey = "error.download.rootFolderUnavailable";

    /// <summary>A chapter still behind early access, parked Waiting until it unlocks.</summary>
    public const string EarlyAccessKey = "error.download.earlyAccess";

    internal Func<string, string, bool> Hardlink { get; init; } = FileLinker.TryHardlink;

    /// <summary>Puts an upgrade's packaged copy over the file it replaces.</summary>
    internal Action<string, string> MoveOver { get; init; } = UpgradeTrash.ReplaceFile;

    internal Func<string, long?> FreeSpace { get; init; } = DiskSpace.AvailableFor;

    public Task<DownloadOutcome> ProcessAsync(int queueItemId, CancellationToken ct) =>
        ProcessAsync(queueItemId, [], ct, null, null);

    /// <param name="triedMappingIds">
    /// Mappings this item has already 404'd on during this dispatch. The fallback below re-enters
    /// ProcessAsync on the next mapping, and it used to exclude only the mapping in use — so two
    /// mappings that both 404 bounced the item A → B → A → B forever, holding a worker and hammering
    /// both sources with nothing ever settling. Carrying the set across the recursion makes the
    /// fallback strictly narrowing, so it terminates on the mapping count. The set also goes into
    /// <see cref="ChapterSourceResolver.ResolveAsync"/>: excluding it only from the fallback's own
    /// pick is not enough, since the resolver falls back through the priority order whenever the
    /// preferred mapping doesn't list the chapter and would hand back a mapping just ruled out.
    /// </param>
    /// <param name="hold">
    /// Where the item waits if it has to: the first mapping that said the chapter is early access in this
    /// dispatch, and the soonest unlock any of them gave. Set once a lock moved the item to another source.
    /// </param>
    /// <param name="ghostDetail">
    /// Set once a placeholder moved the item to another source: its detail, so a fallback that turns out
    /// not to list the chapter fails with the placeholder's reason rather than hiding it.
    /// </param>
    private async Task<DownloadOutcome> ProcessAsync(
        int queueItemId, List<int> triedMappingIds, CancellationToken ct, EarlyAccessHold? hold, string? ghostDetail)
    {
        var item = await db.DownloadQueue
            .Include(q => q.SourceMapping)
            .Include(q => q.Chapter)
            .Include(q => q.Series)!.ThenInclude(s => s!.RootFolder)
            .FirstOrDefaultAsync(q => q.Id == queueItemId, ct);

        if (item is null || item.Status is QueueStatus.Completed or QueueStatus.Cancelled)
        {
            return DownloadOutcome.Settled;
        }
        if (item.HealthOperationId is { } operationId && !await db.HealthOperations.AnyAsync(o => o.Id == operationId && o.Status == "downloading", ct))
        {
            item.Status = QueueStatus.Cancelled;
            await db.SaveChangesAsync(ct);
            return DownloadOutcome.Settled;
        }

        if (item.Chapter is null)
        {
            // Torrent grabs are handled by CompletedDownloadJob, not the page pipeline.
            return DownloadOutcome.Settled;
        }

        var chapter = item.Chapter;
        var series = item.Series!;
        var rootFolder = series.RootFolder!;

        // What the chapter held when this started. A file restored from the recycle bin or by an upgrade
        // revert keeps its old DateAdded, so only the link itself tells it apart from the file a re-download
        // was queued to replace.
        var fileAtClaim = chapter.ChapterFileId;

        // A plain download revived after its chapter got a file, or lost one on purpose, would overwrite
        // or undo that.
        if (item.HealthOperationId == null && item.UpgradeInfoJson == null &&
            await FileChangedSinceAsync(chapter.Id, item.QueuedAt, ct))
        {
            await batches.DiscardAsync(series.Id, item.Id);
            item.Status = QueueStatus.Cancelled;
            await db.SaveChangesAsync(ct);
            return DownloadOutcome.Settled;
        }

        var workingDir = Path.Combine(paths.DownloadCacheDir, item.Id.ToString());

        // Tracks whichever mapping is actually in use, kept up to date even across the mid-flight
        // fallback in the NotFound catch below, so a rate-limit/failure catch block can attribute
        // the cooldown to the right source instead of guessing from item.SourceMapping (which EF
        // won't have refreshed if the mapping just changed).
        SourceMapping? usedMapping = null;
        string? usedSourceChapterId = null;

        // The packaged archive inside the library share. Moved on success; anything else that ends the
        // attempt (a failure, a Clear, the item timeout) must not leave a full chapter behind.
        string? tmpCbz = null;

        try
        {
            // 1. The mapping and source chapter id were already resolved at enqueue time — no
            // network call needed here in the common case. Only re-resolve if the item predates
            // persisted resolution, or its mapping was disabled/removed since it was queued.
            await SetStatusAsync(item, QueueStatus.FetchingPages, ct);

            if (!await RootFolderAvailableAsync(rootFolder, ct))
            {
                await RootFolderUnavailableAsync(item, rootFolder, ct);
                return DownloadOutcome.Settled;
            }

            var disabledSources = await sourceAvailability.DisabledAsync(ct);
            SourceMapping mapping;
            ISource source;
            string sourceChapterId;

            // An id that now belongs to another chapter row was a fold's first part when this row was
            // queued, and the fold has broken since: used as it is, it would download one part as the whole.
            var takenByAnotherChapter = item.SourceMappingId is { } queuedMappingId && item.SourceChapterId is { } queuedChapterId &&
                await db.ChapterSourceLinks.AnyAsync(l =>
                    l.SourceMappingId == queuedMappingId && l.SourceChapterId == queuedChapterId && l.ChapterId != chapter.Id, ct);
            if (item.SourceMapping is { Enabled: true } existingMapping &&
                !disabledSources.Contains(existingMapping.SourceName) &&
                item.SourceChapterId is { } existingChapterId &&
                !takenByAnotherChapter &&
                sourceRegistry.Find(existingMapping.SourceName) is { } existingSource)
            {
                mapping = existingMapping;
                source = existingSource;
                sourceChapterId = existingChapterId;
            }
            else
            {
                if (item.HealthOperationId != null)
                {
                    await FailAsync(item, "error.download.repairSourceGone", ct);
                    return DownloadOutcome.Settled;
                }

                // A paused or cooling-down source is left out, and a row only one of those can serve
                // waits on it rather than failing. With no mapping it would be claimable again at once.
                var held = await queue.HeldSourcesAsync(ct);
                var heldMappings = held.Count == 0
                    ? []
                    : await db.SourceMappings
                        .Where(m => m.SeriesId == chapter.SeriesId && m.Enabled && held.Contains(m.SourceName) &&
                                    !disabledSources.Contains(m.SourceName) && !triedMappingIds.Contains(m.Id) &&
                                    (item.PreferredMappingId == null || m.Id == item.PreferredMappingId))
                        .ToListAsync(ct);

                ResolvedChapterSource resolved;
                try
                {
                    resolved = await sourceResolver.ResolveAsync(
                        db, chapter, item.PreferredMappingId ?? item.SourceMappingId, ct,
                        [.. triedMappingIds, .. heldMappings.Select(m => m.Id)],
                        onlyPreferred: item.PreferredMappingId != null);
                }
                catch (ChapterUnavailableException) when (heldMappings.Count > 0)
                {
                    return await HoldAsync(item, chapter, series, heldMappings, ct);
                }

                mapping = resolved.Mapping;
                source = resolved.Source;
                sourceChapterId = resolved.SourceChapterId;

                item.SourceMappingId = mapping.Id;
                item.SourceChapterId = sourceChapterId;
                await db.SaveChangesAsync(ct);
            }

            usedMapping = mapping;
            usedSourceChapterId = sourceChapterId;

            // A site that marks locked chapters in its list may still serve the chapter page, just
            // without the images, so the listing is asked first.
            if (await sourceResolver.ListedAsLockedAsync(db, source, mapping, sourceChapterId, ct) is { } listedLock)
            {
                throw new ChapterLockedException($"{source.DisplayName} lists this chapter as locked", listedLock.UnlockAt);
            }

            var sourceChapter = new SourceChapter(
                mapping.SourceName, mapping.SourceSeriesId, sourceChapterId,
                chapter.NumberRaw, chapter.Number, chapter.Volume, chapter.Title,
                chapter.Language, chapter.ReleaseDate);
            // Nullable so it can be dropped after the download: some sources (scrambled pages,
            // TopManhua) carry every page's bytes in it, and as a local hoisted across these awaits
            // it would otherwise stay reachable through validation and packaging.
            var parts = await FoldedPartsAsync(chapter.Id, mapping.Id, sourceChapterId, ct);
            // Read before the pages are fetched, so a re-upload that lands meanwhile doesn't get these hashes.
            var uploadedAt = source.ReplacesUploadsInPlace
                ? await db.ChapterSourceLinks
                    .Where(l => l.ChapterId == chapter.Id && l.SourceMappingId == mapping.Id)
                    .Select(l => l.ReleaseDate)
                    .FirstOrDefaultAsync(ct)
                : null;
            ChapterPages? pages = parts.Count > 0
                ? await PagesOfPartsAsync(source, mapping, chapter, parts, ct)
                : await source.GetPagesAsync(sourceChapter, ct);
            int pageCount;
            List<string> pageFiles;
            try
            {
                pageCount = pages.Pages.Count;

                if (pageCount == 0)
                {
                    await FailAsync(item, "error.download.noPages", ct);
                    return DownloadOutcome.Settled;
                }

                item.PagesTotal = pageCount;
                await SetStatusAsync(item, QueueStatus.Downloading, ct);
                var soleSource = !await ListedElsewhereAsync(chapter.Id, [.. triedMappingIds, mapping.Id], disabledSources, ct);

                var upload = parts.Count > 0 ? string.Join("+", parts.Select(p => p.SourceChapterId)) : sourceChapterId;
                if (pages.ContentId is { } contentId)
                {
                    upload += $"@{contentId}";
                }

                if (PageCacheManifest.Prepare(workingDir, PageCacheManifest.Key(mapping.Id, upload, pageCount)))
                {
                    logger.LogInformation("Discarded cached pages of queue item {Id}: they came from another source chapter",
                        item.Id);
                }

                // 2. Download pages (resumable: existing files are kept).
                // Pages finish on up to four threads at once, so the count only moves forward and the
                // throttle is decided under a lock; the broadcast itself runs outside it.
                var progressLock = new Lock();
                var furthest = 0;
                var lastBroadcast = DateTime.MinValue;
                pageFiles = await pageDownloader.DownloadAsync(pages, mapping.SourceName, workingDir, async (done, _) =>
                {
                    bool broadcast;
                    lock (progressLock)
                    {
                        if (done > furthest)
                        {
                            furthest = done;
                            item.PagesDone = done;
                        }

                        broadcast = DateTime.UtcNow - lastBroadcast > TimeSpan.FromSeconds(1);
                        if (broadcast)
                        {
                            lastBroadcast = DateTime.UtcNow;
                        }
                    }

                    if (broadcast)
                    {
                        await BroadcastAsync(item, chapter, series, mapping.SourceName);
                    }
                }, ct, source as IPageClientSource, new GhostChapterCheck(soleSource));
            }
            finally
            {
                pages.Dispose();
                pages = null;
            }

            item.PagesDone = pageCount;

            // 3. Validate images.
            await SetStatusAsync(item, QueueStatus.Validating, ct, persist: false);
            // Undecodable means undecodable, for every source: a page that is not an image is a
            // failed download, never something to package. Sources that pad chapters with tiny
            // separator images (TopManhua does) are handled where the problem actually was — see
            // ImageValidator.MinTrustedLength — rather than by tolerating some number of broken
            // pages here, which shipped corrupt CBZs whenever the count happened to land under it.
            var validated = await ImageValidator.ValidateImagesAsync(pageFiles, ct);
            var widePages = new List<bool>(pageFiles.Count);
            // The archive's pages as it will list them, so the file is measured from here rather than read
            // back once it is in the library.
            var archivePages = new List<ChapterFileMeasurer.PageFile>(pageFiles.Count);
            var allValid = validated.All(page => page.IsValid);
            for (var i = 0; i < pageFiles.Count; i++)
            {
                var file = pageFiles[i];
                var (valid, header) = validated[i];
                if (!valid)
                {
                    File.Delete(file); // force re-download on retry
                    logger.LogWarning("Queue item {Id}: page {Page} is not an image", item.Id, Path.GetFileName(file));
                    await FailAsync(item, "error.download.invalidPage", ct, detail: Path.GetFileName(file));
                    return DownloadOutcome.Settled;
                }

                // Only once every page is good: a retry looks for the names the downloader gave them.
                if (allValid && ImageValidator.ExtensionOf(file) is { } extension && !SameFormat(extension, Path.GetExtension(file)))
                {
                    var named = Path.ChangeExtension(file, extension);
                    File.Move(file, named, overwrite: true);
                    file = pageFiles[i] = named;
                }

                // Reuse the header validation already parsed; AVIF trusts magic without decoding, so fall back there.
                widePages.Add(header is { } parsed ? parsed.Width > parsed.Height : ComicInfoPages.IsWideFile(file));
                var entryName = CbzPackager.EntryName(i, pageFiles.Count, file);
                if (CbzReader.IsImage(entryName))
                {
                    archivePages.Add(new ChapterFileMeasurer.PageFile(entryName, file));
                }
            }

            await KeepPageHashesAsync(series.Id, chapter.Number, mapping.Id, sourceChapterId, uploadedAt, parts.Count > 0, pageFiles, ct);

            // 4–5. ComicInfo + CBZ into a temp dir on the same volume as the library.
            await SetStatusAsync(item, QueueStatus.Packaging, ct);
            if (!await RootFolderAvailableAsync(rootFolder, ct))
            {
                await RootFolderUnavailableAsync(item, rootFolder, ct);
                return DownloadOutcome.Settled;
            }

            var link = await db.ChapterSourceLinks
                .Where(l => l.ChapterId == chapter.Id && l.SourceMappingId == mapping.Id)
                .Select(l => new { l.Group, l.Url, l.SourceChapterId })
                .FirstOrDefaultAsync(ct);
            // A row queued before a sync moved the link (or resolved with a fresher pick) downloads
            // another upload than the link names; the file is credited to the upload it came from.
            var otherUpload = source is IScanlationGroupSource && parts.Count == 0 &&
                              link is not null && link.SourceChapterId != sourceChapterId;
            var downloaded = otherUpload
                ? await sourceResolver.ListedUploadAsync(source, mapping, sourceChapterId, ct)
                : null;
            var group = (otherUpload ? downloaded?.Group : link?.Group) ?? ChapterFileQualityService.SiteGroup(source);
            var userTags = await TagService.LabelsForSeriesAsync(db, series.Id, ct);
            var provenance = new ComicInfoProvenance(
                source.DisplayName, (otherUpload ? downloaded?.Url : link?.Url) ?? NullIfBlank(mapping.Url),
                source.TierOf(sourceChapterId));
            var chapterTitleFormat = await naming.ChapterTitleFormatAsync(ct);
            var comicInfo = ComicInfoBuilder.Serialize(
                ComicInfoBuilder.Build(series, chapter, pageFiles.Count, group, userTags, provenance,
                    widePages, chapterTitleFormat));
            var tmpDir = Path.Combine(rootFolder.Path, ".maki", "tmp");
            tmpCbz = Path.Combine(tmpDir, $"{item.Id}.cbz");
            CbzPackager.Package(pageFiles, comicInfo, tmpCbz);

            if (item.HealthOperationId is { } repairId)
            {
                await HealthOperationService.MutationGate.WaitAsync(ct);
                try
                {
                var operation = await db.HealthOperations.FindAsync([repairId], ct);
                if (operation != null) await db.Entry(operation).ReloadAsync(ct);
                if (operation?.Status != "downloading")
                {
                    await FailAsync(item, "error.download.repairNotAccepting", ct);
                    return DownloadOutcome.Settled;
                }
                var staged = HealthPaths.Resolve(rootFolder.Path, $".maki/health/{repairId}/chapter-{chapter.Id}.cbz");
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                File.Move(tmpCbz, staged, overwrite: true);
                item.Status = QueueStatus.Completed;
                item.CompletedAt = DateTime.UtcNow;
                item.ClearError();
                await db.SaveChangesAsync(ct);
                TryDeleteDirectory(workingDir);
                return DownloadOutcome.Settled;
                }
                finally { HealthOperationService.MutationGate.Release(); }
            }

            // 6. Atomic move into the library.
            await SetStatusAsync(item, QueueStatus.Importing, ct);
            if (item.UpgradeInfoJson is not null)
            {
                // Takes the series lock itself, after the archive is measured.
                return await ApplyUpgradeAsync(item, chapter, series, rootFolder, mapping, source, sourceChapterId,
                    group, tmpCbz, archivePages, workingDir, ct);
            }

            var queueConversion = await ConversionOnAsync(ct);

            // Measured from the pages still in the working dir, before the series lock: the archive holds the
            // same bytes, and reading it back from the library share under the lock held up every other
            // writer of the series for the length of a page decode and an FFT.
            var packagedSize = new FileInfo(tmpCbz).Length;
            PageMeasurement measured;
            using (await MeasureGates.AcquireAsync(series.Id, ct))
            {
                measured = await MeasurePagesAsync(item, archivePages, ct);
            }

            // Released right after the save below; the using covers every other way out.
            using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

            // The series was loaded when the item was claimed. A rename or move that held the lock
            // meanwhile changed where the folder is, so the path is built from what it is now.
            await db.Entry(series).ReloadAsync(ct);

            // The chapter was read at the claim too. A file linked, or deleted on purpose, while this waited
            // on the lock would be overwritten or repointed below. Asked before the archive check, which saves the
            // row: a chapter deleted meanwhile took the row with it.
            await db.Entry(chapter).ReloadAsync(ct);
            var chapterGone = db.Entry(chapter).State == EntityState.Detached;
            if (chapterGone || chapter.ChapterFileId != fileAtClaim || await FileChangedSinceAsync(chapter.Id, item.QueuedAt, ct))
            {
                await batches.DiscardAsync(series.Id, item.Id);
                if (chapterGone)
                {
                    // The chapter's delete cascades to this row, so there is nothing left to save.
                    db.Entry(item).State = EntityState.Detached;
                }
                else
                {
                    item.Status = QueueStatus.Cancelled;
                    await db.SaveChangesAsync(CancellationToken.None);
                }

                TryDeleteDirectory(workingDir);
                return DownloadOutcome.Settled;
            }

            // Archived between the claim and the lock: the archive's queue sweep may have missed this
            // row, and a file placed now would land in a series that no longer takes downloads.
            if (series.ArchivedAt is not null)
            {
                await batches.DiscardAsync(series.Id, item.Id);
                item.Status = QueueStatus.Cancelled;
                await db.SaveChangesAsync(CancellationToken.None);
                TryDeleteDirectory(workingDir);
                return DownloadOutcome.Settled;
            }

            if (series.RootFolderId != rootFolder.Id)
            {
                rootFolder = await db.RootFolders.FindAsync([series.RootFolderId], ct) ?? rootFolder;
            }

            // The tier a scraped file gets comes from its source, known before the archive is measured.
            var desiredPath = await naming.BuildChapterRelativePathAsync(series, chapter, ct, group,
                source.DisplayName, provenance.Tier);

            var seriesFiles = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
            var heldByOthers = (await db.Chapters
                    .Where(c => c.SeriesId == series.Id && c.Id != chapter.Id && c.ChapterFileId != null)
                    .Select(c => c.ChapterFileId!.Value)
                    .ToListAsync(ct))
                .ToHashSet();
            var relativePath = await UnclaimedRelativePathAsync(
                rootFolder, series.Id, seriesFiles, heldByOthers, desiredPath, ct);
            var finalPath = Path.Combine(rootFolder.Path, relativePath);
            var chapterFile = seriesFiles.FirstOrDefault(f => SamePath(f.RelativePath, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

            // A file already there is kept in the trash until the rows below are saved.
            var kept = File.Exists(finalPath)
                ? await UpgradeTrash.NewRelativePathAsync(db, rootFolder.Path, series.Id,
                    $"dl-{item.Id.ToString(CultureInfo.InvariantCulture)}", Path.GetFileName(relativePath), ct)
                : null;
            using var note = kept is null
                ? null
                : SwapJournal.Begin(paths, rootFolder.Id, rootFolder.Path, series.Id, relativePath, kept, tmpCbz, chapterFile?.Id,
                    chapterFile?.ReplacedAtUtc, dropOriginal: true, logger);
            var keptPath = kept is null ? null : LibraryPaths.Resolve(rootFolder.Path, kept);
            if (kept is null || keptPath is null)
            {
                Place(tmpCbz, finalPath);
            }
            else
            {
                UpgradeTrash.EnsureFolder(rootFolder.Path, series.Id);
                if (await SwapUpgradeAsync(item.Id, rootFolder.Path, finalPath, keptPath, kept,
                        new FileInfo(finalPath).Length, tmpCbz, chapter, series.Id, note) is { } swapFailure)
                {
                    await FailAsync(item, swapFailure, ct);
                    return DownloadOutcome.Settled;
                }
            }

            // The archive is in the library now, so nothing from here to the save below is cancellable:
            // a cancel in between left the file on disk with no row, or a row no chapter pointed at.

            var fileBefore = chapter.ChapterFile;
            try
            {
                // The swap above replaced whatever was at this path, so a re-download (switching a
                // series to a better source, or retrying a bad rip) must update that file's row rather
                // than insert a second one for the same path: the old row would keep pointing at bytes
                // that now belong to the new one, and nothing would ever clean it up.
                var isNewFile = chapterFile is null;

                if (chapterFile is null)
                {
                    chapterFile = new ChapterFile
                    {
                        SeriesId = series.Id,
                        RelativePath = relativePath,
                        Size = packagedSize,
                        SourceName = mapping.SourceName,
                        DateAdded = DateTime.UtcNow,
                        NamedByMaki = true
                    };
                    db.ChapterFiles.Add(chapterFile);
                }
                else
                {
                    chapterFile.RelativePath = relativePath;
                    chapterFile.NamedByMaki = true;
                    chapterFile.Size = packagedSize;
                    chapterFile.SourceName = mapping.SourceName;
                    chapterFile.DateAdded = DateTime.UtcNow;
                    chapterFile.ReplacedAtUtc = chapterFile.DateAdded;

                    // New bytes, so nothing about the old rip carries over: Stamp never downgrades a
                    // tier or group it finds already set, and a failed measure must leave this unmeasured.
                    chapterFile.Tier = QualityTier.Unknown;
                    chapterFile.Group = null;
                    chapterFile.MeasuredAtUtc = null;
                    chapterFile.ResetConversion();
                    chapterFile.ForgetUpscaleCheck();

                    // Same row id, different archive behind it. The reader caches its page list per
                    // ChapterFile, so without this the reader serves the old rip's page names.
                    archives.Invalidate(chapterFile.Id);
                }

                chapterFile.SourceChapterId = sourceChapterId;
                if (measured.Measurement is { } measurement)
                {
                    quality.Stamp(chapterFile, measurement, provenance.Tier, group);
                    if (measured.Upscale is { } upscale)
                    {
                        quality.StampUpscale(chapterFile, upscale.Factor);
                    }
                }
                else
                {
                    // The pages could not be read where they lie, so the placed archive is read as before. Not
                    // cancellable: the archive is already in the library.
                    quality.Stamp(chapterFile, finalPath, provenance.Tier, group,
                        ChapterFileMeasureService.SampleSize, CancellationToken.None);
                    if (chapterFile.MeasuredAtUtc is not null)
                    {
                        await quality.StampUpscaleAsync(chapterFile, finalPath, CancellationToken.None);
                    }
                }
                chapterFile.ConversionQueuedAtUtc = queueConversion ? DateTime.UtcNow : null;

                await SourceQualitySamples.RecordAsync(db, mapping, chapter.Id, SourceQualityOrigin.Download,
                    chapterFile.PageCount, chapterFile.MedianWidth, chapterFile.MedianHeight, chapterFile.QualitySize,
                    chapterFile.QualityImageFormat, DateTime.UtcNow, CancellationToken.None, chapterFile.UpscaleFactor);

                // Only a chapter the library didn't already have counts. A re-download replaces bytes
                // at a path that was already there, so recording it again inflates the instance's
                // download totals and can unlock Library-track achievements nobody earned: switching
                // a 200-chapter series to a better source would post 200 phantom downloads.
                if (isNewFile)
                {
                    await stats.StageAsync(StatsEventType.ChapterDownloaded, series.Id, series.Title, ct: CancellationToken.None);
                }

                if (downloaded is not null)
                {
                    await FollowDownloadedUploadAsync(chapter.Id, mapping.Id, downloaded);
                }

                // One save for the file row, the chapter's link and Completed, so none lands without the others.
                chapter.ChapterFile = chapterFile;
                item.Status = QueueStatus.Completed;
                item.CompletedAt = DateTime.UtcNow;
                item.NextAttempt = null;
                item.ClearError();
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch
            {
                logger.LogError("The rows of downloaded {Path} were not saved; taking the file back out", finalPath);
                ForgetUnsaved(chapter, fileBefore);
                if (kept is null || keptPath is null)
                {
                    TryDeleteFile(finalPath);
                }
                else if (await PutOriginalBackAsync(finalPath, keptPath, kept, chapter, series.Id))
                {
                    note?.Settled();
                }

                if (chapterFile is { Id: > 0 })
                {
                    archives.Invalidate(chapterFile.Id);
                }

                throw;
            }

            if (keptPath is not null)
            {
                TryDeleteFile(keptPath);
                note?.Settled();
            }

            seriesLock.Dispose();
            if (queueConversion)
            {
                PageConversionWorker.Signal();
            }

            CreditScanWorker.Signal();

            Watermarks.WatermarkScanWorker.Signal();

            await AnnounceImportAsync(item, chapter, series, rootFolder, mapping, ct);

            TryDeleteDirectory(workingDir);
            logger.LogInformation("Imported {Series} {Chapter} from {Source}",
                series.Title, chapter.Number, mapping.SourceName);
            return DownloadOutcome.Settled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutdown; startup recovery re-queues in-flight items
        }
        catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
        {
            // Don't fail the chapter — back this source off and let other trackers keep dispatching.
            var limitedSource = (ex as SourceRateLimitedException)?.SourceName ?? usedMapping?.SourceName ?? "?";
            await CooldownAsync(item, chapter, series, limitedSource, retryAfter, ct);
            return DownloadOutcome.RateLimited;
        }
        catch (ChapterLockedException ex)
        {
            logger.LogInformation("Queue item {Id} still early-access locked: {Message}", item.Id, ex.Message);
            var next = NextLockedAttempt(ex.UnlockAt);
            hold = hold is null
                ? new EarlyAccessHold(usedMapping?.Id ?? item.SourceMappingId, usedSourceChapterId ?? item.SourceChapterId,
                    usedMapping?.SourceName ?? "?", next)
                : hold with { NextAttempt = next < hold.NextAttempt ? next : hold.NextAttempt };

            // A lock says nothing about the source's health, so nothing is blamed and no attempt is spent.
            if (item.PreferredMappingId == null && item.HealthOperationId == null && item.UpgradeInfoJson == null &&
                await LockedFailOverAsync(item, chapter, usedMapping, triedMappingIds, workingDir, ct) is { } other)
            {
                logger.LogInformation("Queue item {Id} is early access on {Locked}, trying {Source} instead",
                    item.Id, usedMapping?.SourceName ?? "?", other.SourceName);
                return await ProcessAsync(item.Id, triedMappingIds, ct, hold, ghostDetail);
            }

            await LockedAsync(item, chapter, series, hold, ct);
            return DownloadOutcome.Settled;
        }
        catch (GhostChapterException ghost)
        {
            // Retrying the same placeholder only repeats it, so it moves on at once like a 404 does.
            BlameSource(item, usedMapping, DownloadFailureReason.GhostChapter);
            if (item.PreferredMappingId == null && item.HealthOperationId == null && item.UpgradeInfoJson == null &&
                await FailOverAsync(item, chapter, usedMapping, triedMappingIds, workingDir, ct) is { } next)
            {
                logger.LogWarning("Queue item {Id}: {Source} serves an error page for every page ({Detail}), trying {Next} instead",
                    item.Id, usedMapping?.SourceName ?? "?", ghost.Message, next.SourceName);
                return await ProcessAsync(item.Id, triedMappingIds, ct, hold, ghost.Message);
            }

            logger.LogWarning("Queue item {Id}: {Source} serves an error page for every page ({Detail})",
                item.Id, usedMapping?.SourceName ?? "?", ghost.Message);
            if (hold is not null)
            {
                await LockedAsync(item, chapter, series, hold, ct);
                return DownloadOutcome.Settled;
            }

            await FailAsync(item, DownloadFailureReason.GhostChapter, ct, detail: ghost.Message);
            return DownloadOutcome.Settled;
        }
        catch (HttpRequestException hre) when (hre.StatusCode is HttpStatusCode.NotFound)
        {
            BlameSource(item, usedMapping, DownloadFailureReason.SourceError);
            if (item.HealthOperationId != null)
            {
                await FailAsync(item, "error.download.approvedSourceNoPages", ct, detail: hre.Message);
                return DownloadOutcome.Settled;
            }
            if (item.PreferredMappingId != null)
            {
                await FailAsync(item, "error.download.pickedSourceUnavailable", ct, detail: hre.Message);
                return DownloadOutcome.Settled;
            }
            logger.LogError(hre, "Download failed for queue item {Id}. Page not found, retrying.", item.Id);

            if (await FailOverAsync(item, chapter, usedMapping, triedMappingIds, workingDir, ct) is null)
            {
                if (hold is not null)
                {
                    await LockedAsync(item, chapter, series, hold, ct);
                    return DownloadOutcome.Settled;
                }

                await FailAsync(item, "error.download.noMoreSources", ct, detail: hre.Message);
                return DownloadOutcome.Settled;
            }

            return await ProcessAsync(item.Id, triedMappingIds, ct, hold, ghostDetail);
        }
        catch (ChapterRequiresPurchaseException ex)
        {
            logger.LogWarning("Queue item {Id}: {Source} wants a login or purchase for this chapter",
                item.Id, usedMapping?.SourceName ?? "?");
            BlameSource(item, usedMapping, DownloadFailureReason.NeedsPurchase);
            if (item.HealthOperationId == null && item.PreferredMappingId == null && item.UpgradeInfoJson == null &&
                await FailOverAsync(item, chapter, usedMapping, triedMappingIds, workingDir, ct) is not null)
            {
                return await ProcessAsync(item.Id, triedMappingIds, ct, hold, ghostDetail);
            }

            if (hold is not null)
            {
                await LockedAsync(item, chapter, series, hold, ct);
                return DownloadOutcome.Settled;
            }

            await FailAsync(item, DownloadFailureReason.NeedsPurchase, ct, permanent: true, detail: ex.Message);
            return DownloadOutcome.Settled;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Download failed for queue item {Id}", item.Id);
            var (key, detail) = DownloadFailureReason.Classify(ex);
            if (ex is ChapterUnavailableException && ghostDetail is not null)
            {
                (key, detail) = (DownloadFailureReason.GhostChapter, ghostDetail);
            }

            if (SourceFailover.CountsAgainstSource(key))
            {
                BlameSource(item, usedMapping, key);
            }

            if (SourceFailover.ShouldFailOver(key, item.RetryCount + 1, item.PreferredMappingId != null,
                    item.HealthOperationId != null, item.UpgradeInfoJson != null) &&
                await FailOverAsync(item, chapter, usedMapping, triedMappingIds, workingDir, ct) is { } failedOverTo)
            {
                logger.LogWarning("Queue item {Id} failed {Count} times on one source, trying {Source} instead",
                    item.Id, item.RetryCount + 1, failedOverTo.SourceName);
                item.RetryCount++;
                await db.SaveChangesAsync(ct);
                return await ProcessAsync(item.Id, triedMappingIds, ct, hold, ghostDetail);
            }

            // The row only came here because its own source said early access, so it goes back to wait
            // for that unlock rather than failing on the fallback's trouble.
            if (hold is not null)
            {
                await LockedAsync(item, chapter, series, hold, ct);
                return DownloadOutcome.Settled;
            }

            await FailAsync(item, key, ct, detail: detail);
            return DownloadOutcome.Settled;
        }
        finally
        {
            if (tmpCbz is not null)
            {
                TryDeleteFile(tmpCbz);
            }
        }
    }

    /// <summary>
    /// Whether page conversion is on. A placed file is then queued for <see cref="PageConversionWorker"/>
    /// rather than converted here, so a worker slot never waits on an encode.
    /// </summary>
    private async Task<bool> ConversionOnAsync(CancellationToken ct) =>
        (await PageConversionOptions.ReadAsync(db, ct)).Active is not null;

    /// <summary>
    /// Whether the chapter got a file, or lost one on purpose, at or after <paramref name="queuedAt"/>. A file
    /// or removal older than the row is what the row was queued against, as with a manual re-download.
    /// </summary>
    private Task<bool> FileChangedSinceAsync(int chapterId, DateTime queuedAt, CancellationToken ct) =>
        db.Chapters.AnyAsync(c => c.Id == chapterId &&
            ((c.ChapterFile != null && c.ChapterFile.DateAdded >= queuedAt) ||
             (c.FileRemovedAt != null && c.FileRemovedAt >= queuedAt)), ct);

    /// <summary>
    /// Whether an enabled source this dispatch has not tried lists the chapter. A placeholder only the
    /// current source lists is told apart on fewer pages (<see cref="GhostChapter.MinPagesSoleSource"/>).
    /// </summary>
    private Task<bool> ListedElsewhereAsync(int chapterId, List<int> excludedMappingIds, List<string> disabledSources, CancellationToken ct) =>
        db.ChapterSourceLinks.AnyAsync(l => l.ChapterId == chapterId && !excludedMappingIds.Contains(l.SourceMappingId) &&
                                            l.SourceMapping!.Enabled && !disabledSources.Contains(l.SourceMapping.SourceName), ct);

    /// <summary>
    /// Logs the failure against the mapping that caused it, before a failover moves the row off it.
    /// Saved with the row's next save.
    /// </summary>
    private void BlameSource(DownloadQueueItem item, SourceMapping? usedMapping, string key)
    {
        if ((usedMapping?.Id ?? item.SourceMappingId) is { } mappingId)
        {
            db.SourceFailures.Add(new SourceFailure
            {
                SourceMappingId = mappingId, SeriesId = item.SeriesId, ErrorKey = key, OccurredAtUtc = DateTime.UtcNow
            });
        }
    }

    /// <summary>
    /// Moves the item onto the next enabled mapping that has not been tried in this dispatch, leaving
    /// it in flight for the caller to carry on with. Null when no other mapping is left.
    /// </summary>
    private async Task<SourceMapping?> FailOverAsync(
        DownloadQueueItem item, Chapter chapter, SourceMapping? usedMapping, List<int> triedMappingIds,
        string workingDir, CancellationToken ct)
    {
        // The mapping actually in use, which after a previous fallback is not necessarily the one
        // still on the (unrefreshed) navigation property.
        if ((usedMapping?.Id ?? item.SourceMappingId) is not { } failedMappingId)
        {
            return null;
        }

        triedMappingIds.Add(failedMappingId);

        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var held = await queue.HeldSourcesAsync(ct);
        // A paused or cooling-down source only as a last resort; the resolve then parks the row on it.
        var mappings = await sourceResolver.OrderAsync(db, chapter, await db.SourceMappings
                .Where(m => m.SeriesId == chapter.SeriesId && m.Enabled && !triedMappingIds.Contains(m.Id) &&
                            !disabledSources.Contains(m.SourceName))
                .ToListAsync(ct), held, ct);
        if (mappings.Count == 0)
        {
            return null;
        }

        // Clear the stale resolution so the recursive call re-verifies the new mapping via
        // ResolveAsync instead of short-circuiting back onto the sourceChapterId that just
        // failed (SourceChapterId is null already forces that path regardless of the now-stale
        // SourceMapping navigation, which EF won't refresh just from the FK write below).
        // The row stays in flight: this worker carries on with it, and a Queued row here could be
        // claimed by a second worker onto the same working dir and temp archive.
        item.SourceMappingId = mappings[0].Id;
        item.SourceChapterId = null;
        item.Status = QueueStatus.FetchingPages;
        item.PagesDone = 0;
        await db.SaveChangesAsync(ct);
        TryDeleteDirectory(workingDir);
        return mappings[0];
    }

    /// <summary>
    /// Everything that follows a saved import. The chapter is already in the library and the row is
    /// Completed, so a failure here (the hub's audience query, the locale read) is logged and left
    /// there: letting it reach <c>ProcessAsync</c>'s catch-all would overwrite Completed with Failed
    /// and have the retry job download the chapter again.
    /// </summary>
    private async Task AnnounceImportAsync(
        DownloadQueueItem item, Chapter chapter, Series series, RootFolder rootFolder, SourceMapping mapping,
        CancellationToken ct)
    {
        try
        {
            // Downloads from this source are flowing again, so reset its escalating rate-limit backoff.
            queue.ClearRateLimitBackoff(mapping.SourceName);

            await BroadcastAsync(item, chapter, series, mapping.SourceName);
            await events.ChapterImported(series.Id, chapter.Id, series.RootFolderId);

            // Part of a batch (series add, search-missing, refresh)? The batch sends one summary
            // when every chapter in it has settled, instead of a ping per chapter.
            if (!await batches.CompletedAsync(series.Id, item.Id))
            {
                var label = chapter.Number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                            ?? chapter.Title;

                var locale = await locales.DefaultAsync(ct);
                notifications.Dispatch(NotificationEventType.ChapterDownloaded, new NotificationMessage(
                    NotificationEventType.ChapterDownloaded,
                    Title: localizer.GetFor(locale, "notify.chapter.downloaded.title"),
                    Body: localizer.GetFor(locale, "notify.chapter.downloaded.body", new
                    {
                        series = series.Title,
                        hasChapter = label is null ? "no" : "yes",
                        chapter = label ?? string.Empty,
                    }),
                    SeriesTitle: series.Title,
                    SeriesId: series.Id,
                    ChapterNumber: label));

                // Only what nobody asked for. A chapter somebody clicked Download on needs no
                // notification: they watched it happen and the queue already showed them.
                if (item.IsAutomatic)
                {
                    inbox.RaiseForSeries(InboxEventType.ChapterDownloaded, new InboxMessage(
                        Key: InboxEventTypes.ChapterDownloadedKey,
                        Params: InboxMessage.Args(new { chapter = label }),
                        SeriesId: series.Id,
                        ChapterId: chapter.Id,
                        Url: $"/series/{series.Id}"), series.Id);
                }
            }

            kavitaScans.QueueScan(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Queue item {Id} was imported but announcing it failed", item.Id);
        }
    }

    /// <summary>
    /// The replacement gate for items carrying an <see cref="UpgradeInfo"/>. The packaged archive is
    /// measured in full and judged again against the file as it is now, under the series' profile as
    /// it is now; a forced item (a user's pick) skips the profile and only faces the hard guards. A
    /// loss deletes the archive and leaves the library untouched. A win keeps the old file in
    /// <c>.maki-trash</c> and puts the new one at the same relative path (<see cref="SwapUpgradeAsync"/>),
    /// then updates the same <see cref="ChapterFile"/> row. No StatsEvent is written.
    /// </summary>
    private async Task<DownloadOutcome> ApplyUpgradeAsync(
        DownloadQueueItem item, Chapter chapter, Series series, RootFolder rootFolder, SourceMapping mapping,
        ISource source, string sourceChapterId, string? group, string tmpCbz,
        IReadOnlyList<ChapterFileMeasurer.PageFile> archivePages, string workingDir, CancellationToken ct)
    {
        var info = UpgradeInfo.Parse(item.UpgradeInfoJson);
        if (info is null)
        {
            TryDeleteFile(tmpCbz);
            await FailAsync(item, "error.download.upgradeTargetGone", ct, permanent: true);
            return DownloadOutcome.Settled;
        }

        // Measuring every page is the slow part and touches nothing the lock protects, so it happens before
        // the lock is taken. The target is judged again under it. The pages the archive was packaged from are
        // still in the working dir, so the archive is not read back.
        var measurement = ChapterFileMeasurer.MeasurePageFiles(archivePages, 0, ct);
        var upscaleFactor = await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync(
            [.. archivePages.Select(p => p.Path)], measurement.MedianWidth, ct);
        var size = new FileInfo(tmpCbz).Length;
        var queueConversion = await ConversionOnAsync(ct);

        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        // As on the placement path: a move to another root while this waited changed where the file is.
        var packagedRoot = rootFolder.Path;
        await db.Entry(series).ReloadAsync(ct);
        if (await db.RootFolders.FindAsync([series.RootFolderId], ct) is { } currentRoot)
        {
            await db.Entry(currentRoot).ReloadAsync(ct);
            rootFolder = currentRoot;
        }

        // The chapter was read when the item started, long before the lock: a link made since is
        // only visible after a reload.
        await db.Entry(chapter).ReloadAsync(ct);
        if (db.Entry(chapter).State == EntityState.Detached)
        {
            // The chapter's delete cascades to this row, so there is nothing left to save.
            await batches.DiscardAsync(series.Id, item.Id);
            db.Entry(item).State = EntityState.Detached;
            TryDeleteFile(tmpCbz);
            TryDeleteDirectory(workingDir);
            return DownloadOutcome.Settled;
        }

        // Archived between the claim and the lock, as on the placement path.
        if (series.ArchivedAt is not null)
        {
            await batches.DiscardAsync(series.Id, item.Id);
            item.Status = QueueStatus.Cancelled;
            await db.SaveChangesAsync(CancellationToken.None);
            TryDeleteFile(tmpCbz);
            TryDeleteDirectory(workingDir);
            return DownloadOutcome.Settled;
        }

        var current = chapter.ChapterFileId != info.ChapterFileId
            ? null
            : await db.ChapterFiles.FirstOrDefaultAsync(f => f.Id == info.ChapterFileId && f.SeriesId == series.Id, ct);
        var finalPath = current is null ? null : LibraryPaths.Resolve(rootFolder.Path, current.RelativePath);
        if (current is null || finalPath is null || !File.Exists(finalPath))
        {
            TryDeleteFile(tmpCbz);
            await FailAsync(item, "error.download.upgradeTargetGone", ct, permanent: true);
            return DownloadOutcome.Settled;
        }

        // The packaged copy is always a zip; putting it under a .pdf name would corrupt the chapter.
        if (!UpgradeTrash.IsReplaceable(current.RelativePath))
        {
            return await RejectUpgradeAsync(item, chapter, series, mapping, sourceChapterId, tmpCbz, workingDir, info,
                UpgradeReasons.UnsupportedFile, after: null, info.ProfileId, info.ProfileVersion, null, null, null, ct);
        }

        // The scan leaves these alone; this catches one queued before the chapter was read. Not
        // remembered, so the copy is a candidate again if the chapter stops being due.
        if ((await ReadFileCleanupService.PendingAsync(db, settings, series.Id, ct)).ContainsKey(chapter.Id))
        {
            return await RejectUpgradeAsync(item, chapter, series, mapping, sourceChapterId, tmpCbz, workingDir, info,
                UpgradeReasons.RemovalScheduled, after: null, info.ProfileId, info.ProfileVersion, null, null, null, ct,
                remember: false);
        }

        // The scan holds read chapters back under upgrades.unreadOnly; this catches one read while the
        // item waited. A user's own pick or "Upgrade now" asked for this chapter, read or not.
        if (!info.Force && !info.Requested &&
            (await UpgradeReadChapters.HeldBackAsync(db, settings, series.Id, ct)).Contains(chapter.Id))
        {
            return await RejectUpgradeAsync(item, chapter, series, mapping, sourceChapterId, tmpCbz, workingDir, info,
                UpgradeReasons.AlreadyRead, after: null, info.ProfileId, info.ProfileVersion, null, null, null, ct,
                remember: false);
        }

        await SourceQualitySamples.RecordAsync(db, mapping, chapter.Id, SourceQualityOrigin.Download,
            measurement.PageCount, measurement.MedianWidth, measurement.MedianHeight, size, measurement.ImageFormat,
            DateTime.UtcNow, ct, upscaleFactor);
        var fileName = Path.GetFileName(current.RelativePath);
        var tier = source.TierOf(sourceChapterId);

        var evaluator = await new UpgradeEvaluationService(db, quality).ForSeriesAsync(series.Id, ct);
        var shared = UpgradeCandidateRules.SharedFile(await db.Chapters.CountAsync(c => c.ChapterFileId == current.Id, ct));
        QualityScore? before = null;
        QualityScore? candidate = null;
        var reason = UpgradeReasons.UpgradeRejected;
        if (info.Force)
        {
            before = evaluator?.Evaluate(current, chapter.Language)?.Score;
            candidate = evaluator?.Score(evaluator.CandidateFor(mapping.SourceName, sourceChapterId, group, fileName,
                measurement.PageCount, measurement.MedianWidth, measurement.ImageFormat, size, chapter.Language,
                measurement.MedianHeight, upscaleFactor));
            tier = candidate?.Tier ?? tier;
            reason = ForcedGuard(info, current, shared, measurement, evaluator?.Profile.PageTolerancePercent ?? 10);
        }
        else if (evaluator?.Evaluate(current, chapter.Language) is { } evaluated)
        {
            before = evaluated.Score;
            candidate = evaluator.Score(evaluator.CandidateFor(mapping.SourceName, sourceChapterId, group, fileName,
                measurement.PageCount, measurement.MedianWidth, measurement.ImageFormat, size, chapter.Language,
                measurement.MedianHeight, upscaleFactor));
            tier = candidate.Tier;
            reason = QualityScorer.IsUpgrade(evaluator.Profile, before, current.PageCount, current.Trusted, candidate,
                measurement.MedianWidth, measurement.PageCount)
                ? null
                : UpgradeReasons.Explain(evaluator.Profile, current.PageCount, candidate, measurement.MedianWidth,
                    measurement.PageCount);

            // A chapter linked to this file since the scan would read this one chapter's pages.
            if (reason is null && shared)
            {
                reason = UpgradeReasons.SharedFile;
            }
        }

        var after = new QualitySnapshot
        {
            Tier = QualitySnapshot.TierName(tier),
            SourceName = mapping.SourceName,
            SourceChapterId = sourceChapterId,
            Group = group,
            PageCount = measurement.PageCount,
            MedianWidth = measurement.MedianWidth,
            MedianHeight = measurement.MedianHeight,
            UpscaleFactor = upscaleFactor,
            ImageFormat = measurement.ImageFormat,
            SizeBytes = size,
            Score = candidate?.Score ?? 0
        };
        var profileId = evaluator?.Profile.Id ?? info.ProfileId;
        var profileVersion = evaluator?.Profile.Version ?? info.ProfileVersion;

        if (reason is not null || (before is null && !info.Force))
        {
            return await RejectUpgradeAsync(item, chapter, series, mapping, sourceChapterId, tmpCbz, workingDir, info,
                reason, after, profileId, profileVersion, measurement.PageCount, measurement.MedianWidth,
                candidate?.Score, ct);
        }

        var beforeSnapshot = UpgradeEvaluator.Snapshot(current, before?.Score ?? 0);
        var trashRelative = await UpgradeTrash.NewRelativePathAsync(db, rootFolder.Path, series.Id,
            current.Id.ToString(CultureInfo.InvariantCulture), fileName, ct);
        var trashPath = LibraryPaths.Resolve(rootFolder.Path, trashRelative)!;
        UpgradeTrash.EnsureFolder(rootFolder.Path, series.Id);
        var trashBytes = new FileInfo(finalPath).Length;

        // Packaged under the root the series was in at the claim. The last step must be a rename on one
        // volume, since a move across volumes copies over the original in place.
        if (rootFolder.Path != packagedRoot)
        {
            var staged = Path.Combine(rootFolder.Path, ".maki", "tmp", Path.GetFileName(tmpCbz));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                File.Move(tmpCbz, staged, overwrite: true);
                tmpCbz = staged;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not move upgraded {Path} into the series' new root folder", tmpCbz);
                TryDeleteFile(tmpCbz);
                TryDeleteFile(staged);
                await FailAsync(item, "error.download.upgradeMoveFailed", ct);
                return DownloadOutcome.Settled;
            }
        }

        SwapJournal.Swap? begun;
        try
        {
            begun = SwapJournal.Begin(paths, rootFolder.Id, rootFolder.Path, series.Id, current.RelativePath, trashRelative, tmpCbz,
                current.Id, current.ReplacedAtUtc, dropOriginal: false, logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not note the upgrade of {Path}; left as it was", finalPath);
            TryDeleteFile(tmpCbz);
            await FailAsync(item, DownloadFailureReason.Disk, ct, detail: ex.Message);
            return DownloadOutcome.Settled;
        }

        // Until the history row below names the trash copy, the purge's orphan sweep must not read it as old.
        using var note = begun;
        if (await SwapUpgradeAsync(item.Id, rootFolder.Path, finalPath, trashPath, trashRelative, trashBytes, tmpCbz,
                chapter, series.Id, note) is { } failure)
        {
            TryDeleteFile(tmpCbz);
            await FailAsync(item, failure, ct);
            return DownloadOutcome.Settled;
        }

        archives.Invalidate(current.Id);

        // The swap is done; from here on nothing may stop the rows describing it from being written.
        var now = DateTime.UtcNow;
        var currentBefore = db.Entry(current).CurrentValues.Clone();
        current.Tier = tier;
        current.Group = group;
        current.SourceName = mapping.SourceName;
        current.SourceChapterId = sourceChapterId;
        current.Size = size;
        current.PageCount = measurement.PageCount;
        current.MedianWidth = measurement.MedianWidth;
        current.MedianHeight = measurement.MedianHeight;
        current.ImageFormat = measurement.ImageFormat;
        current.UpscaleFactor = upscaleFactor;
        current.UpscaleCheckedAtUtc = now;
        current.ResetConversion();
        current.ConversionQueuedAtUtc = queueConversion ? now : null;
        current.MeasuredAtUtc = now;
        current.ReplacedAtUtc = now;
        current.ReleaseName = null;
        current.ReleaseHash = null;

        var history = new UpgradeHistory
        {
            SeriesId = series.Id,
            ChapterId = chapter.Id,
            ChapterFileId = current.Id,
            QueueItemId = item.Id,
            ProfileId = profileId,
            ProfileVersion = profileVersion,
            QueuedByUserId = item.QueuedByUserId,
            BeforeJson = beforeSnapshot.Serialize(),
            AfterJson = after.Serialize(),
            TrashPath = trashRelative,
            TrashBytes = trashBytes,
            CreatedAtUtc = now
        };
        db.UpgradeHistory.Add(history);

        // One commit for the file row, its history and the item's completion: a restart between two of them
        // left a Completed-less row that the recovery requeued, upgrading the new file again.
        // A rollback must not leave the item claiming an applied upgrade and a history row that does not exist,
        // which a later save of the item (the failure path) would write.
        var (infoBefore, statusBefore, completedBefore, nextBefore) =
            (item.UpgradeInfoJson, item.Status, item.CompletedAt, item.NextAttempt);
        var (errorKeyBefore, errorParamsBefore, errorMessageBefore) = (item.ErrorKey, item.ErrorParamsJson, item.ErrorMessage);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            info.Outcome = UpgradeOutcomes.Applied;
            info.Reason = null;
            info.After = after;
            info.HistoryId = history.Id;
            item.UpgradeInfoJson = info.Serialize();
            item.Status = QueueStatus.Completed;
            item.CompletedAt = now;
            item.NextAttempt = null;
            item.ClearError();
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch
        {
            (item.UpgradeInfoJson, item.Status, item.CompletedAt, item.NextAttempt) =
                (infoBefore, statusBefore, completedBefore, nextBefore);
            (item.ErrorKey, item.ErrorParamsJson, item.ErrorMessage) = (errorKeyBefore, errorParamsBefore, errorMessageBefore);

            // The tracked rows go back to what the rollback left, so the failure path's save writes neither a
            // file row nor a history row the rest of the commit did not.
            var file = db.Entry(current);
            file.CurrentValues.SetValues(currentBefore);
            file.OriginalValues.SetValues(currentBefore);
            file.State = EntityState.Unchanged;
            db.Entry(history).State = EntityState.Detached;

            // The file row describes the original again, so the original goes back too. No history row names the
            // trash copy, so where that fails it is stamped for the purge and an admin is told where it is.
            logger.LogError("The rows of upgraded {Path} did not commit; putting the original back from {Trash}",
                finalPath, trashPath);
            if (await PutOriginalBackAsync(finalPath, trashPath, trashRelative, chapter, series.Id))
            {
                note?.Settled();
            }

            archives.Invalidate(current.Id);
            throw;
        }

        note?.Settled();

        if (queueConversion)
        {
            PageConversionWorker.Signal();
        }

        CreditScanWorker.Signal();

        Watermarks.WatermarkScanWorker.Signal();
        queue.ClearRateLimitBackoff(mapping.SourceName);
        await events.QueueUpdated(QueueItemDto.FromEntity(item, chapter, series, mapping.SourceName,
            new UpgradeHistoryState(Reverted: false, TrashAvailable: true)));
        await events.ChapterImported(series.Id, chapter.Id, series.RootFolderId);

        // A user who clicked "Upgrade now" watched it happen; only the unattended scan pings the inbox.
        if (!await batches.CompletedAsync(series.Id, item.Id) && item.IsAutomatic && item.QueuedByUserId is null)
        {
            var label = chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? chapter.Title;
            inbox.RaiseForSeries(InboxEventType.ChapterUpgraded, new InboxMessage(
                Key: "inbox.upgrade.chapter",
                Params: InboxMessage.Args(new
                {
                    chapter = label,
                    fromSource = beforeSnapshot.SourceName,
                    hasFromWidth = beforeSnapshot.MedianWidth is null ? "no" : "yes",
                    fromWidth = beforeSnapshot.MedianWidth,
                    toSource = after.SourceName,
                    toWidth = after.MedianWidth,
                }),
                SeriesId: series.Id,
                ChapterId: chapter.Id,
                Url: $"/series/{series.Id}"), series.Id);
        }

        kavitaScans.QueueScan(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        TryDeleteDirectory(workingDir);
        logger.LogInformation("Upgraded {Series} {Chapter} from {From} to {To}",
            series.Title, chapter.Number, beforeSnapshot.SourceName, mapping.SourceName);
        return DownloadOutcome.Settled;
    }

    /// <summary>
    /// Keeps the original in the trash and puts the packaged copy at its path, the way page conversion's
    /// swap does: a hardlink into the trash (a copy where the probe found no hardlinks that hold up), then a
    /// rename over the original, so the library path holds a whole archive at every step. Moving the original
    /// out first left it only in the trash, with no history row, whenever the move in and the move back
    /// both failed. Null when the swap is done; otherwise the failure key. On failure the trash copy goes only
    /// when the library file is verifiably the original still; otherwise it is put back from the trash, and
    /// when that fails too it stays there and an admin is told where. A failure settles <paramref name="note"/> only
    /// where the library is known to hold the original: a share that went away also answers that the trash copy is gone.
    /// </summary>
    private async Task<string?> SwapUpgradeAsync(int itemId, string rootPath, string finalPath, string trashPath,
        string trashRelative, long bytes, string tmpCbz, Chapter chapter, int seriesId, SwapJournal.Swap? note)
    {
        if (StampOf(tmpCbz) is not { } packaged)
        {
            note?.Settled();
            logger.LogWarning("Could not upgrade queue item {Id}: the packaged copy {Path} is gone", itemId, tmpCbz);
            return "error.download.upgradeMoveFailed";
        }

        var hardlinks = UpgradeTrash.HardlinksHoldUpCached(rootPath, Hardlink, logger);
        if (!hardlinks && FreeSpace(rootPath) is { } free && free < bytes + PageConversionWorker.DiskReserveBytes)
        {
            logger.LogWarning(
                "Could not upgrade queue item {Id}: {Root} has no working hardlinks, so the original is copied into the trash, which needs {Needed} bytes free and {Free} are",
                itemId, rootPath, bytes + PageConversionWorker.DiskReserveBytes, free);
            note?.Settled();
            return DownloadFailureReason.Disk;
        }

        var original = StampOf(finalPath);
        try
        {
            if (!hardlinks || !Hardlink(finalPath, trashPath))
            {
                File.Copy(finalPath, trashPath);
                FileModes.TryCarry(finalPath, trashPath);
                // A copy is its own file, so it can take its trash time now; a hardlink waits for the rename.
                FileTimes.TryStamp(trashPath, DateTime.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not keep {Path} in the trash; left as it was", finalPath);
            TryDeleteFile(trashPath);
            note?.Settled();
            return "error.download.upgradeMoveFailed";
        }

        FileModes.TryCarry(finalPath, tmpCbz);

        // A rename keeps the file's length and write time, so the packaged copy's stamp at the library path,
        // with the copy itself gone, is what a move that reported a failure but happened looks like.
        if (await MoveOverAsync(tmpCbz, finalPath, () => UpgradeTrash.LandedAs(tmpCbz, finalPath, packaged)))
        {
            // The purge ages trash by its write time. Stamped only now: before the rename it was the library file's too.
            try
            {
                File.SetLastWriteTimeUtc(trashPath, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not stamp {Path} with its trash time", trashPath);
            }

            return null;
        }

        if (original is not null && StampOf(finalPath) == original)
        {
            logger.LogWarning("Could not place upgraded {Path}; the original stays", finalPath);
            TryDeleteFile(trashPath);
            note?.Settled();
            return "error.download.upgradeMoveFailed";
        }

        // Changed or gone, though the copy did not land: put the original back from the trash.
        logger.LogError("Placing upgraded {Path} failed and left it changed; putting the original back from {Trash}",
            finalPath, trashPath);
        if (await PutOriginalBackAsync(finalPath, trashPath, trashRelative, chapter, seriesId))
        {
            note?.Settled();
        }

        return "error.download.upgradeMoveFailed";
    }

    /// <summary>
    /// Moves the trash copy back over the library file. When that fails it stays in the trash, stamped so the purge
    /// gives it a full retention period, and the admins are told where. False when the original is not back.
    /// </summary>
    private async Task<bool> PutOriginalBackAsync(string finalPath, string trashPath, string trashRelative,
        Chapter chapter, int seriesId)
    {
        // A trash copy that vanished is not a restore, whatever now sits at the library path.
        if (StampOf(trashPath) is { } kept &&
            await MoveOverAsync(trashPath, finalPath, () => UpgradeTrash.LandedAs(trashPath, finalPath, kept)))
        {
            return true;
        }

        // A hardlinked copy still has the library file's old write time, which the purge would read as expired.
        var inTrash = SameVolumeMove.Occupied(trashPath);
        try
        {
            if (inTrash)
            {
                File.SetLastWriteTimeUtc(trashPath, DateTime.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not stamp {Path} with its trash time", trashPath);
        }

        var label = chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? chapter.Title;
        if (inTrash)
        {
            logger.LogError("Could not put {Trash} back at {Path}; the original is kept in the trash", trashPath, finalPath);
        }
        else
        {
            logger.LogError("Could not put the original back at {Path}: its trash copy {Trash} is gone", finalPath, trashPath);
        }

        inbox.Raise(InboxEventType.UpgradeRestoreFailed, new InboxMessage(
            Key: inTrash ? InboxEventTypes.UpgradeRestoreFailedKey : "inbox.upgrade.restoreFailedGone",
            Params: inTrash
                ? InboxMessage.Args(new { chapter = label, trashPath = trashRelative })
                : InboxMessage.Args(new { chapter = label }),
            Level: NotificationLevel.Error,
            SeriesId: seriesId,
            ChapterId: chapter.Id,
            Url: $"/series/{seriesId}"), InboxAudience.Admins);
        return false;
    }

    /// <summary>
    /// Puts a packaged archive where no file is, whole or not at all even when the two are on different volumes. Throws
    /// when a file is there after all.
    /// </summary>
    private void Place(string packaged, string finalPath)
    {
        var stamp = StampOf(packaged);
        try
        {
            UpgradeTrash.PlaceFile(packaged, finalPath);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && stamp is { } placed &&
                                   UpgradeTrash.LandedAs(packaged, finalPath, placed))
        {
            logger.LogDebug(ex, "Placing {Path} reported a failure but the file is there", finalPath);
        }
    }

    /// <summary>
    /// Takes back every change a failed save left on the context. The failure path saves the queue row on the same
    /// context, and would otherwise link a file that is no longer in the library to its chapter.
    /// </summary>
    private void ForgetUnsaved(Chapter chapter, ChapterFile? fileBefore)
    {
        var entries = db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList();
        foreach (var entry in entries.Where(e => e.State == EntityState.Added))
        {
            entry.State = EntityState.Detached;
        }

        chapter.ChapterFile = fileBefore;
        foreach (var entry in entries.Where(e => e.State is EntityState.Modified or EntityState.Deleted))
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
        }
    }

    /// <summary>
    /// <see cref="MoveOver"/>, retried on <see cref="UpgradeTrash.MoveBackoff"/> since the reader or Kavita may
    /// hold the file for a moment. A failure for which <paramref name="landed"/> holds counts as done (an NFS
    /// retransmit). Never the item's token: a cancel here would leave the trash copy with no history row.
    /// </summary>
    private async Task<bool> MoveOverAsync(string from, string to, Func<bool> landed)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                MoveOver(from, to);
                return true;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && landed())
            {
                logger.LogDebug(ex, "Replacing {Path} reported a failure but {From} is in place", to, from);
                return true;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < UpgradeTrash.MoveBackoff.Length)
            {
                logger.LogDebug(ex, "Replacing {Path} failed, trying again", to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not replace {Path} with {From}", to, from);
                return false;
            }

            await Task.Delay(UpgradeTrash.MoveBackoff[attempt], CancellationToken.None);
        }
    }

    private static (long Length, DateTime Written)? StampOf(string path) => UpgradeTrash.StampOf(path);

    /// <summary>
    /// Why a forced replacement may not go ahead, or null. A shared file would take other chapters'
    /// pages with it, so that guard holds even when the caller may ignore the rest.
    /// </summary>
    private static string? ForcedGuard(UpgradeInfo info, ChapterFile current, bool shared,
        ChapterFileMeasurement measurement, int pageTolerancePercent)
    {
        if (shared) return UpgradeReasons.SharedFile;
        if (info.IgnoreGuards) return null;
        if (current.Trusted) return "trusted";
        if (measurement.MedianWidth is null) return UpgradeReasons.Unmeasurable;
        if (measurement.PageCount < current.PageCount * (1 - pageTolerancePercent / 100.0)) return UpgradeReasons.FewerPages;
        return null;
    }

    /// <summary>
    /// Settles an upgrade that will not be applied: the packaged copy is deleted, the library is left
    /// exactly as it was, the candidate is memoised (unless a user forced it) and the row completes
    /// with its reason recorded.
    /// </summary>
    private async Task<DownloadOutcome> RejectUpgradeAsync(
        DownloadQueueItem item, Chapter chapter, Series series, SourceMapping mapping, string sourceChapterId,
        string tmpCbz, string workingDir, UpgradeInfo info, string? reason, QualitySnapshot? after, int profileId,
        int profileVersion, int? pageCount, int? width, int? score, CancellationToken ct, bool remember = true)
    {
        TryDeleteFile(tmpCbz);
        if (!info.Force && remember)
        {
            await UpgradeAttempts.UpsertAsync(db, chapter.Id, series.Id, mapping.Id, sourceChapterId, profileId,
                profileVersion, reason ?? UpgradeReasons.UpgradeRejected, probed: true, pageCount, width, score, ct);
        }

        info.Outcome = UpgradeOutcomes.Rejected;
        info.Reason = reason ?? UpgradeReasons.UpgradeRejected;
        info.After = after;
        item.UpgradeInfoJson = info.Serialize();
        item.Status = QueueStatus.Completed;
        item.CompletedAt = DateTime.UtcNow;
        item.NextAttempt = null;
        item.ClearError();
        await db.SaveChangesAsync(ct);

        queue.ClearRateLimitBackoff(mapping.SourceName);
        await BroadcastAsync(item, chapter, series, mapping.SourceName);
        await batches.DiscardAsync(series.Id, item.Id);
        TryDeleteDirectory(workingDir);
        logger.LogInformation("Upgrade of {Series} {Chapter} from {Source} rejected: {Reason}",
            series.Title, chapter.Number, mapping.SourceName, info.Reason);
        return DownloadOutcome.Settled;
    }

    /// <summary>
    /// A share that is not mounted is often still a directory (an empty mount point), and creating
    /// folders under it writes the download to the local disk instead. So beyond existing, a root
    /// folder the library already has files in must not be empty. A new, empty root with no files on
    /// record is fine.
    /// </summary>
    private async Task<bool> RootFolderAvailableAsync(RootFolder rootFolder, CancellationToken ct)
    {
        if (!Directory.Exists(rootFolder.Path))
        {
            return false;
        }

        if (Directory.EnumerateFileSystemEntries(rootFolder.Path).Any())
        {
            return true;
        }

        return !await db.ChapterFiles.AnyAsync(
            f => db.Series.Any(s => s.Id == f.SeriesId && s.RootFolderId == rootFolder.Id), ct);
    }

    /// <summary>
    /// Parks the item until the root folder is back, without counting an attempt or sending a
    /// failure notification: nothing is wrong with the chapter, and every queued item would otherwise
    /// burn its retries and send a failure each while the share is down. RateLimited is claimable
    /// again once NextAttempt passes, so this does not wait on the retry job or its setting.
    /// </summary>
    private async Task RootFolderUnavailableAsync(DownloadQueueItem item, RootFolder rootFolder, CancellationToken ct)
    {
        logger.LogWarning("Root folder {Path} is not available; queue item {Id} will try again later",
            rootFolder.Path, item.Id);
        HealthWriteProbe.Shared.Expire();
        item.Status = QueueStatus.RateLimited;
        item.SetError(RootFolderUnavailableKey);
        item.NextAttempt = queue.NextRetryAttempt(1);
        await db.SaveChangesAsync(ct);
        if (item.Series != null)
        {
            await BroadcastAsync(item, item.Chapter, item.Series, item.SourceMapping?.SourceName ?? "?");
        }
    }

    /// <summary>
    /// <paramref name="relativePath"/>, or a numbered variant of it when the file there already backs
    /// another chapter. Two one-shots with no distinct title render the same name, and moving over
    /// it would replace the other chapter's pages while both rows point at one file.
    /// </summary>
    private async Task<string> UnclaimedRelativePathAsync(RootFolder rootFolder, int seriesId,
        List<ChapterFile> seriesFiles, HashSet<int> heldByOthers, string relativePath, CancellationToken ct)
    {
        var extension = Path.GetExtension(relativePath);
        var stem = relativePath[..^extension.Length];
        var candidate = relativePath;
        for (var n = 2; n < 1000 && await TakenAsync(candidate); n++)
        {
            candidate = $"{stem} ({n}){extension}";
        }

        return candidate;

        async Task<bool> TakenAsync(string path) =>
            seriesFiles.Any(f => heldByOthers.Contains(f.Id) && SamePath(f.RelativePath, path)) ||
            (File.Exists(Path.Combine(rootFolder.Path, path)) &&
             await HeldByOtherSeriesAsync(rootFolder.Id, seriesId, path, ct));
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(LibraryPaths.ComparisonKey(a), LibraryPaths.ComparisonKey(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A series sharing the folder (older data can have one) may own the file already at this path,
    /// and overwriting it would replace that series' archive.
    /// </summary>
    internal async Task<bool> HeldByOtherSeriesAsync(int rootFolderId, int seriesId, string relativePath, CancellationToken ct)
    {
        // SQL narrows the root's files to the few that can be this path; SamePath decides. No length
        // pre-filter: SQLite's length() counts code points and C# counts UTF-16 units, so a name with an
        // emoji would be filtered out and the collision missed.
        var pattern = "%" + SamePathLikePattern(relativePath);
        var candidates = await db.ChapterFiles
            .Where(f => f.SeriesId != seriesId &&
                        db.Series.Any(s => s.Id == f.SeriesId && s.RootFolderId == rootFolderId) &&
                        EF.Functions.Like(f.RelativePath, pattern, LikeEscape))
            .Select(f => f.RelativePath)
            .ToListAsync(ct);
        return candidates.Any(p => SamePath(p, relativePath));
    }

    private const string LikeEscape = "!";

    /// <summary>
    /// A LIKE pattern every path <see cref="SamePath"/> counts as <paramref name="relativePath"/> matches,
    /// some others too. SQLite's LIKE folds ASCII case only, so a separator (either one counts) and any
    /// character outside ASCII (whose case <see cref="SamePath"/> folds) match any one character, and the
    /// caller's leading <c>%</c> covers the leading separators <see cref="LibraryPaths.ComparisonKey"/> drops.
    /// </summary>
    internal static string SamePathLikePattern(string relativePath)
    {
        var key = LibraryPaths.ComparisonKey(relativePath);
        var pattern = new System.Text.StringBuilder(key.Length + 8);
        foreach (var rune in key.EnumerateRunes())
        {
            if (!rune.IsAscii || rune.Value == '/')
            {
                pattern.Append('_');
            }
            else if (rune.Value is '%' or '_' or '!')
            {
                pattern.Append(LikeEscape).Append((char)rune.Value);
            }
            else
            {
                pattern.Append((char)rune.Value);
            }
        }

        return pattern.ToString();
    }

    /// <summary>
    /// One page measurement per series at a time. Under the series lock, where the check used to run, a batch
    /// of one series measured its chapters one after another; each check holds a native page buffer, so
    /// letting every worker run one at once would raise a one-series batch's peak.
    /// </summary>
    private static readonly KeyedAsyncLock<int> MeasureGates = new();

    /// <summary>What a placement stamps on its file, worked out from the pages before the series lock.</summary>
    private readonly record struct PageMeasurement(ChapterFileMeasurement? Measurement, UpscaleVerdict? Upscale);

    /// <summary>An upscale check that ran; <see cref="Factor"/> null is a check without a verdict.</summary>
    private readonly record struct UpscaleVerdict(double? Factor);

    /// <summary>
    /// The measurement and upscale verdict <see cref="ChapterFileQualityService.Stamp(ChapterFile, string, QualityTier?, string?, int, CancellationToken, byte[]?)"/>
    /// and <see cref="ChapterFileQualityService.StampUpscaleAsync"/> would take from the placed archive, from the
    /// pages it is packaged from. No measurement when a page cannot be read here, so the placement reads the
    /// archive as before; no verdict when a sampled page cannot be read, so the measure job checks it later.
    /// </summary>
    private async Task<PageMeasurement> MeasurePagesAsync(
        DownloadQueueItem item, IReadOnlyList<ChapterFileMeasurer.PageFile> archivePages, CancellationToken ct)
    {
        ChapterFileMeasurement measurement;
        try
        {
            measurement = ChapterFileMeasurer.MeasurePageFiles(archivePages, ChapterFileMeasureService.SampleSize, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Queue item {Id}: pages could not be measured in the working dir", item.Id);
            return new PageMeasurement(null, null);
        }

        // A new or re-downloaded row has no conversion behind it, so only the width decides whether it is read.
        if (!UpscaleDetector.Judges(measurement.MedianWidth))
        {
            return new PageMeasurement(measurement, new UpscaleVerdict(null));
        }

        try
        {
            var factor = await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync(
                [.. archivePages.Select(p => p.Path)], measurement.MedianWidth, ct);
            return new PageMeasurement(measurement, new UpscaleVerdict(factor));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Queue item {Id}: pages could not be checked for upscaling", item.Id);
            return new PageMeasurement(measurement, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Queue item {Id}: could not check the pages for upscaling", item.Id);
            return new PageMeasurement(measurement, new UpscaleVerdict(null));
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete {Path}", path);
        }
    }

    /// <summary>
    /// Parks the item in <see cref="QueueStatus.RateLimited"/> and starts <paramref name="sourceName"/>'s
    /// cooldown. Only that source backs off — other trackers keep dispatching from the rest of the
    /// queue, and <see cref="DownloadQueueService.ClaimNextAsync"/> picks this item back up once its
    /// tracker's cooldown lifts.
    /// </summary>
    private async Task CooldownAsync(
        DownloadQueueItem item, Chapter chapter, Series series, string sourceName, TimeSpan? retryAfter, CancellationToken ct)
    {
        var until = queue.EnterRateLimitCooldown(sourceName, retryAfter);
        item.Status = QueueStatus.RateLimited;
        item.NextAttempt = until;
        item.SetError("error.download.rateLimited", new { source = sourceName });
        await db.SaveChangesAsync(ct);
        await BroadcastAsync(item, chapter, series, sourceName);

        logger.LogWarning(
            "Rate limited by {Source} on queue item {Id}; backing off until {Until:o}", sourceName, item.Id, until);
    }

    /// <summary>
    /// Parks a row whose chapter only a paused or cooling-down source can serve, on the first of them:
    /// Queued for a pause and RateLimited until the cooldown ends, so <see cref="DownloadQueueService.ClaimNextAsync"/>
    /// skips it until that source may be used again. The source chapter id is left empty for the
    /// claim after that to resolve again.
    /// </summary>
    private async Task<DownloadOutcome> HoldAsync(
        DownloadQueueItem item, Chapter chapter, Series series, List<SourceMapping> heldMappings, CancellationToken ct)
    {
        var mapping = (await sourceResolver.OrderAsync(db, chapter, heldMappings, held: null, ct))[0];
        var cooldownUntil = queue.CooldownUntil(mapping.SourceName);

        item.SourceMappingId = mapping.Id;
        item.SourceChapterId = null;
        item.PagesDone = 0;
        item.Status = cooldownUntil is null ? QueueStatus.Queued : QueueStatus.RateLimited;
        item.NextAttempt = cooldownUntil;
        if (cooldownUntil is null)
        {
            item.ClearError();
        }
        else
        {
            item.SetError("error.download.rateLimited", new { source = mapping.SourceName });
        }

        await db.SaveChangesAsync(ct);
        await BroadcastAsync(item, chapter, series, mapping.SourceName);
        return cooldownUntil is null ? DownloadOutcome.Settled : DownloadOutcome.RateLimited;
    }

    private static readonly TimeSpan LockedRecheckInterval = TimeSpan.FromHours(4);
    private static readonly TimeSpan LockedUnlockBuffer = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A chapter that could take part in a fold keeps its pages' hashes, so checking the fold later
    /// does not download it a second time (<see cref="ChapterPageHashService"/>). Never fails the download.
    /// </summary>
    private async Task KeepPageHashesAsync(
        int seriesId, decimal? number, int mappingId, string sourceChapterId, DateTime? uploadedAt, bool folded,
        IReadOnlyList<string> pageFiles, CancellationToken ct)
    {
        try
        {
            if ((folded || await PageHashStore.WantedForAsync(db, seriesId, number, ct)) &&
                await PageHashStore.OfAsync(pageFiles, logger, ct) is { } hashes)
            {
                await PageHashStore.StoreAsync(db, mappingId, sourceChapterId, uploadedAt, hashes, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not keep the page hashes of {Chapter}", sourceChapterId);
        }
    }

    /// <summary>
    /// Points the chapter's link at the upload its new file came from, when that is another upload of
    /// a multi-group source than the link names, so the link's group, address and page count describe
    /// the file. Page hashes of the old upload go. Saved with the file. A folded link, or an upload
    /// another chapter's link already names, is left alone.
    /// </summary>
    private async Task FollowDownloadedUploadAsync(int chapterId, int mappingId, SourceChapter downloaded)
    {
        var link = await db.ChapterSourceLinks
            .FirstOrDefaultAsync(l => l.ChapterId == chapterId && l.SourceMappingId == mappingId, CancellationToken.None);
        if (link is null || link.Parts is not null || link.SourceChapterId == downloaded.SourceChapterId ||
            await db.ChapterSourceLinks.AnyAsync(o => o.SourceMappingId == mappingId &&
                o.SourceChapterId == downloaded.SourceChapterId && o.ChapterId != chapterId, CancellationToken.None))
        {
            return;
        }

        link.SourceChapterId = downloaded.SourceChapterId;
        link.Group = downloaded.Group;
        link.Url = downloaded.Url;
        link.ReleaseDate = downloaded.ReleaseDate;
        link.PageCount = downloaded.PageCount;
        link.PageHashes = null;
        link.StripHashes = null;
    }

    /// <summary>The parts of a folded chapter this mapping lists it as, when that is how it is downloaded.</summary>
    private async Task<IReadOnlyList<ChapterFoldPart>> FoldedPartsAsync(
        int chapterId, int mappingId, string sourceChapterId, CancellationToken ct)
    {
        var stored = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.ChapterId == chapterId && l.SourceMappingId == mappingId && l.Parts != null)
            .Select(l => l.Parts)
            .FirstOrDefaultAsync(ct);
        var parts = ChapterFoldPart.Parse(stored);
        return parts.Count > 0 && parts[0].SourceChapterId == sourceChapterId ? parts : [];
    }

    /// <summary>
    /// A folded chapter's pages: every part's page list, in order, as one chapter. A part that is gone
    /// or locked fails the whole chapter, as any page of it would.
    /// </summary>
    private static async Task<ChapterPages> PagesOfPartsAsync(
        ISource source, SourceMapping mapping, Chapter chapter, IReadOnlyList<ChapterFoldPart> parts, CancellationToken ct)
    {
        var pages = new List<PageRequest>();
        var pieces = new List<ChapterPages>();
        try
        {
            foreach (var part in parts)
            {
                var piece = await source.GetPagesAsync(new SourceChapter(
                    mapping.SourceName, mapping.SourceSeriesId, part.SourceChapterId, part.NumberRaw, part.Number,
                    chapter.Volume, null, chapter.Language, chapter.ReleaseDate), ct);
                pieces.Add(piece);
                if (piece.Pages.Count == 0)
                {
                    foreach (var p in pieces)
                    {
                        p.Dispose();
                    }

                    return new ChapterPages([]);
                }

                pages.AddRange(piece.Pages);
            }

            return new ChapterPages(pages, () =>
            {
                foreach (var p in pieces)
                {
                    p.Dispose();
                }
            })
            {
                ContentId = pieces.Any(p => p.ContentId is not null) ? string.Join("+", pieces.Select(p => p.ContentId)) : null
            };
        }
        catch
        {
            foreach (var p in pieces)
            {
                p.Dispose();
            }

            throw;
        }
    }

    /// <summary>Where a locked chapter waits and until when; see <c>ProcessAsync</c>'s <c>hold</c>.</summary>
    private sealed record EarlyAccessHold(int? MappingId, string? SourceChapterId, string SourceName, DateTime NextAttempt);

    /// <summary>
    /// A few minutes after the unlock time when the source told us one, else the blind recheck interval.
    /// </summary>
    private static DateTime NextLockedAttempt(DateTimeOffset? unlockAt)
    {
        var now = DateTime.UtcNow;
        var next = unlockAt is { } at ? at.UtcDateTime.Add(LockedUnlockBuffer) : now.Add(LockedRecheckInterval);
        // An unlock time already passed (clock skew, or the source's own timer running behind) must not
        // schedule a retry in the past.
        return next < now ? now.Add(LockedRecheckInterval) : next;
    }

    /// <summary>
    /// Moves an early-access chapter to another enabled mapping that lists it unlocked, leaving the row in
    /// flight for the caller. Null when no such mapping is left; paused or cooling-down sources are not
    /// tried, since parking on them would hide the lock. Nothing here counts against the locked source.
    /// </summary>
    private async Task<SourceMapping?> LockedFailOverAsync(
        DownloadQueueItem item, Chapter chapter, SourceMapping? usedMapping, List<int> triedMappingIds,
        string workingDir, CancellationToken ct)
    {
        if ((usedMapping?.Id ?? item.SourceMappingId) is not { } lockedMappingId)
        {
            return null;
        }

        triedMappingIds.Add(lockedMappingId);
        var held = await queue.HeldSourcesAsync(ct);
        var heldMappingIds = held.Count == 0
            ? []
            : await db.SourceMappings
                .Where(m => m.SeriesId == chapter.SeriesId && held.Contains(m.SourceName))
                .Select(m => m.Id)
                .ToListAsync(ct);

        ResolvedChapterSource resolved;
        try
        {
            resolved = await sourceResolver.ResolveAsync(db, chapter, null, ct, [.. triedMappingIds, .. heldMappingIds]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "No other source has queue item {Id} unlocked", item.Id);
            return null;
        }

        if (resolved.Locked)
        {
            return null;
        }

        item.SourceMappingId = resolved.Mapping.Id;
        item.SourceChapterId = null;
        item.Status = QueueStatus.FetchingPages;
        item.PagesDone = 0;
        await db.SaveChangesAsync(ct);
        TryDeleteDirectory(workingDir);
        return resolved.Mapping;
    }

    /// <summary>
    /// Parks a still-early-access-locked chapter in <see cref="QueueStatus.Waiting"/> until it unlocks,
    /// on the first mapping that said so. It is claimed again at <see cref="DownloadQueueItem.NextAttempt"/>,
    /// spends no attempt and raises no failure notification.
    /// </summary>
    private async Task LockedAsync(
        DownloadQueueItem item, Chapter chapter, Series series, EarlyAccessHold hold, CancellationToken ct)
    {
        if (hold.MappingId is { } mappingId)
        {
            item.SourceMappingId = mappingId;
            item.SourceChapterId = hold.SourceChapterId;
        }

        item.PagesDone = 0;
        item.Status = QueueStatus.Waiting;
        item.NextAttempt = hold.NextAttempt;
        item.SetError(EarlyAccessKey, new { source = hold.SourceName });
        await db.SaveChangesAsync(ct);
        await BroadcastAsync(item, chapter, series, hold.SourceName);

        // Parked until the unlock, which can be days away. The batch would otherwise wait on an item
        // that reports nothing until the stale sweep closes it with a "went quiet" warning.
        await batches.DiscardAsync(series.Id, item.Id);
    }

    /// <param name="persist">
    /// False for a stage too short for anyone polling the queue to see (validating, a few milliseconds of
    /// header reads): every server-side check treats the in-flight statuses alike, so the row keeps the last
    /// stored one and the next save (packaging, an outcome) writes over it.
    /// </param>
    private async Task SetStatusAsync(DownloadQueueItem item, QueueStatus status, CancellationToken ct, bool persist = true)
    {
        item.Status = status;
        if (persist)
        {
            await db.SaveChangesAsync(ct);
        }
        else
        {
            db.Entry(item).Property(q => q.Status).OriginalValue = status;
        }

        if (item.Series != null)
        {
            await BroadcastAsync(item, item.Chapter, item.Series, item.SourceMapping?.SourceName ?? "?");
        }
    }

    /// <param name="key">
    /// A catalogue key, not a sentence. It goes to three places that render at different times and
    /// for different readers: the queue row, the batch summary, and the inbox. None of them can be
    /// handed English. These keys take no placeholders, because the batch summary keeps one reason
    /// for a whole series and has nowhere to put values.
    /// </param>
    /// <param name="permanent">
    /// Nothing a retry could change: the row fails without a retry scheduled or counted. The automatic
    /// retry only leaves it alone when <paramref name="key"/> is in
    /// <see cref="DownloadQueueService.PermanentErrorKeys"/> or <see cref="DownloadQueueService.ManualRetryOnlyErrorKeys"/>;
    /// any other key is picked up on the next sweep with its retry count unchanged, and so retried forever.
    /// </param>
    /// <param name="detail">What the source or the exception said, shown after the keyed reason.</param>
    private async Task FailAsync(
        DownloadQueueItem item, string key, CancellationToken ct, bool permanent = false, string? detail = null)
    {
        if (key == DownloadFailureReason.Disk) HealthWriteProbe.Shared.Expire();
        item.Status = QueueStatus.Failed;
        item.SetError(key, detail: detail);
        if (permanent)
        {
            item.NextAttempt = null;
        }
        else
        {
            item.RetryCount++;
            item.NextAttempt = queue.NextRetryAttempt(item.RetryCount);
        }

        await db.SaveChangesAsync(ct);
        if (item.Series != null)
        {
            await BroadcastAsync(item, item.Chapter, item.Series, item.SourceMapping?.SourceName ?? "?");
        }

        var chapterLabel = item.Chapter?.Number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? item.Chapter?.Title;
        if (item.HealthOperationId != null) return;

        // Failures inside a batch are counted into its summary rather than pinged one by one.
        if (await batches.FailedAsync(item.SeriesId, item.Id, key))
        {
            return;
        }

        // Outbound chat and webhooks, not somebody's inbox. There is no reader whose preference
        // could be consulted, so this renders once in the instance's own language. Upgrades never go
        // there: the chapter is already in the library, so a failed replacement is not a lost download.
        if (item.Origin != DownloadOrigin.Upgrade && item.UpgradeInfoJson is null)
        {
            var locale = await locales.DefaultAsync(ct);
            var series = item.Series?.Title ?? localizer.GetFor(locale, "inbox.unknownSeries");
            var body = localizer.GetFor(locale, "notify.download.failed.body", new
            {
                series,
                hasChapter = chapterLabel is null ? "no" : "yes",
                chapter = chapterLabel ?? string.Empty,
                reason = localizer.GetFor(locale, key),
            });

            notifications.Dispatch(NotificationEventType.DownloadFailed, new NotificationMessage(
                NotificationEventType.DownloadFailed,
                Title: localizer.GetFor(locale, "notify.download.failed.title"),
                Body: body,
                Level: NotificationLevel.Error,
                SeriesTitle: item.Series?.Title,
                SeriesId: item.SeriesId,
                ChapterNumber: chapterLabel));
        }

        if (item.IsAutomatic)
        {
            // The chapter label is optional, so it is a parameter the message omits with a
            // `select` rather than a second key. `error` is itself a key, resolved by the renderer
            // in each reader's own language rather than frozen into one here.
            inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.download.failed",
                Params: InboxMessage.Args(new
                {
                    hasChapter = chapterLabel is null ? "no" : "yes",
                    chapter = chapterLabel,
                    error = key,
                }),
                Level: NotificationLevel.Error,
                SeriesId: item.SeriesId,
                ChapterId: item.ChapterId,
                Url: $"/series/{item.SeriesId}"), item.SeriesId);
        }
    }

    private Task BroadcastAsync(DownloadQueueItem item, Chapter? chapter, Series series, string sourceName) =>
        events.QueueUpdated(QueueItemDto.FromEntity(item, chapter, series, sourceName));

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not clean working dir {Dir}", dir);
        }
    }

    private static bool SameFormat(string extension, string other) =>
        string.Equals(extension, other, StringComparison.OrdinalIgnoreCase) ||
        (extension == ".jpg" && other.Equals(".jpeg", StringComparison.OrdinalIgnoreCase));

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
