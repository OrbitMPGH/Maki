using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Quality;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>Daily cleanup: orphaned page caches, old finished queue rows, old health history, WAL checkpoint, SQLite pool.</summary>
[DisallowConcurrentExecution]
public class HousekeepingJob(
    MakiDbContext db, AppPaths paths, UpgradeTrashService upgradeTrash, UpscaleCache upscaleCache,
    ILogger<HousekeepingJob> logger, CreditNoticeStore? creditNotices = null, HealthOperationService? healthOperations = null) : IJob
{
    /// <summary>Most in-app notifications kept per user, read or not. Well past what anyone scrolls.</summary>
    private const int InboxCap = 200;

    // "*.cbz.*.partial" is CbzPackager's own partial name ("<id>.cbz.<guid>.partial").
    private static readonly string[] TmpPatterns = ["*.cbz", "*.cbz.partial", "*.cbz.*.partial", "*.cbz.converted", "*.cbz.converted.partial"];

    /// <summary>
    /// The converted copy a failed undo rollback left in tmp (<see cref="PageConversionUndoService.AsideExtension"/>)
    /// may be the only one, and the next undo puts it back, so it waits a month rather than a day.
    /// </summary>
    internal static readonly TimeSpan AsideRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Failed rows that are not waiting on a retry. A failure stamps neither <c>CompletedAt</c> nor
    /// resets <c>QueuedAt</c>, so a chapter that failed once and is parked behind a backoff is still
    /// live work however old the row is.
    /// </summary>
    internal static IQueryable<DownloadQueueItem> SettledFailures(IQueryable<DownloadQueueItem> queue, DateTime now) =>
        queue.Where(q => q.Status == QueueStatus.Failed && (q.NextAttempt == null || q.NextAttempt <= now));

    /// <summary>Settled failures whose last activity (the retry date, else completion, else queueing) is before <paramref name="cutoff"/>.</summary>
    internal static IQueryable<DownloadQueueItem> StaleFailures(IQueryable<DownloadQueueItem> queue, DateTime now, DateTime cutoff) =>
        SettledFailures(queue, now).Where(q => (q.NextAttempt ?? q.CompletedAt ?? q.QueuedAt) < cutoff);

    /// <summary>
    /// Completed and cancelled rows last active before <paramref name="cutoff"/>. One still waiting for its
    /// torrent to leave the client stays until <see cref="TorrentRemovalJob"/> settles it or gives up.
    /// </summary>
    internal static IQueryable<DownloadQueueItem> StaleSettled(IQueryable<DownloadQueueItem> queue, DateTime cutoff) =>
        queue.Where(q => (q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled) &&
                         (q.CompletedAt ?? q.QueuedAt) < cutoff &&
                         q.ClientRemovalPendingAt == null);

    /// <summary>Settled failures from the last 30 days, which is what the downloads health check reports.</summary>
    internal static IQueryable<DownloadQueueItem> RecentFailures(IQueryable<DownloadQueueItem> queue, DateTime now, DateTime cutoff) =>
        SettledFailures(queue, now).Where(q => (q.NextAttempt ?? q.CompletedAt ?? q.QueuedAt) >= cutoff);

    /// <summary>
    /// Deletes the tmp leftovers older than a day (aside copies after <see cref="AsideRetention"/>) that no
    /// live queue row names, nor an operation that has not finished (<see cref="MoveJournal.Names"/>). False when cancelled.
    /// </summary>
    internal static bool SweepTmp(string tmpDir, IReadOnlySet<string> liveTmp, DateTime now, ILogger logger,
        CancellationToken ct, AppPaths? paths = null)
    {
        if (!Directory.Exists(tmpDir))
        {
            return true;
        }

        try
        {
            var files = TmpPatterns
                .SelectMany(pattern => Directory.GetFiles(tmpDir, pattern).Select(file => (file, cutoff: now.AddDays(-1))))
                .Concat(Directory.GetFiles(tmpDir, "*" + PageConversionUndoService.AsideExtension)
                    .Select(file => (file, cutoff: now - AsideRetention)));
            foreach (var (file, cutoff) in files)
            {
                if (ct.IsCancellationRequested)
                {
                    return false;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff &&
                        !liveTmp.Contains(Path.GetFileName(file).Split('.')[0]) &&
                        (paths is null || !MoveJournal.Names(paths, file)))
                    {
                        File.Delete(file);
                    }
                }
                // One file still held open must not keep the rest of the folder from being swept.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not delete {File}", file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not clean {Dir}", tmpDir);
        }

        SevenZipExtractor.SweepStaleWorkspaces(tmpDir, TimeSpan.FromDays(1), ct);
        return !ct.IsCancellationRequested;
    }

    /// <summary>
    /// Deletes the files and folders in <paramref name="directory"/> matching <paramref name="patterns"/>
    /// that were last written before <paramref name="cutoff"/>: work a killed process left behind. Links
    /// are never followed.
    /// </summary>
    internal static void SweepLeftovers(string directory, IEnumerable<string> patterns, DateTime cutoff, ILogger logger)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var pattern in patterns)
        {
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory, pattern))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.LastWriteTimeUtc >= cutoff || info.LinkTarget is not null)
                        {
                            continue;
                        }

                        if (info.Attributes.HasFlag(FileAttributes.Directory))
                        {
                            Directory.Delete(path, recursive: true);
                        }
                        else
                        {
                            File.Delete(path);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogDebug(ex, "Could not delete {Path}", path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not clean {Dir}", directory);
            }
        }
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;

        // Page caches whose queue item no longer exists or is finished.
        if (Directory.Exists(paths.DownloadCacheDir))
        {
            var activeIds = (await db.DownloadQueue
                    .Where(q => q.Status != QueueStatus.Completed &&
                                q.Status != QueueStatus.Failed &&
                                q.Status != QueueStatus.Cancelled)
                    .Select(q => q.Id)
                    .ToListAsync(ct))
                .Select(id => id.ToString())
                .ToHashSet();

            foreach (var dir in Directory.GetDirectories(paths.DownloadCacheDir))
            {
                if (ct.IsCancellationRequested)
                {
                    // Shutdown mid-sweep. Every section here is independent and idempotent,
                    // so the next run picks up whatever this one did not get to.
                    return;
                }

                // Something writing here now (a download, an upgrade probe's scratch) keeps its folder.
                var name = Path.GetFileName(dir);
                if (activeIds.Contains(name) || Directory.GetLastWriteTimeUtc(dir) > DateTime.UtcNow.AddHours(-1))
                {
                    continue;
                }

                // The ids were read before the walk, and a retry may have requeued a row since.
                if (int.TryParse(name, out var id) && await db.DownloadQueue.IgnoreQueryFilters().AnyAsync(q =>
                        q.Id == id && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                        q.Status != QueueStatus.Cancelled, ct))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not delete cache dir {Dir}", dir);
                }
            }
        }

        // Packaged chapters, their converted copies, and the .partial files of both from a kill mid-write,
        // left in a library share's .maki/tmp by an item that was cleared or whose process died mid-import. Named after the queue row, so one still active is left alone.
        var liveTmp = (await db.DownloadQueue
                .Where(q => q.Status != QueueStatus.Completed &&
                            q.Status != QueueStatus.Failed &&
                            q.Status != QueueStatus.Cancelled)
                .Select(q => q.Id)
                .ToListAsync(ct))
            .Select(id => id.ToString())
            .ToHashSet();
        foreach (var rootPath in await db.RootFolders.IgnoreQueryFilters().Select(r => r.Path).ToListAsync(ct))
        {
            if (!SweepTmp(Path.Combine(rootPath, ".maki", "tmp"), liveTmp, DateTime.UtcNow, logger, ct, paths))
            {
                return;
            }
        }

        SevenZipExtractor.SweepStaleWorkspaces(Path.GetTempPath(), TimeSpan.FromDays(1), ct);

        // What a process killed mid-way leaves outside the library: page-hash downloads, backup snapshots and
        // unfinished zips, restore staging folders. Each is removed by the work that made it when it finishes.
        var dayAgo = DateTime.UtcNow.AddDays(-1);
        SweepLeftovers(paths.PageHashDir, ["*"], dayAgo, logger);
        SweepLeftovers(paths.BackupDir, BackupService.BackupLeftovers, dayAgo, logger);
        SweepLeftovers(Path.GetDirectoryName(paths.RestorePendingDir)!, BackupService.RestoreLeftovers, dayAgo, logger);

        // Health operations an interruption left half done (startup skips one whose root was offline then),
        // and the staging of finished ones. Under the gate every apply and delete holds, so an operation
        // still in "applying" or "deleting" here is one that stopped, not one running.
        if (healthOperations is not null)
        {
            await HealthOperationService.MutationGate.WaitAsync(ct);
            try
            {
                await healthOperations.RecoverAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not recover or clean health operations");
            }
            finally
            {
                HealthOperationService.MutationGate.Release();
            }
        }

        // Reader thumbnails. Regenerable on demand, so anything doubtful is safe to delete.
        // Two kinds of garbage, and only the first used to be collected:
        //   1. whole directories for ChapterFile rows that no longer exist;
        //   2. files inside a *live* directory left by an earlier version of the same archive —
        //      the name is "{ArchiveSize}-{stamp}-{page}[.full].jpg", so a re-download at a different
        //      size or write time orphans every render it had without the directory ever going away.
        if (Directory.Exists(paths.ReaderCacheDir))
        {
            var sizeByFileId = await db.ChapterFiles
                .Select(f => new { f.Id, f.Size })
                .ToDictionaryAsync(f => f.Id.ToString(), f => f.Size.ToString(), ct);

            foreach (var dir in Directory.GetDirectories(paths.ReaderCacheDir))
            {
                if (ct.IsCancellationRequested)
                {
                    // Shutdown mid-sweep. Every section here is independent and idempotent,
                    // so the next run picks up whatever this one did not get to.
                    return;
                }

                try
                {
                    if (!sizeByFileId.TryGetValue(Path.GetFileName(dir), out var currentSize))
                    {
                        Directory.Delete(dir, recursive: true);
                        continue;
                    }

                    PruneReaderCacheDir(dir, currentSize);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not clean reader cache dir {Dir}", dir);
                }
            }

            ReaderPageCache.Trim(paths.ReaderCacheDir);
        }

        VolumeCoverService.Sweep(paths);

        // Credit edge strips: a file whose edge key no stored answer names, a week after it was written,
        // and any strip of an older strip version.
        var creditStrips = CreditStrips.RootOf(paths);
        if (Directory.Exists(creditStrips))
        {
            try
            {
                var named = (await db.ChapterCredits.IgnoreQueryFilters().Select(c => c.EdgeKey).ToListAsync(ct)).ToHashSet();
                var stripCutoff = DateTime.UtcNow - CreditStrips.UnnamedLifetime;
                var writing = DateTime.UtcNow - TimeSpan.FromHours(1);
                foreach (var file in Directory.EnumerateFiles(creditStrips, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var written = File.GetLastWriteTimeUtc(file);
                        var key = CreditStrips.KeyOf(Path.GetFileName(file));
                        var stale = key is null
                            ? written < writing
                            : !named.Contains(key) && written < stripCutoff;
                        if (stale)
                        {
                            File.Delete(file);
                        }
                    }
                    catch (IOException ex)
                    {
                        logger.LogDebug(ex, "Could not delete the credit strip {File}", file);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not clean the credit strips");
            }
        }

        // Credit notices no chapter links to any more.
        if (creditNotices is not null)
        {
            try
            {
                await creditNotices.PruneAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not prune the credit notices");
            }
        }

        // Server upscales, under their own root. Same two kinds of garbage as the reader cache above,
        // then the size cap.
        if (Directory.Exists(upscaleCache.Root))
        {
            try
            {
                var sizes = await db.ChapterFiles.Select(f => new { f.Id, f.Size }).ToDictionaryAsync(f => f.Id, f => f.Size, ct);
                await upscaleCache.PruneAsync(sizes, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not clean the upscale cache");
            }
        }

        // Source-comparison samples and Discover previews. Each job clears its own folder when it
        // is superseded, so anything still here belongs to one somebody looked at and closed.
        foreach (var previewRoot in new[] { paths.SourcePreviewDir, paths.SeriesPreviewDir }.Where(Directory.Exists))
        {
            var stale = DateTime.UtcNow.AddDays(-1);
            foreach (var dir in Directory.GetDirectories(previewRoot))
            {
                if (ct.IsCancellationRequested)
                {
                    // Shutdown mid-sweep. Every section here is independent and idempotent,
                    // so the next run picks up whatever this one did not get to.
                    return;
                }

                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < stale)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not clean preview dir {Dir}", dir);
                }
            }
        }

        if (Directory.Exists(paths.ConversionPreviewDir))
        {
            var stale = DateTime.UtcNow.AddDays(-1);
            foreach (var file in Directory.EnumerateFiles(paths.ConversionPreviewDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < stale)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not delete {File}", file);
                }
            }
        }

        try
        {
            var purged = await upgradeTrash.PurgeAsync(ct);
            if (purged > 0)
            {
                logger.LogInformation("Purged {Count} replaced chapter file(s) from upgrade trash", purged);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Upgrade trash purge failed");
        }

        RestoreBootstrap.PurgeStalePreRestoreCopies(paths, TimeSpan.FromDays(7), logger);

        // Settled queue rows whose last activity is older than 30 days.
        var now = DateTime.UtcNow;
        var cutoff = now.AddDays(-30);
        await StaleSettled(db.DownloadQueue, cutoff).ExecuteDeleteAsync(ct);

        // Failed rows go too, or the downloads health check would stay yellow over a failure from months ago.
        await StaleFailures(db.DownloadQueue, now, cutoff).ExecuteDeleteAsync(ct);

        await db.SourceFailures.Where(f => f.OccurredAtUtc < now - SourceReliability.Window).ExecuteDeleteAsync(ct);

        await PruneUpgradeAttemptsAsync(db, ct);

        await PruneInboxAsync(ct);

        // Discovery sightings only rule a card out of Discover Weekly for their retention window.
        await Maki.Api.Services.DiscoverWeeklyService.PruneSightingsAsync(db, now, ct);

        // Library import records past the window they can be undone in.
        var importCutoff = now.AddDays(-LibraryImportUndoService.RetentionDays);
        await db.ImportBatchFolders.Where(r => r.CreatedAt < importCutoff).ExecuteDeleteAsync(ct);
        var prunedScans = await PruneHealthScansAsync(db, cutoff, ct);
        if (prunedScans > 0)
        {
            logger.LogDebug("Housekeeping removed {Count} old health scans", prunedScans);
        }

        var prunedHistory = await PruneHealthHistoryAsync(db, now - HealthHistoryRetention, ct);
        if (prunedHistory > 0)
        {
            logger.LogDebug("Housekeeping removed {Count} old health history rows", prunedHistory);
        }

        // 0x10002: consider every table, not only the ones this pooled connection happened to query.
        await db.Database.ExecuteSqlRawAsync("PRAGMA optimize=0x10002;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);

        // Microsoft.Data.Sqlite pools native handles per connection string with no upper bound, and
        // each one keeps SQLite's own page cache (~2 MB by default) alive behind it. The pool
        // therefore grows to the highest concurrency the process ever saw - a scan overlapping a
        // download burst overlapping a request - and never gives any of it back. Clearing it daily
        // makes that a sawtooth instead of a ratchet. Connections currently in use are untouched;
        // they return to an empty pool. Nothing else in the app is affected: every other SQLite
        // consumer here opens with Pooling=False so the nightly artifact swaps can replace a file.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        logger.LogDebug("Housekeeping complete");
    }

    /// <summary>
    /// Upgrade scan memos of a profile version that is no longer current, or of a profile that is gone. A
    /// scan reads only the current version's memos, and every profile save moves the version, so each
    /// edit used to leave a whole generation behind. A <c>reverted_by_user</c> memo counts under any
    /// version and stays.
    /// </summary>
    internal static Task<int> PruneUpgradeAttemptsAsync(MakiDbContext db, CancellationToken ct) =>
        db.UpgradeAttempts.IgnoreQueryFilters()
            .Where(a => a.Reason != UpgradeReasons.RevertedByUser &&
                        !db.UpgradeProfiles.Any(p => p.Id == a.ProfileId && p.Version == a.ProfileVersion))
            .ExecuteDeleteAsync(ct);

    /// <summary>How long the health page's History tab keeps a line of the audit trail.</summary>
    internal static readonly TimeSpan HealthHistoryRetention = TimeSpan.FromDays(90);

    /// <summary>The newest rows kept whatever their age (ten pages of the History tab), so a quiet instance still shows its last events.</summary>
    internal const int HealthHistoryKeep = 300;

    /// <summary>Health history rows written before <paramref name="cutoff"/>, except the newest <see cref="HealthHistoryKeep"/>.</summary>
    internal static async Task<int> PruneHealthHistoryAsync(MakiDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var oldestKept = await db.HealthHistory
            .OrderByDescending(h => h.Id)
            .Skip(HealthHistoryKeep - 1)
            .Select(h => (long?)h.Id)
            .FirstOrDefaultAsync(ct);
        if (oldestKept is null)
        {
            return 0;
        }

        return await db.HealthHistory
            .Where(h => h.Id < oldestKept && h.CreatedAt < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>Health scans that finished before <paramref name="cutoff"/>, except the ten newest, which is what the health page lists.</summary>
    internal static async Task<int> PruneHealthScansAsync(MakiDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var oldestKept = await db.HealthScans
            .OrderByDescending(s => s.Id)
            .Skip(9)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync(ct);
        if (oldestKept is null)
        {
            return 0;
        }

        return await db.HealthScans
            .Where(s => s.Id < oldestKept && s.Status != "pending" && s.Status != "running" && (s.FinishedAt ?? s.CreatedAt) < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Two rules for the in-app notification inbox, because either alone leaks:
    /// <list type="bullet">
    /// <item>read rows older than 30 days go, since a notification the user acknowledged a month ago
    /// is history nobody asked to keep;</item>
    /// <item>everything past the newest <see cref="InboxCap"/> per user goes too, <b>unread
    /// included</b>. Somebody who never opens the bell would otherwise accumulate a row per automatic
    /// download forever, and an age rule alone never touches them.</item>
    /// </list>
    /// <para>
    /// Runs unrestricted (this job has no user), so the cap is applied per user by a window function
    /// rather than by walking accounts — one statement instead of a query per account.
    /// </para>
    /// </summary>
    private async Task PruneInboxAsync(CancellationToken ct)
    {
        var inboxCutoff = DateTime.UtcNow.AddDays(-30);
        var aged = await db.UserNotifications
            .IgnoreQueryFilters()
            .Where(n => n.ReadAt != null && n.CreatedAt < inboxCutoff)
            .ExecuteDeleteAsync(ct);

        var capped = await db.Database.ExecuteSqlRawAsync(
            """
            DELETE FROM UserNotifications
            WHERE Id IN (
                SELECT Id FROM (
                    SELECT Id, ROW_NUMBER() OVER (
                        PARTITION BY UserId ORDER BY CreatedAt DESC, Id DESC) AS rn
                    FROM UserNotifications
                )
                WHERE rn > {0}
            );
            """,
            [InboxCap], ct);

        if (aged + capped > 0)
        {
            logger.LogDebug("Pruned {Aged} aged and {Capped} over-cap inbox notification(s)", aged, capped);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ReaderCacheName =
        new(@"^(\d+)-(\d+)(?:" + ReaderPageOrder.Mark + @")?-\d+(\.full)?\.(?:jpg|webp)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Keeps the renders of the file's current version: its size and the newest write-time stamp
    /// present. Anything else, including names from before the stamp existed, is regenerable.
    /// </summary>
    internal static void PruneReaderCacheDir(string dir, string currentSize)
    {
        var files = new List<(string Path, bool Sized, long Stamp)>();
        foreach (var file in Directory.GetFiles(dir, "*.jpg").Concat(Directory.GetFiles(dir, "*.webp")))
        {
            var match = ReaderCacheName.Match(System.IO.Path.GetFileName(file));
            files.Add(match.Success
                ? (file, match.Groups[1].Value == currentSize, long.TryParse(match.Groups[2].Value, out var stamp) ? stamp : -1)
                : (file, false, -1));
        }

        var newest = files.Where(f => f.Sized).Select(f => f.Stamp).DefaultIfEmpty(-1).Max();
        foreach (var (path, sized, stamp) in files)
        {
            if (!sized || stamp != newest)
            {
                File.Delete(path);
            }
        }
    }
}
