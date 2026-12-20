using Maki.Core.Reading;
namespace Maki.Api.Tests;
public class FileRelinkPlannerTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-relink-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() {
        _db.Dispose();
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    [Fact] public async Task A_partial_volume_takes_only_the_chapters_its_pages_name() {
        int seriesId;
        using (var db = _db.NewContext()) {
            var rootFolder = new RootFolder { Path = _root };
            db.RootFolders.Add(rootFolder);
            db.SaveChanges();
            var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
            db.Series.Add(series);
            db.SaveChanges();
            seriesId = series.Id;
            foreach (var number in Enumerable.Range(1, 6)) {
                var relative = Combine("Berserk", $"Berserk Vol.1 Ch.{number}.cbz");
                WriteCbz(Combine(_root, relative), [$"Berserk - c00{number} - p001.png"]);
                var file = new ChapterFile { SeriesId = series.Id, RelativePath = relative, SourceName = "mangadex", DateAdded = DateTime.UtcNow };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = number, Volume = 1, Language = "en", ChapterFileId = file.Id });
                db.SaveChanges();
            }
        }
        WriteCbz(Combine(_root, "Berserk", "Berserk v01 (Digital) (1r0n).cbz"), [.. Enumerable.Range(1, 3).Select(c => $"Berserk - c{c:000} - p001 [Oak].png")]);
        using var context = _db.NewContext();
        var loaded = await context.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
        var scans = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
        var planner = new FileRelinkPlanner(context, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), scans, new ChapterFileDeletion(context, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System, TestRecycleBin.For(context), NullLogger<ChapterFileDeletion>.Instance), NullLogger<FileRelinkPlanner>.Instance);
        var plan = await planner.PlanAsync(loaded, RelinkOptions.None);
        Equal(3, plan.SupersededCount);
        var volume = Single(plan.Files, f => f.IsVolume);
        Equal(["1", "2", "3"], volume.Chapters);
        var chapterFour = Single(plan.Files, f => f.FileName == "Berserk Vol.1 Ch.4.cbz");
        False(chapterFour.Superseded);
        Empty(chapterFour.Loses);
    }
    [Fact] public async Task A_volume_known_only_by_estimate_is_never_superseded() {
        var seriesId = SeedCompletedSeries();
        foreach (var number in Enumerable.Range(41, 10)) {
            WriteSeriesFile($"Series Ch.{number}.cbz");
        }
        var plan = await PlanAsync(seriesId);
        var volumeFive = Single(plan.Files, f => f.FileName == "Series v05.cbz");
        Empty(volumeFive.Chapters);
        False(volumeFive.Superseded);
        Equal(0, plan.SupersededCount);
    }
    [Fact] public async Task A_volume_with_a_partial_range_and_estimated_chapters_is_not_superseded_by_its_twin() {
        var seriesId = SeedCompletedSeries(providerVolumeFive: [41, 42, 43]);
        WriteSeriesFile("Series v05 (Digital).cbz");
        var plan = await PlanAsync(seriesId);
        Equal(10, Single(plan.Files, f => f.FileName == "Series v05 (Digital).cbz").Chapters.Count);
        var plain = Single(plan.Files, f => f.FileName == "Series v05.cbz");
        Empty(plain.Chapters);
        False(plain.Superseded);
    }
    [Fact] public async Task A_named_single_beats_an_existing_guess_on_a_volume_without_evidence() {
        var seriesId = SeedSeries(s => s.Status = SeriesStatus.Ongoing);
        _db.Do(db =>
{
var volume = AddFile(db, seriesId, "Series v05.cbz");
            db.Chapters.AddRange(Enumerable.Range(41, 10).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en", ChapterFileId = volume.Id }));
});
        WriteSeriesFile("Series v05.cbz");
        WriteSeriesFile("Series Ch.45.cbz");
        var plan = await PlanAsync(seriesId);
        var single = Single(plan.Files, f => f.FileName == "Series Ch.45.cbz");
        Equal(["45"], single.Chapters);
        False(single.Superseded);
        var volumeFive = Single(plan.Files, f => f.FileName == "Series v05.cbz");
        Equal(["45"], volumeFive.Loses.Select(r => r.Label));
        Equal(9, volumeFive.Chapters.Count);
        False(volumeFive.Superseded);
    }
    [Fact] public async Task A_partial_range_does_not_vouch_for_the_volume_s_other_guessed_links() {
        var seriesId = SeedSeries(s => s.Status = SeriesStatus.Ongoing);
        _db.Do(db =>
{
var volume = AddFile(db, seriesId, "Series v05.cbz");
            db.Chapters.AddRange(Enumerable.Range(41, 10).Select(n => new Chapter { SeriesId = seriesId, Number = n, Volume = n <= 43 ? 5 : null, Language = "en", ChapterFileId = volume.Id }));
});
        WriteSeriesFile("Series v05.cbz");
        WriteSeriesFile("Series Ch.45.cbz");
        var plan = await PlanAsync(seriesId);
        var single = Single(plan.Files, f => f.FileName == "Series Ch.45.cbz");
        Equal(["45"], single.Chapters);
        False(single.Superseded);
    }
    [Fact] public async Task Page_markers_do_not_vouch_for_a_guessed_link_they_leave_out() {
        var seriesId = SeedSeries(s => { s.Status = SeriesStatus.Completed; s.TotalVolumes = 1; s.TotalChapters = 10; });
        _db.Do(db =>
{
var volume = AddFile(db, seriesId, "Series v01.cbz");
            db.Chapters.AddRange(Enumerable.Range(1, 10).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en", ChapterFileId = volume.Id }));
});
        WriteSeriesFile("Series v01.cbz", [.. Enumerable.Range(1, 4).Select(c => $"Series - c{c:000} - p001.png")]);
        WriteSeriesFile("Series Ch.5.cbz");
        var plan = await PlanAsync(seriesId);
        var single = Single(plan.Files, f => f.FileName == "Series Ch.5.cbz");
        Equal(["5"], single.Chapters);
        False(single.Superseded);
    }
    [Fact] public async Task An_english_file_does_not_take_the_spanish_row() {
        var seriesId = SeedSeries();
        int spanishId;
        using (var db = _db.NewContext()) {
            var file = AddFile(db, seriesId, "Series Ch.45.cbz");
            var spanish = new Chapter { SeriesId = seriesId, Number = 45, Language = "es" };
            db.Chapters.AddRange(new Chapter { SeriesId = seriesId, Number = 45, Language = "en", ChapterFileId = file.Id }, spanish);
            db.SaveChanges();
            spanishId = spanish.Id;
        }
        WriteSeriesFile("Series Ch.45.cbz");
        var plan = await PlanAsync(seriesId);
        Equal(0, plan.Moved);
        Empty(Single(plan.Files).Gains);
        Equal("missing", Single(plan.Chapters, c => c.Id == spanishId).State);
    }
    [Fact] public async Task A_spanish_row_already_on_the_english_file_is_unlinked() {
        var seriesId = SeedSeries();
        int englishId, spanishId;
        using (var db = _db.NewContext()) {
            var file = AddFile(db, seriesId, "Series Ch.45.cbz");
            var english = new Chapter { SeriesId = seriesId, Number = 45, Language = "en", ChapterFileId = file.Id };
            var spanish = new Chapter { SeriesId = seriesId, Number = 45, Language = "es", ChapterFileId = file.Id };
            db.Chapters.AddRange(english, spanish);
            db.SaveChanges();
            englishId = english.Id;
            spanishId = spanish.Id;
        }
        WriteSeriesFile("Series Ch.45.cbz");
        var plan = await PlanAsync(seriesId);
        Equal("missing", Single(plan.Chapters, c => c.Id == spanishId).State);
        Equal([spanishId], Single(plan.Files).Loses.Select(r => r.Id));
        await ApplyAsync(seriesId);
        using var check = _db.NewContext();
        Null(check.Chapters.Single(c => c.Id == spanishId).ChapterFileId);
        NotNull(check.Chapters.Single(c => c.Id == englishId).ChapterFileId);
    }
    [Fact] public async Task An_untagged_file_takes_the_default_language_row() {
        var (seriesId, englishId, spanishId) = SeedTwoLanguageChapter();
        WriteSeriesFile("Series Ch.45.cbz");
        var plan = await PlanAsync(seriesId);
        Equal([englishId], Single(plan.Files).Gains.Select(r => r.Id));
        Equal("missing", Single(plan.Chapters, c => c.Id == spanishId).State);
    }
    [Fact] public async Task A_language_tag_picks_the_row_for_an_unlinked_file() {
        var (seriesId, englishId, spanishId) = SeedTwoLanguageChapter();
        WriteSeriesFile("Series Ch.45 [es].cbz");
        var plan = await PlanAsync(seriesId);
        Equal([spanishId], Single(plan.Files).Gains.Select(r => r.Id));
        Equal("missing", Single(plan.Chapters, c => c.Id == englishId).State);
    }
    [Fact] public async Task A_tag_is_ignored_when_the_series_has_one_language() {
        var seriesId = SeedSeries();
        _db.Do(db =>
{
db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 45, Language = "en" });
});
        WriteSeriesFile("Series Ch.45 [fr].cbz");
        var plan = await PlanAsync(seriesId);
        Single(Single(plan.Files).Gains);
    }
    [Fact] public async Task A_manual_link_keeps_its_row_over_the_untagged_convention() {
        var seriesId = SeedSeries();
        _db.Do(db =>
{
var file = AddFile(db, seriesId, "Series Ch.45 MANUAL.cbz");
            file.SourceName = "Manual";
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 45, Language = "en" });
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 45, Language = "es", ChapterFileId = file.Id });
});
        WriteSeriesFile("Series Ch.45 MANUAL.cbz");
        var plan = await PlanAsync(seriesId);
        var single = Single(plan.Files);
        Empty(single.Gains);
        Empty(single.Loses);
    }
    [Fact] public async Task Files_whose_chapters_a_provider_volume_holds_are_superseded() {
        var seriesId = SeedSeries();
        using (var db = _db.NewContext()) {
            foreach (var number in Enumerable.Range(1, 3)) {
                var file = AddFile(db, seriesId, $"Series Ch.{number}.cbz");
                db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Volume = 1, Language = "en", ChapterFileId = file.Id });
                db.SaveChanges();
                WriteSeriesFile($"Series Ch.{number}.cbz");
            }
        }
        WriteSeriesFile("Series v01.cbz");
        WriteSeriesFile("Series v01 (Digital).cbz");
        var plan = await PlanAsync(seriesId);
        Equal(4, plan.SupersededCount);
        All(plan.Files.Where(f => !f.IsVolume), f => True(f.Superseded));
        True(Single(plan.Files, f => f.FileName == "Series v01.cbz").Superseded);
        Equal(["1", "2", "3"], Single(plan.Files, f => f.FileName == "Series v01 (Digital).cbz").Chapters);
    }
    private int SeedCompletedSeries(int[]? providerVolumeFive = null) {
        var seriesId = SeedSeries(s => { s.Status = SeriesStatus.Completed; s.TotalVolumes = 12; s.TotalChapters = 120; });
        _db.Do(db =>
{
db.Chapters.AddRange(Enumerable.Range(1, 120).Select(n => new Chapter { SeriesId = seriesId, Number = n, Volume = providerVolumeFive?.Contains(n) == true ? 5 : null, Language = "en" }));
});
        foreach (var volume in Enumerable.Range(1, 12)) {
            WriteSeriesFile($"Series v{volume:00}.cbz");
        }
        return seriesId;
    }
    private (int SeriesId, int EnglishId, int SpanishId) SeedTwoLanguageChapter() {
        var seriesId = SeedSeries();
        using var db = _db.NewContext();
        var english = new Chapter { SeriesId = seriesId, Number = 45, Language = "en" };
        var spanish = new Chapter { SeriesId = seriesId, Number = 45, Language = "es" };
        db.Chapters.AddRange(english, spanish);
        db.SaveChanges();
        return (seriesId, english.Id, spanish.Id);
    }
    private int SeedSeries(Action<Series>? configure = null) {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();
        var series = new Series { Title = "Series", SortTitle = "Series", FolderName = "Series", RootFolderId = rootFolder.Id };
        configure?.Invoke(series);
        db.Series.Add(series);
        db.SaveChanges();
        return series.Id;
    }
    private static ChapterFile AddFile(MakiDbContext db, int seriesId, string fileName) {
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = Combine("Series", fileName), SourceName = "mangadex", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file;
    }
    private void WriteSeriesFile(string fileName, IReadOnlyList<string>? pageNames = null) => WriteCbz(Combine(_root, "Series", fileName), pageNames ?? ["001.png"]);
    private async Task<RelinkPlan> PlanAsync(int seriesId) { using var context = _db.NewContext(); var loaded = await context.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId); return await Planner(context).PlanAsync(loaded, RelinkOptions.None); }
    private async Task<RelinkResult> ApplyAsync(int seriesId, bool deleteSuperseded = false, IReadOnlyCollection<string>? confirmedSuperseded = null) {
        using var context = _db.NewContext();
        var loaded = await context.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
        return await Planner(context).ApplyAsync(loaded, RelinkOptions.None, deleteSuperseded, confirmedSuperseded ?? []);
    }
    private (int SeriesId, int ChapterId, string SinglePath) SeedSupersededSingle() {
        var seriesId = SeedSeries();
        int chapterId;
        string singlePath;
        using (var db = _db.NewContext()) {
            var file = AddFile(db, seriesId, "Series Vol.1 Ch.1.cbz");
            singlePath = file.RelativePath;
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, Volume = 1, Language = "en", ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            chapterId = chapter.Id;
        }
        WriteSeriesFile("Series Vol.1 Ch.1.cbz", ["Series - c001 - p001.png"]);
        WriteSeriesFile("Series v01 (Digital).cbz", ["Series - c001 - p001 [Grp].png"]);
        return (seriesId, chapterId, singlePath);
    }
    [Fact] public async Task Apply_deletes_a_superseded_file_the_caller_confirmed() {
        var (seriesId, chapterId, singlePath) = SeedSupersededSingle();
        var plan = await PlanAsync(seriesId);
        Equal([singlePath], plan.Files.Where(f => f.Superseded).Select(f => f.RelativePath));
        var result = await ApplyAsync(seriesId, deleteSuperseded: true, confirmedSuperseded: [singlePath]);
        Equal(1, result.Deleted);
        False(File.Exists(Combine(_root, singlePath)));
        using var check = _db.NewContext();
        var chapter = check.Chapters.Single(c => c.Id == chapterId);
        EndsWith("Series v01 (Digital).cbz", check.ChapterFiles.Single(f => f.Id == chapter.ChapterFileId).RelativePath);
        DoesNotContain(check.ChapterFiles, f => f.RelativePath == singlePath);
        var entry = Single(check.RecycleBin.IgnoreQueryFilters());
        Equal(singlePath, entry.RelativePath);
        True(File.Exists(Combine(_root, entry.BinPath)));
    }
    [Fact] public async Task Apply_keeps_a_superseded_file_the_caller_never_saw() {
        var (seriesId, chapterId, singlePath) = SeedSupersededSingle();
        var result = await ApplyAsync(seriesId, deleteSuperseded: true, confirmedSuperseded: []);
        Equal(0, result.Deleted);
        Equal(1, result.Moved);
        True(File.Exists(Combine(_root, singlePath)));
        using var check = _db.NewContext();
        var chapter = check.Chapters.Single(c => c.Id == chapterId);
        EndsWith("Series v01 (Digital).cbz", check.ChapterFiles.Single(f => f.Id == chapter.ChapterFileId).RelativePath);
    }
    [Fact] public async Task Plan_ignores_a_series_folder_that_escapes_the_root() {
        var seriesId = SeedSeries(s => s.FolderName = Combine("..", "Outside"));
        _db.Do(db => db.RootFolders.Find(db.Series.Single(s => s.Id == seriesId).RootFolderId)!.Path = Combine(_root, "lib"));
        Directory.CreateDirectory(Combine(_root, "lib"));
        WriteCbz(Combine(_root, "Outside", "Series v01.cbz"), ["Series - c001 - p001.png"]);
        var plan = await PlanAsync(seriesId);
        Empty(plan.Files);
    }
    [Fact] public async Task Apply_keeps_a_superseded_file_another_series_records() {
        var (seriesId, _, singlePath) = SeedSupersededSingle();
        var otherId = SeedSeries(s => { s.Title = "Other"; s.SortTitle = "Other"; s.FolderName = "Other"; });
        _db.Do(db =>
{
db.ChapterFiles.Add(new ChapterFile { SeriesId = otherId, RelativePath = singlePath, SourceName = "manual", DateAdded = DateTime.UtcNow });
});
        var result = await ApplyAsync(seriesId, deleteSuperseded: true, confirmedSuperseded: [singlePath]);
        Equal(0, result.Deleted);
        Equal(1, result.Kept);
        Equal(0, result.Failed);
        True(File.Exists(Combine(_root, singlePath)));
        using var check = _db.NewContext();
        DoesNotContain(check.ChapterFiles, f => f.SeriesId == seriesId && f.RelativePath == singlePath);
        Single(check.ChapterFiles, f => f.SeriesId == otherId);
    }
    [Fact] public async Task Apply_without_delete_leaves_a_confirmed_superseded_file_on_disk() {
        var (seriesId, _, singlePath) = SeedSupersededSingle();
        var result = await ApplyAsync(seriesId, deleteSuperseded: false, confirmedSuperseded: [singlePath]);
        Equal(0, result.Deleted);
        Equal(1, result.Superseded);
        True(File.Exists(Combine(_root, singlePath)));
    }
    private FileRelinkPlanner Planner(MakiDbContext context) {
        var scans = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
        return new FileRelinkPlanner(context, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), scans, new ChapterFileDeletion(context, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System, TestRecycleBin.For(context), NullLogger<ChapterFileDeletion>.Instance), NullLogger<FileRelinkPlanner>.Instance);
    }
    private static void WriteCbz(string path, IReadOnlyList<string> pageNames) {
        Directory.CreateDirectory(GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in pageNames) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write("page"); }
    }
}
