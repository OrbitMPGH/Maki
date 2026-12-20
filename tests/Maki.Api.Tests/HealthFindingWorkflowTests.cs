using Maki.Core.Reading;
namespace Maki.Api.Tests;
public sealed class HealthFindingWorkflowTests : IDisposable {
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-flow-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root, true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!, null!, fixture.ScopeFactory(), NullLogger<KavitaScanService>.Instance), TestQuality.Create());
    private HealthController Controller(MakiDbContext db) => new(db, null!, Operations(db), new HealthMatchService(db), new TestCurrentUser(1), null!, Loc, null!, null!, NullLogger<HealthController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    private void WriteChapter(string relative, string comicInfo = "<ComicInfo/>", int seed = 1) {
        var path = Combine(root, relative);
        Directory.CreateDirectory(GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 0; i < 3; i++) {
            using var stream = zip.CreateEntry($"{i:000}.png").Open();
            var image = new Raster(8, 8);
            for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++) image[x, y] = new Rgba((byte)(x * (i + seed)), (byte)(y * 7), 40); stream.Write(image.EncodePng());
        }
        using var info = zip.CreateEntry("ComicInfo.xml").Open();
        info.Write(UTF8.GetBytes(comicInfo));
    }
    private sealed record Library(RootFolder Root, Series Series, ChapterFile Record, Chapter Chapter, HealthFile File);
    private async Task<Library> SeedLinked(MakiDbContext db, string folder = "Series", string name = "Series Ch.1.cbz", bool verify = true) {
        var rootFolder = new RootFolder { Path = root };
        db.RootFolders.Add(rootFolder);
        await db.SaveChangesAsync();
        var series = new Series { Title = "Series", SortTitle = "series", FolderName = folder, RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        var relative = Combine(folder, name);
        WriteChapter(relative);
        var record = new ChapterFile { SeriesId = series.Id, RelativePath = relative, Size = new FileInfo(Combine(root, relative)).Length, PageCount = 3 };
        db.ChapterFiles.Add(record);
        await db.SaveChangesAsync();
        var chapter = new Chapter { SeriesId = series.Id, ChapterFileId = record.Id, Number = 1, Wanted = true };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync();
        var file = new HealthFile { RootFolderId = rootFolder.Id, RelativePath = relative, ChapterFileId = record.Id, SeriesId = series.Id };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file, root, true, default, 0, verify);
        return new(rootFolder, series, record, chapter, file);
    }
    private async Task<HealthFile> MoveFolder(MakiDbContext db, Library lib, string to, string comicInfo = "<ComicInfo><Year>2024</Year></ComicInfo>", bool verify = true) {
        var name = GetFileName(lib.File.RelativePath);
        File.Delete(Combine(root, lib.File.RelativePath));
        Directory.Delete(Combine(root, GetDirectoryName(lib.File.RelativePath)!));
        var relative = Combine(to, name);
        WriteChapter(relative, comicInfo);
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(lib.File, root, true, default);
        var moved = new HealthFile { RootFolderId = lib.Root.Id, RelativePath = relative };
        db.HealthFiles.Add(moved);
        await db.SaveChangesAsync();
        await scan.AnalyzeAsync(moved, root, true, default, 0, verify);
        return moved;
    }
    [Fact] public async Task A_missing_file_is_not_also_reported_as_a_size_mismatch() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        File.Delete(Combine(root, lib.File.RelativePath));
        await new HealthScanService(db).AnalyzeAsync(lib.File, root, true, default);
        var open = db.HealthFindings.AsNoTracking().Where(f => f.FileId == lib.File.Id && f.Version == lib.File.Version && f.State == "open").Select(f => f.Kind).ToList();
        Equal(["missing"], open);
    }
    [Fact] public async Task A_size_mismatch_left_open_on_a_missing_file_closes_on_the_next_pass() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        File.Delete(Combine(root, lib.File.RelativePath));
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(lib.File, root, true, default);
        db.HealthFindings.Add(new HealthFinding { FileId = lib.File.Id, Version = lib.File.Version, Kind = "sizeMismatch", Severity = "warning", MessageKey = "health.finding.sizeMismatch" });
        await db.SaveChangesAsync();
        await scan.AnalyzeAsync(lib.File, root, true, default);
        False(db.HealthFindings.AsNoTracking().Any(f => f.FileId == lib.File.Id && f.Kind == "sizeMismatch" && f.State == "open"));
    }
    [Fact] public async Task A_renamed_folder_is_found_by_its_pages_and_relinked_with_the_series() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        var moved = await MoveFolder(db, lib, "Series (2024)");
        var found = (await HealthMovedFiles.FindAsync(db, [lib.File.Id], default))[lib.File.Id];
        Equal(moved.Id, found.TargetId);
        Equal(HealthMovedFiles.SamePages, found.Evidence);
        await Operations(db).RelinkMovedAsync(lib.File.Id, lib.File.Version, moved.Id, moved.Version, false, 1, default);
        var record = db.ChapterFiles.AsNoTracking().Single();
        Equal(lib.Record.Id, record.Id);
        Equal(moved.RelativePath, record.RelativePath);
        Equal(moved.Size, record.Size);
        Equal(record.Id, db.Chapters.AsNoTracking().Single().ChapterFileId);
        True(db.HealthFiles.AsNoTracking().Single(f => f.Id == lib.File.Id).Removed);
        Equal(record.Id, db.HealthFiles.AsNoTracking().Single(f => f.Id == moved.Id).ChapterFileId);
        False(db.HealthFindings.AsNoTracking().Any(f => (f.FileId == lib.File.Id || f.Kind == "unlinked") && f.State == "open"));
        Equal("Series (2024)", db.Series.AsNoTracking().Single().FolderName);
    }
    [Fact] public async Task An_indexed_copy_with_the_same_page_count_and_size_is_a_likely_match() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db, verify: false);
        var moved = await MoveFolder(db, lib, "Series (2024)", verify: false);
        var found = (await HealthMovedFiles.FindAsync(db, [lib.File.Id], default))[lib.File.Id];
        Equal(moved.Id, found.TargetId);
        Equal(HealthMovedFiles.Likely, found.Evidence);
    }
    [Fact] public async Task A_name_only_match_is_refused_in_bulk_and_allowed_one_at_a_time() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        File.Delete(Combine(root, lib.File.RelativePath));
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(lib.File, root, true, default);
        var relative = Combine("Elsewhere", GetFileName(lib.File.RelativePath));
        Directory.CreateDirectory(Combine(root, "Elsewhere"));
        using (var zip = ZipFile.Open(Combine(root, relative), ZipArchiveMode.Create))
        { using var s = zip.CreateEntry("001.png").Open(); s.Write(new Raster(4, 4).EncodePng()); }
        var other = new HealthFile { RootFolderId = lib.Root.Id, RelativePath = relative };
        db.HealthFiles.Add(other);
        await db.SaveChangesAsync();
        await scan.AnalyzeAsync(other, root, true, default, 0, true);
        var service = Operations(db);
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.RelinkMovedAsync(lib.File.Id, lib.File.Version, other.Id, other.Version, false, 1, default));
        Equal("error.health.relinkWeakMatch", refused.Key);
        Equal(lib.File.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        await service.RelinkMovedAsync(lib.File.Id, lib.File.Version, other.Id, other.Version, true, 1, default);
        Equal(relative, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        Equal("Series", db.Series.AsNoTracking().Single().FolderName);
    }
    [Fact] public async Task A_scan_relinks_a_renamed_folder_by_itself() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        var moved = await MoveFolder(db, lib, "Series (2024)");
        Equal(1, await Operations(db).RelinkFoundMovesAsync(null, default));
        Equal(moved.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        True(db.HealthFiles.AsNoTracking().Single(f => f.Id == lib.File.Id).Removed);
        Equal("Series (2024)", db.Series.AsNoTracking().Single().FolderName);
        Null(db.HealthHistory.AsNoTracking().Single(h => h.MessageKey == "health.history.relinkedMoved").UserId);
        Equal($"[{moved.Id}]", db.HealthScans.AsNoTracking().Single().FileIdsJson);
    }
    [Fact] public async Task A_series_scan_relinks_only_that_series_missing_files() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        var moved = await MoveFolder(db, lib, "Series (2024)");
        var other = new Series { Title = "Other", SortTitle = "other", FolderName = "Other", RootFolderId = lib.Root.Id };
        db.Series.Add(other);
        await db.SaveChangesAsync();
        Equal(0, await Operations(db).RelinkFoundMovesAsync(lib.Root.Id, default, other.Id));
        Equal(lib.File.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        Equal(1, await Operations(db).RelinkFoundMovesAsync(lib.Root.Id, default, lib.Series.Id));
        Equal(moved.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
    }
    [Fact] public async Task A_scan_leaves_a_name_only_match_for_a_reviewer() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        File.Delete(Combine(root, lib.File.RelativePath));
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(lib.File, root, true, default);
        var relative = Combine("Elsewhere", GetFileName(lib.File.RelativePath));
        Directory.CreateDirectory(Combine(root, "Elsewhere"));
        using (var zip = ZipFile.Open(Combine(root, relative), ZipArchiveMode.Create))
        { using var s = zip.CreateEntry("001.png").Open(); s.Write(new Raster(4, 4).EncodePng()); }
        var other = new HealthFile { RootFolderId = lib.Root.Id, RelativePath = relative };
        db.HealthFiles.Add(other);
        await db.SaveChangesAsync();
        await scan.AnalyzeAsync(other, root, true, default, 0, true);
        Equal(0, await Operations(db).RelinkFoundMovesAsync(null, default));
        Equal(lib.File.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        Empty(db.HealthScans.AsNoTracking());
    }
    [Fact] public async Task A_copy_inside_another_series_folder_is_never_offered() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        db.Series.Add(new Series { Title = "Other", SortTitle = "other", FolderName = "Other", RootFolderId = lib.Root.Id });
        await db.SaveChangesAsync();
        await MoveFolder(db, lib, "Other");
        Empty(await HealthMovedFiles.FindAsync(db, [lib.File.Id], default));
    }
    [Fact] public async Task Updating_a_record_takes_the_size_on_disk_and_queues_a_scan() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        var record = db.ChapterFiles.Single();
        record.Size += 250;
        record.MeasuredAtUtc = DateTime.UtcNow;
        record.ConversionSavedBytes = 10;
        await db.SaveChangesAsync();
        Equal(1, await Operations(db).RefreshRecordsAsync([lib.File.Id], 1, default));
        var after = db.ChapterFiles.AsNoTracking().Single();
        Equal(new FileInfo(Combine(root, lib.File.RelativePath)).Length, after.Size);
        Null(after.MeasuredAtUtc);
        Equal(0, after.ConversionSavedBytes);
        Contains(db.HealthScans.AsNoTracking(), s => s.FileIdsJson.Contains(lib.File.Id.ToString()));
    }
    [Fact] public async Task Getting_a_new_copy_verifies_first_and_requests_nothing_when_the_file_reads_clean() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db, verify: false);
        db.HealthFindings.Add(new HealthFinding { FileId = lib.File.Id, Version = lib.File.Version, Kind = "damagedImage", Severity = "error", MessageKey = "health.finding.cannotRead" });
        await db.SaveChangesAsync();
        var result = await Controller(db).RepairAuto(new HealthController.FileReview(lib.File.Id, lib.File.Version), new HealthScanService(db), default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        Equal("clean", body.GetProperty("state").GetString());
        Equal(ArchiveHealthAnalyzer.VerifyVersion, db.HealthFiles.AsNoTracking().Single().VerifiedVersion);
        Empty(db.HealthOperations);
    }
    [Fact] public async Task Bulk_replacements_queue_one_verify_for_files_only_indexed_so_far() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db, verify: false);
        var result = await Controller(db).RepairBulk(new HealthController.BulkRepair([new(lib.File.Id, lib.File.Version)]), default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        Equal(0, body.GetProperty("requested").GetInt32());
        Equal(1, body.GetProperty("verifying").GetInt32());
        var scan = db.HealthScans.AsNoTracking().Single();
        True(scan.Verify);
        Empty(db.HealthOperations);
    }
    [Fact] public async Task Unlinked_files_are_sorted_into_what_each_one_needs() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        db.Chapters.Add(new Chapter { SeriesId = lib.Series.Id, Number = 2 });
        await db.SaveChangesAsync();
        var scan = new HealthScanService(db);
        async Task<HealthFile> Add(string relative, int seed) {
            WriteChapter(relative, seed: seed);
            var file = new HealthFile { RootFolderId = lib.Root.Id, RelativePath = relative };
            db.HealthFiles.Add(file);
            await db.SaveChangesAsync();
            await scan.AnalyzeAsync(file, root, true, default, 0, true);
            return file;
        }
        var import = await Add(Combine("Series", "Series Ch.2.cbz"), 2);
        var rival = await Add(Combine("Series", "Series Ch.1 [other].cbz"), 3);
        var noChapter = await Add(Combine("Series", "Series Ch.9.cbz"), 4);
        var outside = await Add(Combine("Loose", "Loose Ch.1.cbz"), 5);
        var result = await Controller(db).Files(kind: "unlinked", ct: default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        var cases = body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("Id").GetInt32(), i => i.GetProperty("detail").GetProperty("Case").GetString());
        Equal(HealthMatchService.Cases.Import, cases[import.Id]);
        Equal(HealthMatchService.Cases.Rival, cases[rival.Id]);
        Equal(HealthMatchService.Cases.NoChapter, cases[noChapter.Id]);
        Equal(HealthMatchService.Cases.Outside, cases[outside.Id]);
        var importable = body.GetProperty("cases").GetProperty("importable");
        Equal(import.Id, importable.GetProperty("items").EnumerateArray().Single().GetProperty("Id").GetInt32());
        Equal("Loose", body.GetProperty("cases").GetProperty("outside").EnumerateArray().Single().GetProperty("folder").GetString());
        var filtered = await Controller(db).Files(kind: "unlinked", fileCase: HealthMatchService.Cases.Rival, ct: default);
        var rows = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(filtered).Value).GetProperty("items");
        Equal(rival.Id, rows.EnumerateArray().Single().GetProperty("Id").GetInt32());
    }
    [Fact] public async Task The_missing_filter_offers_moved_files_for_one_relink_and_groups_the_rest_by_folder() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        var moved = await MoveFolder(db, lib, "Series (2024)");
        var result = await Controller(db).Files(kind: "missing", ct: default);
        var moves = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value).GetProperty("moves");
        Equal(1, moves.GetProperty("total").GetInt32());
        var item = moves.GetProperty("items").EnumerateArray().Single();
        Equal(moved.Id, item.GetProperty("TargetId").GetInt32());
        Empty(moves.GetProperty("gone").EnumerateArray());
    }
    [Fact] public async Task A_file_two_missing_records_could_claim_is_offered_to_neither_and_is_not_gone() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db);
        await MoveFolder(db, lib, "Series (2024)");
        var other = new ChapterFile { SeriesId = lib.Series.Id, RelativePath = Combine("Series", "Old", "Series Ch.1.cbz") };
        db.ChapterFiles.Add(other);
        await db.SaveChangesAsync();
        db.HealthFiles.Add(new HealthFile { RootFolderId = lib.Root.Id, RelativePath = other.RelativePath, ChapterFileId = other.Id, SeriesId = lib.Series.Id, Size = -1 });
        await db.SaveChangesAsync();
        var ambiguous = new HashSet<int>();
        Empty(await HealthMovedFiles.FindAsync(db, [lib.File.Id], default, ambiguous));
        Equal([lib.File.Id], ambiguous);
        var result = await Controller(db).Files(kind: "missing", search: "Ch.1", ct: default);
        var moves = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value).GetProperty("moves");
        Equal(0, moves.GetProperty("total").GetInt32());
        Empty(moves.GetProperty("gone").EnumerateArray());
    }
    [Fact] public async Task A_folder_renamed_only_in_case_is_followed() {
        using var db = fixture.NewContext();
        var lib = await SeedLinked(db, folder: "series");
        var oldPath = lib.Record.RelativePath;
        Directory.Move(Combine(root, "series"), Combine(root, "Series-tmp"));
        Directory.Move(Combine(root, "Series-tmp"), Combine(root, "Series"));
        lib.Record.RelativePath = Combine("Series", GetFileName(oldPath));
        await db.SaveChangesAsync();
        await Operations(db).FollowFolderAsync(lib.Record, oldPath, lib.Root, 1, default);
        Equal("Series", db.Series.AsNoTracking().Single().FolderName);
    }
}
