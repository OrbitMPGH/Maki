using System.Text.Json;
using System.Security.Cryptography;
using Maki.Api.Configuration;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class HealthScanService(MakiDbContext db, AppPaths? appPaths = null)
{
    private readonly HealthReadGuard? _guard = appPaths is null ? null : new(Path.Combine(appPaths.CacheDir, "health-reading.json"));

    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<int, CancellationTokenSource> Running = new();
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan BusyCacheFor = TimeSpan.FromSeconds(5);
    private const int ProgressFlushEvery = 100;
    /// <summary>
    /// The stored analysis, with every list guaranteed present. Rows written by an older analyzer
    /// deserialize with nulls where its shape differed, and they stay readable until the next scan
    /// rewrites them.
    /// </summary>
    /// <remarks>
    /// Rebuilt field by field, so every field added to <see cref="ArchiveAnalysis"/> has to be
    /// added here too or it silently reads back as its default. That has already happened once.
    /// </remarks>
    public static ArchiveAnalysis Analysis(HealthFile file)
    {
        var stored = JsonSerializer.Deserialize<ArchiveAnalysis>(file.AnalysisJson, Json);
        return new ArchiveAnalysis(stored?.Status ?? "pending", stored?.Hash,
            stored?.Pages ?? [], stored?.Problems ?? [], stored?.Verified ?? false);
    }

    /// <summary>
    /// Full paths of every tracked file, per root, for "does another root claim this file?" (nested
    /// roots). Stored paths are keyed by <see cref="LibraryPaths.ComparisonKey"/>: a row written under
    /// Docker holds "/" where a Windows scan builds "\", and the two are one file.
    /// </summary>
    private async Task<Dictionary<int, HashSet<string>>> TrackedFullPathsAsync(
        Dictionary<int, string> rootPathById, IEqualityComparer<string> comparer, CancellationToken ct)
    {
        var trackedLocations = await db.ChapterFiles.Join(db.Series, f => f.SeriesId, s => s.Id, (f, s) => new { s.RootFolderId, f.RelativePath }).ToListAsync(ct);
        return trackedLocations
            .Where(t => rootPathById.ContainsKey(t.RootFolderId))
            .GroupBy(t => t.RootFolderId)
            .ToDictionary(g => g.Key, g => g
                .Select(t => Path.GetFullPath(Path.Combine(rootPathById[g.Key], LibraryPaths.ComparisonKey(t.RelativePath))))
                .ToHashSet(comparer));
    }

    public async Task RunAsync(HealthScan scan, CancellationToken ct, int workers = 0)
    {
        scan.Status = "running";
        scan.Completed = 0;
        scan.Error = null;
        await db.SaveChangesAsync(ct);
        var selected = (JsonSerializer.Deserialize<int[]>(scan.FileIdsJson) ?? []).ToHashSet();
        var roots = await db.RootFolders.OrderBy(r => r.Id).ToListAsync(ct);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var rootPathById = roots.ToDictionary(r => r.Id, r => r.Path);
        // Built on first use: only a path no record of this root names asks it, and a series scan
        // rarely has one, so it does not read every tracked path in the library for nothing.
        Dictionary<int, HashSet<string>>? trackedFullPaths = null;
        // A series lives in one root, so a series scan visits only that one. An unrelated root that
        // is offline says nothing about this series and must not mark its scan partial.
        var seriesRootId = scan.SeriesId == null
            ? null
            : await db.Series.Where(s => s.Id == scan.SeriesId).Select(s => (int?)s.RootFolderId).FirstOrDefaultAsync(ct);
        var files = new List<HealthFile>();
        var retired = new List<int>();
        // Rows of a deleted root are never enumerated below, and left live their hashes read as duplicates.
        if (scan.RootFolderId == null && scan.SeriesId == null && selected.Count == 0)
            retired.AddRange(await HealthInventory.RetireAsync(db, db.HealthFiles.Where(f => !db.RootFolders.Any(r => r.Id == f.RootFolderId)), ct));
        foreach (var root in roots)
        {
            if (scan.RootFolderId != null && root.Id != scan.RootFolderId) continue;
            if (seriesRootId != null && root.Id != seriesRootId) continue;
            try
            {
                var tracked = await db.ChapterFiles.AsNoTracking()
                    .Where(f => db.Series.Any(s => s.Id == f.SeriesId && s.RootFolderId == root.Id))
                    .Where(f => scan.SeriesId == null || f.SeriesId == scan.SeriesId)
                    .Select(f => new TrackedFile(f.Id, f.SeriesId, f.RelativePath))
                    .ToListAsync(ct);
                // The empty mount point of a share that dropped off would read as every file missing.
                if (!await RootAvailability.IsOnlineAsync(root.Path, tracked.Count > 0, ct))
                    throw new IOException("Root folder unavailable");
                HealthPaths.Resolve(root.Path, ".maki-health-check");
                // A series scan only ever reports that series' tracked files, so it needs only the
                // inventory rows for them; a row still unlinked from the last full sweep is matched
                // by path, in either separator, or a second row would be created for the same file.
                var trackedSpellings = scan.SeriesId == null
                    ? []
                    : tracked.SelectMany(f => new[] { f.RelativePath, f.RelativePath.Replace('\\', '/'), f.RelativePath.Replace('/', '\\') })
                        .Distinct().ToList();
                // Everything but AnalysisJson, then attached: this phase only moves paths and links,
                // and a row's analysis is tens of KB of page fingerprints, about 100 MB over 50k
                // files. Attached rows write back only the columns changed here.
                var knownFiles = await db.HealthFiles.AsNoTracking()
                    .Where(f => f.RootFolderId == root.Id)
                    .Where(f => scan.SeriesId == null || f.SeriesId == scan.SeriesId || trackedSpellings.Contains(f.RelativePath))
                    .Select(f => new HealthFile
                    {
                        Id = f.Id, RootFolderId = f.RootFolderId, SeriesId = f.SeriesId, ChapterFileId = f.ChapterFileId,
                        RelativePath = f.RelativePath, Version = f.Version, Size = f.Size, ModifiedAt = f.ModifiedAt,
                        ContentHash = f.ContentHash, AnalyzerVersion = f.AnalyzerVersion, VerifiedVersion = f.VerifiedVersion,
                        Status = f.Status, AnalyzedAt = f.AnalyzedAt, Removed = f.Removed,
                    })
                    .ToListAsync(ct);
                // Read once: every read of Local runs DetectChanges over everything tracked, which per
                // row made this loop quadratic (gigabytes of snapshots on a few thousand files).
                var local = db.HealthFiles.Local;
                for (var i = 0; i < knownFiles.Count; i++)
                {
                    if (local.FindEntry(knownFiles[i].Id) is { } entry) knownFiles[i] = entry.Entity;
                    else db.HealthFiles.Attach(knownFiles[i]);
                }
                var trackedByKey = new Dictionary<string, TrackedFile>(seen.Comparer);
                foreach (var f in tracked.OrderBy(f => f.Id)) trackedByKey.TryAdd(LibraryPaths.ComparisonKey(f.RelativePath), f);
                var knownByKey = knownFiles
                    .GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), seen.Comparer)
                    .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Removed).ThenBy(f => f.Id).ToList(), seen.Comparer);
                var paths = new HashSet<string>(trackedByKey.Keys, seen.Comparer);
                foreach (var known in knownFiles.Where(f => !f.Removed)) paths.Add(LibraryPaths.ComparisonKey(known.RelativePath));
                // Series and selected-file scans do not enumerate unrelated unlinked archives.
                var enumerated = new HashSet<string>(StringComparer.Ordinal);
                var unlisted = new List<string>();
                if (scan.SeriesId == null && selected.Count == 0)
                    foreach (var path in HealthPaths.ArchivesOutside(appPaths?.ConfigDir, root.Path,
                                 (folder, ex) =>
                                 {
                                     scan.Error = HealthScanProblems.WithFolder(scan.Error, root, folder, ex);
                                     unlisted.Add(folder + Path.DirectorySeparatorChar);
                                 }))
                    {
                        ct.ThrowIfCancellationRequested();
                        var key = LibraryPaths.ComparisonKey(Path.GetRelativePath(root.Path, path));
                        paths.Add(key);
                        enumerated.Add(key);
                    }
                var aliases = CaseAliases(root.Path, paths, trackedByKey, enumerated);
                var configInside = HealthPaths.ConfigInside(appPaths?.ConfigDir, root.Path);
                foreach (var key in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = key.Replace('/', Path.DirectorySeparatorChar);
                    var trackedFile = trackedByKey.GetValueOrDefault(key);
                    string absolute;
                    try
                    {
                        absolute = HealthPaths.Resolve(root.Path, key);
                    }
                    catch (InvalidOperationException ex)
                    {
                        scan.Error = HealthScanProblems.WithFolder(scan.Error, root,
                            LibraryPaths.FindLink(root.Path, Path.Combine(root.Path, relative)) ?? root.Path, ex);
                        StampUnchecked(key, relative, trackedFile);
                        continue;
                    }

                    // Its folder could not be listed, so nothing says whether the file is there.
                    if (unlisted.Any(folder => absolute.StartsWith(folder, LibraryPaths.PathComparison)))
                    {
                        StampUnchecked(key, relative, trackedFile);
                        continue;
                    }

                    // Another spelling of a file a record already names. As its own row it read as an
                    // unlinked duplicate of itself, and deleting that "spare" deleted the only copy. Nor does a row
                    // an earlier version made for a file that is no longer looked at stay.
                    if (aliases.Contains(key) || trackedFile == null &&
                        (!ComicFile.IsComic(absolute) || configInside is not null && RootFolderPathService.Under(absolute, configInside)))
                    {
                        foreach (var row in knownByKey.GetValueOrDefault(key) ?? [])
                            if (!row.Removed) { row.Removed = true; retired.Add(row.Id); }
                        continue;
                    }
                    if (trackedFile == null)
                    {
                        trackedFullPaths ??= await TrackedFullPathsAsync(rootPathById, seen.Comparer, ct);
                        if (trackedFullPaths.Any(t => t.Key != root.Id && t.Value.Contains(absolute))) continue;
                    }
                    if (!seen.Add(absolute)) continue;
                    var sameFile = knownByKey.GetValueOrDefault(key);
                    var file = sameFile?[0];
                    // Gone from disk with no record pointing at it: Maki deleted or renamed it itself
                    // (relink, chapter delete, rename) or the owner did. There is nothing left to report
                    // on. A series scan retires its own such rows too, or the file verified at its new
                    // path read as a duplicate of its old row.
                    if (trackedFile == null && file != null && !File.Exists(absolute)
                        && (scan.SeriesId == null || file.SeriesId == scan.SeriesId)
                        && (selected.Count == 0 || selected.Contains(file.Id)))
                    {
                        file.Removed = true;
                        retired.Add(file.Id);
                        continue;
                    }
                    if (scan.SeriesId != null && trackedFile?.SeriesId != scan.SeriesId) continue;
                    // A row stored with the other host's separator is one this host cannot open.
                    if (sameFile is [var only] && !OperatingSystem.IsWindows() && only.RelativePath.Contains('\\'))
                        only.RelativePath = relative;
                    if (selected.Count > 0 && (file == null || !selected.Contains(file.Id))) continue;
                    if (file == null)
                    {
                        file = new HealthFile { RootFolderId = root.Id, RelativePath = relative };
                        db.HealthFiles.Add(file);
                    }
                    var linkageChanged = file.ChapterFileId != trackedFile?.Id;
                    file.ChapterFileId = trackedFile?.Id;
                    file.SeriesId = trackedFile?.SeriesId;
                    if (linkageChanged) file.Status = "pending";
                    file.Removed = false;
                    files.Add(file);
                }

                // Never looked at, but stamped: the worker queues a scan for every tracked file without
                // a stamp, so an unstamped file behind a link was scanned again on every pass.
                void StampUnchecked(string key, string relative, TrackedFile? trackedFile)
                {
                    if (trackedFile == null || selected.Count > 0) return;
                    if (scan.SeriesId != null && trackedFile.SeriesId != scan.SeriesId) return;
                    var row = knownByKey.GetValueOrDefault(key)?[0];
                    if (row == null)
                    {
                        row = new HealthFile { RootFolderId = root.Id, RelativePath = relative };
                        db.HealthFiles.Add(row);
                    }
                    row.ChapterFileId = trackedFile.Id;
                    row.SeriesId = trackedFile.SeriesId;
                    row.Removed = false;
                    row.AnalyzedAt = DateTime.UtcNow;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                scan.Error = HealthScanProblems.WithRoot(scan.Error, root, ex);
            }
        }
        // Explicit selections include unlinked inventory records even when disk enumeration is skipped.
        var added = files.ToHashSet();
        foreach (var file in await db.HealthFiles.Where(f => EF.Parameter(selected.ToList()).Contains(f.Id) && !f.Removed).ToListAsync(ct))
            if (!file.Removed && added.Add(file)) files.Add(file);
        scan.Total = files.Count;
        await db.SaveChangesAsync(ct);
        if (retired.Count > 0)
            await db.HealthFindings.Where(f => EF.Parameter(retired).Contains(f.FileId) && f.State != "resolved")
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.State, "resolved"), ct);
        // Clears duplicates left open by deletes from before deletion resolved them itself.
        await HealthDuplicates.ResolveLonelyAsync(db, null, ct);

        // From here the scan works by id and lets every entity go after each file. Keeping them
        // tracked is what a scan naturally does and it does not survive a real library: each
        // analysis is tens of KB of page fingerprints, held twice over by EF's original-value
        // snapshot, and DetectChanges re-walks the whole set on every save. Measured over 4000
        // files it ran 2.5x slower and its memory climbed for the entire run instead of holding
        // flat.
        var pending = files
            .OrderBy(f => f.SeriesId ?? int.MaxValue)
            .ThenBy(f => f.Id)
            .Select(f => new FileStamp(f.Id, f.RootFolderId, f.SeriesId, f.RelativePath, f.Status, f.Size,
                f.ModifiedAt, f.AnalyzerVersion, f.VerifiedVersion))
            .ToList();
        var rootPaths = roots.ToDictionary(r => r.Id, r => r.Path);
        var force = scan.Force;
        var verify = scan.Verify;
        var scanId = scan.Id;
        db.ChangeTracker.Clear();

        HealthScan? current = null;
        var skippedForQueue = 0;
        // Which series have a download in flight and which files have an open operation is the same
        // answer for every file of a series, so ask when the series changes or after a few seconds
        // instead of once per file. A download or operation that starts after the read and before the
        // series' last file is checked is missed by that file: it is analysed, and the next scan of
        // the file is the repair.
        var busySeries = new HashSet<int?>();
        var busyFiles = new HashSet<int>();
        var busyReadAt = DateTime.MinValue;
        int? busySeriesOf = null;
        var unwritten = 0;
        // Files found unchanged are only re-stamped, so they are stamped together at the next write
        // instead of each costing a commit. The stamp is the time the first of them was looked at,
        // never later than any of their own looks.
        var unchanged = new List<int>();
        DateTime? unchangedSince = null;
        try
        {
            for (var position = 0; position < pending.Count; position++)
            {
                var file = pending[position];
                var id = file.Id;
                var errored = false;
                var analyzed = false;
                try
                {
                    if (DateTime.UtcNow - busyReadAt > BusyCacheFor || file.SeriesId != busySeriesOf)
                    {
                        busySeries = (await db.DownloadQueue
                            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting)
                            .Select(q => q.SeriesId)
                            .Distinct()
                            .ToListAsync(ct)).Select(seriesId => (int?)seriesId).ToHashSet();
                        busyFiles = (await db.HealthOperations
                            .Where(o => o.Status != "completed" && o.Status != "cancelled" && o.Status != "failed")
                            .Select(o => o.FileId)
                            .Distinct()
                            .ToListAsync(ct)).ToHashSet();
                        busyReadAt = DateTime.UtcNow;
                        busySeriesOf = file.SeriesId;
                    }

                    // The sets only say who might be busy; a hit is confirmed against the row before
                    // a file is skipped, so an operation or download that ended inside the window does
                    // not cost the file its analysis.
                    var busy = busySeries.Contains(file.SeriesId) && await db.DownloadQueue.AnyAsync(q => q.SeriesId == file.SeriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting, ct)
                        || busyFiles.Contains(file.Id) && await db.HealthOperations.AnyAsync(o => o.FileId == file.Id && o.Status != "completed" && o.Status != "cancelled" && o.Status != "failed", ct);
                    if (busy)
                        skippedForQueue++;
                    else if (!force && IsCurrent(file, HealthPaths.Resolve(rootPaths[file.RootFolderId], file.RelativePath), verify))
                    {
                        unchangedSince ??= DateTime.UtcNow;
                        unchanged.Add(file.Id);
                    }
                    else if (await db.HealthFiles.FindAsync([id], ct) is { } row)
                    {
                        await AnalyzeAsync(row, rootPaths[row.RootFolderId], force, ct, workers, verify);
                        analyzed = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errored = true;
                }

                // A file that was only looked at and skipped changed nothing, so its count rides along
                // with the next write instead of taking a commit of its own.
                unwritten++;
                var touched = errored || analyzed || db.ChangeTracker.Entries().Any(e => e.Entity is not HealthScan && e.State != EntityState.Unchanged);
                if (touched || unwritten >= ProgressFlushEvery || position == pending.Count - 1)
                {
                    current = await db.HealthScans.FindAsync([scanId], ct);
                    if (current == null || current.Status == "cancelled") return;
                    if (errored) current.Error = HealthScanProblems.WithFile(current.Error, file.RootFolderId);

                    current.Completed += unwritten;
                    await FlushAsync(unchanged, unchangedSince, ct);
                    unchangedSince = null;
                    unwritten = 0;
                    db.ChangeTracker.Clear();
                }
            }

        }
        finally
        {
            // A cancel or an uncaught error leaves up to ProgressFlushEvery looked-at files uncounted.
            if (unwritten > 0)
            {
                db.ChangeTracker.Clear();
                var row = await db.HealthScans.FindAsync([scanId], CancellationToken.None);
                if (row != null) row.Completed += unwritten;
                await FlushAsync(unchanged, unchangedSince, CancellationToken.None);
            }
        }

        current = await db.HealthScans.FindAsync([scanId], ct);
        if (current == null) return;
        current.Status = current.Error == null ? "completed" : "partial";
        current.FinishedAt = DateTime.UtcNow;
        var analysedNothing = current.Error == null && pending.Count > 0 && skippedForQueue == pending.Count;
        if (!analysedNothing)
        {
            db.HealthHistory.Add(new()
            {
                Kind = "scan",
                MessageKey = "health.history.scan",
                ParamsJson = JsonSerializer.Serialize(new
                {
                    scan = scanId,
                    completed = current.Completed,
                    total = current.Total,
                    status = current.Status,
                }),
            });
        }
        await db.SaveChangesAsync(ct);
        // The caller was handed a HealthScan and reads it after this returns; it detached with the
        // first Clear, so hand back what was actually written.
        scan.Status = current.Status;
        scan.Completed = current.Completed;
        scan.Error = current.Error;
        scan.FinishedAt = current.FinishedAt;
    }

    /// <summary>
    /// Stamps the files a scan found unchanged and writes the scan row's progress, in one commit.
    /// </summary>
    private async Task FlushAsync(List<int> unchanged, DateTime? since, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (unchanged.Count > 0)
        {
            var stamp = since ?? DateTime.UtcNow;
            await db.HealthFiles.Where(f => unchanged.Contains(f.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.AnalyzedAt, stamp), ct);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        // Only once committed: a flush that fails is retried with the same files by the caller's finally.
        unchanged.Clear();
    }

    private sealed record FileStamp(int Id, int RootFolderId, int? SeriesId, string RelativePath, string Status,
        long Size, DateTime ModifiedAt, int AnalyzerVersion, int VerifiedVersion);

    private static bool IsCurrent(FileStamp file, string path, bool verify)
    {
        var info = new FileInfo(path);
        return IsCurrent(file.AnalyzerVersion, file.VerifiedVersion, file.Status, file.Size, file.ModifiedAt,
            info.Exists ? info.Length : -1, info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue, verify);
    }

    /// <summary>Whether the stored analysis still describes the file on disk, so there is nothing to redo.</summary>
    private static bool IsCurrent(int analyzerVersion, int verifiedVersion, string status, long storedSize,
        DateTime storedModified, long size, DateTime modified, bool verify)
    {
        // A file that has been verified stays verified. Without this an index-level rerun would
        // quietly downgrade it, replacing what was read from the bytes with what the directory
        // claims - and silently dropping the content hash that repair and deletion check against.
        verify |= verifiedVersion == ArchiveHealthAnalyzer.VerifyVersion;
        // Verify is otherwise only run when it was asked for, so bumping the verify analyzer costs
        // an indexed library nothing, and bumping the index analyzer never reads a file that was
        // not going to be read anyway.
        var stale = analyzerVersion != ArchiveHealthAnalyzer.IndexVersion ||
                    (verify && verifiedVersion != ArchiveHealthAnalyzer.VerifyVersion);
        return !stale && status == "complete" && storedSize == size && storedModified == modified;
    }

    /// <param name="verify">Read the archive's contents. Indexing is the default because it reads
    /// only the zip's directory, which is seconds for a whole library against a full read of it.</param>
    public async Task AnalyzeAsync(HealthFile file, string root, bool force, CancellationToken ct, int workers = 0, bool verify = false)
    {
        var path = HealthPaths.Resolve(root, file.RelativePath);
        var before = new FileInfo(path);
        var size = before.Exists ? before.Length : -1;
        var modified = before.Exists ? before.LastWriteTimeUtc : DateTime.MinValue;
        verify |= file.VerifiedVersion == ArchiveHealthAnalyzer.VerifyVersion;
        if (!force && IsCurrent(file.AnalyzerVersion, file.VerifiedVersion, file.Status, file.Size, file.ModifiedAt, size, modified, verify))
        {
            // Nothing to redo, but the worker re-queues a series whose files were added after they were
            // last analysed, so say they have been looked at.
            file.AnalyzedAt = DateTime.UtcNow;
            return;
        }
        ArchiveAnalysis? analysis = null;
        string? hash = null;
        // Only a verify has a content hash to look the cache up by, and only a verify is expensive
        // enough to be worth caching. Indexing is cheaper than the lookup would be.
        if (verify && before.Exists)
        {
            try
            {
                await using var stream = File.OpenRead(path);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                var cached = await db.HealthAnalyses.FindAsync([$"{hash}:{ArchiveHealthAnalyzer.VerifyVersion}"], ct);
                if (cached != null)
                {
                    analysis = JsonSerializer.Deserialize<ArchiveAnalysis>(cached.AnalysisJson, Json);
                    // The hash read the whole file and the analyzer, which drops it after its own
                    // read, will not run. A miss keeps the pages: the analyzer reads them next.
                    PageCache.DropAfterScan(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Recorded as a finding with a timestamp rather than thrown: an unthrown failure
                // is analysed once, where a thrown one leaves AnalyzedAt behind and is retried forever.
                var denied = ex is UnauthorizedAccessException;
                analysis = new ArchiveAnalysis("partial", null, [],
                    [new("unreadable", "warning", denied ? "health.finding.accessDenied" : "health.finding.unreadable")]);
            }
        }
        // Hand the hash on: checking the cache already read the whole archive, and the analyzer
        // would otherwise read and hash every file in the library a second time.
        if (analysis is null && before.Exists && _guard?.Start(file.Id, size, modified) == false)
            analysis = new ArchiveAnalysis("partial", hash, [], [new("unreadable", "warning", "health.finding.stopsMaki")]);
        if (analysis is null)
        {
            try { analysis = await ArchiveHealthAnalyzer.AnalyzeAsync(path, ct, workers, hash, verify); }
            finally { if (before.Exists) _guard?.End(file.Id, size, modified); }
        }
        var after = new FileInfo(path);
        if (size != (after.Exists ? after.Length : -1) || modified != (after.Exists ? after.LastWriteTimeUtc : DateTime.MinValue))
        {
            file.Status = "pending";
            return;
        }
        var changed = file.ContentHash != analysis.Hash || file.Size != size || file.AnalyzerVersion != ArchiveHealthAnalyzer.IndexVersion;
        if (changed) file.Version = Guid.NewGuid().ToString("N");
        file.Size = size;
        file.ModifiedAt = modified;
        file.ContentHash = analysis.Hash;
        file.Status = analysis.Status;
        file.AnalyzerVersion = ArchiveHealthAnalyzer.IndexVersion;
        file.VerifiedVersion = analysis.Verified ? ArchiveHealthAnalyzer.VerifyVersion : 0;
        file.AnalyzedAt = DateTime.UtcNow;
        file.AnalysisJson = JsonSerializer.Serialize(analysis, Json);
        if (!await db.HealthFileVersions.AnyAsync(v => v.Id == file.Version, ct))
            db.HealthFileVersions.Add(HealthInventory.VersionOf(file));
        var cacheId = $"{analysis.Hash}:{ArchiveHealthAnalyzer.VerifyVersion}";
        if (analysis.Hash != null && analysis.Status == "complete" && !await db.HealthAnalyses.AnyAsync(a => a.Id == cacheId, ct))
            db.HealthAnalyses.Add(new() { Id = cacheId, ContentHash = analysis.Hash, AnalyzerVersion = ArchiveHealthAnalyzer.VerifyVersion, AnalysisJson = file.AnalysisJson });
        // Partial analysis is a hint about what the analyzer could not check, not a problem with
        // the file. It stays on the analysis and never becomes a finding.
        var problems = analysis.Problems.Where(p => p.Kind != "incomplete").ToList();
        if (file.ChapterFileId == null) problems.Add(new("unlinked", "warning", "health.finding.unlinked"));
        // A missing file has no size to compare; it is already reported as missing.
        else if (size >= 0 && await db.ChapterFiles.AnyAsync(f => f.Id == file.ChapterFileId && f.Size != size, ct))
            problems.Add(new("sizeMismatch", "warning", "health.finding.sizeMismatch"));
        // Byte-identical archives can only be spotted by files that have both been read.
        if (analysis.Hash != null)
        {
            var duplicates = await db.HealthFiles.Where(f => f.Id != file.Id && !f.Removed && f.ContentHash == analysis.Hash).ToListAsync(ct);
            if (duplicates.Count > 0)
            {
                problems.Add(new("duplicate", "warning", "health.finding.duplicate"));
                foreach (var other in duplicates)
                    if (!await db.HealthFindings.AnyAsync(f => f.FileId == other.Id && f.Version == other.Version && f.Kind == "duplicate", ct))
                        db.HealthFindings.Add(new()
                        {
                            FileId = other.Id,
                            Version = other.Version,
                            Kind = "duplicate",
                            MessageKey = "health.finding.duplicate",
                            CreatedAt = DateTime.UtcNow,
                        });
            }
        }
        var existing = await db.HealthFindings.Where(f => f.FileId == file.Id).ToListAsync(ct);
        // An index pass must not close what it never looked at. It knows what the archive claims
        // to hold, not whether those bytes are still good, so it never clears a finding that came
        // from reading them. A finding on bytes that have since changed is resolved regardless:
        // the version check above owns that.
        var blind = analysis.Verified ? [] : new[] { "damagedImage", "corrupt", "duplicate" };
        // These two come from the database, not the archive, so they are decided on every pass
        // whatever the archive's status. A missing file never reaches "complete", and without this
        // the size mismatch it used to be given alongside "missing" would never close.
        string[] fromRecords = ["unlinked", "sizeMismatch"];
        foreach (var old in existing.Where(x => x.Version != file.Version ||
                     ((analysis.Status == "complete" || fromRecords.Contains(x.Kind)) && !blind.Contains(x.Kind) && !problems.Any(p => p.Kind == x.Kind))))
            old.State = "resolved";
        foreach (var group in problems.GroupBy(p => p.Kind))
        {
            var items = group.Take(5).ToList();
            var first = items[0];
            var finding = existing.FirstOrDefault(x => x.Version == file.Version && x.Kind == first.Kind);
            if (finding == null)
                db.HealthFindings.Add(new()
                {
                    FileId = file.Id,
                    Version = file.Version,
                    Kind = first.Kind,
                    Severity = first.Severity,
                    // Several problems can share one finding (several bad entries in one archive).
                    // Rendering has to wait for a reader's own language, so the single-problem case
                    // carries that problem's own key straight through and only the multi-problem
                    // case needs the join sentinel.
                    MessageKey = items.Count == 1 ? first.MessageKey : "health.finding.joined",
                    ParamsJson = items.Count == 1
                        ? first.ParamsJson
                        : JsonSerializer.Serialize(items.Select(p => new JoinedProblem(p.MessageKey, p.ParamsJson)), Json),
                    CreatedAt = DateTime.UtcNow,
                });
            else if (finding.State == "resolved") finding.State = "open";
        }
        await db.SaveChangesAsync(ct);
    }

    private sealed record TrackedFile(int Id, int SeriesId, string RelativePath);

    /// <summary>
    /// Keys that differ from another key only in case and open the same file, which a case-insensitive
    /// mount on a case-sensitive host allows. The spelling a record names is kept, then the one on disk.
    /// </summary>
    private static HashSet<string> CaseAliases(string rootPath, IEnumerable<string> keys,
        Dictionary<string, TrackedFile> tracked, HashSet<string> enumerated)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Skip(1).Any()))
        {
            var keep = group
                .OrderBy(k => tracked.ContainsKey(k) ? 0 : enumerated.Contains(k) ? 1 : 2)
                .ThenBy(k => tracked.TryGetValue(k, out var t) ? t.Id : 0)
                .ThenBy(k => k, StringComparer.Ordinal)
                .First();
            foreach (var other in group.Where(k => k != keep && !tracked.ContainsKey(k)))
            {
                // A folder that cannot be read is no reason to give up on the rest of the root.
                try
                {
                    if (LibraryPaths.IsSameFile(HealthPaths.Resolve(rootPath, keep), HealthPaths.Resolve(rootPath, other))) aliases.Add(other);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
        }
        return aliases;
    }
}

/// <summary>
/// One problem inside a <c>health.finding.joined</c> finding's <c>ParamsJson</c>. Rendered by
/// <c>HealthController</c> at read time and joined with "; ", the same way the raw problems used
/// to be joined as English before findings were keyed.
/// </summary>
public record JoinedProblem(string Key, string? ParamsJson);
