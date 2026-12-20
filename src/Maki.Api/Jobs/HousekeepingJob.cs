namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class HousekeepingJob(
    MakiDbContext db, AppPaths paths, UpgradeTrashService upgradeTrash, UpscaleCache upscaleCache,
    ILogger<HousekeepingJob> logger, CreditNoticeStore? creditNotices = null, HealthOperationService? healthOperations = null) : IJob {
    const int InboxCap = 200;

    static readonly string[] TmpPatterns = ["*.cbz", "*.cbz.partial", "*.cbz.*.partial", "*.cbz.converted", "*.cbz.converted.partial"];
    internal static readonly TimeSpan AsideRetention = Days(30);
    internal static IQueryable<DownloadQueueItem> SettledFailures(IQueryable<DownloadQueueItem> queue, DateTime now) =>
        queue.Where(q => q.Status == QueueStatus.Failed && (q.NextAttempt == null || q.NextAttempt <= now));
    internal static IQueryable<DownloadQueueItem> StaleFailures(IQueryable<DownloadQueueItem> queue, DateTime now, DateTime cutoff) =>
        SettledFailures(queue, now).Where(q => (q.NextAttempt ?? q.CompletedAt ?? q.QueuedAt) < cutoff);
    internal static IQueryable<DownloadQueueItem> StaleSettled(IQueryable<DownloadQueueItem> queue, DateTime cutoff) =>
        queue.Where(
        q => (q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled) && (q.CompletedAt ?? q.QueuedAt) < cutoff && q.ClientRemovalPendingAt == null);
    internal static IQueryable<DownloadQueueItem> RecentFailures(IQueryable<DownloadQueueItem> queue, DateTime now, DateTime cutoff) =>
        SettledFailures(queue, now).Where(q => (q.NextAttempt ?? q.CompletedAt ?? q.QueuedAt) >= cutoff);
    internal static bool SweepTmp(string tmpDir, IReadOnlySet<string> liveTmp, DateTime now, ILogger logger, CancellationToken ct) {
        if (!Directory.Exists(tmpDir)) return true;
        try {
            var files = TmpPatterns
                .SelectMany(pattern => Directory.GetFiles(tmpDir, pattern).Select(file => (file, cutoff: now.AddDays(-1))))
                .Concat(Directory.GetFiles(tmpDir, "*" + PageConversionUndoService.AsideExtension)
                    .Select(file => (file, cutoff: now - AsideRetention)));
            foreach (var (file, cutoff) in files) {
                if (ct.IsCancellationRequested) return false;
                try {
                    if (File.GetLastWriteTimeUtc(file) < cutoff && !liveTmp.Contains(Path.GetFileName(file).Split('.')[0]))
                        File.Delete(file);
                }

                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    logger.LogDebug(ex, "Could not delete {File}", file);
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogDebug(ex, "Could not clean {Dir}", tmpDir);
        }
        SevenZipExtractor.SweepStaleWorkspaces(tmpDir, Days(1), ct);
        return !ct.IsCancellationRequested;
    }

    internal static void SweepLeftovers(string directory, IEnumerable<string> patterns, DateTime cutoff, ILogger logger) {
        if (!Directory.Exists(directory)) return;
        foreach (var pattern in patterns)
            try {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory, pattern))
                    try {
                        var info = new FileInfo(path);
                        if (info.LastWriteTimeUtc >= cutoff || info.LinkTarget is not null) continue;
                        if (info.Attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: true);
                        else File.Delete(path);
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        logger.LogDebug(ex, "Could not delete {Path}", path);
                    }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogDebug(ex, "Could not clean {Dir}", directory);
            }
    }

    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;

        if (Directory.Exists(paths.DownloadCacheDir)) {
            var activeIds = (await db.DownloadQueue
                    .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
                    .Select(q => q.Id)
                    .ToListAsync(ct))
                .Select(id => id.ToString())
                .ToHashSet();
            foreach (var dir in Directory.GetDirectories(paths.DownloadCacheDir)) {
                if (ct.IsCancellationRequested) {

                    return;
                }

                var name = Path.GetFileName(dir);
                if (activeIds.Contains(name) || Directory.GetLastWriteTimeUtc(dir) > UtcNow.AddHours(-1)) continue;

                if (int.TryParse(name, out var id) && await db.DownloadQueue.IgnoreQueryFilters().AnyAsync(q =>
                        q.Id == id && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
                        q.Status != QueueStatus.Cancelled, ct))
                    continue;
                try { Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not delete cache dir {Dir}", dir); }
            }
        }

        var liveTmp = (await db.DownloadQueue
                .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled)
                .Select(q => q.Id)
                .ToListAsync(ct))
            .Select(id => id.ToString())
            .ToHashSet();
        foreach (var rootPath in await db.RootFolders.IgnoreQueryFilters().Select(r => r.Path).ToListAsync(ct))
            if (!SweepTmp(Path.Combine(rootPath, ".maki", "tmp"), liveTmp, UtcNow, logger, ct)) return;
        SevenZipExtractor.SweepStaleWorkspaces(Path.GetTempPath(), Days(1), ct);

        var dayAgo = UtcNow.AddDays(-1);
        SweepLeftovers(Path.Combine(Path.GetTempPath(), ChapterPageHasher.TempFolder), ["*"], dayAgo, logger);
        SweepLeftovers(paths.BackupDir, BackupService.BackupLeftovers, dayAgo, logger);
        SweepLeftovers(Path.GetDirectoryName(paths.RestorePendingDir)!, BackupService.RestoreLeftovers, dayAgo, logger);

        if (healthOperations is not null) {
            await HealthOperationService.MutationGate.WaitAsync(ct);
            try { await healthOperations.RecoverAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogDebug(ex, "Could not recover or clean health operations");
            } finally { HealthOperationService.MutationGate.Release(); }
        }

        if (Directory.Exists(paths.ReaderCacheDir)) {
            var sizeByFileId = await db.ChapterFiles.Select(f => new { f.Id, f.Size })
                .ToDictionaryAsync(f => f.Id.ToString(), f => f.Size.ToString(), ct);
            foreach (var dir in Directory.GetDirectories(paths.ReaderCacheDir)) {
                if (ct.IsCancellationRequested) {

                    return;
                }
                try {
                    if (!sizeByFileId.TryGetValue(Path.GetFileName(dir), out var currentSize)) {
                        Directory.Delete(dir, recursive: true);
                        continue;
                    }
                    PruneReaderCacheDir(dir, currentSize);
                } catch (Exception ex) { logger.LogDebug(ex, "Could not clean reader cache dir {Dir}", dir); }
            }
        }

        var creditStrips = CreditStrips.RootOf(paths);
        if (Directory.Exists(creditStrips))
            try {
                var named = (await db.ChapterCredits.IgnoreQueryFilters().Select(c => c.EdgeKey).ToListAsync(ct)).ToHashSet();
                var stripCutoff = UtcNow - CreditStrips.UnnamedLifetime;
                var writing = UtcNow - Hours(1);
                foreach (var file in Directory.EnumerateFiles(creditStrips, "*", SearchOption.AllDirectories))
                    try {
                        var written = File.GetLastWriteTimeUtc(file);
                        var key = CreditStrips.KeyOf(Path.GetFileName(file));
                        var stale = key is null ? written < writing : !named.Contains(key) && written < stripCutoff;
                        if (stale) File.Delete(file);
                    } catch (IOException ex) { logger.LogDebug(ex, "Could not delete the credit strip {File}", file); }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogDebug(ex, "Could not clean the credit strips");
            }

        if (creditNotices is not null)
            try { await creditNotices.PruneAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogDebug(ex, "Could not prune the credit notices");
            }

        if (Directory.Exists(upscaleCache.Root))
            try {
                var sizes = await db.ChapterFiles.Select(f => new { f.Id, f.Size }).ToDictionaryAsync(f => f.Id, f => f.Size, ct);
                await upscaleCache.PruneAsync(sizes, ct);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogDebug(ex, "Could not clean the upscale cache");
            }

        foreach (var previewRoot in new[] { paths.SourcePreviewDir, paths.SeriesPreviewDir }.Where(Directory.Exists)) {
            var stale = UtcNow.AddDays(-1);
            foreach (var dir in Directory.GetDirectories(previewRoot)) {
                if (ct.IsCancellationRequested) {

                    return;
                }
                try { if (Directory.GetLastWriteTimeUtc(dir) < stale) Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not clean preview dir {Dir}", dir); }
            }
        }
        if (Directory.Exists(paths.ConversionPreviewDir)) {
            var stale = UtcNow.AddDays(-1);
            foreach (var file in Directory.EnumerateFiles(paths.ConversionPreviewDir))
                try { if (File.GetLastWriteTimeUtc(file) < stale) File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    logger.LogDebug(ex, "Could not delete {File}", file);
                }
        }
        try {
            var purged = await upgradeTrash.PurgeAsync(ct);
            if (purged > 0) logger.LogInformation("Purged {Count} replaced chapter file(s) from upgrade trash", purged);
        } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Upgrade trash purge failed"); }
        RestoreBootstrap.PurgeStalePreRestoreCopies(paths, Days(7), logger);

        var now = UtcNow;
        var cutoff = now.AddDays(-30);
        await StaleSettled(db.DownloadQueue, cutoff).ExecuteDeleteAsync(ct);

        await StaleFailures(db.DownloadQueue, now, cutoff).ExecuteDeleteAsync(ct);
        await db.SourceFailures.Where(f => f.OccurredAtUtc < now - SourceReliability.Window).ExecuteDeleteAsync(ct);
        await PruneUpgradeAttemptsAsync(db, ct);
        await PruneInboxAsync(ct);

        await DiscoverWeeklyService.PruneSightingsAsync(db, now, ct);

        var importCutoff = now.AddDays(-LibraryImportUndoService.RetentionDays);
        await db.ImportBatchFolders.Where(r => r.CreatedAt < importCutoff).ExecuteDeleteAsync(ct);
        var prunedScans = await PruneHealthScansAsync(db, cutoff, ct);
        if (prunedScans > 0) logger.LogDebug("Housekeeping removed {Count} old health scans", prunedScans);
        var prunedHistory = await PruneHealthHistoryAsync(db, now - HealthHistoryRetention, ct);
        if (prunedHistory > 0) logger.LogDebug("Housekeeping removed {Count} old health history rows", prunedHistory);

        await db.Database.ExecuteSqlRawAsync("PRAGMA optimize=0x10002;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        logger.LogDebug("Housekeeping complete");
    }

    internal static Task<int> PruneUpgradeAttemptsAsync(MakiDbContext db, CancellationToken ct) =>
        db.UpgradeAttempts.IgnoreQueryFilters()
            .Where(a => a.Reason != UpgradeReasons.RevertedByUser &&
                        !db.UpgradeProfiles.Any(p => p.Id == a.ProfileId && p.Version == a.ProfileVersion))
            .ExecuteDeleteAsync(ct);
    internal static readonly TimeSpan HealthHistoryRetention = Days(90);
    internal const int HealthHistoryKeep = 300;
    internal static async Task<int> PruneHealthHistoryAsync(MakiDbContext db, DateTime cutoff, CancellationToken ct) {
        var oldestKept = await db.HealthHistory.OrderByDescending(h => h.Id).Skip(HealthHistoryKeep - 1).Select(h => (long?)h.Id)
            .FirstOrDefaultAsync(ct);
        if (oldestKept is null) return 0;
        return await db.HealthHistory.Where(h => h.Id < oldestKept && h.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }

    internal static async Task<int> PruneHealthScansAsync(MakiDbContext db, DateTime cutoff, CancellationToken ct) {
        var oldestKept = await db.HealthScans.OrderByDescending(s => s.Id).Skip(9).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
        if (oldestKept is null) return 0;
        return await db.HealthScans
            .Where(s => s.Id < oldestKept && s.Status != "pending" && s.Status != "running" && (s.FinishedAt ?? s.CreatedAt) < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    async Task PruneInboxAsync(CancellationToken ct) {
        var inboxCutoff = UtcNow.AddDays(-30);
        var aged = await db.UserNotifications.IgnoreQueryFilters().Where(n => n.ReadAt != null && n.CreatedAt < inboxCutoff)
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
        if (aged + capped > 0) logger.LogDebug("Pruned {Aged} aged and {Capped} over-cap inbox notification(s)", aged, capped);
    }

    static readonly System.Text.RegularExpressions.Regex ReaderCacheName =
        new(@"^(\d+)-(\d+)-\d+(\.full)?\.(?:jpg|webp)$", Compiled);
    internal static void PruneReaderCacheDir(string dir, string currentSize) {
        var files = new List<(string Path, bool Sized, long Stamp)>();
        foreach (var file in Directory.GetFiles(dir, "*.jpg").Concat(Directory.GetFiles(dir, "*.webp"))) {
            var match = ReaderCacheName.Match(System.IO.Path.GetFileName(file));
            files.Add(
                match.Success ? (file, match.Groups[1].Value == currentSize, long.TryParse(match.Groups[2].Value, out var stamp) ? stamp : -1) : (file, false, -1));
        }
        var newest = files.Where(f => f.Sized).Select(f => f.Stamp).DefaultIfEmpty(-1).Max();
        foreach (var (path, sized, stamp) in files)
            if (!sized || stamp != newest) File.Delete(path);
    }
}
