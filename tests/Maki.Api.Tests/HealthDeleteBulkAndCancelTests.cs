using Maki.Core.Reading;
namespace Maki.Api.Tests;
public sealed class HealthDeleteBulkAndCancelTests : IDisposable {
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-bulk-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root, true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!, null!, fixture.ScopeFactory(), NullLogger<KavitaScanService>.Instance), TestQuality.Create());
    private HealthController Controller(MakiDbContext db, HealthOperationService operations) => new(db, null!, operations, null!, new TestCurrentUser(1), null!, Loc, null!, null!, NullLogger<HealthController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    private async Task<HealthFile> Seed(MakiDbContext db) {
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var path = Combine(root, "one.cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        { using var stream = zip.CreateEntry("ComicInfo.xml").Open(); stream.Write("<ComicInfo/>"u8); }
        var file = new HealthFile { RootFolderId = folder.Id, RelativePath = "one.cbz" };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file, root, true, default, 0, true);
        return file;
    }
    [Fact] public async Task Bulk_delete_refuses_a_file_whose_version_moved_since_review() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var reviewedVersion = file.Version;
        file.Version = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        var controller = Controller(db, Operations(db));
        var result = await controller.DeleteBulk(new HealthController.BulkDelete([new HealthController.FileReview(file.Id, reviewedVersion)], true), default);
        var ok = IsType<OkObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(ok.Value);
        Equal(0, body.GetProperty("deleted").GetInt32());
        Equal(1, body.GetProperty("failures").GetArrayLength());
        True(File.Exists(Combine(root, "one.cbz")));
        False(file.Removed);
    }
    [Fact] public async Task Cancelled_token_after_file_delete_still_completes_db_cleanup() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var series = new Series { Title = "Bulk delete test", SortTitle = "bulk delete test", FolderName = "Test", RootFolderId = file.RootFolderId };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        var cf = new ChapterFile { SeriesId = series.Id, RelativePath = "one.cbz", Size = new FileInfo(Combine(root, "one.cbz")).Length };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, ChapterFileId = cf.Id, Number = 1 });
        await db.SaveChangesAsync();
        var service = Operations(db);
        var op = await service.PreviewDeleteAsync(file.Id, file.Version, 1, default);
        using var cts = new CancellationTokenSource();
        service.TestHookAfterFileDeleted = cts.Cancel;
        await service.ApplyAsync(op.Id, file.Version, true, false, cts.Token);
        Equal("completed", op.Status);
        False(File.Exists(Combine(root, "one.cbz")));
        Empty(db.ChapterFiles);
        True(file.Removed);
        var history = db.HealthHistory.Single(h => h.FileId == file.Id);
        Equal("health.history.deletedFile", history.MessageKey);
        Contains("one.cbz", history.ParamsJson);
    }
    [Fact] public async Task Deleting_a_missing_files_record_is_keyed_differently_from_a_real_delete() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        File.Delete(Combine(root, "one.cbz"));
        file.Size = -1;
        file.ModifiedAt = DateTime.MinValue;
        await db.SaveChangesAsync();
        var service = Operations(db);
        var op = await service.PreviewDeleteAsync(file.Id, file.Version, 1, default);
        await service.ApplyAsync(op.Id, file.Version, true, false, default);
        var history = db.HealthHistory.Single(h => h.FileId == file.Id);
        Equal("health.history.deletedMissing", history.MessageKey);
    }
    private async Task<HealthOperation> StageDownloading(MakiDbContext db, HealthFile file) {
        var op = new HealthOperation { FileId = file.Id, Version = file.Version, Status = "downloading", UserId = 1 };
        db.HealthOperations.Add(op);
        await db.SaveChangesAsync();
        var relative = $".maki/health/{op.Id}/chapter-1.cbz";
        var path = Combine(root, relative);
        Directory.CreateDirectory(GetDirectoryName(path)!);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        { using var stream = zip.CreateEntry("001.png").Open(); stream.WriteByte(1); }
        return op;
    }
    [Fact] public async Task Cancel_after_one_candidate_downloaded_leaves_no_staging_directory() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var op = await StageDownloading(db, file);
        var stagingDir = Combine(root, ".maki", "health", op.Id.ToString());
        True(Directory.Exists(stagingDir));
        var controller = Controller(db, Operations(db));
        await controller.CancelOperation(op.Id, default);
        Equal("cancelled", op.Status);
        False(Directory.Exists(stagingDir));
    }
    [Fact] public async Task Startup_recovery_removes_a_stale_cancelled_operations_staging_directory() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var op = await StageDownloading(db, file);
        op.Status = "cancelled";
        await db.SaveChangesAsync();
        var stagingDir = Combine(root, ".maki", "health", op.Id.ToString());
        True(Directory.Exists(stagingDir));
        await Operations(db).RecoverAsync(default);
        False(Directory.Exists(stagingDir));
    }
    [Fact] public async Task Startup_recovery_recovers_each_operation_on_its_own_and_never_throws() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var offline = new RootFolder { Path = Combine(root, "not-mounted") };
        db.RootFolders.Add(offline);
        await db.SaveChangesAsync();
        var offlineFile = new HealthFile { RootFolderId = offline.Id, RelativePath = "gone.cbz" };
        db.HealthFiles.Add(offlineFile);
        await db.SaveChangesAsync();
        var waiting = new HealthOperation { Kind = "delete", FileId = offlineFile.Id, Status = "deleting", UserId = 1 };
        var changed = new HealthOperation { FileId = file.Id, Status = "applying", UserId = 1 };
        var interrupted = new HealthOperation { Kind = "delete", FileId = file.Id, Status = "deleting", UserId = 1 };
        db.HealthOperations.AddRange(waiting, changed, interrupted);
        await db.SaveChangesAsync();
        var rollback = Combine(root, ".maki", "health", changed.Id.ToString(), "original.cbz");
        Directory.CreateDirectory(GetDirectoryName(rollback)!);
        await File.WriteAllBytesAsync(rollback, [1, 2, 3]);
        await Operations(db).RecoverAsync(default);
        db.ChangeTracker.Clear();
        Equal("deleting", db.HealthOperations.Single(o => o.Id == waiting.Id).Status);
        var failed = db.HealthOperations.Single(o => o.Id == changed.Id);
        Equal(("failed", "health.operation.error.recoveryFailed"), (failed.Status, failed.ErrorKey));
        Equal("health.operation.error.deleteInterrupted", db.HealthOperations.Single(o => o.Id == interrupted.Id).ErrorKey);
        True(File.Exists(rollback));
    }
    [Fact] public async Task A_failed_operations_candidates_are_swept_and_its_rollback_copy_kept() {
        using var db = fixture.NewContext();
        var file = await Seed(db);
        var op = await StageDownloading(db, file);
        op.Status = "failed";
        await db.SaveChangesAsync();
        var stagingDir = Combine(root, ".maki", "health", op.Id.ToString());
        var rollback = Combine(stagingDir, "original.cbz");
        await File.WriteAllBytesAsync(rollback, [1]);
        await Operations(db).SweepFinishedStagingAsync(default);
        Equal([rollback], Directory.GetFiles(stagingDir));
    }
}
