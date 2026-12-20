using Maki.Core.Tests;
namespace Maki.Api.Tests;
public sealed class SeriesFilesControllerTests : IDisposable {
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly string _temp = Combine(GetTempPath(), "maki-move-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() {
        _db.Dispose();
        if (Directory.Exists(_temp)) { Directory.Delete(_temp, recursive: true); }
    }
    private SeriesController Controller(MakiDbContext db, MakiPermission permissions = MakiPermission.Admin, ICurrentUser? currentUser = null) {
        var user = currentUser ?? new TestCurrentUser(1, permissions: permissions);
        return new(localizer: Loc, db: db, coverService: null!, chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: null!, downloadBatches: null!, appSettings: null!, kavitaScans: new KavitaScanService(
                new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(), _db.ScopeFactory(),
                NullLogger<KavitaScanService>.Instance),
            scrobbler: null!,
            stats: null!,
            mangaBakaStore: null!,
            similarSeries: null!,
            recommendationFeedback: null!,
            readingProfiles: null!,
            readingTimeEstimates: null!,
            sourceAvailability: null!,
            currentUser: user,
            userSettings: new UserSettingsService(db, user),
            notifications: null!,
            locales: null!,
            logger: NullLogger<SeriesController>.Instance);
    }
    private sealed class GrantedRootUser(int userId, MakiPermission permissions, params int[] rootFolderIds) : ICurrentUser {
        public bool IsAuthenticated => true;
        public int UserId => userId;
        public string UserName => "u";
        public MakiPermission Permissions => permissions;
        public bool AllRootFolders => false;
        public IReadOnlySet<int> RootFolderIds => rootFolderIds.ToHashSet();
        public string MaxContentRating => "erotica";
    }
    private (int SeriesId, int FromId, int ToId, string From, string To) SeedTwoFolderSeries(string toRoot) {
        var from = Combine(_temp, "a");
        _db.SeedUser("admin");
        using var db = _db.NewContext();
        var fromRoot = new RootFolder { Path = from };
        var destination = new RootFolder { Path = toRoot };
        db.RootFolders.AddRange(fromRoot, destination);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = fromRoot.Id };
        db.Series.Add(series);
        db.SaveChanges();
        foreach (var relative in new[] { Combine("Berserk", "Berserk Ch.1.cbz"), Combine("Old Berserk", "Berserk Ch.2.cbz") }) {
            Write(Combine(from, relative));
            db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = relative, DateAdded = DateTime.UtcNow });
        }
        db.SaveChanges();
        Write(Combine(from, "Old Berserk", "not tracked.cbz"));
        return (series.Id, fromRoot.Id, destination.Id, from, toRoot);
    }
    private static string? Code(IActionResult result) { var body = BadReq(result).Value; return (string?)body!.GetType().GetProperty("code")!.GetValue(body); }
    private static void Write(string path) { Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllText(path, "cbz"); }
    [Fact] public async Task Move_takes_the_own_folder_whole_but_only_tracked_files_from_another() {
        var (seriesId, _, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        using var db = _db.NewContext(userId: 1);
        IsType<OkObjectResult>(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default));
        False(Directory.Exists(Combine(from, "Berserk")));
        True(File.Exists(Combine(to, "Berserk", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(to, "Old Berserk", "Berserk Ch.2.cbz")));
        False(File.Exists(Combine(from, "Old Berserk", "Berserk Ch.2.cbz")));
        True(File.Exists(Combine(from, "Old Berserk", "not tracked.cbz")));
        False(File.Exists(Combine(to, "Old Berserk", "not tracked.cbz")));
        using var check = _db.NewContext();
        Equal(toId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    private SeriesMoveService MoveService(MakiDbContext db) => new(db, new TestCurrentUser(1, permissions: MakiPermission.Admin), new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(), _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), NullLogger.Instance);
    [Fact] public async Task Move_acts_on_the_folder_the_series_has_once_it_holds_the_lock() {
        var (seriesId, _, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        using var db = _db.NewContext(userId: 1);
        Equal("Berserk", db.Series.Single(s => s.Id == seriesId).FolderName);
        _db.Do(other =>
{
other.Series.Single(s => s.Id == seriesId).FolderName = "Berserk (1989)";
            foreach (var file in other.ChapterFiles.Where(f => f.SeriesId == seriesId && f.RelativePath.StartsWith("Berserk")).ToList()) { file.RelativePath = Combine("Berserk (1989)", GetFileName(file.RelativePath)); }
});
        Directory.Move(Combine(from, "Berserk"), Combine(from, "Berserk (1989)"));
        Write(Combine(from, "Berserk (1989)", "cover.cbz"));
        var result = await MoveService(db).MoveAsync(seriesId, toId, moveFiles: true, default);
        True(result.Succeeded);
        True(File.Exists(Combine(to, "Berserk (1989)", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(to, "Berserk (1989)", "cover.cbz")));
        False(Directory.Exists(Combine(from, "Berserk (1989)")));
    }
    [Fact] public async Task Move_of_a_series_deleted_meanwhile_is_not_found() {
        var (seriesId, _, toId, _, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        using var db = _db.NewContext(userId: 1);
        NotNull(db.Series.Single(s => s.Id == seriesId));
        using (var other = _db.NewContext()) { other.ChapterFiles.Where(f => f.SeriesId == seriesId).ExecuteDelete(); other.Series.Where(s => s.Id == seriesId).ExecuteDelete(); }
        var result = await MoveService(db).MoveAsync(seriesId, toId, moveFiles: true, default);
        Equal(SeriesMoveFailure.NotFound, result.Failure);
    }
    [NotWindowsFact]
    public async Task A_failed_second_folder_puts_the_first_back() {
        var deep = Combine(_temp, Combine(Enumerable.Range(0, 20).Select(i => new string((char)('a' + i), 200)).ToArray()));
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(deep);
        Directory.CreateDirectory(to);
        var longName = new string('x', 240) + ".cbz";
        _db.Do(db =>
{
var relative = Combine("Old Berserk", longName);
            Write(Combine(from, relative));
            db.ChapterFiles.Add(new ChapterFile { SeriesId = seriesId, RelativePath = relative, DateAdded = DateTime.UtcNow });
});
        using var context = _db.NewContext(userId: 1);
        Equal(500, IsAssignableFrom<ObjectResult>(await Controller(context).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default)).StatusCode);
        True(File.Exists(Combine(from, "Berserk", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(from, "Old Berserk", "Berserk Ch.2.cbz")));
        True(File.Exists(Combine(from, "Old Berserk", longName)));
        False(Directory.Exists(Combine(to, "Berserk")));
        using var check = _db.NewContext();
        Equal(fromId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    [Fact] public async Task Move_refuses_a_destination_root_the_caller_has_no_grant_for() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        using var db = _db.NewContext(userId: 1);
        var user = new GrantedRootUser(1, MakiPermission.EditMetadata, fromId);
        BadReq(await Controller(db, currentUser: user).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default));
        True(File.Exists(Combine(from, "Berserk", "Berserk Ch.1.cbz")));
        False(File.Exists(Combine(to, "Berserk", "Berserk Ch.1.cbz")));
        using var check = _db.NewContext();
        Equal(fromId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    [Fact] public async Task Move_refuses_a_series_folder_with_a_nested_link() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        var outside = Combine(_temp, "outside");
        Write(Combine(outside, "Berserk Ch.3.cbz"));
        var link = Combine(from, "Berserk", "Extras", "linked");
        Directory.CreateDirectory(GetDirectoryName(link)!);
        True(TestLinks.TryLinkDirectory(link, outside));
        try {
            using var db = _db.NewContext(userId: 1);
            Equal("error.series.folderContainsLinks", Code(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default)));
            True(File.Exists(Combine(from, "Berserk", "Berserk Ch.1.cbz")));
            True(File.Exists(Combine(link, "Berserk Ch.3.cbz")));
            False(Directory.Exists(Combine(to, "Berserk")));
            using var check = _db.NewContext();
            Equal(fromId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
        } finally { TestLinks.UnlinkDirectory(link); }
    }
    [Fact] public async Task Move_refuses_a_series_folder_that_is_itself_a_link() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        var outside = Combine(_temp, "outside");
        var seriesFolder = Combine(from, "Berserk");
        Directory.Move(seriesFolder, outside);
        True(TestLinks.TryLinkDirectory(seriesFolder, outside));
        try {
            using var db = _db.NewContext(userId: 1);
            Equal("error.series.folderContainsLinks", Code(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default)));
            True(File.Exists(Combine(outside, "Berserk Ch.1.cbz")));
            False(Directory.Exists(Combine(to, "Berserk")));
            using var check = _db.NewContext();
            Equal(fromId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
        } finally { TestLinks.UnlinkDirectory(seriesFolder); }
    }
    private sealed class ThrowOnceDbContext(DbContextOptions<MakiDbContext> options, DataScope? scope) : MakiDbContext(options, scope) {
        private bool _armed = true;
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default) {
            if (_armed) { _armed = false; throw new InvalidOperationException("simulated save failure"); }
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        }
    }
    [Fact] public async Task Move_undoes_the_file_moves_when_the_save_after_the_loop_fails() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        var scope = new DataScope();
        scope.SetUser(1, allRootFolders: true);
        using var db = new ThrowOnceDbContext(_db.Options, scope);
        Equal(500, IsAssignableFrom<ObjectResult>(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default)).StatusCode);
        True(File.Exists(Combine(from, "Berserk", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(from, "Old Berserk", "Berserk Ch.2.cbz")));
        False(Directory.Exists(Combine(to, "Berserk")));
        False(File.Exists(Combine(to, "Old Berserk", "Berserk Ch.2.cbz")));
        using var check = _db.NewContext();
        Equal(fromId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    [Fact] public async Task Move_succeeds_on_retry_after_a_rolled_back_save_failure() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        var scope = new DataScope();
        scope.SetUser(1, allRootFolders: true);
        using var db = new ThrowOnceDbContext(_db.Options, scope);
        var controller = Controller(db);
        Equal(500, IsAssignableFrom<ObjectResult>(await controller.Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default)).StatusCode);
        False(Directory.Exists(Combine(to, "Old Berserk")));
        IsType<OkObjectResult>(await controller.Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default));
        True(File.Exists(Combine(to, "Berserk", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(to, "Old Berserk", "Berserk Ch.2.cbz")));
        using var check = _db.NewContext();
        Equal(toId, check.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    [Fact] public async Task Move_carries_the_health_rows_so_a_following_scan_raises_no_duplicate() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        using (var seed = _db.NewContext()) {
            foreach (var chapterFile in seed.ChapterFiles.Where(f => f.SeriesId == seriesId).ToList()) {
                var path = Combine(from, chapterFile.RelativePath);
                File.Delete(path);
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) {
                    using var entry = zip.CreateEntry("ComicInfo.xml").Open();
                    entry.Write(UTF8.GetBytes($"<ComicInfo><Title>{chapterFile.Id}</Title></ComicInfo>"));
                }
                chapterFile.Size = new FileInfo(path).Length;
                var row = new HealthFile { RootFolderId = fromId, SeriesId = seriesId, ChapterFileId = chapterFile.Id, RelativePath = chapterFile.RelativePath };
                seed.HealthFiles.Add(row);
                seed.SaveChanges();
                await new HealthScanService(seed).AnalyzeAsync(row, from, true, default, 0, verify: true);
            }
        }
        using var db = _db.NewContext(userId: 1);
        IsType<OkObjectResult>(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default));
        using (var check = _db.NewContext()) {
            Equal([toId, toId], check.HealthFiles.Select(f => f.RootFolderId).ToList());
            var scan = new HealthScan { Verify = true };
            check.HealthScans.Add(scan);
            check.SaveChanges();
            await new HealthScanService(check).RunAsync(scan, default);
        }
        using var after = _db.NewContext();
        Equal(2, after.HealthFiles.Count(f => !f.Removed && f.RootFolderId == toId));
        DoesNotContain(after.HealthFiles, f => f.RootFolderId == fromId && f.SeriesId == seriesId);
        DoesNotContain(after.HealthFindings, f => f.Kind == "duplicate" && f.State == "open");
    }
    [Fact] public async Task Relink_refuses_deleting_superseded_files_without_delete_permission() {
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext(userId: 1);
        IsType<ForbidResult>(await Controller(db, MakiPermission.EditMetadata).Relink(seriesId, new SeriesController.RelinkRequest(null, null, DeleteSuperseded: true, ["Series/a.cbz"]), default));
    }
    [Fact] public async Task Relink_refuses_while_a_download_for_the_series_is_in_flight() {
        var seriesId = _db.SeedSeries();
        _db.Do(seed =>
{
seed.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, Status = QueueStatus.Downloading });
});
        using var db = _db.NewContext(userId: 1);
        Equal(409, IsAssignableFrom<ObjectResult>(await Controller(db).Relink(seriesId, new SeriesController.RelinkRequest(null, null, DeleteSuperseded: false), default)).StatusCode);
    }
    [Fact] public async Task Relink_waits_for_the_series_lock() {
        var seriesId = _db.SeedSeries();
        _db.Do(seed =>
{
seed.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, Status = QueueStatus.Downloading });
});
        using var db = _db.NewContext(userId: 1);
        Task<IActionResult> relink;
        using (await SeriesLocks.SeriesAsync(seriesId, default)) {
            relink = Controller(db).Relink(seriesId, new SeriesController.RelinkRequest(null, null, DeleteSuperseded: false), default);
            await Wait.UntilAsync(() => relink.IsCompleted || SeriesLocks.SeriesUsers(seriesId) >= 2, "the relink never asked for the series lock");
            False(relink.IsCompleted);
        }
        Equal(409, IsAssignableFrom<ObjectResult>(await relink).StatusCode);
    }
    private static SeriesFilesSummaryDto Summary(IActionResult result) => Ok<SeriesFilesSummaryDto>(result);
    [Fact] public async Task Files_summary_matches_the_listing_and_rewalks_only_when_the_records_change() {
        var (seriesId, _, _, from, _) = SeedTwoFolderSeries(Combine(_temp, "b"));
        var cache = new MemoryCache(new MemoryCacheOptions());
        using var db = _db.NewContext(userId: 1);
        Equal(new SeriesFilesSummaryDto(3, 3), Summary(await Controller(db).FilesSummary(seriesId, cache, default)));
        _db.Do(seed =>
{
var file = seed.ChapterFiles.Single(f => f.SeriesId == seriesId && f.RelativePath.StartsWith("Berserk"));
            seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, ChapterFileId = file.Id });
});
        Equal(new SeriesFilesSummaryDto(3, 2), Summary(await Controller(db).FilesSummary(seriesId, cache, default)));
        var dropped = Combine("Berserk", "Berserk Ch.3.cbz");
        Write(Combine(from, dropped));
        Equal(new SeriesFilesSummaryDto(3, 2), Summary(await Controller(db).FilesSummary(seriesId, cache, default)));
        _db.Do(seed =>
{
seed.ChapterFiles.Add(new ChapterFile { SeriesId = seriesId, RelativePath = dropped, DateAdded = DateTime.UtcNow });
});
        Equal(new SeriesFilesSummaryDto(4, 3), Summary(await Controller(db).FilesSummary(seriesId, cache, default)));
    }
    [Fact] public async Task The_full_listing_refreshes_the_summary_walk() {
        var (seriesId, _, _, from, _) = SeedTwoFolderSeries(Combine(_temp, "b"));
        var cache = new MemoryCache(new MemoryCacheOptions());
        using var db = _db.NewContext(userId: 1);
        Equal(3, Summary(await Controller(db).FilesSummary(seriesId, cache, default)).Count);
        Write(Combine(from, "Berserk", "Berserk Ch.9.cbz"));
        var listing = await Controller(db).Files(seriesId, new UpgradeEvaluationService(db, TestQuality.Create()), cache, default);
        var files = IsAssignableFrom<IEnumerable<SeriesFileDto>>(IsType<OkObjectResult>(listing).Value).ToList();
        var summary = Summary(await Controller(db).FilesSummary(seriesId, cache, default));
        Equal(files.Count, summary.Count);
        Equal(files.Count(f => f.OnDisk && f.Status != "linked"), summary.UnlinkedOnDisk);
        Equal(4, summary.Count);
    }
    [Fact] public async Task A_file_backing_an_unnumbered_chapter_counts_as_linked() {
        var (seriesId, _, _, _, _) = SeedTwoFolderSeries(Combine(_temp, "b"));
        _db.Do(seed =>
{
var file = seed.ChapterFiles.Single(f => f.SeriesId == seriesId && f.RelativePath.StartsWith("Berserk"));
            seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = null, IsOneShot = true, ChapterFileId = file.Id });
});
        var cache = new MemoryCache(new MemoryCacheOptions());
        using var db = _db.NewContext(userId: 1);
        Equal(new SeriesFilesSummaryDto(3, 2), Summary(await Controller(db).FilesSummary(seriesId, cache, default)));
        var listing = await Controller(db).Files(seriesId, new UpgradeEvaluationService(db, TestQuality.Create()), cache, default);
        var files = IsAssignableFrom<IEnumerable<SeriesFileDto>>(IsType<OkObjectResult>(listing).Value).ToList();
        var linked = Single(files, f => f.RelativePath.StartsWith("Berserk"));
        Equal("linked", linked.Status);
        Empty(linked.MappedChapters);
    }
    [Fact] public async Task Move_refuses_a_root_where_another_series_already_owns_the_folder_name() {
        var (seriesId, _, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        _db.Do(seed =>
{
seed.Series.Add(new Series { Title = "Berserk (other)", SortTitle = "berserk", FolderName = "berserk", RootFolderId = toId, });
});
        using var db = _db.NewContext(userId: 1);
        IsType<ConflictObjectResult>(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default));
        True(Directory.Exists(Combine(from, "Berserk")));
        False(Directory.Exists(Combine(to, "Berserk")));
        using var verify = _db.NewContext();
        NotEqual(toId, verify.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
    [Fact] public async Task Move_without_files_refuses_a_root_where_another_series_owns_the_folder_name() {
        var (seriesId, _, toId, _, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(Combine(to, "Berserk"));
        _db.Do(seed =>
{
seed.Series.Add(new Series { Title = "Berserk (other)", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = toId, });
});
        using var db = _db.NewContext(userId: 1);
        IsType<ConflictObjectResult>(await Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId, MoveFiles: false), default));
    }
    [Fact] public async Task Move_rolls_the_files_back_when_a_series_takes_the_folder_name_mid_move() {
        var (seriesId, fromId, toId, from, to) = SeedTwoFolderSeries(Combine(_temp, "b"));
        Directory.CreateDirectory(to);
        Task<IActionResult> move;
        var held = await SeriesLocks.FolderNamesAsync(default);
        try {
            var db = _db.NewContext(userId: 1);
            move = Controller(db).Move(seriesId, new SeriesController.MoveSeriesRequest(toId), default);
            var moved = Combine(to, "Berserk");
            await Wait.UntilAsync(() => Directory.Exists(moved), "the move never moved the folder");
            using var seed = _db.NewContext();
            seed.Series.Add(new Series { Title = "Berserk (other)", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = toId, });
            seed.SaveChanges();
        } finally { held.Dispose(); }
        IsType<ConflictObjectResult>(await move);
        True(File.Exists(Combine(from, "Berserk", "Berserk Ch.1.cbz")));
        True(File.Exists(Combine(from, "Old Berserk", "Berserk Ch.2.cbz")));
        False(Directory.Exists(Combine(to, "Berserk")));
        using var verify = _db.NewContext();
        Equal(fromId, verify.Series.Single(s => s.Id == seriesId).RootFolderId);
    }
}
