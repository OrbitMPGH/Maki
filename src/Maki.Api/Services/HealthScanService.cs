namespace Maki.Api.Services;

public class HealthScanService(MakiDbContext db) {
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<int, CancellationTokenSource> Running = new();
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan BusyCacheFor = Secs(5);
    const int ProgressFlushEvery = 100;
    public static ArchiveAnalysis Analysis(HealthFile file) {
        var stored = JsonSerializer.Deserialize<ArchiveAnalysis>(file.AnalysisJson, Json);
        return new ArchiveAnalysis(stored?.Status ?? "pending", stored?.Hash, stored?.Pages ?? [], stored?.Problems ?? [], stored?.Verified ?? false);
    }

    async Task<Dictionary<int, HashSet<string>>> TrackedFullPathsAsync(Dictionary<int, string> rootPathById, IEqualityComparer<string> comparer, CancellationToken ct) {
        var trackedLocations = await db.ChapterFiles.Join(db.Series, f => f.SeriesId, s => s.Id, (f, s) => new { s.RootFolderId, f.RelativePath }).ToListAsync(ct);
        return trackedLocations.Where(t => rootPathById.ContainsKey(t.RootFolderId)).GroupBy(t => t.RootFolderId)
            .ToDictionary(g => g.Key, g => g.Select(t => Path.GetFullPath(Path.Combine(rootPathById[g.Key], LibraryPaths.ComparisonKey(t.RelativePath))))
                .ToHashSet(comparer));
    }

    public async Task RunAsync(HealthScan scan, CancellationToken ct, int workers = 0) {
        scan.Status = "running";
        scan.Completed = 0;
        scan.Error = null;
        await db.SaveChangesAsync(ct);
        var selected = JsonSerializer.Deserialize<int[]>(scan.FileIdsJson) ?? [];
        var roots = await db.RootFolders.OrderBy(r => r.Id).ToListAsync(ct);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? OrdIgnoreCase : Ord);
        var rootPathById = roots.ToDictionary(r => r.Id, r => r.Path);

        Dictionary<int, HashSet<string>>? trackedFullPaths = null;

        var seriesRootId = scan.SeriesId == null
            ? null
            : await db.Series.Where(s => s.Id == scan.SeriesId).Select(s => (int?)s.RootFolderId).FirstOrDefaultAsync(ct);
        List<HealthFile> files = [];
        List<int> retired = [];

