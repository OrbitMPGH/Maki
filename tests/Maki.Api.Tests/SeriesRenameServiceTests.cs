using Maki.Core.Naming;
namespace Maki.Api.Tests;
public class SeriesRenameServiceTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-rename-" + Guid.NewGuid().ToString("N")[..8]);
    public SeriesRenameServiceTests() => Directory.CreateDirectory(_root);
    public void Dispose() {
        _db.Dispose();
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private SeriesRenameService Service() {
        var scans = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
        return new SeriesRenameService(_db.NewContext(), new NamingService(_settings), scans, Loc, NullLogger<SeriesRenameService>.Instance);
    }
    private int SeedSeries(string title, string folderName, int? year = 1989, params (decimal Number, int? Volume, string Language)[] chapters) {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();
        var series = new Series { Title = title, SortTitle = title, Year = year, FolderName = folderName, RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        Directory.CreateDirectory(Combine(_root, folderName));
        foreach (var (number, volume, language) in chapters) {
            var chapter = new Chapter { SeriesId = series.Id, Number = number, Volume = volume, Language = language };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            var relative = Combine(folderName, FileNameBuilder.BuildChapterFileName(series, chapter));
            File.WriteAllText(Combine(_root, relative), "cbz");
            var file = new ChapterFile { SeriesId = series.Id, RelativePath = relative, Size = 3, SourceName = "test", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            chapter.ChapterFileId = file.Id;
            db.SaveChanges();
        }
        return series.Id;
    }
    [Fact] public async Task Plan_reports_the_folder_the_default_format_wants() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var plan = await Service().PlanAsync(id, default);
        NotNull(plan);
        Equal("Berserk", plan!.FolderFrom);
        Equal("Berserk (1989)", plan.FolderTo);
        True(plan.FolderChanged);
        Single(plan.Files);
        Equal(Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), plan.Files[0].To);
    }
    [Fact] public async Task Plan_has_nothing_to_do_when_the_names_already_match() { var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en")); var plan = await Service().PlanAsync(id, default); False(plan!.HasChanges); Empty(plan.Files); }
    [Fact] public async Task Rename_moves_the_folder_and_updates_the_rows() {
        var id = SeedSeries("Berserk", "Berserk", chapters: [(24m, 3, "en"), (25m, 3, "en")]);
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Null(result.Error);
        Empty(result.Warnings);
        False(Directory.Exists(Combine(_root, "Berserk")));
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));
        using var db = _db.NewContext();
        Equal("Berserk (1989)", db.Series.Single(s => s.Id == id).FolderName);
        All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(), f => StartsWith("Berserk (1989)", f.RelativePath));
        All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(), f => False(f.NamedByMaki));
    }
    [Fact] public async Task Rename_follows_a_changed_chapter_format() {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk - 024.cbz")));
        False(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));
        using var db = _db.NewContext();
        var file = db.ChapterFiles.Single(f => f.SeriesId == id);
        Equal(Combine("Berserk (1989)", "Berserk - 024.cbz"), file.RelativePath);
        True(file.NamedByMaki);
    }
    [Fact] public async Task Rename_is_refused_while_a_download_is_in_flight() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        _db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = id, ChapterId = db.Chapters.First(c => c.SeriesId == id).Id, Status = QueueStatus.Downloading });
});
        var result = await Service().RenameAsync(id, default);
        False(result.Applied);
        Equal("error.seriesRename.activeDownload", result.Error);
        True(Directory.Exists(Combine(_root, "Berserk")));
    }
    [Fact] public async Task Rename_goes_ahead_when_downloads_are_only_queued() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        _db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = id, ChapterId = db.Chapters.First(c => c.SeriesId == id).Id, Status = QueueStatus.Queued });
});
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
    }
    [Fact] public async Task Rename_keeps_the_two_languages_of_one_chapter_apart() {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        SeedExtraChapterWithFile(id, 24m, 3, "es", "Berserk Vol.3 Ch.24 (spanish).cbz");
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        using var db = _db.NewContext();
        Equal([Combine("Berserk (1989)", "Berserk Vol.3 Ch.24 [es].cbz"), Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"),], db.ChapterFiles.Select(f => f.RelativePath).OrderBy(p => p).ToList());
    }
    [Fact] public async Task Rename_is_refused_when_two_chapters_want_one_name() {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        SeedExtraChapterWithFile(id, 24m, 3, "en", "Berserk Vol.3 Ch.24 (copy).cbz");
        var result = await Service().RenameAsync(id, default);
        False(result.Applied);
        Equal("error.seriesRename.formatCollision", result.Error);
        NotEmpty(result.Warnings);
    }
    private void SeedExtraChapterWithFile(int seriesId, decimal number, int? volume, string language, string fileName) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = number, Volume = volume, Language = language };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var relativePath = Combine("Berserk (1989)", fileName);
        File.WriteAllText(Combine(_root, relativePath), "x");
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = relativePath, Size = 3, SourceName = "test", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        chapter.ChapterFileId = file.Id;
        db.SaveChanges();
    }
    [Fact] public async Task Rename_refuses_to_merge_into_an_existing_folder() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Directory.CreateDirectory(Combine(_root, "Berserk (1989)"));
        var result = await Service().RenameAsync(id, default);
        False(result.Applied);
        Contains("error.series.destinationExists", result.Error);
    }
    [Fact] public async Task Rename_refuses_a_folder_another_series_owns_even_without_its_own_folder() {
        var owner = SeedSeries("Monster", "Monster (1994)", 1994, (1m, 1, "en"));
        int id;
        using (var db = _db.NewContext()) {
            var rootId = db.Series.Single(s => s.Id == owner).RootFolderId;
            var other = new Series { Title = "Monster", SortTitle = "Monster", Year = 1994, FolderName = "Monster (1994) [mb-123]", RootFolderId = rootId, };
            db.Series.Add(other);
            db.SaveChanges();
            id = other.Id;
        }
        var result = await Service().RenameAsync(id, default);
        False(result.Applied);
        Contains("error.series.destinationExists", result.Error);
        using var check = _db.NewContext();
        Equal("Monster (1994) [mb-123]", check.Series.Single(s => s.Id == id).FolderName);
    }
    [Fact] public async Task Rename_is_a_no_op_when_nothing_changes() { var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en")); var result = await Service().RenameAsync(id, default); True(result.Applied); True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"))); }
    [Fact] public async Task Missing_file_still_gets_its_row_repointed() {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        File.Delete(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"));
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Contains(result.Warnings, w => w.Contains("error.seriesRename.fileMissingUpdated"));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk - 024.cbz"), db.ChapterFiles.Single(f => f.SeriesId == id).RelativePath);
    }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_refuses_while_the_root_is_unreachable(bool emptyMountPoint) {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        Directory.Delete(_root, recursive: true);
        if (emptyMountPoint) { Directory.CreateDirectory(_root); }
        var result = await Service().RenameAsync(id, default);
        False(result.Applied);
        Equal("error.series.rootUnavailable", result.ErrorCode);
        using var db = _db.NewContext();
        Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
        StartsWith("Berserk" + Path.DirectorySeparatorChar, db.ChapterFiles.Single(f => f.SeriesId == id).RelativePath);
    }
    [Fact] public async Task Rename_many_reports_an_unreachable_root_per_series() {
        var offline = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        _db.Do(db => db.RootFolders.Single(r => r.Id == db.Series.Single(s => s.Id == offline).RootFolderId).Path = Combine(_root, "unmounted"));
        var online = SeedSeries("Vagabond", "Vagabond", chapters: (1m, 1, "en"));
        var results = await Service().RenameManyAsync([offline, online], default);
        Equal("error.series.rootUnavailable", results[0].ErrorCode);
        True(results[1].Applied);
    }
    [Fact] public async Task A_missing_series_folder_repoints_only_the_files_found_under_the_new_one() {
        var id = SeedSeries("Berserk", "Berserk", chapters: [(24m, 3, "en"), (25m, 3, "en")]);
        Directory.CreateDirectory(Combine(_root, "Berserk (1989)"));
        File.Move(Combine(_root, "Berserk", "Berserk Vol.3 Ch.24.cbz"), Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"));
        Directory.Delete(Combine(_root, "Berserk"), recursive: true);
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Contains(result.Warnings, w => w.Contains("error.seriesRename.fileFailed"));
        using var db = _db.NewContext();
        var paths = db.ChapterFiles.Where(f => f.SeriesId == id).Select(f => f.RelativePath).ToList();
        Contains(Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), paths);
        Contains(Combine("Berserk", "Berserk Vol.3 Ch.25.cbz"), paths);
    }
    [Fact] public async Task Folder_rename_with_a_colliding_target_keeps_every_path_resolvable() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var imported = SeedChapterAt(id, 25m, 3, Combine("Berserk", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Combine(_root, "Berserk", "Berserk Vol.3 Ch.25.cbz"), "someone else");
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));
        using var db = _db.NewContext();
        All(db.ChapterFiles.Where(f => f.SeriesId == id).ToList(), f => True(File.Exists(Combine(_root, f.RelativePath)), f.RelativePath));
        Equal(Combine("Berserk (1989)", "Berserk.v03.c25.cbz"), db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }
    [Fact] public async Task Rename_can_swap_two_chapter_filenames() {
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var ch24 = SeedChapterAt(id, 24m, 3, Combine("Berserk (1989)", "Berserk - 025.cbz"));
        var ch25 = SeedChapterAt(id, 25m, 3, Combine("Berserk (1989)", "Berserk - 024.cbz"));
        File.WriteAllText(Combine(_root, "Berserk (1989)", "Berserk - 025.cbz"), "ch24");
        File.WriteAllText(Combine(_root, "Berserk (1989)", "Berserk - 024.cbz"), "ch25");
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Empty(result.Warnings);
        Equal("ch24", File.ReadAllText(Combine(_root, "Berserk (1989)", "Berserk - 024.cbz")));
        Equal("ch25", File.ReadAllText(Combine(_root, "Berserk (1989)", "Berserk - 025.cbz")));
        Equal(2, Directory.GetFiles(Combine(_root, "Berserk (1989)")).Length);
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk - 024.cbz"), db.ChapterFiles.Single(f => f.Id == ch24).RelativePath);
        Equal(Combine("Berserk (1989)", "Berserk - 025.cbz"), db.ChapterFiles.Single(f => f.Id == ch25).RelativePath);
    }
    [Fact] public void Staged_name_keeps_the_extension_at_the_end() {
        var staged = SeriesRenameService.StagedName(Combine(_root, "Berserk - 024.cbz"));
        EndsWith(".cbz", staged);
        Matches(@"^.*Berserk - 024\.maki-rename-[0-9a-f]{8}\.cbz$", staged);
    }
    [Fact] public void Case_only_move_puts_the_file_back_when_the_second_step_fails() {
        var from = Combine(_root, "Berserk.cbz");
        File.WriteAllText(from, "cbz");
        var calls = 0;
        Throws<IOException>(() => SeriesRenameService.MovePath(from, Combine(_root, "berserk.cbz"), (s, d) => { if (++calls == 2) { throw new IOException("second step failed"); } File.Move(s, d); }));
        Equal(["Berserk.cbz"], Directory.GetFiles(_root).Select(f => GetFileName(f)).ToArray());
    }
    [Fact] public async Task Rename_is_refused_when_the_plan_changed_since_the_preview() {
        var id = SeedSeries("Berserk", "Berserk (1989)", chapters: (24m, 3, "en"));
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} - {Chapter Number:000}");
        var previewed = await Service().PlanAsync(id, default);
        _settings.Set(SettingKeys.LibraryChapterFormat, "{Series Title} {Chapter Number:000}");
        var stale = await Service().RenameAsync(id, previewed!.Fingerprint, default);
        False(stale.Applied);
        Equal("error.seriesRename.planChanged", stale.Error);
        Equal("error.seriesRename.planChanged", stale.ErrorCode);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));
        var current = await Service().PlanAsync(id, default);
        var applied = await Service().RenameAsync(id, current!.Fingerprint, default);
        True(applied.Applied);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk 024.cbz")));
    }
    [Fact] public async Task Rename_carries_a_chapter_nested_below_the_series_folder() {
        var id = SeedSeries("Berserk", "Berserk");
        var nested = SeedChapterAt(id, 24m, 3, Combine("Berserk", "Volume 03", "raw scan.cbz"));
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Empty(result.Warnings);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.24.cbz")));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), db.ChapterFiles.Single(f => f.Id == nested).RelativePath);
    }
    [Fact] public async Task RenameFiles_names_only_the_listed_files_and_leaves_the_folder() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var imported = SeedChapterAt(id, 25m, 3, Combine("Berserk", "Berserk.v03.c25.SOMEGROUP.cbz"));
        var result = await Service().RenameFilesAsync(id, [imported], default);
        True(result.Applied);
        Empty(result.Warnings);
        True(File.Exists(Combine(_root, "Berserk", "Berserk Vol.3 Ch.25.cbz")));
        True(File.Exists(Combine(_root, "Berserk", "Berserk Vol.3 Ch.24.cbz")));
        False(Directory.Exists(Combine(_root, "Berserk (1989)")));
        using var db = _db.NewContext();
        Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
        Equal(Combine("Berserk", "Berserk Vol.3 Ch.25.cbz"), db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }
    [Fact] public async Task RenameFiles_with_nothing_to_name_does_not_touch_the_series() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        var result = await Service().RenameFilesAsync(id, [], default);
        True(result.Applied);
        True(Directory.Exists(Combine(_root, "Berserk")));
        using var db = _db.NewContext();
        Equal("Berserk", db.Series.Single(s => s.Id == id).FolderName);
    }
    [Fact] public async Task Compilation_is_named_after_its_volume_not_its_first_chapter() {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var compilation = SeedCompilationAt(id, Combine("Berserk (1989)", "Berserk v01 (Digital) (1r0n).cbz"), (1m, 1), (2m, 1), (3m, 1));
        var result = await Service().RenameFilesAsync(id, [compilation], default);
        True(result.Applied);
        Empty(result.Warnings);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.1.cbz")));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk Vol.1.cbz"), db.ChapterFiles.Single(f => f.Id == compilation).RelativePath);
    }
    [Fact] public async Task A_chapter_without_a_volume_does_not_lead_the_span() {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var compilation = SeedCompilationAt(id, Combine("Berserk (1989)", "Berserk v01 (Digital) (Oak).cbz"), (1m, 1), (2m, 1), (2.1m, null), (3m, 1));
        var result = await Service().RenameFilesAsync(id, [compilation], default);
        True(result.Applied);
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk Vol.1 Ch.1-3.cbz"), db.ChapterFiles.Single(f => f.Id == compilation).RelativePath);
    }
    [Fact] public async Task Compilation_covering_part_of_a_volume_keeps_its_chapter_range() {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var first = SeedCompilationAt(id, Combine("Berserk (1989)", "first half.cbz"), (1m, 1), (2m, 1));
        SeedCompilationAt(id, Combine("Berserk (1989)", "second half.cbz"), (3m, 1), (4m, 1));
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        Empty(result.Warnings);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.1 Ch.1-2.cbz")));
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk Vol.1 Ch.3-4.cbz")));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk Vol.1 Ch.1-2.cbz"), db.ChapterFiles.Single(f => f.Id == first).RelativePath);
    }
    [Fact] public async Task Rename_refuses_a_target_an_existing_file_holds_in_another_case() {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var imported = SeedChapterAt(id, 25m, 3, Combine("Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Combine(_root, "Berserk (1989)", "berserk vol.3 ch.25.cbz"), "cbz");
        var result = await Service().RenameFilesAsync(id, [imported], default);
        True(result.Applied);
        Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk.v03.c25.cbz")));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk.v03.c25.cbz"), db.ChapterFiles.Single(f => f.Id == imported).RelativePath);
    }
    [Fact] public async Task Missing_file_is_not_repointed_onto_a_name_something_else_holds() {
        var id = SeedSeries("Berserk", "Berserk (1989)");
        var missing = SeedChapterAt(id, 25m, 3, Combine("Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.Delete(Combine(_root, "Berserk (1989)", "Berserk.v03.c25.cbz"));
        File.WriteAllText(Combine(_root, "Berserk (1989)", "Berserk Vol.3 Ch.25.cbz"), "someone else");
        var result = await Service().RenameFilesAsync(id, [missing], default);
        True(result.Applied);
        Contains(result.Warnings, w => w.Contains("error.seriesRename.fileSkippedExists"));
        using var db = _db.NewContext();
        Equal(Combine("Berserk (1989)", "Berserk.v03.c25.cbz"), db.ChapterFiles.Single(f => f.Id == missing).RelativePath);
    }
    private int SeedCompilationAt(int seriesId, string relativePath, params (decimal Number, int? Volume)[] chapters) {
        using var db = _db.NewContext();
        var absolute = Combine(_root, relativePath);
        Directory.CreateDirectory(GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, "cbz");
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = relativePath, Size = 3, SourceName = "test", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        foreach (var (number, volume) in chapters) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Volume = volume, Language = "en", ChapterFileId = file.Id });
        }
        db.SaveChanges();
        return file.Id;
    }
    private int SeedChapterAt(int seriesId, decimal number, int? volume, string relativePath) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = number, Volume = volume, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var absolute = Combine(_root, relativePath);
        Directory.CreateDirectory(GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, "cbz");
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = relativePath, Size = 3, SourceName = "test", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        chapter.ChapterFileId = file.Id;
        db.SaveChanges();
        return file.Id;
    }
    [Fact] public async Task Plan_keeps_the_pdf_extension_on_a_placed_pdf() { var id = SeedSeries("Look Back", "Look Back"); SeedChapterAt(id, 1m, null, Combine("Look Back", "Look Back.pdf")); var plan = await Service().PlanAsync(id, default); NotNull(plan); var file = Single(plan!.Files); EndsWith(".pdf", file.To); }
    [Fact] public async Task Rename_carries_the_health_inventory_to_the_new_paths() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        File.WriteAllText(Combine(_root, "Berserk", "extra.cbz"), "cbz");
        int linkedId, extraId;
        using (var db = _db.NewContext()) {
            var file = db.ChapterFiles.Single(f => f.SeriesId == id);
            var rootId = db.Series.Single(s => s.Id == id).RootFolderId;
            var linked = new HealthFile { RootFolderId = rootId, SeriesId = id, ChapterFileId = file.Id, RelativePath = file.RelativePath, ContentHash = "H" };
            var extra = new HealthFile { RootFolderId = rootId, RelativePath = Combine("Berserk", "extra.cbz"), ContentHash = "E" };
            db.HealthFiles.AddRange(linked, extra);
            db.SaveChanges();
            (linkedId, extraId) = (linked.Id, extra.Id);
        }
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        using var check = _db.NewContext();
        Equal(check.ChapterFiles.Single(f => f.SeriesId == id).RelativePath, check.HealthFiles.Single(f => f.Id == linkedId).RelativePath);
        Equal(Combine("Berserk (1989)", "extra.cbz"), check.HealthFiles.Single(f => f.Id == extraId).RelativePath);
        DoesNotContain(check.HealthFiles, f => f.Removed);
    }
    [Fact] public async Task Rename_retires_the_old_row_when_the_new_path_already_has_one() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        int oldId, occupantId, fileId;
        using (var db = _db.NewContext()) {
            var file = db.ChapterFiles.Single(f => f.SeriesId == id);
            fileId = file.Id;
            var rootId = db.Series.Single(s => s.Id == id).RootFolderId;
            var old = new HealthFile { RootFolderId = rootId, SeriesId = id, ChapterFileId = file.Id, RelativePath = file.RelativePath, ContentHash = "H" };
            var occupant = new HealthFile { RootFolderId = rootId, RelativePath = Combine("Berserk (1989)", "Berserk Vol.3 Ch.24.cbz"), ContentHash = "H" };
            db.HealthFiles.AddRange(old, occupant);
            db.SaveChanges();
            db.HealthFindings.AddRange(new HealthFinding { FileId = old.Id, Version = old.Version, Kind = "duplicate" }, new HealthFinding { FileId = occupant.Id, Version = occupant.Version, Kind = "duplicate" });
            db.SaveChanges();
            (oldId, occupantId) = (old.Id, occupant.Id);
        }
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        using var check = _db.NewContext();
        True(check.HealthFiles.Single(f => f.Id == oldId).Removed);
        Equal(fileId, check.HealthFiles.Single(f => f.Id == occupantId).ChapterFileId);
        All(check.HealthFindings.ToList(), f => Equal("resolved", f.State));
    }
    [Fact] public async Task A_folder_rename_carries_files_that_back_no_chapter() {
        var id = SeedSeries("Berserk", "Berserk", chapters: (24m, 3, "en"));
        File.WriteAllText(Combine(_root, "Berserk", "Berserk - Extra 1.cbz"), "cbz");
        int looseId;
        using (var db = _db.NewContext()) {
            var loose = new ChapterFile { SeriesId = id, RelativePath = Combine("Berserk", "Berserk - Extra 1.cbz"), Size = 3, SourceName = "import" };
            db.ChapterFiles.Add(loose);
            db.SaveChanges();
            looseId = loose.Id;
        }
        var result = await Service().RenameAsync(id, default);
        True(result.Applied);
        True(File.Exists(Combine(_root, "Berserk (1989)", "Berserk - Extra 1.cbz")));
        using var check = _db.NewContext();
        var row = check.ChapterFiles.Single(f => f.Id == looseId);
        Equal(Combine("Berserk (1989)", "Berserk - Extra 1.cbz"), row.RelativePath);
        False(row.NamedByMaki);
    }
}
