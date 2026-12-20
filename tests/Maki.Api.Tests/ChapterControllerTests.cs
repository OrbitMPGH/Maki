using Maki.Core.Tests;
namespace Maki.Api.Tests;
public class ChapterControllerTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _root = new();
    public ChapterControllerTests() => Directory.CreateDirectory(Combine(_root, "Series"));
    public void Dispose() {
        _db.Dispose();
        _root.Dispose();}
    private ChapterController Controller(MakiDbContext db) => new(Loc, db, new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceRegistry([]), new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), Loc, LocaleRes, TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);
    private static ReadingProgressService Progress(MakiDbContext db) => new(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance);
    private static ChapterFileDeletion Deletion(MakiDbContext db) => new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System, TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance);
    private (int SeriesId, int ChapterId) SeedSeriesWithChapter(string title = "Series", int? rootFolderId = null) {
        using var db = _db.NewContext();
        var rootId = rootFolderId;
        if (rootId is null) {
            var root = new RootFolder { Path = _root };
            db.RootFolders.Add(root);
            db.SaveChanges();
            rootId = root.Id;
        }
        var series = new Series { Title = title, SortTitle = title.ToLowerInvariant(), RootFolderId = rootId.Value, FolderName = title, Added = DateTime.UtcNow };
        db.Series.Add(series);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (series.Id, chapter.Id);
    }
    [Theory] [InlineData(@"..\outside.cbz")]
    [InlineData("../outside.cbz")]
    [InlineData(@"Series\..\..\outside.cbz")]
    public async Task Link_refuses_a_path_that_escapes_the_root_folder(string relativePath) {
        var (_, chapterId) = SeedSeriesWithChapter();
        var outside = Combine(GetDirectoryName(_root)!, "outside.cbz");
        await File.WriteAllTextAsync(outside, "not really a cbz");
        try { using var db = _db.NewContext(); var result = await Controller(db).Link(new LinkChaptersRequest([chapterId], relativePath), default); BadReq(result); Empty(db.ChapterFiles); True(File.Exists(outside)); }
        finally { File.Delete(outside); }
    }
    [Fact] public async Task SetWantedBulk_flips_only_the_named_chapters_and_reports_the_count() {
        var (seriesId, first) = SeedSeriesWithChapter();
        int second;
        int untouched;
        using (var seed = _db.NewContext()) {
            var two = seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2, Wanted = true }).Entity;
            var three = seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 3, Wanted = true }).Entity;
            seed.SaveChanges();
            (second, untouched) = (two.Id, three.Id);
        }
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Controller(db).SetWantedBulk(new SetChaptersWantedRequest([first, second, 999_999], false), default)); Equal(2, result.Value!.GetType().GetProperty("updated")!.GetValue(result.Value)); }
        using var check = _db.NewContext();
        False(check.Chapters.Single(c => c.Id == first).Wanted);
        False(check.Chapters.Single(c => c.Id == second).Wanted);
        True(check.Chapters.Single(c => c.Id == untouched).Wanted);
    }
    [Fact] public async Task ClearDelisted_clears_only_the_named_delisted_chapters() {
        var (seriesId, first) = SeedSeriesWithChapter();
        var stamped = Utc(2026, 11, 1);
        int untouched;
        using (var seed = _db.NewContext()) {
            seed.Chapters.Single(c => c.Id == first).DelistedAt = stamped;
            var other = seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2, DelistedAt = stamped }).Entity;
            seed.SaveChanges();
            untouched = other.Id;
        }
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Controller(db).ClearDelisted(new ClearDelistedRequest([first, 999_999]), default)); Equal(1, result.Value!.GetType().GetProperty("cleared")!.GetValue(result.Value)); }
        using var check = _db.NewContext();
        Null(check.Chapters.Single(c => c.Id == first).DelistedAt);
        Equal(stamped, check.Chapters.Single(c => c.Id == untouched).DelistedAt);
    }
    [Fact] public async Task Link_accepts_a_path_inside_the_root_folder() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var relativePath = Combine("Series", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, relativePath), "cbz");
        using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db).Link(new LinkChaptersRequest([chapterId], relativePath), default));
        var file = Single(db.ChapterFiles);
        Equal(seriesId, file.SeriesId);
        Equal(relativePath, file.RelativePath);
    }
    [Fact] public async Task Link_canonicalizes_a_path_with_a_leading_dot_segment() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var onDisk = Combine("Series", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, onDisk), "cbz");
        var requestPath = "." + Path.DirectorySeparatorChar + onDisk;
        using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db).Link(new LinkChaptersRequest([chapterId], requestPath), default));
        var file = Single(db.ChapterFiles);
        Equal(seriesId, file.SeriesId);
        Equal(onDisk, file.RelativePath);
    }
    [Fact] public async Task Link_canonicalizes_a_path_that_leaves_and_reenters_the_root_by_name() {
        var (_, chapterId) = SeedSeriesWithChapter();
        var onDisk = Combine("Series", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, onDisk), "cbz");
        var requestPath = Combine("..", GetFileName(_root)!, onDisk);
        using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db).Link(new LinkChaptersRequest([chapterId], requestPath), default));
        var file = Single(db.ChapterFiles);
        Equal(onDisk, file.RelativePath);
    }
    [Fact] public async Task Link_canonicalizes_a_path_with_an_internal_dot_dot_segment() {
        var (_, chapterId) = SeedSeriesWithChapter();
        Directory.CreateDirectory(Combine(_root, "Series", "Sub"));
        var onDisk = Combine("Series", "ch2.cbz");
        await File.WriteAllTextAsync(Combine(_root, onDisk), "cbz");
        var requestPath = Combine("Series", "Sub", "..", "ch2.cbz");
        using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db).Link(new LinkChaptersRequest([chapterId], requestPath), default));
        var file = Single(db.ChapterFiles);
        Equal(onDisk, file.RelativePath);
    }
    [Fact] public async Task Link_refuses_a_path_inside_another_series_folder() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var rootFolderId = await RootFolderIdOf(seriesId);
        SeedSeriesWithChapter("Other", rootFolderId);
        Directory.CreateDirectory(Combine(_root, "Other"));
        var relativePath = Combine("Other", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, relativePath), "cbz");
        using var db = _db.NewContext();
        BadReq(await Controller(db).Link(new LinkChaptersRequest([chapterId], relativePath), default));
        Empty(db.ChapterFiles);
    }
    private async Task<int> RootFolderIdOf(int seriesId) { using var db = _db.NewContext(); return (await db.Series.FindAsync(seriesId))!.RootFolderId; }
    [Fact] public async Task Delete_refuses_a_batch_spanning_two_series() {
        var (_, first) = SeedSeriesWithChapter("First");
        var (_, second) = SeedSeriesWithChapter("Second");
        using var db = _db.NewContext();
        BadReq(await Controller(db).Delete([first, second], Deletion(db), Progress(db), default));
        Equal(2, await db.Chapters.CountAsync());
    }
    [Fact] public async Task Delete_leaves_a_file_that_resolves_outside_the_root_alone() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var outside = Combine(GetDirectoryName(_root)!, "keepme.cbz");
        await File.WriteAllTextAsync(outside, "not really a cbz");
        try {
            using (var seed = _db.NewContext()) {
                var file = new ChapterFile { SeriesId = seriesId, RelativePath = Combine("..", "keepme.cbz"), Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
                seed.ChapterFiles.Add(file);
                seed.SaveChanges();
                var chapter = await seed.Chapters.FirstAsync(c => c.Id == chapterId);
                chapter.ChapterFileId = file.Id;
                seed.SaveChanges();
            }
            using var db = _db.NewContext();
            IsType<OkObjectResult>(await Controller(db).Delete([chapterId], Deletion(db), Progress(db), default));
            True(File.Exists(outside));
            Empty(db.Chapters);
        } finally { File.Delete(outside); }
    }
    [Fact] public async Task Link_and_Delete_do_not_follow_a_directory_symlink_out_of_the_root() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var outside = Combine(GetTempPath(), $"maki-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var external = Combine(outside, "ch1.cbz");
        await File.WriteAllTextAsync(external, "not really a cbz");
        var link = Combine(_root, "Series", "linked");
        var throughLink = Combine("Series", "linked", "ch1.cbz");
        try {
            True(TestLinks.TryLinkDirectory(link, outside));
            using (var db = _db.NewContext()) { var result = await Controller(db).Link(new LinkChaptersRequest([chapterId], throughLink), default); BadReq(result); Empty(db.ChapterFiles); }
            using (var seed = _db.NewContext()) {
                var file = new ChapterFile { SeriesId = seriesId, RelativePath = throughLink, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
                seed.ChapterFiles.Add(file);
                seed.SaveChanges();
                (await seed.Chapters.FirstAsync(c => c.Id == chapterId)).ChapterFileId = file.Id;
                seed.SaveChanges();
            }
            using (var db = _db.NewContext()) { var result = await Controller(db).Delete([chapterId], Deletion(db), Progress(db), default); IsType<OkObjectResult>(result); Empty(db.Chapters); }
            True(File.Exists(external));
        } finally { TestLinks.UnlinkDirectory(link); Directory.Delete(outside, recursive: true); }
    }
    [FileSymlinkFact]
    public async Task Delete_removes_a_chapter_file_symlink_and_its_row_but_not_the_target() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var outside = Combine(GetTempPath(), $"maki-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var external = Combine(outside, "ch1.cbz");
        await File.WriteAllTextAsync(external, "not really a cbz");
        var link = Combine(_root, "Series", "ch1.cbz");
        try {
            True(TestLinks.TryLinkFile(link, external));
            using (var seed = _db.NewContext()) {
                var file = new ChapterFile { SeriesId = seriesId, RelativePath = Combine("Series", "ch1.cbz"), Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
                seed.ChapterFiles.Add(file);
                seed.SaveChanges();
                (await seed.Chapters.FirstAsync(c => c.Id == chapterId)).ChapterFileId = file.Id;
                seed.SaveChanges();
            }
            using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Controller(db).Delete([chapterId], Deletion(db), Progress(db), default)); Empty(db.ChapterFiles); }
            False(File.Exists(link));
            True(File.Exists(external));
        } finally { Directory.Delete(outside, recursive: true); }
    }
    [Fact] public async Task Delete_keeps_the_file_when_another_series_row_still_points_at_it() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var rootFolderId = await RootFolderIdOf(seriesId);
        var (otherSeriesId, otherChapterId) = SeedSeriesWithChapter("Other", rootFolderId);
        var sharedPath = Combine("Series", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, sharedPath), "cbz");
        int otherFileId;
        using (var seed = _db.NewContext()) {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = sharedPath, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(file);
            seed.SaveChanges();
            (await seed.Chapters.FirstAsync(c => c.Id == chapterId)).ChapterFileId = file.Id;
            var otherFile = new ChapterFile { SeriesId = otherSeriesId, RelativePath = sharedPath, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(otherFile);
            seed.SaveChanges();
            (await seed.Chapters.FirstAsync(c => c.Id == otherChapterId)).ChapterFileId = otherFile.Id;
            seed.SaveChanges();
            otherFileId = otherFile.Id;
        }
        using (var db = _db.NewContext()) { var result = await Controller(db).Delete([chapterId], Deletion(db), Progress(db), default); IsType<OkObjectResult>(result); Null(await db.Chapters.FindAsync(chapterId)); var remaining = Single(db.ChapterFiles); Equal(otherFileId, remaining.Id); }
        True(File.Exists(Combine(_root, sharedPath)));
    }
    [Fact] public async Task Delete_keeps_the_file_when_a_row_in_the_batch_stays_for_another_chapter() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var sharedPath = Combine("Series", "v01.cbz");
        await File.WriteAllTextAsync(Combine(_root, sharedPath), "cbz");
        int secondChapterId = 0, keptFileId = 0;
        using (var seed = _db.NewContext()) {
            ChapterFile NewFile() => new() { SeriesId = seriesId, RelativePath = sharedPath, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            var first = NewFile();
            var second = NewFile();
            seed.ChapterFiles.AddRange(first, second);
            seed.SaveChanges();
            (await seed.Chapters.FirstAsync(c => c.Id == chapterId)).ChapterFileId = first.Id;
            var secondChapter = new Chapter { SeriesId = seriesId, Number = 2, NumberRaw = "2", ChapterFileId = second.Id };
            seed.Chapters.AddRange(secondChapter, new Chapter { SeriesId = seriesId, Number = 3, NumberRaw = "3", ChapterFileId = second.Id });
            seed.SaveChanges();
            secondChapterId = secondChapter.Id;
            keptFileId = second.Id;
        }
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Controller(db).Delete([chapterId, secondChapterId], Deletion(db), Progress(db), default)); Equal(keptFileId, Single(db.ChapterFiles).Id); }
        True(File.Exists(Combine(_root, sharedPath)));
    }
    private sealed class FailingSaveDbContext(DbContextOptions<MakiDbContext> options) : MakiDbContext(options) { public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Simulated save failure"); }
    [Fact] public async Task Delete_leaves_the_file_and_rows_intact_when_the_save_fails() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        var relativePath = Combine("Series", "ch1.cbz");
        await File.WriteAllTextAsync(Combine(_root, relativePath), "cbz");
        using (var seed = _db.NewContext()) {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = relativePath, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(file);
            seed.SaveChanges();
            (await seed.Chapters.FirstAsync(c => c.Id == chapterId)).ChapterFileId = file.Id;
            seed.SaveChanges();
        }
        using (var failing = new FailingSaveDbContext(_db.Options)) { await ThrowsAsync<InvalidOperationException>(() => Controller(failing).Delete([chapterId], Deletion(failing), Progress(failing), default)); }
        using var db = _db.NewContext();
        True(File.Exists(Combine(_root, relativePath)));
        NotNull(await db.Chapters.FindAsync(chapterId));
        Single(db.ChapterFiles);
    }
    private async Task<int> LinkFile(int seriesId, string relativePath, params int[] chapterIds) {
        await File.WriteAllTextAsync(Combine(_root, relativePath), "cbz");
        using var seed = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = relativePath, Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
        seed.ChapterFiles.Add(file);
        seed.SaveChanges();
        foreach (var chapter in seed.Chapters.Where(c => chapterIds.Contains(c.Id))) { chapter.ChapterFileId = file.Id; }
        seed.SaveChanges();
        return file.Id;
    }
    [Fact] public async Task Delete_moves_the_reading_mark_back_off_a_removed_chapter() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        int bogusId = 0;
        _db.Do(seed =>
{
var bogus = new Chapter { SeriesId = seriesId, Number = 123, NumberRaw = "123" };
            seed.Chapters.Add(bogus);
            seed.SaveChanges();
            bogusId = bogus.Id;
            seed.ChapterProgress.AddRange(new[] { chapterId, bogusId }.Select(id => new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = id, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow }));
            seed.ReadingStates.Add(new ReadingState { UserId = 1, SeriesId = seriesId, Title = "Series", MaxChapter = 123, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
});
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Controller(db).Delete([bogusId], Deletion(db), Progress(db), default)); }
        using var check = _db.NewContext();
        Equal(1, check.ReadingStates.IgnoreQueryFilters().Single().MaxChapter);
    }
    [Fact] public async Task DeleteFiles_keeps_the_chapters_and_their_reads_and_marks_them_removed() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        int secondChapterId = 0;
        _db.Do(seed =>
{
var second = new Chapter { SeriesId = seriesId, Number = 2, NumberRaw = "2" };
            seed.Chapters.Add(second);
            seed.SaveChanges();
            secondChapterId = second.Id;
            seed.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapterId, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
});
        var relativePath = Combine("Series", "v01.cbz");
        await LinkFile(seriesId, relativePath, chapterId, secondChapterId);
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Controller(db).DeleteFiles([chapterId], Deletion(db), default)); var counts = IsType<ChapterFileDeletion.Result>(result.Value); Equal(1, counts.Deleted); Equal(2, counts.ChaptersRemoved); }
        False(File.Exists(Combine(_root, relativePath)));
        using var check = _db.NewContext();
        Empty(check.ChapterFiles);
        All(check.Chapters, c => { Null(c.ChapterFileId); NotNull(c.FileRemovedAt); });
        True(Single(check.ChapterProgress).Completed);
    }
    [Fact] public async Task Both_deletes_keep_a_file_another_series_reaches_through_a_nested_root_folder() {
        var (seriesId, chapterId) = SeedSeriesWithChapter();
        int otherChapterId = 0;
        _db.Do(seed =>
{
var nested = new RootFolder { Path = Combine(_root, "Series") };
            seed.RootFolders.Add(nested);
            seed.SaveChanges();
            var other = new Series { Title = "Other", SortTitle = "other", RootFolderId = nested.Id, FolderName = "Other", Added = DateTime.UtcNow };
            seed.Series.Add(other);
            seed.SaveChanges();
            var otherChapter = new Chapter { SeriesId = other.Id, Number = 1, NumberRaw = "1" };
            seed.Chapters.Add(otherChapter);
            seed.SaveChanges();
            otherChapterId = otherChapter.Id;
            var otherFile = new ChapterFile { SeriesId = other.Id, RelativePath = "ch1.cbz", Size = 1, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(otherFile);
            seed.SaveChanges();
            otherChapter.ChapterFileId = otherFile.Id;
});
        var path = Combine("Series", "ch1.cbz");
        await LinkFile(seriesId, path, chapterId);
        using (var db = _db.NewContext()) { var result = IsType<OkObjectResult>(await Controller(db).DeleteFiles([chapterId], Deletion(db), default)); Equal(1, IsType<ChapterFileDeletion.Result>(result.Value).Kept); }
        True(File.Exists(Combine(_root, path)));
        using (var check = _db.NewContext()) { NotNull((await check.Chapters.FindAsync(chapterId))!.FileRemovedAt); NotNull((await check.Chapters.FindAsync(otherChapterId))!.ChapterFileId); }
        await LinkFile(seriesId, path, chapterId);
        using (var db = _db.NewContext()) { IsType<OkObjectResult>(await Controller(db).Delete([chapterId], Deletion(db), Progress(db), default)); }
        True(File.Exists(Combine(_root, path)));
    }
    [Fact] public async Task List_marks_a_chapter_file_missing_only_while_the_health_inventory_says_so_at_its_path() {
        var (seriesId, gone) = SeedSeriesWithChapter();
        int present;
        int relinked;
        using (var seed = _db.NewContext()) {
            var series = await seed.Series.FindAsync(seriesId);
            ChapterFile NewFile(string name) => new() { SeriesId = seriesId, RelativePath = Combine("Series", name), SourceName = "import", DateAdded = DateTime.UtcNow, };
            var goneFile = seed.ChapterFiles.Add(NewFile("ch1.cbz")).Entity;
            var presentFile = seed.ChapterFiles.Add(NewFile("ch2.cbz")).Entity;
            var relinkedFile = seed.ChapterFiles.Add(NewFile("ch3 new.cbz")).Entity;
            var two = seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2, NumberRaw = "2" }).Entity;
            var three = seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 3, NumberRaw = "3" }).Entity;
            seed.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 4, NumberRaw = "4" });
            seed.SaveChanges();
            (await seed.Chapters.FindAsync(gone))!.ChapterFileId = goneFile.Id;
            two.ChapterFileId = presentFile.Id;
            three.ChapterFileId = relinkedFile.Id;
            (present, relinked) = (two.Id, three.Id);
            HealthFile Row(ChapterFile file, string path, long size) => new() { RootFolderId = series!.RootFolderId, SeriesId = seriesId, ChapterFileId = file.Id, RelativePath = path, Size = size, };
            seed.HealthFiles.Add(Row(goneFile, "Series/ch1.cbz", -1));
            seed.HealthFiles.Add(Row(presentFile, presentFile.RelativePath, 1234));
            seed.HealthFiles.Add(Row(relinkedFile, Combine("Series", "ch3.cbz"), -1));
            seed.SaveChanges();
        }
        using var db = _db.NewContext();
        var result = IsType<OkObjectResult>(await Controller(db).List(seriesId, new UpgradeEvaluationService(db, TestQuality.Create()), new FakeAppSettings(), default));
        var missing = ((IEnumerable<object>)result.Value!).ToDictionary(row => (int)row.GetType().GetProperty("Id")!.GetValue(row)!, row => (bool)row.GetType().GetProperty("FileMissing")!.GetValue(row)!);
        True(missing[gone]);
        False(missing[present]);
        False(missing[relinked]);
        Equal(1, missing.Values.Count(m => m));
    }
}