        if (scan.RootFolderId == null && scan.SeriesId == null && selected.Length == 0)
            retired.AddRange(await HealthInventory.RetireAsync(db, db.HealthFiles.Where(f => !db.RootFolders.Any(r => r.Id == f.RootFolderId)), ct));
        foreach (var root in roots) {
            if (scan.RootFolderId != null && root.Id != scan.RootFolderId) continue;
            if (seriesRootId != null && root.Id != seriesRootId) continue;
            try {
                HealthPaths.Resolve(root.Path, ".maki-health-check");
                if (!Directory.Exists(root.Path)) throw new IOException("Root folder unavailable");
                var tracked = await db.ChapterFiles.AsNoTracking().Where(f => db.Series.Any(s => s.Id == f.SeriesId && s.RootFolderId == root.Id))
                    .Where(f => scan.SeriesId == null || f.SeriesId == scan.SeriesId)
                    .Select(f => new TrackedFile(f.Id, f.SeriesId, f.RelativePath))
                    .ToListAsync(ct);

                var trackedSpellings = scan.SeriesId == null
                    ? []
                    : tracked.SelectMany(f => new[] { f.RelativePath, f.RelativePath.Replace('\\', '/'), f.RelativePath.Replace('/', '\\') })
                        .Distinct().ToList();

                var knownFiles = await db.HealthFiles.AsNoTracking().Where(f => f.RootFolderId == root.Id)
                    .Where(f => scan.SeriesId == null || f.SeriesId == scan.SeriesId || trackedSpellings.Contains(f.RelativePath))
                    .Select(
        f => new HealthFile {
                    Id = f.Id, RootFolderId = f.RootFolderId, SeriesId = f.SeriesId, ChapterFileId = f.ChapterFileId,
                    RelativePath = f.RelativePath, Version = f.Version, Size = f.Size, ModifiedAt = f.ModifiedAt,
                    ContentHash = f.ContentHash, AnalyzerVersion = f.AnalyzerVersion, VerifiedVersion = f.VerifiedVersion,
                    Status = f.Status, AnalyzedAt = f.AnalyzedAt, Removed = f.Removed})
                    .ToListAsync(ct);

                var local = db.HealthFiles.Local;
                for (var i = 0; i < knownFiles.Count; i++)
                    if (local.FindEntry(knownFiles[i].Id) is { } entry) knownFiles[i] = entry.Entity;
                    else db.HealthFiles.Attach(knownFiles[i]);
                var trackedByKey = new Dictionary<string, TrackedFile>(seen.Comparer);
                foreach (var f in tracked.OrderBy(f => f.Id)) trackedByKey.TryAdd(LibraryPaths.ComparisonKey(f.RelativePath), f);
                var knownByKey = knownFiles.GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), seen.Comparer)
                    .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Removed).ThenBy(f => f.Id).ToList(), seen.Comparer);
                var paths = new HashSet<string>(trackedByKey.Keys, seen.Comparer);
                foreach (var known in knownFiles.Where(f => !f.Removed)) paths.Add(LibraryPaths.ComparisonKey(known.RelativePath));

                var enumerated = new HashSet<string>(Ord);
                if (scan.SeriesId == null && selected.Length == 0)
                    foreach (var path in HealthPaths.Archives(root.Path)) {
                        ct.ThrowIfCancellationRequested();
                        var key = LibraryPaths.ComparisonKey(Path.GetRelativePath(root.Path, path));
                        paths.Add(key);
                        enumerated.Add(key);
                    }
                var aliases = CaseAliases(root.Path, paths, trackedByKey, enumerated);
                foreach (var key in paths) {
                    ct.ThrowIfCancellationRequested();
                    var relative = key.Replace('/', Path.DirectorySeparatorChar);
                    var absolute = HealthPaths.Resolve(root.Path, key);
                    var trackedFile = trackedByKey.GetValueOrDefault(key);

                    if (aliases.Contains(key)) {
                        foreach (var row in knownByKey.GetValueOrDefault(key) ?? [])
                            if (!row.Removed) { row.Removed = true; retired.Add(row.Id); }
                        continue;
                    }
                    if (trackedFile == null) {
                        trackedFullPaths ??= await TrackedFullPathsAsync(rootPathById, seen.Comparer, ct);
                        if (trackedFullPaths.Any(t => t.Key != root.Id && t.Value.Contains(absolute))) continue;
                    }
                    if (!seen.Add(absolute)) continue;
                    var sameFile = knownByKey.GetValueOrDefault(key);
                    var file = sameFile?[0];

                    if (trackedFile == null && file != null && !File.Exists(absolute)
                        && (scan.SeriesId == null || file.SeriesId == scan.SeriesId)
                        && (selected.Length == 0 || selected.Contains(file.Id))) {
                        file.Removed = true;
                        retired.Add(file.Id);
                        continue;
                    }
                    if (scan.SeriesId != null && trackedFile?.SeriesId != scan.SeriesId) continue;

                    if (sameFile is [var only] && !OperatingSystem.IsWindows() && only.RelativePath.Contains('\\'))
                        only.RelativePath = relative;
                    if (selected.Length > 0 && (file == null || !selected.Contains(file.Id))) continue;
                    if (file == null) {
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
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                scan.Error = $"{scan.Error} Root {root.Id}: {ex.Message}".Trim();
            }
        }

        foreach (var file in await db.HealthFiles.Where(f => selected.Contains(f.Id) && !f.Removed).ToListAsync(ct))
            if (!file.Removed && !files.Contains(file)) files.Add(file);
        scan.Total = files.Count;
        await db.SaveChangesAsync(ct);
        if (retired.Count > 0)
            await db.HealthFindings.Where(f => retired.Contains(f.FileId) && f.State != "resolved")
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.State, "resolved"), ct);

        await HealthDuplicates.ResolveLonelyAsync(db, null, ct);

        var pending = files.OrderBy(f => f.SeriesId ?? int.MaxValue).ThenBy(f => f.Id)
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

        HashSet<int?> busySeries = [];
        HashSet<int> busyFiles = [];
        var busyReadAt = DateTime.MinValue;
        int? busySeriesOf = null;
        var unwritten = 0;

        List<int> unchanged = [];
        DateTime? unchangedSince = null;
        try {
            for (var position = 0; position < pending.Count; position++) {
                var file = pending[position];
                var id = file.Id;
                var errored = false;
                string? fileError = null;
                var analyzed = false;
                try {
                    if (UtcNow - busyReadAt > BusyCacheFor || file.SeriesId != busySeriesOf) {
                        busySeries = (await db.DownloadQueue
                            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting)
                            .Select(q => q.SeriesId)
                            .Distinct()
                            .ToListAsync(ct)).Select(seriesId => (int?)seriesId).ToHashSet();
                        busyFiles = (await db.HealthOperations.Where(o => o.Status != "completed" && o.Status != "cancelled" && o.Status != "failed")
                            .Select(o => o.FileId)
                            .Distinct()
                            .ToListAsync(ct)).ToHashSet();
                        busyReadAt = UtcNow;
                        busySeriesOf = file.SeriesId;
                    }

                    var busy = busySeries.Contains(file.SeriesId) && await db.DownloadQueue.AnyAsync(q => q.SeriesId == file.SeriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting, ct)
                        || busyFiles.Contains(file.Id) && await db.HealthOperations.AnyAsync(o => o.FileId == file.Id && o.Status != "completed" && o.Status != "cancelled" && o.Status != "failed", ct);
                    if (busy) skippedForQueue++;
                    else if (!force && IsCurrent(file, HealthPaths.Resolve(rootPaths[file.RootFolderId], file.RelativePath), verify)) {
                        unchangedSince ??= UtcNow;
                        unchanged.Add(file.Id);
                    } else if (await db.HealthFiles.FindAsync([id], ct) is { } row) {
                        await AnalyzeAsync(row, rootPaths[row.RootFolderId], force, ct, workers, verify);
                        analyzed = true;
                    }
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    fileError = $"File {file.Id}: {ex.Message}";
                    errored = true;
                }

                unwritten++;
                var touched = errored || analyzed || db.ChangeTracker.Entries().Any(e => e.Entity is not HealthScan && e.State != EntityState.Unchanged);
                if (touched || unwritten >= ProgressFlushEvery || position == pending.Count - 1) {
                    current = await db.HealthScans.FindAsync([scanId], ct);
                    if (current == null || current.Status == "cancelled") return;
                    if (fileError is not null) current.Error = $"{current.Error} {fileError}".Trim();
                    current.Completed += unwritten;
                    await FlushAsync(unchanged, unchangedSince, ct);
                    unchangedSince = null;
                    unwritten = 0;
                    db.ChangeTracker.Clear();
                }
            }
        } finally {

            if (unwritten > 0) {
                db.ChangeTracker.Clear();
                var row = await db.HealthScans.FindAsync([scanId], CancellationToken.None);
                if (row != null) row.Completed += unwritten;
                await FlushAsync(unchanged, unchangedSince, CancellationToken.None);
            }
        }
        current = await db.HealthScans.FindAsync([scanId], ct);
        if (current == null) return;
        current.Status = current.Error == null ? "completed" : "partial";
        current.FinishedAt = UtcNow;
        var analysedNothing = current.Error == null && pending.Count > 0 && skippedForQueue == pending.Count;
        if (!analysedNothing)
            db.HealthHistory.Add(
        new() {
                Kind = "scan", MessageKey = "health.history.scan",
                ParamsJson = JsonSerializer.Serialize(new { scan = scanId, completed = current.Completed, total = current.Total, status = current.Status, })});
        await db.SaveChangesAsync(ct);

        scan.Status = current.Status;
        scan.Completed = current.Completed;
        scan.Error = current.Error;
        scan.FinishedAt = current.FinishedAt;
    }

    async Task FlushAsync(List<int> unchanged, DateTime? since, CancellationToken ct) {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (unchanged.Count > 0) {
            var stamp = since ?? UtcNow;
            await db.HealthFiles.Where(f => unchanged.Contains(f.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.AnalyzedAt, stamp), ct);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        unchanged.Clear();
    }

    record FileStamp(int Id, int RootFolderId, int? SeriesId, string RelativePath, string Status,
        long Size, DateTime ModifiedAt, int AnalyzerVersion, int VerifiedVersion);
    static bool IsCurrent(FileStamp file, string path, bool verify) {
        var info = new FileInfo(path);
        return IsCurrent(file.AnalyzerVersion, file.VerifiedVersion, file.Status, file.Size, file.ModifiedAt,
            info.Exists ? info.Length : -1, info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue, verify);
    }

    static bool IsCurrent(int analyzerVersion, int verifiedVersion, string status, long storedSize,
        DateTime storedModified, long size, DateTime modified, bool verify) {

        verify |= verifiedVersion == ArchiveHealthAnalyzer.VerifyVersion;

        var stale = analyzerVersion != ArchiveHealthAnalyzer.IndexVersion ||
                    (verify && verifiedVersion != ArchiveHealthAnalyzer.VerifyVersion);
        return !stale && status == "complete" && storedSize == size && storedModified == modified;
    }

    public async Task AnalyzeAsync(HealthFile file, string root, bool force, CancellationToken ct, int workers = 0, bool verify = false) {
        var path = HealthPaths.Resolve(root, file.RelativePath);
        var before = new FileInfo(path);
        var size = before.Exists ? before.Length : -1;
        var modified = before.Exists ? before.LastWriteTimeUtc : DateTime.MinValue;
        verify |= file.VerifiedVersion == ArchiveHealthAnalyzer.VerifyVersion;
        if (!force && IsCurrent(file.AnalyzerVersion, file.VerifiedVersion, file.Status, file.Size, file.ModifiedAt, size, modified, verify)) {

            file.AnalyzedAt = UtcNow;
            return;
        }
        ArchiveAnalysis? analysis = null;
        string? hash = null;

        if (verify && before.Exists)
            try {
                await using var stream = File.OpenRead(path);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                var cached = await db.HealthAnalyses.FindAsync([$"{hash}:{ArchiveHealthAnalyzer.VerifyVersion}"], ct);
                if (cached != null) {
                    analysis = JsonSerializer.Deserialize<ArchiveAnalysis>(cached.AnalysisJson, Json);

                    PageCache.DropAfterScan(path);
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {

                var denied = ex is UnauthorizedAccessException;
                analysis = new ArchiveAnalysis("partial", null, [],
                    [new("unreadable", "warning", denied ? "health.finding.accessDenied" : "health.finding.unreadable")]);
            }

        analysis ??= await ArchiveHealthAnalyzer.AnalyzeAsync(path, ct, workers, hash, verify);
        var after = new FileInfo(path);
        if (size != (after.Exists ? after.Length : -1) || modified != (after.Exists ? after.LastWriteTimeUtc : DateTime.MinValue)) {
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
        file.AnalyzedAt = UtcNow;
        file.AnalysisJson = JsonSerializer.Serialize(analysis, Json);
        if (!await db.HealthFileVersions.AnyAsync(v => v.Id == file.Version, ct))
            db.HealthFileVersions.Add(HealthInventory.VersionOf(file));
        var cacheId = $"{analysis.Hash}:{ArchiveHealthAnalyzer.VerifyVersion}";
        if (analysis.Hash != null && analysis.Status == "complete" && !await db.HealthAnalyses.AnyAsync(a => a.Id == cacheId, ct))
            db.HealthAnalyses.Add(new() { Id = cacheId, ContentHash = analysis.Hash, AnalyzerVersion = ArchiveHealthAnalyzer.VerifyVersion, AnalysisJson = file.AnalysisJson });

        var problems = analysis.Problems.Where(p => p.Kind != "incomplete").ToList();
        if (file.ChapterFileId == null) problems.Add(new("unlinked", "warning", "health.finding.unlinked"));

        else if (size >= 0 && await db.ChapterFiles.AnyAsync(f => f.Id == file.ChapterFileId && f.Size != size, ct))
            problems.Add(new("sizeMismatch", "warning", "health.finding.sizeMismatch"));

        if (analysis.Hash != null) {
            var duplicates = await db.HealthFiles.Where(f => f.Id != file.Id && !f.Removed && f.ContentHash == analysis.Hash).ToListAsync(ct);
            if (duplicates.Count > 0) {
                problems.Add(new("duplicate", "warning", "health.finding.duplicate"));
                foreach (var other in duplicates)
                    if (!await db.HealthFindings.AnyAsync(f => f.FileId == other.Id && f.Version == other.Version && f.Kind == "duplicate", ct))
                        db.HealthFindings.Add(
        new() { FileId = other.Id, Version = other.Version, Kind = "duplicate", MessageKey = "health.finding.duplicate", CreatedAt = UtcNow});
            }
        }
        var existing = await db.HealthFindings.Where(f => f.FileId == file.Id).ToListAsync(ct);

        var blind = analysis.Verified ? [] : new[] { "damagedImage", "corrupt", "duplicate" };

        string[] fromRecords = ["unlinked", "sizeMismatch"];
        foreach (var old in existing.Where(x => x.Version != file.Version ||
                     ((analysis.Status == "complete" || fromRecords.Contains(x.Kind)) && !blind.Contains(x.Kind) && !problems.Any(p => p.Kind == x.Kind))))
            old.State = "resolved";
        foreach (var group in problems.GroupBy(p => p.Kind)) {
            var items = group.Take(5).ToList();
            var first = items[0];
            var finding = existing.FirstOrDefault(x => x.Version == file.Version && x.Kind == first.Kind);
            if (finding == null)
                db.HealthFindings.Add(new() {
                    FileId = file.Id,
                    Version = file.Version,
                    Kind = first.Kind,
                    Severity = first.Severity,

                    MessageKey = items.Count == 1 ? first.MessageKey : "health.finding.joined",
                    ParamsJson = items.Count == 1
                        ? first.ParamsJson
                        : JsonSerializer.Serialize(items.Select(p => new JoinedProblem(p.MessageKey, p.ParamsJson)), Json),
                    CreatedAt = UtcNow,
                });
            else if (finding.State == "resolved") finding.State = "open";
        }
        await db.SaveChangesAsync(ct);
    }

    record TrackedFile(int Id, int SeriesId, string RelativePath);
    static HashSet<string> CaseAliases(string rootPath, IEnumerable<string> keys, Dictionary<string, TrackedFile> tracked, HashSet<string> enumerated) {
        var aliases = new HashSet<string>(Ord);
        foreach (var group in keys.GroupBy(k => k, OrdIgnoreCase).Where(g => g.Skip(1).Any())) {
            var keep = group.OrderBy(k => tracked.ContainsKey(k) ? 0 : enumerated.Contains(k) ? 1 : 2)
                .ThenBy(k => tracked.TryGetValue(k, out var t) ? t.Id : 0)
                .ThenBy(k => k, Ord)
                .First();
            foreach (var other in group.Where(k => k != keep && !tracked.ContainsKey(k))) {

                try {
                    if (LibraryPaths.IsSameFile(HealthPaths.Resolve(rootPath, keep), HealthPaths.Resolve(rootPath, other))) aliases.Add(other);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
        }
        return aliases;
    }
}

public record JoinedProblem(string Key, string? ParamsJson);
