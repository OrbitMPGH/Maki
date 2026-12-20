using Maki.Core.Storage;
namespace Maki.Api.Tests;
public class RecycleBinTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    private readonly string _root;
    private readonly FakeAppSettings _settings = new();
    public RecycleBinTests() { _root = Combine(_configDir, "library"); Directory.CreateDirectory(Combine(_root, "Berserk")); }
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
    private sealed class ScriptedMover(Func<string, string, MoveOutcome?> script) : RecycleBinMover { public override MoveOutcome Move(string source, string target, bool allowLinkFallback) => script(source, target) ?? base.Move(source, target, allowLinkFallback); }
    private static RecycleBinMover CrossVolume() => new ScriptedMover((_, _) => new MoveOutcome(MoveResult.CrossVolume));
    private static RecycleBinMover FailingMoves() => new ScriptedMover((source, _) => GetFileName(source).StartsWith(".maki-bin-probe", Ordinal) ? null : new MoveOutcome(MoveResult.Failed, new IOException("locked")));
    private RecycleBinService Bin(MakiDbContext db, RecycleBinMover? mover = null) => TestRecycleBin.For(db, _settings, mover);
    private static ReadingProgressService Progress(MakiDbContext db) => new(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance);
    private ChapterFileDeletion Deletion(MakiDbContext db, RecycleBinMover? mover = null) => new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System, Bin(db, mover), NullLogger<ChapterFileDeletion>.Instance);
    private ChapterController Chapters(MakiDbContext db) => new(Loc, db, new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceRegistry([]), new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), Loc, LocaleRes, TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);
    private SeriesController SeriesApi(MakiDbContext db) => new(localizer: Loc, db: db, coverService: new CoverService(null!, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance), chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: null!,
        downloadBatches: null!,
        appSettings: null!,
        kavitaScans: null!,
        scrobbler: null!,
        stats: new StatsEventService(db),
        mangaBakaStore: null!,
        similarSeries: null!,
        recommendationFeedback: null!,
        readingProfiles: null!,
        readingTimeEstimates: null!,
        sourceAvailability: null!,
        currentUser: new TestCurrentUser(1),
        userSettings: null!,
        notifications: new RecordingNotifications(),
        locales: LocaleRes,
        logger: NullLogger<SeriesController>.Instance);
    private sealed record Seeded(int SeriesId, int ChapterId, int SecondChapterId, int FileId, string RelativePath, string Absolute);
    private Seeded Seed() {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var relative = Combine("Berserk", "Berserk v01.cbz");
        var absolute = Combine(_root, relative);
        File.WriteAllText(absolute, "volume one");
        var file = new ChapterFile { SeriesId = series.Id, RelativePath = relative, Size = 10, SourceName = "Manual", Group = "lfp", Trusted = true, PageCount = 200, DateAdded = DateTime.UtcNow.AddDays(-30) };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var first = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1", Volume = 1, ChapterFileId = file.Id };
        var second = new Chapter { SeriesId = series.Id, Number = 2, NumberRaw = "2", Volume = 1, ChapterFileId = file.Id };
        db.Chapters.AddRange(first, second);
        db.SaveChanges();
        return new Seeded(series.Id, first.Id, second.Id, file.Id, relative, absolute);
    }
    private string BinFile(RecycleBinEntry entry) => Combine(_root, entry.BinPath);
    private static string? Code(IActionResult result) => (result as ObjectResult)?.Value?.GetType().GetProperty("code")?.GetValue(((ObjectResult)result).Value) as string;
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task Moves_link_then_unlink_only_where_the_roots_tmp_probe_says_hardlinks_hold_up(bool holdUp) {
        var s = Seed();
        if (!holdUp) { File.WriteAllText(Combine(_root, ".maki"), ""); }
        var fallbacks = new List<(string Source, bool Allowed)>();
        var mover = new RecordingMover(fallbacks);
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default)); }
        False(File.Exists(s.Absolute));
        Contains((s.Absolute, holdUp), fallbacks);
        All(fallbacks, f => Equal(holdUp, f.Allowed));
        Empty(Directory.GetFiles(Combine(_root, "Berserk")));
    }
    private sealed class RecordingMover(List<(string Source, bool Allowed)> calls) : RecycleBinMover {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) { calls.Add((source, allowLinkFallback)); return base.Move(source, target, allowLinkFallback); }
    }
    [Fact] public async Task Delete_file_moves_the_file_into_the_bin_and_records_it() {
        var s = Seed();
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Deleted); }
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        var entry = Single(check.RecycleBin);
        Equal("volume one", File.ReadAllText(BinFile(entry)));
        StartsWith(".maki-trash/bin/", entry.BinPath);
        Equal(RecycleReason.DeleteFile, entry.Reason);
        Equal(s.RelativePath, entry.RelativePath);
        Equal(s.Absolute, entry.OriginalPath);
        Equal("Berserk", entry.SeriesTitle);
        Equal(s.FileId, entry.ChapterFileId);
        Equal(1, entry.DeletedByUserId);
        Contains("\"group\":\"lfp\"", entry.FileJson);
        Equal([s.ChapterId, s.SecondChapterId], RecycleBinService.Chapters(entry).Select(c => c.Id).Order());
        Empty(check.ChapterFiles);
        All(check.Chapters, c => NotNull(c.FileRemovedAt));
    }
    [Fact] public async Task Remove_chapter_moves_the_file_into_the_bin_and_records_it() {
        var s = Seed();
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default)); }
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        var entry = Single(check.RecycleBin);
        True(File.Exists(BinFile(entry)));
        Equal(RecycleReason.RemoveChapter, entry.Reason);
        Equal(2, RecycleBinService.Chapters(entry).Count);
        Empty(check.Chapters);
        Empty(check.ChapterFiles);
    }
    [Fact] public async Task Series_delete_with_files_bins_every_file_whatever_its_extension() {
        var s = Seed();
        var folder = Combine(_root, "Berserk");
        var others = new[] { Combine(folder, "Extra c999.cbz"), Combine(folder, "Berserk v02.cbr"), Combine(folder, "scans.zip"), Combine(folder, "notes.txt"), Combine(folder, "Extras", "Art", "poster.png"), Combine(folder, "cover.jpg"), Combine(folder, "ComicInfo.xml"), };
        foreach (var path in others) { Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllText(path, GetFileName(path)); }
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default)); }
        False(Directory.Exists(folder));
        using var check = _db.NewContext();
        Empty(check.Series);
        var entries = check.RecycleBin.OrderBy(e => e.Id).ToList();
        Equal(others.Length + 1, entries.Count);
        All(entries, e => { Equal(RecycleReason.SeriesDelete, e.Reason); True(File.Exists(BinFile(e))); });
        Equal(others.Select(p => GetRelativePath(_root, p)).Append(s.RelativePath).Order(), entries.Select(e => e.RelativePath).Order());
        NotNull(Single(entries, e => e.ChapterFileId == s.FileId).FileJson);
    }
    [Fact] public async Task Series_delete_removes_a_cover_maki_wrote_instead_of_binning_it() {
        var s = Seed();
        var folder = Combine(_root, "Berserk");
        var cover = Combine(folder, "cover.jpg");
        File.WriteAllText(cover, "maki cover");
        var record = Combine(new AppPaths(_configDir).MediaCoverDir, s.SeriesId.ToString(), "library-cover.sha256");
        Directory.CreateDirectory(GetDirectoryName(record)!);
        File.WriteAllText(record, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(cover))));
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default)); }
        False(Directory.Exists(folder));
        using var check = _db.NewContext();
        Equal(s.RelativePath, Single(check.RecycleBin).RelativePath);
    }
    [Fact] public async Task Series_delete_keeps_the_folder_when_a_file_arrives_mid_delete() {
        var s = Seed();
        var late = Combine(_root, "Berserk", "Berserk v03.cbz");
        var mover = new ScriptedMover((source, _) => { if (source == s.Absolute) { File.WriteAllText(late, "late"); } return null; });
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, mover), default)); }
        Equal("late", File.ReadAllText(late));
        using var check = _db.NewContext();
        True(File.Exists(BinFile(Single(check.RecycleBin))));
    }
    [Fact] public async Task Series_delete_leaves_a_file_another_series_claims() {
        var s = Seed();
        _db.Do(seed =>
{
var other = new Series { Title = "Other", SortTitle = "other", FolderName = "Other", RootFolderId = seed.RootFolders.Single().Id };
            seed.Series.Add(other);
            seed.SaveChanges();
            seed.ChapterFiles.Add(new ChapterFile { SeriesId = other.Id, RelativePath = s.RelativePath, SourceName = "Manual", DateAdded = DateTime.UtcNow });
});
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default)); }
        Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
    }
    [Fact] public async Task Restore_puts_the_file_back_and_relinks_its_chapters() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        int entryId;
        using (var db = _db.NewContext()) { entryId = db.RecycleBin.Single().Id; var result = await Bin(db).RestoreAsync(entryId, default); Equal(RecycleBinService.RestoreStatus.Linked, result.Status); Equal(2, result.ChaptersLinked); }
        Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        var file = Single(check.ChapterFiles);
        Equal(s.RelativePath, file.RelativePath);
        Equal("lfp", file.Group);
        True(file.Trusted);
        Equal(200, file.PageCount);
        All(check.Chapters, c => { Equal(file.Id, c.ChapterFileId); Null(c.FileRemovedAt); });
        var scan = Single(check.HealthScans);
        Equal(s.SeriesId, scan.SeriesId);
    }
    [Fact] public async Task A_restore_whose_entry_a_purge_takes_mid_move_still_relinks() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        var mover = new ScriptedMover((_, _) => { using var other = _db.NewContext(); other.RecycleBin.ExecuteDelete(); return null; });
        using (var db = _db.NewContext()) { var result = await Bin(db, mover).RestoreAsync(db.RecycleBin.Single().Id, default); Equal(RecycleBinService.RestoreStatus.Linked, result.Status); }
        Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        var file = Single(check.ChapterFiles);
        All(check.Chapters, c => Equal(file.Id, c.ChapterFileId));
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_after_a_rename_goes_into_the_series_current_folder(bool nameReused) {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        var renamed = Combine(_root, "Berserk (1989)");
        Directory.Move(Combine(_root, "Berserk"), renamed);
        _db.Do(db =>
{
db.Series.Single().FolderName = "Berserk (1989)";
            if (nameReused) {
                db.Series.Add(new Series { Title = "Berserk Remake", SortTitle = "berserk remake", FolderName = "Berserk", RootFolderId = db.RootFolders.Single().Id });
                Directory.CreateDirectory(Combine(_root, "Berserk"));
            }
});
        using (var db = _db.NewContext()) { var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default); Equal(RecycleBinService.RestoreStatus.Linked, result.Status); }
        Equal("volume one", File.ReadAllText(Combine(renamed, "Berserk v01.cbz")));
        Equal(nameReused, Directory.Exists(Combine(_root, "Berserk")));
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk v01.cbz"), Single(check.ChapterFiles).RelativePath);
    }
    [Fact] public async Task Restore_after_a_rename_falls_back_to_the_stored_path_when_the_new_name_is_taken() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        var renamed = Combine(_root, "Berserk (1989)");
        Directory.Move(Combine(_root, "Berserk"), renamed);
        File.WriteAllText(Combine(renamed, "Berserk v01.cbz"), "a new download");
        _db.Do(db => db.Series.Single().FolderName = "Berserk (1989)");
        using (var db = _db.NewContext()) { var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default); Equal(RecycleBinService.RestoreStatus.Linked, result.Status); }
        Equal("volume one", File.ReadAllText(s.Absolute));
        Equal("a new download", File.ReadAllText(Combine(renamed, "Berserk v01.cbz")));
        using var check = _db.NewContext();
        Equal(s.RelativePath, Single(check.ChapterFiles).RelativePath);
    }
    [Maki.Core.Tests.FileSymlinkFact]
    public async Task A_binned_link_whose_target_is_gone_can_still_be_restored() {
        var s = Seed();
        var target = Combine(_configDir, "elsewhere.cbz");
        File.WriteAllText(target, "elsewhere");
        File.Delete(s.Absolute);
        True(Maki.Core.Tests.TestLinks.TryLinkFile(s.Absolute, target));
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        File.Delete(target);
        using (var db = _db.NewContext()) {
            var list = IsType<OkObjectResult>(await new RecycleBinController(db, Bin(db), _settings, Loc).List(default));
            False(Single(IsType<RecycleBinController.BinDto>(list.Value).Entries).Missing);
            var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default);
            NotEqual(RecycleBinService.RestoreStatus.FileMissing, result.Status);
        }
        NotNull(new FileInfo(s.Absolute).LinkTarget);
    }
    [Fact] public async Task Restore_refuses_when_something_now_sits_at_the_original_path() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        File.WriteAllText(s.Absolute, "a new download");
        using (var db = _db.NewContext()) { var api = new RecycleBinController(db, Bin(db), _settings, Loc); var result = await api.Restore(db.RecycleBin.Single().Id, default); IsType<ConflictObjectResult>(result); Equal("error.recycleBin.targetExists", Code(result)); }
        Equal("a new download", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Equal("volume one", File.ReadAllText(BinFile(Single(check.RecycleBin))));
    }
    [Fact] public async Task Restore_of_a_removed_chapter_puts_the_file_back_unlinked() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default); }
        using (var db = _db.NewContext()) { var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default); Equal(RecycleBinService.RestoreStatus.Unlinked, result.Status); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.ChapterFiles);
        Empty(check.RecycleBin);
        Null(Single(check.HealthScans).SeriesId);
    }
    [Fact] public async Task Restore_after_the_series_is_gone_recreates_the_folder_and_leaves_the_file_unlinked() {
        var s = Seed();
        using (var db = _db.NewContext()) { await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default); }
        False(File.Exists(s.Absolute));
        using (var db = _db.NewContext()) { var entry = db.RecycleBin.Single(); Equal(RecycleBinService.RestoreStatus.Unlinked, (await Bin(db).RestoreAsync(entry.Id, default)).Status); }
        Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.ChapterFiles);
        Empty(check.RecycleBin);
    }
    [Fact] public async Task Housekeeping_purges_bin_entries_past_retention() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        var freshPath = Combine(_root, "Berserk", "Berserk v02.cbz");
        File.WriteAllText(freshPath, "volume two");
        File.SetLastWriteTimeUtc(freshPath, DateTime.UtcNow.AddYears(-2));
        string oldBin, freshBin;
        using (var db = _db.NewContext()) {
            var old = db.RecycleBin.Single();
            old.DeletedAtUtc = DateTime.UtcNow.AddDays(-15);
            oldBin = BinFile(old);
            var series = db.Series.Include(x => x.RootFolder).Single();
            var bin = Bin(db);
            var fresh = bin.Record(series, _root, Combine("Berserk", "Berserk v02.cbz"), freshPath, null, [], RecycleReason.DeleteFile);
            db.SaveChanges();
            True(await bin.MoveInAsync(fresh, default));
            freshBin = BinFile(fresh);
        }
        using (var db = _db.NewContext()) {
            var job = new HousekeepingJob(db, new AppPaths(_configDir), new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance), new UpscaleCache(new AppPaths(_configDir), _settings, NullLogger<UpscaleCache>.Instance), NullLogger<HousekeepingJob>.Instance);
            await job.Execute(new TestJobContext());
        }
        False(File.Exists(oldBin));
        True(File.Exists(freshBin));
        using var check = _db.NewContext();
        Equal(freshBin, BinFile(Single(check.RecycleBin)));
    }
    [Fact] public async Task A_move_reported_as_failed_that_happened_counts_as_binned() {
        var s = Seed();
        var mover = new ScriptedMover((source, target) => { if (GetFileName(source).StartsWith(".maki-bin-probe", Ordinal)) { return null; } File.Move(source, target); return new MoveOutcome(MoveResult.Failed, new IOException("retransmitted")); });
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Deleted); }
        using var check = _db.NewContext();
        True(File.Exists(BinFile(Single(check.RecycleBin))));
        Empty(check.ChapterFiles);
    }
    [Fact] public async Task A_move_that_could_not_tell_whether_the_source_went_is_not_counted_as_binned() {
        var s = Seed();
        var mover = new ScriptedMover((source, target) => { if (GetFileName(source).StartsWith(".maki-bin-probe", Ordinal)) { return null; } File.Move(source, target); return new MoveOutcome(MoveResult.Failed, new IOException("lstat failed with errno 5"), Indeterminate: true); });
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default)); Equal(0, IsType<ChapterFileDeletion.Result>(result.Value).Deleted); }
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        Single(check.ChapterFiles);
    }
    [Fact] public async Task The_orphan_sweep_keeps_a_bin_file_whose_entry_spells_its_path_differently() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        string binFile = "";
        _db.Do(db =>
{
var entry = db.RecycleBin.Single(); binFile = BinFile(entry); entry.BinPath = entry.BinPath[..(entry.BinPath.LastIndexOf('-') + 1)] + "Berserk v01\u0301.cbz";
});
        File.SetLastWriteTimeUtc(binFile, DateTime.UtcNow.AddYears(-2));
        using (var db = _db.NewContext()) { await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        True(File.Exists(binFile));
    }
    [Fact] public async Task A_bin_folder_a_purge_removes_before_the_move_is_made_again() {
        var s = Seed();
        var swept = false;
        var mover = new ScriptedMover((source, target) => { if (source == s.Absolute && !swept) { swept = true; Directory.Delete(GetDirectoryName(target)!); } return null; });
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default)); Equal(0, IsType<ChapterFileDeletion.Result>(result.Value).Failed); }
        True(swept);
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Equal("volume one", File.ReadAllText(BinFile(Single(check.RecycleBin))));
    }
    [Fact] public async Task A_purge_with_retention_zero_leaves_an_entry_that_was_just_recorded() {
        var s = Seed();
        _settings.Set(SettingKeys.RecycleBinRetentionDays, "0");
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        using (var db = _db.NewContext()) { await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        using (var db = _db.NewContext()) { var entry = Single(db.RecycleBin); entry.DeletedAtUtc = DateTime.UtcNow.AddMinutes(-10); db.SaveChanges(); await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default); }
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
    }
    [Fact] public async Task A_failed_move_whose_entry_a_purge_already_took_still_keeps_the_rows() {
        var s = Seed();
        var mover = new ScriptedMover((source, _) => { if (GetFileName(source).StartsWith(".maki-bin-probe", Ordinal)) { return null; } using var other = _db.NewContext(); other.RecycleBin.ExecuteDelete(); return new MoveOutcome(MoveResult.Failed, new IOException("locked")); });
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Failed); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        Single(check.ChapterFiles);
        All(check.Chapters, c => Equal(s.FileId, c.ChapterFileId));
    }
    [Fact] public async Task A_file_with_a_name_at_the_length_limit_still_bins_and_restores_under_its_name() {
        var s = Seed();
        var name = new string('x', 247) + ".cbz";
        var relative = Combine("Berserk", name);
        var absolute = Combine(_root, relative);
        File.WriteAllText(absolute, "long");
        _db.Do(seed =>
{
var file = new ChapterFile { SeriesId = s.SeriesId, RelativePath = relative, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(file);
            seed.SaveChanges();
            seed.Chapters.Single(c => c.Id == s.SecondChapterId).ChapterFileId = file.Id;
            seed.Chapters.Single(c => c.Id == s.ChapterId).ChapterFileId = null;
});
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.SecondChapterId], Deletion(db), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Deleted); }
        False(File.Exists(absolute));
        using (var db = _db.NewContext()) {
            var entry = db.RecycleBin.Single();
            var binName = GetFileName(entry.BinPath);
            True(UTF8.GetByteCount(binName) <= 255);
            EndsWith(".cbz", binName);
            Equal(relative, entry.RelativePath);
            Equal("long", File.ReadAllText(BinFile(entry)));
            await Bin(db).RestoreAsync(entry.Id, default);
        }
        Equal("long", File.ReadAllText(absolute));
    }
    [Theory] [InlineData("short.cbz", 20, "short.cbz")]
    [InlineData("abcdefghij.cbz", 10, "abcdef.cbz")]
    [InlineData("éééé.cbz", 9, "éé.cbz")]
    public void Fit_shortens_the_stem_by_utf8_bytes_and_keeps_the_extension(string name, int max, string expected) => Equal(expected, RecycleBin.Fit(name, max));
    [Fact] public async Task A_bin_on_another_volume_refuses_the_delete_and_touches_nothing() {
        var s = Seed();
        using (var db = _db.NewContext()) { var result = await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default); Equal("error.recycleBin.crossVolume", Code(result)); True(OffersPermanent(result)); }
        using (var db = _db.NewContext()) { var result = await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, CrossVolume()), default); Equal("error.recycleBin.crossVolume", Code(result)); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Single(check.Series);
        Single(check.ChapterFiles);
        Empty(check.RecycleBin);
        All(check.Chapters, c => Null(c.FileRemovedAt));
        Empty(Directory.EnumerateFiles(Combine(_root, "Berserk"), ".maki-bin-probe*"));
    }
    private static bool OffersPermanent(IActionResult result) => (result as ObjectResult)?.Value?.GetType().GetProperty("permanentDeleteAvailable")?.GetValue(((ObjectResult)result).Value) is true;
    [Fact] public async Task A_refused_bin_offers_a_permanent_delete_that_works() {
        var s = Seed();
        using (var db = _db.NewContext()) { var refused = await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default); True(OffersPermanent(refused)); }
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default, permanent: true)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Deleted); }
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        Empty(check.ChapterFiles);
        All(check.Chapters, c => NotNull(c.FileRemovedAt));
    }
    [Fact] public async Task A_series_delete_can_go_permanent_when_the_bin_is_unavailable() {
        var s = Seed();
        var extra = Combine(_root, "Berserk", "notes.txt");
        File.WriteAllText(extra, "notes");
        Directory.CreateDirectory(Combine(_root, ".maki-trash"));
        File.WriteAllText(Combine(_root, ".maki-trash", "bin"), "in the way");
        using (var db = _db.NewContext()) { var refused = await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default); Equal("error.recycleBin.unavailable", Code(refused)); True(OffersPermanent(refused)); }
        True(File.Exists(s.Absolute));
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default, permanent: true)); }
        False(Directory.Exists(Combine(_root, "Berserk")));
        using var check = _db.NewContext();
        Empty(check.Series);
        Empty(check.RecycleBin);
    }
    [Fact] public async Task A_move_that_fails_leaves_the_file_and_its_rows_where_they_were() {
        var s = Seed();
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, FailingMoves()), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Failed); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
        Single(check.ChapterFiles);
        All(check.Chapters, c => Equal(s.FileId, c.ChapterFileId));
    }
    [Fact] public async Task A_series_delete_whose_move_fails_keeps_the_file_and_its_folder() {
        var s = Seed();
        using (var db = _db.NewContext()) { NoContentRes(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, FailingMoves()), default)); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
    }
    private sealed class SaveBudgetDbContext(DbContextOptions<MakiDbContext> options, int saves) : MakiDbContext(options) {
        private int _left = saves;
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => _left-- > 0 ? base.SaveChangesAsync(cancellationToken) : throw new InvalidOperationException("Simulated save failure");
    }
    [Fact] public async Task A_save_failing_after_the_move_leaves_the_file_recorded_in_the_bin_and_restorable() {
        var s = Seed();
        using (var failing = new SaveBudgetDbContext(_db.Options, saves: 1)) { await ThrowsAsync<InvalidOperationException>(() => Chapters(failing).DeleteFiles([s.ChapterId], Deletion(failing), default)); }
        RecycleBinEntry entry;
        using (var db = _db.NewContext()) { entry = db.RecycleBin.Single(); True(File.Exists(BinFile(entry))); False(File.Exists(s.Absolute)); Single(db.ChapterFiles); Equal(RecycleBinService.RestoreStatus.Linked, (await Bin(db).RestoreAsync(entry.Id, default)).Status); }
        True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Equal(s.FileId, Single(check.ChapterFiles).Id);
        Empty(check.RecycleBin);
    }
    [Fact] public async Task A_restore_whose_move_fails_keeps_the_file_in_the_bin() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        using (var db = _db.NewContext()) { var result = await Bin(db, FailingMoves()).RestoreAsync(db.RecycleBin.Single().Id, default); Equal(RecycleBinService.RestoreStatus.Failed, result.Status); }
        False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        True(File.Exists(BinFile(Single(check.RecycleBin))));
    }
    [Fact] public async Task Delete_and_empty_leave_a_fresh_entry_whose_file_is_still_moving() {
        var s = Seed();
        _db.Do(db =>
{
var series = db.Series.Include(x => x.RootFolder).Single(); Bin(db).Record(series, _root, s.RelativePath, s.Absolute, null, [], RecycleReason.DeleteFile);
});
        using (var db = _db.NewContext()) {
            var entry = db.RecycleBin.Single();
            var api = new RecycleBinController(db, Bin(db), _settings, Loc);
            var deleted = await api.Delete(entry.Id, default);
            IsType<ConflictObjectResult>(deleted);
            Equal("error.recycleBin.stillMoving", Code(deleted));
            var emptied = IsType<OkObjectResult>(await api.EmptyBin(default));
            Equal(1, emptied.Value?.GetType().GetProperty("failed")?.GetValue(emptied.Value));
        }
        using var check = _db.NewContext();
        Single(check.RecycleBin);
    }
    [Fact] public async Task A_bin_delete_whose_entry_a_restore_already_took_is_no_error() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default); }
        using (var db = _db.NewContext()) {
            var entry = db.RecycleBin.Single();
            entry.DeletedAtUtc = DateTime.UtcNow.AddMinutes(-10);
            db.SaveChanges();
            using (var other = _db.NewContext()) { other.RecycleBin.ExecuteDelete(); }
            Equal(RecycleBinService.DeleteStatus.Deleted, await Bin(db).DeleteAsync(entry, default));
        }
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
    }
    [Fact] public async Task Delete_permanently_and_empty_remove_the_files() {
        var s = Seed();
        using (var db = _db.NewContext()) { await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default); }
        string binFile = "";
        using (var db = _db.NewContext()) { var entry = db.RecycleBin.Single(); binFile = BinFile(entry); var api = new RecycleBinController(db, Bin(db), _settings, Loc); NoContentRes(await api.Delete(entry.Id, default)); IsType<OkObjectResult>(await api.EmptyBin(default)); }
        False(File.Exists(binFile));
        using var check = _db.NewContext();
        Empty(check.RecycleBin);
    }
}
