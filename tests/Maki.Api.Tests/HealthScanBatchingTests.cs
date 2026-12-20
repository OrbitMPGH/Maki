namespace Maki.Api.Tests;
public sealed class HealthScanBatchingTests : IDisposable {
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-batch-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root, true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!, null!, fixture.ScopeFactory(), NullLogger<KavitaScanService>.Instance), TestQuality.Create());
    private static readonly byte[] TinyArchiveBytes = BuildTinyArchive();
    private static byte[] BuildTinyArchive() {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) { using var stream = zip.CreateEntry("001.png", CompressionLevel.NoCompression).Open(); stream.Write([0x89, 0x50, 0x4E, 0x47]); }
        return ms.ToArray();
    }
    private string Archive(string relative) { var path = Combine(root, relative); Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllBytes(path, TinyArchiveBytes); return path; }
    private async Task<(int RootId, List<int> FileIds)> SeedAnalysedAsync(int count) {
        using var db = fixture.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var files = new List<HealthFile>(count);
        for (var i = 0; i < count; i++) {
            Archive($"s/c{i}.cbz");
            files.Add(new HealthFile { RootFolderId = folder.Id, RelativePath = Combine("s", $"c{i}.cbz") });
        }
        db.HealthFiles.AddRange(files);
        await db.SaveChangesAsync();
        var scanner = new HealthScanService(db);
        foreach (var file in files) { await scanner.AnalyzeAsync(file, root, true, default); }
        return (folder.Id, [.. files.Select(f => f.Id)]);
    }
    private async Task<HealthScan> ScanAsync(int rootId) {
        using var db = fixture.NewContext();
        var scan = new HealthScan { RootFolderId = rootId };
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan, default);
        return scan;
    }
    [Fact] public async Task Unchanged_files_are_stamped_without_their_analysis_changing() {
        var (rootId, ids) = await SeedAnalysedAsync(60);
        Dictionary<int, (string Json, string Version, DateTime? At)> before;
        using (var db = fixture.NewContext()) { before = db.HealthFiles.ToDictionary(f => f.Id, f => (f.AnalysisJson, f.Version, f.AnalyzedAt)); }
        await Task.Delay(20);
        var started = DateTime.UtcNow;
        var scan = await ScanAsync(rootId);
        Equal("completed", scan.Status);
        Equal(60, scan.Completed);
        using var check = fixture.NewContext();
        foreach (var file in check.HealthFiles.Where(f => ids.Contains(f.Id))) {
            Equal(before[file.Id].Json, file.AnalysisJson);
            Equal(before[file.Id].Version, file.Version);
            True(file.AnalyzedAt >= started.AddSeconds(-1) && file.AnalyzedAt > before[file.Id].At, $"file {file.Id} was not re-stamped");
        }
    }
    [Fact] public async Task A_changed_file_among_unchanged_ones_is_analysed_again() {
        var (rootId, ids) = await SeedAnalysedAsync(30);
        string changedVersion;
        using (var db = fixture.NewContext()) { changedVersion = db.HealthFiles.Single(f => f.Id == ids[7]).Version; }
        File.Delete(Combine(root, "s", "c7.cbz"));
        File.WriteAllBytes(Combine(root, "s", "c7.cbz"), [1, 2, 3]);
        var scan = await ScanAsync(rootId);
        Equal(30, scan.Completed);
        using var check = fixture.NewContext();
        var changed = check.HealthFiles.Single(f => f.Id == ids[7]);
        NotEqual(changedVersion, changed.Version);
        Equal(3, changed.Size);
        Contains(check.HealthFindings, f => f.FileId == ids[7] && f.State == "open");
    }
    [Fact] public async Task Start_up_recovery_clears_only_finished_operations_staging_in_their_own_root() {
        using var db = fixture.NewContext();
        var other = new RootFolder { Path = Directory.CreateTempSubdirectory("maki-health-other-").FullName };
        db.RootFolders.Add(other);
        await db.SaveChangesAsync();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        try {
            var file = new HealthFile { RootFolderId = folder.Id, RelativePath = "one.cbz", Status = "complete" };
            db.HealthFiles.Add(file);
            await db.SaveChangesAsync();
            HealthOperation Op(string status) => new() { FileId = file.Id, Status = status, Kind = "repair" };
            var cancelled = Op("cancelled");
            var completed = Op("completed");
            var failed = Op("failed");
            var cancelledNoFolder = Op("cancelled");
            db.HealthOperations.AddRange(cancelled, completed, failed, cancelledNoFolder);
            await db.SaveChangesAsync();
            string Stage(string rootPath, int id, string name) { var path = Combine(rootPath, ".maki", "health", id.ToString(), name); Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllBytes(path, [1]); return path; }
            var cancelledStage = Stage(root, cancelled.Id, "chapter-1.cbz");
            var completedRollback = Stage(root, completed.Id, "original.cbz");
            var completedOther = Stage(root, completed.Id, "chapter-1.cbz");
            var failedStage = Stage(root, failed.Id, "original.cbz");
            var otherRoot = Stage(other.Path, cancelled.Id, "chapter-1.cbz");
            Directory.CreateDirectory(Combine(root, ".maki", "health", "not-an-id"));
            await Operations(db).RecoverAsync(default);
            False(Directory.Exists(GetDirectoryName(cancelledStage)));
            False(File.Exists(completedRollback));
            True(File.Exists(completedOther));
            True(File.Exists(failedStage));
            True(File.Exists(otherRoot));
            True(Directory.Exists(Combine(root, ".maki", "health", "not-an-id")));
        } finally { Directory.Delete(other.Path, true); }
    }
}
