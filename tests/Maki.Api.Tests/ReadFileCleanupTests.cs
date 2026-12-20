namespace Maki.Api.Tests;
public sealed class ReadFileCleanupTests : IDisposable {
    private static readonly DateTime Now = new(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    private readonly string _root = Combine(GetTempPath(), $"maki-cleanup-{Guid.NewGuid():N}");
    private int _bob;
    public ReadFileCleanupTests() { Directory.CreateDirectory(Combine(_root, "Series")); _bob = _db.SeedUser("bob"); }
    public void Dispose() {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) {
        }
    }
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private ReadFileCleanupService Service(MakiDbContext db) {
        var clock = new StoppedClock(Now);
        return new ReadFileCleanupService(db, new SettingsService(_db.ScopeFactory()), new ChapterFileDeletion(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), clock, TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance), clock, NullLogger<ReadFileCleanupService>.Instance);
    }
    private (int SeriesId, Dictionary<decimal, int> Chapters) Seed(ReadFileCleanup mode, params decimal[][] files) {
        var seriesId = _db.SeedSeries(configure: s => s.ReadFileCleanup = mode);
        using var db = _db.NewContext();
        db.RootFolders.First(r => r.Id == db.Series.First(s => s.Id == seriesId).RootFolderId).Path = _root;
        db.SaveChanges();
        var ids = new Dictionary<decimal, int>();
        for (var i = 0; i < files.Length; i++) {
            var relative = Combine("Series", $"f{i}.cbz");
            File.WriteAllText(Combine(_root, relative), "cbz");
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = relative, SourceName = "Test", DateAdded = Now.AddYears(-1) };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            foreach (var n in files[i]) {
                var chapter = new Chapter { SeriesId = seriesId, Number = n, ChapterFileId = file.Id };
                db.Chapters.Add(chapter);
                db.SaveChanges();
                ids[n] = chapter.Id;
            }
        }
        return (seriesId, ids);
    }
    private void Finish(int userId, int seriesId, int chapterId, int daysAgo, bool watched = false, int? reReadDaysAgo = null, bool reReadToEnd = true) {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapterId, Completed = true, Watched = watched, PageCount = reReadDaysAgo is null ? 0 : 10, PageIndex = reReadDaysAgo is null || !reReadToEnd ? 0 : 9, StartedAt = Now, UpdatedAt = Now.AddDays(-(reReadDaysAgo ?? daysAgo)), CompletedAt = Now.AddDays(-daysAgo), });
        db.SaveChanges();
    }
    private static readonly ReadFileCleanupService.Options On7 = new(true, 7, KeepLast: false);
    [Fact] public async Task A_chapter_is_due_only_once_every_reader_has_finished_it() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m], [3m]);
        Finish(1, seriesId, ch[1m], daysAgo: 10);
        Finish(_bob, seriesId, ch[1m], daysAgo: 3);
        Finish(1, seriesId, ch[2m], daysAgo: 10);
        using var db = _db.NewContext();
        var due = await Service(db).ScheduleAsync(seriesId, On7, default);
        Equal(Now.AddDays(-3).AddDays(7), Single(due).Value);
        Equal(ch[1m], due.Keys.Single());
    }
    [Fact] public async Task Keep_last_holds_back_each_readers_most_recent_finish() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m], [3m]);
        Finish(1, seriesId, ch[1m], daysAgo: 30);
        Finish(1, seriesId, ch[2m], daysAgo: 20);
        Finish(1, seriesId, ch[3m], daysAgo: 10);
        using var db = _db.NewContext();
        var due = await Service(db).ScheduleAsync(seriesId, On7 with { KeepLast = true }, default);
        Equal([ch[1m], ch[2m]], due.Keys.Order());
    }
    [Fact] public async Task A_chapter_re_read_to_its_end_today_keeps_its_file_and_keep_last() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m], [3m]);
        Finish(1, seriesId, ch[1m], daysAgo: 60, reReadDaysAgo: 0);
        Finish(1, seriesId, ch[2m], daysAgo: 40);
        Finish(1, seriesId, ch[3m], daysAgo: 30);
        using var db = _db.NewContext();
        var service = Service(db);
        var due = await service.ScheduleAsync(seriesId, On7, default);
        Equal(Now.AddDays(7), due[ch[1m]]);
        Equal(Now.AddDays(-33), due[ch[2m]]);
        var kept = await service.ScheduleAsync(seriesId, On7 with { KeepLast = true }, default);
        Equal([ch[2m], ch[3m]], kept.Keys.Order());
    }
    [Fact] public async Task A_chapter_merely_opened_today_stays_due_and_keep_last_stays_on_the_frontier() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m], [3m]);
        Finish(1, seriesId, ch[1m], daysAgo: 60, reReadDaysAgo: 0, reReadToEnd: false);
        Finish(1, seriesId, ch[2m], daysAgo: 40);
        Finish(1, seriesId, ch[3m], daysAgo: 30);
        using var db = _db.NewContext();
        var service = Service(db);
        var due = await service.ScheduleAsync(seriesId, On7, default);
        Equal(Now.AddDays(-53), due[ch[1m]]);
        var kept = await service.ScheduleAsync(seriesId, On7 with { KeepLast = true }, default);
        Equal([ch[1m], ch[2m]], kept.Keys.Order());
    }
    [Fact] public async Task A_watched_tick_does_not_make_a_file_due() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m]);
        Finish(1, seriesId, ch[1m], daysAgo: 30, watched: true);
        Finish(1, seriesId, ch[2m], daysAgo: 30);
        using var db = _db.NewContext();
        Equal(ch[2m], Single(await Service(db).ScheduleAsync(seriesId, On7, default)).Key);
    }
    [Fact] public async Task Keep_last_breaks_a_tied_finish_on_chapter_number() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m], [3m]);
        Finish(1, seriesId, ch[1m], daysAgo: 30);
        Finish(1, seriesId, ch[3m], daysAgo: 30);
        Finish(1, seriesId, ch[2m], daysAgo: 30);
        using var db = _db.NewContext();
        var due = await Service(db).ScheduleAsync(seriesId, On7 with { KeepLast = true }, default);
        Equal([ch[1m], ch[2m]], due.Keys.Order());
    }
    [Fact] public async Task A_volume_file_waits_for_every_chapter_on_it() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m, 2m]);
        Finish(1, seriesId, ch[1m], daysAgo: 30);
        using var db = _db.NewContext();
        Empty(await Service(db).ScheduleAsync(seriesId, On7, default));
        Finish(1, seriesId, ch[2m], daysAgo: 10);
        using var again = _db.NewContext();
        var due = await Service(again).ScheduleAsync(seriesId, On7, default);
        Equal(2, due.Count);
        All(due.Values, at => Equal(Now.AddDays(-10).AddDays(7), at));
    }
    [Theory] [InlineData(false, ReadFileCleanup.Default, false)]
    [InlineData(true, ReadFileCleanup.Default, true)]
    [InlineData(false, ReadFileCleanup.On, true)]
    [InlineData(true, ReadFileCleanup.Off, false)]
    public async Task Run_follows_the_switch_and_the_series_choice(bool globalOn, ReadFileCleanup mode, bool deletes) {
        _db.SetConfig((SettingKeys.ReadFileCleanupEnabled, globalOn ? "true" : "false"), (SettingKeys.ReadFileCleanupDays, "7"), (SettingKeys.ReadFileCleanupKeepLast, "false"));
        var (seriesId, ch) = Seed(mode, [1m]);
        Finish(1, seriesId, ch[1m], daysAgo: 8);
        using (var db = _db.NewContext()) { Equal(deletes ? 1 : 0, await Service(db).RunAsync(default)); }
        Equal(!deletes, File.Exists(Combine(_root, "Series", "f0.cbz")));
        using var check = _db.NewContext();
        var chapter = await check.Chapters.SingleAsync();
        Equal(deletes, chapter.FileRemovedAt != null);
        Equal(deletes, chapter.FileAutoRemoved);
        Equal(!deletes, chapter.Wanted);
        True((await check.ChapterProgress.SingleAsync()).Completed);
    }
    [Fact] public async Task A_file_downloaded_again_after_the_read_gets_the_full_wait() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m]);
        Finish(1, seriesId, ch[1m], daysAgo: 30);
        using (var db = _db.NewContext()) { db.ChapterFiles.ExecuteUpdate(s => s.SetProperty(f => f.DateAdded, Now.AddDays(-2))); }
        using var check = _db.NewContext();
        Equal(Now.AddDays(5), Single(await Service(check).ScheduleAsync(seriesId, On7, default)).Value);
    }
    [Fact] public async Task Wanting_an_auto_removed_chapter_again_makes_it_missing() {
        _db.SetConfig((SettingKeys.ReadFileCleanupEnabled, "true"), (SettingKeys.ReadFileCleanupDays, "7"), (SettingKeys.ReadFileCleanupKeepLast, "false"));
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m]);
        Finish(1, seriesId, ch[1m], daysAgo: 8);
        using (var db = _db.NewContext()) { Equal(1, await Service(db).RunAsync(default)); }
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await ChapterController(db).SetWanted(ch[1m], true, default)); }
        using var check = _db.NewContext();
        True(Chapter.IsMissing(await check.Chapters.SingleAsync()));
    }
    private ChapterController ChapterController(MakiDbContext db) => new(Loc, db, new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceRegistry([]), new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), Loc, LocaleRes, TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreachable_root_lets_go_of_nothing(bool emptyMountPoint) {
        _db.SetConfig((SettingKeys.ReadFileCleanupEnabled, "true"), (SettingKeys.ReadFileCleanupDays, "7"), (SettingKeys.ReadFileCleanupKeepLast, "false"));
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m]);
        Finish(1, seriesId, ch[1m], daysAgo: 8);
        Finish(1, seriesId, ch[2m], daysAgo: 8);
        Directory.Delete(_root, recursive: true);
        if (emptyMountPoint) { Directory.CreateDirectory(_root); }
        using (var db = _db.NewContext()) { Equal(0, await Service(db).RunAsync(default)); }
        using var check = _db.NewContext();
        Equal(2, await check.ChapterFiles.CountAsync());
        All(await check.Chapters.ToListAsync(), c => { NotNull(c.ChapterFileId); Null(c.FileRemovedAt); False(c.FileAutoRemoved); True(c.Wanted); });
    }
    [Fact] public async Task A_file_already_gone_counts_as_deleted_only_while_its_folder_is_there() {
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m], [2m]);
        using (var db = _db.NewContext()) { var moved = await db.ChapterFiles.SingleAsync(f => f.RelativePath.EndsWith("f1.cbz")); moved.RelativePath = Combine("Gone", "f1.cbz"); await db.SaveChangesAsync(); }
        File.Delete(Combine(_root, "Series", "f0.cbz"));
        using (var db = _db.NewContext()) {
            var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
            var files = await db.ChapterFiles.ToListAsync();
            var deletion = new ChapterFileDeletion(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new StoppedClock(Now), TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance);
            var result = await deletion.DeleteAsync(series, files, default, automatic: true);
            Equal(1, result.Deleted);
            Equal(1, result.Failed);
        }
        using var check = _db.NewContext();
        Null((await check.Chapters.SingleAsync(c => c.Id == ch[1m])).ChapterFileId);
        NotNull((await check.Chapters.SingleAsync(c => c.Id == ch[2m])).ChapterFileId);
    }
    [Fact] public async Task Run_leaves_a_file_not_yet_due() {
        _db.SetConfig((SettingKeys.ReadFileCleanupEnabled, "true"), (SettingKeys.ReadFileCleanupDays, "7"));
        var (seriesId, ch) = Seed(ReadFileCleanup.Default, [1m]);
        Finish(1, seriesId, ch[1m], daysAgo: 6);
        using var db = _db.NewContext();
        Equal(0, await Service(db).RunAsync(default));
        True(File.Exists(Combine(_root, "Series", "f0.cbz")));
    }
}
