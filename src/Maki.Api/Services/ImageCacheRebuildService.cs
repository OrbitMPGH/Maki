namespace Maki.Api.Services;

public class ImageCacheRebuildService(
    MakiDbContext db, AppPaths paths, CoverService covers, SeriesMetadataRefreshService metadataRefresh,
    ImageCacheRebuildStatus status, ILogger<ImageCacheRebuildService> logger) {
    public async Task<bool> RunAsync(bool force, CancellationToken ct) {
        // The claim is taken here rather than in the endpoint: a status left saying "running" by a
        // trigger that never reached a job would need a restart to clear.
        if (!status.TryBegin(force)) return false;
        string? error = null;
        try {
            status.SetPhase("clearing");
            var cleared = ClearCacheDir(paths.ReaderCacheDir) + ClearCacheDir(paths.SourcePreviewDir)
                + ClearCacheDir(paths.SeriesPreviewDir);
            status.ReportThumbnailsCleared(cleared);
            DeleteOrphanedCoverDirs(ct);
            if (!ct.IsCancellationRequested) await RebuildCoversAsync(force, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutdown mid-pass. Everything here is idempotent, so the next manual run picks up
            // whatever this one did not reach.
            logger.LogInformation("Image cache rebuild cancelled by shutdown");
        } catch (Exception ex) {
            error = ex.Message;
            logger.LogWarning(ex, "Image cache rebuild failed");
        } finally {
            status.End(error);
            status.InvalidateUsage();
        }
        return true;
    }

    public async Task<ImageCacheUsage> UsageAsync(CancellationToken ct) {
        if (status.CachedUsage() is { } cached) return cached;
        var (coverFiles, coverBytes) = MeasureDir(paths.MediaCoverDir);
        var (thumbFiles, thumbBytes) = MeasureDir(paths.ReaderCacheDir);
        var ids = await db.Series.IgnoreQueryFilters().Select(s => s.Id).ToListAsync(ct);
        var missing = ids.Count(id => !IsUsableCover(covers.CoverPathFor(id)));
        var usage = new ImageCacheUsage(coverFiles, coverBytes, thumbFiles, thumbBytes, ids.Count, missing);
        status.CacheUsage(usage);
        return usage;
    }

    private static (int Files, long Bytes) MeasureDir(string root) {
        if (!Directory.Exists(root)) return (0, 0);
        var files = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            try {
                bytes += new FileInfo(file).Length;
                files++;
            } catch (IOException) {
                // Deleted between the enumeration and the stat, e.g. by a rebuild running now.
            }
        return (files, bytes);
    }

    private int ClearCacheDir(string root) {
        if (!Directory.Exists(root)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            try {
                File.Delete(file);
                removed++;
            } catch (Exception ex) { logger.LogDebug(ex, "Could not delete cached image {File}", file); }
        foreach (var dir in Directory.GetDirectories(root))
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not delete cache dir {Dir}", dir); }
        return removed;
    }

    private void DeleteOrphanedCoverDirs(CancellationToken ct) {
        if (!Directory.Exists(paths.MediaCoverDir)) return;
        // A folder written after this snapshot may belong to a series created since, so it is left alone.
        var snapshotAt = DateTime.UtcNow;
        var live = db.Series.IgnoreQueryFilters().Select(s => s.Id).ToHashSet();
        foreach (var dir in Directory.GetDirectories(paths.MediaCoverDir)) {
            if (ct.IsCancellationRequested) return;
            if (Directory.GetLastWriteTimeUtc(dir) >= snapshotAt) continue;
            if (int.TryParse(Path.GetFileName(dir), out var id) && live.Contains(id)) continue;
            if (int.TryParse(Path.GetFileName(dir), out var orphanId)) CoverVersionCache.Remove(covers.CoverPathFor(orphanId));
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not delete orphaned cover dir {Dir}", dir); }
        }
    }

    private async Task RebuildCoversAsync(bool force, CancellationToken ct) {
        status.SetPhase("covers");
        // IgnoreQueryFilters for the same reason as above: this is instance maintenance, and the
        // set of series it covers must not depend on whose scope the job happens to run under.
        // Project minimal columns untracked so the full Series table is never held in the EF change
        // tracker across a multi-minute rebuild loop.
        var all = await db.Series.AsNoTracking().IgnoreQueryFilters()
            .Select(s => new { s.Id, s.Title, s.MangaBakaId, s.LockedFields })
            .ToListAsync(ct);
        var targets = force ? all : all.Where(s => !IsUsableCover(covers.CoverPathFor(s.Id))).ToList();
        status.SetTotal(targets.Count);
        const int BatchSize = 50;
        var cancelled = false;
        foreach (var chunk in targets.Chunk(BatchSize)) {
            if (ct.IsCancellationRequested) break;
            var eligibleIds = new List<int>(chunk.Length);
            foreach (var target in chunk)
                if (target.MangaBakaId is null || (target.LockedFields & SeriesMetadataField.Cover) == SeriesMetadataField.Cover)
                    status.ReportCover(downloaded: false, failed: false, skipped: true);
                else eligibleIds.Add(target.Id);
            if (eligibleIds.Count == 0) continue;
            try {
                var batch = await db.Series.IgnoreQueryFilters().Include(s => s.RootFolder).Where(s => eligibleIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id, ct);
                foreach (var id in eligibleIds) {
                    if (ct.IsCancellationRequested) {
                        cancelled = true;
                        break;
                    }
                    if (!batch.TryGetValue(id, out var series) || series.MangaBakaId is null || series.IsLocked(SeriesMetadataField.Cover)) {
                        status.ReportCover(downloaded: false, failed: false, skipped: true);
                        continue;
                    }
                    try {
                        var ok = await metadataRefresh.RefreshCoverAsync(series, ct);
                        status.ReportCover(downloaded: ok, failed: !ok, skipped: false);
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                        cancelled = true;
                        break;
                    } catch (Exception ex) {
                        logger.LogWarning(ex, "Cover rebuild failed for {Title}", series.Title);
                        status.ReportCover(downloaded: false, failed: true, skipped: false);
                    }
                }
                // Persist any completed downloads in this batch even if cancellation landed mid-batch
                // (for example, after RefreshCoverAsync wrote the poster and set CoverPath).
                if (db.ChangeTracker.HasChanges())
                    try { await db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateConcurrencyException) { }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } finally { db.ChangeTracker.Clear(); }
            if (cancelled) break;
        }
    }

    internal static bool IsUsableCover(string path) {
        try {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return false;
            // Maki writes every poster as a JPEG itself. A cut-off one still has a readable header,
            // so the end marker is what tells it apart.
            var identified = ImageCodec.IdentifyFile(path);
            return identified.Format is not ImageFormat.Jpeg || EndsWithJpegMarker(path);
        } catch { return false; }
    }

    private static bool EndsWithJpegMarker(string path) {
        using var stream = File.OpenRead(path);
        var tail = Math.Min(stream.Length, 16);
        stream.Seek(-tail, SeekOrigin.End);
        var bytes = new byte[tail];
        stream.ReadExactly(bytes);
        var end = bytes.Length;
        while (end > 0 && bytes[end - 1] == 0) end--;
        return end >= 2 && bytes[end - 2] == 0xFF && bytes[end - 1] == 0xD9;
    }
}
