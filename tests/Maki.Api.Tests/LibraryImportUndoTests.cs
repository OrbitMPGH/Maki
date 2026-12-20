using System.Security.Cryptography;
using Maki.Core.Naming;
using Maki.Core.Tests;
using SharpCompress.Common;
using SharpCompress.Writers;
namespace Maki.Api.Tests;
public class LibraryImportUndoTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly SourceMatchQueue _queue = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-import-undo-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _configDir =
        Combine(GetTempPath(), "maki-import-undo-config-" + Guid.NewGuid().ToString("N")[..8]);
    public LibraryImportUndoTests() { Directory.CreateDirectory(_root); }
    public void Dispose() {
        _db.Dispose();
        foreach (var dir in new[] { _root, _configDir }) {
            if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); }
        }
    }
    private string At(params string[] parts) => Combine([_root, .. parts]);
    private static void WriteZip(string path) { Directory.CreateDirectory(GetDirectoryName(path)!); using var archive = ZipFile.Open(path, ZipArchiveMode.Create); using var writer = new StreamWriter(archive.CreateEntry("001.png").Open()); writer.Write("page " + GetFileName(path)); }
    private static void WriteTar(string path) { Directory.CreateDirectory(GetDirectoryName(path)!); using var stream = File.Create(path); using var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, new WriterOptions(CompressionType.None)); writer.Write("001.png", new MemoryStream(UTF8.GetBytes("tar page")), DateTime.UtcNow); }
    private void WriteFixture(string folder) {
        WriteZip(At(folder, "Chainsaw Man 001.cbz"));
        WriteZip(At(folder, "Chainsaw Man 002.zip"));
        Directory.CreateDirectory(At(folder, "Chainsaw Man 003"));
        File.WriteAllText(At(folder, "Chainsaw Man 003", "001.png"), "loose page");
        WriteTar(At(folder, "Chainsaw Man 004.cbz"));
        File.WriteAllText(At(folder, "notes.txt"), "the user's own notes");
    }
    private static Dictionary<string, string> Fingerprint(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => GetRelativePath(dir, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
    private CbzLinkService LinkService(MakiDbContext db) {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(db, registry, new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceAvailability(_settings, registry), TestQuality.Create(registry), _settings,
            NullLogger<CbzLinkService>.Instance,
            new ChapterFromFilesService(db, new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance), _settings, NullLogger<ChapterFromFilesService>.Instance));
    }
    private LibraryImportService ImportService(MakiDbContext db) => new(db, [new FixedProvider()], null!, LinkService(db), _queue, new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()), _settings, new NamingService(_settings), new StatsEventService(db), new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), Loc, new TestCurrentUser(1),
        new SeriesArchiveService(db, null!, null!, null!, null!, null!, null!, null!, null!, new TestCurrentUser(1), null!, TimeProvider.System, _db.ScopeFactory(), NullLogger<SeriesArchiveService>.Instance),
        NullLogger<LibraryImportService>.Instance);
    private LibraryImportUndoService UndoService(MakiDbContext db, ICurrentUser? user = null) => new(db, _queue, new CoverService(null!, new AppPaths(_configDir), _settings, NullLogger<CoverService>.Instance), new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new MangaBakaLocalStore(
            new MangaBakaDumpOptions("", _configDir), NullLogger<MangaBakaLocalStore>.Instance),
        Loc, user ?? new TestCurrentUser(1), NullLogger<LibraryImportUndoService>.Instance);
    private SourceMatchWorkerHostedService Worker() {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddSingleton<EventBroadcaster>(sp => new EventBroadcaster(new NoopHubContext(), sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped(sp => LinkService(sp.GetRequiredService<MakiDbContext>()));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new SourceMatchWorkerHostedService(_queue, scopes, NullLogger<SourceMatchWorkerHostedService>.Instance);
    }
    private int SeedRoot() {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        return root.Id;
    }
    private async Task<ImportResult> ImportAsync(int rootId, string folder, string batch = "batch-1", string providerId = "42") { await using var db = _db.NewContext(); var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem(folder, providerId), operationId: batch); True(result.Success, result.Error); return result; }
    private async Task<int> RecordIdAsync() { await using var db = _db.NewContext(); return (await db.ImportBatchFolders.SingleAsync()).Id; }
    private async Task<ImportUndoOutcome> UndoAsync(int recordId, ICurrentUser? user = null) { await using var db = _db.NewContext(); return (await UndoService(db, user).UndoFolderAsync(recordId, default))!; }
    [Fact] public async Task Undo_removes_what_the_import_made_and_leaves_every_original_file_alone() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var originals = Fingerprint(At("chainsaw raws"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        NotEqual("chainsaw raws", result.NewFolderName);
        True(File.Exists(At(result.NewFolderName!, "Chainsaw Man 002.cbz")));
        True(File.Exists(At(result.NewFolderName!, "Chainsaw Man 004.cbt")));
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Null(outcome.Warnings);
        False(Directory.Exists(At(result.NewFolderName!)));
        Equal(originals, Fingerprint(At("chainsaw raws")));
        await using var check = _db.NewContext();
        Empty(check.Series);
        Empty(check.ChapterFiles);
        NotNull((await check.ImportBatchFolders.SingleAsync()).UndoneAt);
    }
    [Fact] public async Task Undo_cancels_the_deferred_match_and_link_so_neither_runs_afterwards() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        var seriesId = result.SeriesId!.Value;
        await using (var db = _db.NewContext()) { var series = await db.Series.SingleAsync(); True(series.SourceMatchPending); NotEqual(PendingImportLink.None, series.PendingImportLink); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        await Worker().MatchAsync(seriesId, default);
        await Worker().LinkAsync(seriesId, default);
        False(_queue.LinkReader.TryRead(out _));
        await using var check = _db.NewContext();
        Empty(check.Series);
    }
    [Fact] public async Task Undo_waits_for_a_running_match_and_refuses_when_it_does_not_finish_in_time() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        var seriesId = result.SeriesId!.Value;
        while (_queue.TryReadMatch(out _)) {
        }
        var running = new TaskCompletionSource();
        True(_queue.TryBeginMatch(seriesId, running.Task));
        var wait = LibraryImportUndoService.MatchWait;
        LibraryImportUndoService.MatchWait = Ms(100);
        try {
            var refused = await UndoAsync(await RecordIdAsync());
            False(refused.Undone);
            StartsWith("error.libraryImport.undoMatchRunning", refused.Error);
            await using (var check = _db.NewContext()) { var series = await check.Series.SingleAsync(); True(series.SourceMatchPending); Equal(PendingImportLink.LinkAndComicInfo, series.PendingImportLink); True(_queue.TryReadMatch(out var requeued)); Equal(seriesId, requeued); }
            _queue.EndMatch(seriesId);
            running.SetResult();
            var outcome = await UndoAsync(await RecordIdAsync());
            True(outcome.Undone, outcome.Error);
        } finally { LibraryImportUndoService.MatchWait = wait; }
    }
    [Fact] public async Task Undo_is_refused_and_changes_nothing_once_a_chapter_was_downloaded_into_the_series() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var result = await ImportAsync(rootId, "chainsaw raws");
        await using (var db = _db.NewContext()) {
            db.ChapterFiles.Add(new ChapterFile { SeriesId = result.SeriesId!.Value, RelativePath = Combine(result.NewFolderName!, "Chainsaw Man 005.cbz"), SourceName = "mangadex", });
            await db.SaveChangesAsync();
        }
        var after = Fingerprint(At(result.NewFolderName!));
        var outcome = await UndoAsync(await RecordIdAsync());
        False(outcome.Undone);
        StartsWith("error.libraryImport.undoDownloadedSince", outcome.Error);
        Equal(after, Fingerprint(At(result.NewFolderName!)));
        await using var check = _db.NewContext();
        Single(check.Series);
        Null((await check.ImportBatchFolders.SingleAsync()).UndoneAt);
    }
    [Fact] public async Task Undo_is_refused_when_somebody_read_the_series_since() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        await using (var db = _db.NewContext()) {
            var chapter = new Chapter { SeriesId = result.SeriesId!.Value, Number = 1, Language = "en" };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync();
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = chapter.SeriesId, ChapterId = chapter.Id, PageIndex = 3, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
            await db.SaveChangesAsync();
        }
        var outcome = await UndoAsync(await RecordIdAsync());
        False(outcome.Undone);
        StartsWith("error.libraryImport.undoHasProgress", outcome.Error);
        True(Directory.Exists(At(result.NewFolderName!)));
        await using var check = _db.NewContext();
        Single(check.Series);
    }
    [Fact] public async Task Undo_of_an_import_into_an_existing_series_keeps_the_series_and_moves_merged_files_back() {
        var rootId = SeedRoot();
        int seriesId;
        await using (var db = _db.NewContext()) {
            var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            db.Chapters.AddRange(Enumerable.Range(1, 2).Select(n => new Chapter { SeriesId = series.Id, Number = n, Language = "en" }));
            await db.SaveChangesAsync();
            seriesId = series.Id;
        }
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("cm raws", "Chainsaw Man 002.zip"));
        var originals = Fingerprint(At("cm raws"));
        ImportResult result;
        await using (var db = _db.NewContext()) { result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); }
        True(result.Success, result.Error);
        False(Directory.Exists(At("cm raws")));
        await using (var db = _db.NewContext()) { Equal(2, await db.Chapters.CountAsync(c => c.SeriesId == seriesId && c.ChapterFileId != null)); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Equal(originals, Fingerprint(At("cm raws")));
        Empty(Directory.EnumerateFileSystemEntries(At("Chainsaw Man")));
        await using var check = _db.NewContext();
        var kept = await check.Series.SingleAsync();
        Equal(seriesId, kept.Id);
        Equal("Chainsaw Man", kept.FolderName);
        Empty(check.ChapterFiles);
        Equal(0, await check.Chapters.CountAsync(c => c.ChapterFileId != null));
        Equal(2, await check.Chapters.CountAsync());
    }
    [Fact] public async Task A_batch_is_listed_undone_as_a_whole_and_refused_a_second_time() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        await ImportAsync(rootId, "chainsaw raws");
        await using (var db = _db.NewContext()) {
            var batch = Single(await UndoService(db).RecentAsync(rootId, default));
            Equal("batch-1", batch.BatchId);
            var folder = Single(batch.Folders);
            Equal("chainsaw raws", folder.OriginalFolderName);
            True(folder.CreatedSeries);
            True(folder.LinkPending);
            Equal(1, folder.FileCount);
            var outcomes = await UndoService(db).UndoBatchAsync("batch-1", default);
            True(Single(outcomes!).Undone);
            Null(await UndoService(db).UndoBatchAsync("no-such-batch", default));
        }
        var again = await UndoAsync(await RecordIdAsync());
        False(again.Undone);
        StartsWith("error.libraryImport.undoAlreadyDone", again.Error);
    }
    [Fact] public async Task Keep_original_folder_imports_undo_without_moving_anything() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var originals = Fingerprint(At("chainsaw raws"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        Equal("chainsaw raws", result.NewFolderName);
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Equal(originals, Fingerprint(At("chainsaw raws")));
    }
    [Fact] public async Task A_built_CBZ_whose_loose_pages_were_deleted_since_is_kept_as_the_only_copy() {
        var rootId = SeedRoot();
        Directory.CreateDirectory(At("loose raws"));
        File.WriteAllText(At("loose raws", "001.png"), "page one");
        File.WriteAllText(At("loose raws", "002.png"), "page two");
        var result = await ImportAsync(rootId, "loose raws");
        var builtName = result.NewFolderName + ".cbz";
        True(File.Exists(At(result.NewFolderName!, builtName)));
        File.Delete(At(result.NewFolderName!, "002.png"));
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Contains(outcome.Warnings!, w => w.StartsWith("error.libraryImport.undoKeptBuilt"));
        True(File.Exists(At("loose raws", builtName)));
        True(File.Exists(At("loose raws", "001.png")));
    }
    [Fact] public async Task A_match_that_is_still_running_gets_its_flags_back_and_no_early_link() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        var seriesId = result.SeriesId!.Value;
        while (_queue.TryReadMatch(out _)) {
        }
        await using (var db = _db.NewContext()) {
            db.SourceMappings.Add(new SourceMapping { SeriesId = seriesId, SourceName = "mangadex", SourceSeriesId = "x", Url = "https://example.invalid/x", });
            await db.SaveChangesAsync();
        }
        var running = new TaskCompletionSource();
        True(_queue.TryBeginMatch(seriesId, running.Task));
        var wait = LibraryImportUndoService.MatchWait;
        LibraryImportUndoService.MatchWait = Ms(100);
        try {
            var refused = await UndoAsync(await RecordIdAsync());
            StartsWith("error.libraryImport.undoMatchRunning", refused.Error);
            await using var check = _db.NewContext();
            var series = await check.Series.SingleAsync();
            True(series.SourceMatchPending);
            Equal(PendingImportLink.LinkAndComicInfo, series.PendingImportLink);
            False(_queue.LinkReader.TryRead(out _));
        } finally { LibraryImportUndoService.MatchWait = wait; _queue.EndMatch(seriesId); running.SetResult(); }
    }
    [Fact] public async Task Undo_refuses_to_rename_back_onto_a_name_another_series_owns() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        await using (var db = _db.NewContext()) {
            db.Series.Add(new Series { Title = "Other", SortTitle = "Other", FolderName = "chainsaw raws", RootFolderId = rootId, });
            await db.SaveChangesAsync();
        }
        var outcome = await UndoAsync(await RecordIdAsync());
        False(outcome.Undone);
        StartsWith("error.libraryImport.folderOwnedByOtherSeries", outcome.Error);
        True(Directory.Exists(At(result.NewFolderName!)));
        False(Directory.Exists(At("chainsaw raws")));
    }
    [Fact] public async Task A_failed_save_puts_the_pending_match_back_and_a_batch_keeps_going() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("monster raws", "Monster 001.cbz"));
        await ImportAsync(rootId, "chainsaw raws");
        await ImportAsync(rootId, "monster raws", providerId: "43");
        while (_queue.TryReadMatch(out _)) {
        }
        var options = new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(new FailingSave()).Options;
        await using (var failing = new MakiDbContext(options)) { var outcomes = await UndoService(failing).UndoBatchAsync("batch-1", default); Equal(2, outcomes!.Count); All(outcomes, o => StartsWith("error.libraryImport.undoFailed", o.Error)); }
        await using var check = _db.NewContext();
        All(await check.Series.ToListAsync(), s => { True(s.SourceMatchPending); Equal(PendingImportLink.LinkAndComicInfo, s.PendingImportLink); });
        All(await check.ImportBatchFolders.ToListAsync(), r => Null(r.UndoneAt));
        True(_queue.TryReadMatch(out _));
    }
    [Fact] public async Task Removing_a_created_series_needs_DeleteSeries_unless_the_caller_ran_the_import() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        await ImportAsync(rootId, "chainsaw raws");
        var id = await RecordIdAsync();
        var stranger = await UndoAsync(id, new TestCurrentUser(2, permissions: MakiPermission.ImportLibrary));
        False(stranger.Undone);
        StartsWith("error.libraryImport.undoNeedsDeleteSeries", stranger.Error);
        var importer = await UndoAsync(id, new TestCurrentUser(1, permissions: MakiPermission.ImportLibrary));
        True(importer.Undone, importer.Error);
        await using var check = _db.NewContext();
        var removed = await check.StatsEvents.SingleAsync(e => e.Type == StatsEventType.SeriesRemoved);
        Contains("\"providerId\":\"42\"", removed.PayloadJson);
    }
    [Fact] public async Task Putting_a_series_back_in_the_archive_needs_ArchiveSeries() {
        var rootId = SeedRoot();
        var archivedAt = Utc(2026, 9, 1, 12, 0, 0);
        await using (var db = _db.NewContext()) {
            var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, ArchivedAt = archivedAt, };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 1, Language = "en" });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); True(result.Success, result.Error); }
        await using (var db = _db.NewContext()) { Null((await db.Series.IgnoreQueryFilters().SingleAsync()).ArchivedAt); }
        var id = await RecordIdAsync();
        var refused = await UndoAsync(id, new TestCurrentUser(1, permissions: MakiPermission.ImportLibrary));
        False(refused.Undone);
        StartsWith("error.libraryImport.undoNeedsArchiveSeries", refused.Error);
        await using (var db = _db.NewContext()) { Null((await db.Series.IgnoreQueryFilters().SingleAsync()).ArchivedAt); Null((await db.ImportBatchFolders.SingleAsync()).UndoneAt); }
        var undone = await UndoAsync(id, new TestCurrentUser(1, permissions: MakiPermission.ImportLibrary | MakiPermission.ArchiveSeries));
        True(undone.Undone, undone.Error);
        await using (var db = _db.NewContext()) { Equal(archivedAt, (await db.Series.IgnoreQueryFilters().SingleAsync()).ArchivedAt); }
    }
    [Fact] public async Task Undo_refuses_when_the_series_files_were_renamed_since() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var result = await ImportAsync(rootId, "chainsaw raws");
        var folder = result.NewFolderName!;
        File.Move(At(folder, "Chainsaw Man 002.cbz"), At(folder, "Chainsaw Man - Ch.2.cbz"));
        await using (var db = _db.NewContext()) { var row = await db.ChapterFiles.SingleAsync(f => f.RelativePath.EndsWith("Chainsaw Man 002.cbz")); row.RelativePath = Combine(folder, "Chainsaw Man - Ch.2.cbz"); await db.SaveChangesAsync(); }
        var after = Fingerprint(At(folder));
        var outcome = await UndoAsync(await RecordIdAsync());
        False(outcome.Undone);
        StartsWith("error.libraryImport.undoFilesRenamed", outcome.Error);
        Equal(after, Fingerprint(At(folder)));
    }
    private async Task<int> ReserveUniqueSeriesIdAsync(int rootId) {
        await using var db = _db.NewContext();
        var placeholder = new Series { Id = Random.Shared.Next(1_000_000, int.MaxValue / 2), Title = "placeholder", SortTitle = "placeholder", FolderName = "placeholder-" + Guid.NewGuid().ToString("N"), RootFolderId = rootId, };
        db.Series.Add(placeholder);
        await db.SaveChangesAsync();
        return placeholder.Id;
    }
    private async Task DropSeriesAsync(int seriesId) { await using var db = _db.NewContext(); await db.Series.Where(s => s.Id == seriesId).ExecuteDeleteAsync(); }
    [Fact] public async Task Two_overlapping_refused_undos_leave_the_flags_the_first_put_back() {
        var rootId = SeedRoot();
        var placeholder = await ReserveUniqueSeriesIdAsync(rootId);
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        await DropSeriesAsync(placeholder);
        var seriesId = result.SeriesId!.Value;
        while (_queue.TryReadMatch(out _)) {
        }
        await using (var db = _db.NewContext()) {
            db.Series.Add(new Series { Title = "Other", SortTitle = "Other", FolderName = "chainsaw raws", RootFolderId = rootId, });
            await db.SaveChangesAsync();
        }
        var id = await RecordIdAsync();
        await using var a = _db.NewContext();
        await using var b = _db.NewContext();
        Task<ImportUndoOutcome> first, second;
        using (await SeriesLocks.SeriesAsync(seriesId, default)) { first = UndoService(a).UndoFolderAsync(id, default)!; await WaitForLockUsersAsync(seriesId, 2, first); second = UndoService(b).UndoFolderAsync(id, default)!; await WaitForLockUsersAsync(seriesId, 3, first, second); }
        var outcomes = await WhenAll(first, second);
        All(outcomes, o => StartsWith("error.libraryImport.folderOwnedByOtherSeries", o.Error));
        await using var check = _db.NewContext();
        var series = await check.Series.SingleAsync(s => s.Id == seriesId);
        True(series.SourceMatchPending);
        Equal(PendingImportLink.LinkAndComicInfo, series.PendingImportLink);
    }
    [Fact] public async Task A_retry_does_not_move_the_folder_onto_a_name_another_series_took_since() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var result = await ImportAsync(rootId, "chainsaw raws");
        File.WriteAllText(At("chainsaw raws"), "in the way");
        var first = await UndoAsync(await RecordIdAsync());
        Contains(first.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        File.Delete(At("chainsaw raws"));
        await using (var db = _db.NewContext()) {
            db.Series.Add(new Series { Title = "Other", SortTitle = "Other", FolderName = "chainsaw raws", RootFolderId = rootId, });
            await db.SaveChangesAsync();
        }
        var retry = await UndoAsync(await RecordIdAsync());
        True(retry.Undone, retry.Error);
        Contains(retry.Warnings!, w => w.StartsWith("error.libraryImport.undoFolderNotMoved"));
        Contains(retry.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        True(Directory.Exists(At(result.NewFolderName!)));
        False(Directory.Exists(At("chainsaw raws")));
    }
    [Fact] public async Task Two_undos_at_once_undo_once_and_the_second_says_so() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        var placeholder = await ReserveUniqueSeriesIdAsync(rootId);
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        await DropSeriesAsync(placeholder);
        var id = await RecordIdAsync();
        await using var a = _db.NewContext();
        await using var b = _db.NewContext();
        var seriesId = result.SeriesId!.Value;
        Task<ImportUndoOutcome> first, second;
        using (await SeriesLocks.SeriesAsync(seriesId, default)) { first = UndoService(a).UndoFolderAsync(id, default)!; await WaitForLockUsersAsync(seriesId, 2, first); second = UndoService(b).UndoFolderAsync(id, default)!; await WaitForLockUsersAsync(seriesId, 3, first, second); }
        var outcomes = await WhenAll(first, second);
        Single(outcomes, o => o.Undone);
        Single(outcomes, o => o.Error?.StartsWith("error.libraryImport.undoAlreadyDone") == true);
    }
    private static async Task WaitForLockUsersAsync(int seriesId, int users, params Task[] undos) {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (SeriesLocks.SeriesUsers(seriesId) < users) { True(DateTime.UtcNow < deadline, "the undo never reached the series lock"); DoesNotContain(undos, u => u.IsCompleted); await Task.Delay(5); }
    }
    [Fact] public async Task A_folder_that_could_not_be_moved_back_can_be_retried() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var originals = Fingerprint(At("chainsaw raws"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        File.WriteAllText(At("chainsaw raws"), "in the way");
        var first = await UndoAsync(await RecordIdAsync());
        True(first.Undone, first.Error);
        Contains(first.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        True(Directory.Exists(At(result.NewFolderName!)));
        await using (var db = _db.NewContext()) { var folder = Single(Single(await UndoService(db).RecentAsync(rootId, default)).Folders); True(folder.DiskPending); }
        File.Delete(At("chainsaw raws"));
        var retry = await UndoAsync(await RecordIdAsync());
        True(retry.Undone, retry.Error);
        Null(retry.Warnings);
        Equal(originals, Fingerprint(At("chainsaw raws")));
        await using var check = _db.NewContext();
        False(ImportOperations.Parse((await check.ImportBatchFolders.SingleAsync()).OperationsJson).DiskPending);
    }
    [WindowsFact]
    public async Task A_built_CBZ_that_could_not_be_removed_keeps_the_folder_in_place_for_the_retry() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var originals = Fingerprint(At("chainsaw raws"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        ImportUndoOutcome first;
        using (new FileStream(At(result.NewFolderName!, "Chainsaw Man 002.cbz"), FileMode.Open, FileAccess.Read, FileShare.None)) { first = await UndoAsync(await RecordIdAsync()); }
        True(first.Undone, first.Error);
        Contains(first.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        True(Directory.Exists(At(result.NewFolderName!)));
        False(Directory.Exists(At("chainsaw raws")));
        var retry = await UndoAsync(await RecordIdAsync());
        True(retry.Undone, retry.Error);
        Null(retry.Warnings);
        Equal(originals, Fingerprint(At("chainsaw raws")));
    }
    [Fact] public async Task A_rebuilt_original_left_set_aside_goes_back_under_its_name_even_when_its_CBZ_is_gone() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var originals = Fingerprint(At("chainsaw raws"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        File.Delete(At(result.NewFolderName!, "Chainsaw Man 004.cbz"));
        True(File.Exists(At(result.NewFolderName!, "Chainsaw Man 004.cbt")));
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Equal(originals, Fingerprint(At("chainsaw raws")));
    }
    [Fact] public async Task A_retry_whose_old_name_was_taken_again_stays_pending() {
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        var result = await ImportAsync(rootId, "chainsaw raws");
        File.WriteAllText(At("chainsaw raws"), "in the way");
        var first = await UndoAsync(await RecordIdAsync());
        Contains(first.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        File.Delete(At("chainsaw raws"));
        Directory.CreateDirectory(At("chainsaw raws"));
        var retry = await UndoAsync(await RecordIdAsync());
        True(retry.Undone, retry.Error);
        Contains(retry.Warnings!, w => w.StartsWith("error.libraryImport.undoDiskPending"));
        True(Directory.Exists(At(result.NewFolderName!)));
        await using var check = _db.NewContext();
        True(ImportOperations.Parse((await check.ImportBatchFolders.SingleAsync()).OperationsJson).DiskPending);
    }
    [Fact] public async Task A_built_CBZ_the_user_replaced_under_the_same_name_is_kept() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        WriteFixture("chainsaw raws");
        await ImportAsync(rootId, "chainsaw raws");
        var replaced = At("chainsaw raws", "Chainsaw Man 002.cbz");
        File.Delete(replaced);
        using (var archive = ZipFile.Open(replaced, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("001.png").Open())) { writer.Write("a better scan the user dropped in"); }
        var userCopy = HashOf(replaced);
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        Contains(outcome.Warnings!, w => w.StartsWith("error.libraryImport.undoKeptReplaced"));
        Equal(userCopy, HashOf(replaced));
        False(File.Exists(At("chainsaw raws", "Chainsaw Man 003.cbz")));
    }
    [Fact] public void A_ComicInfo_rewrite_keeps_the_built_digest() {
        var path = At("digest.cbz");
        WriteZip(path);
        var built = ImportBuiltFile.DigestOf(path);
        NotNull(built);
        var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "x" };
        True(Maki.Core.ComicInfo.ComicInfoUpdater.UpdateFile(path, series, Maki.Core.Parsing.ReleaseNameParser.ParseFileName("Chainsaw Man 001.cbz"), null));
        Equal(built, ImportBuiltFile.DigestOf(path));
    }
    [Fact] public async Task Undo_into_an_existing_series_marks_chapters_removed_again_that_were_removed_before() {
        var rootId = SeedRoot();
        var removedAt = Utc(2026, 9, 1, 12, 0, 0);
        await using (var db = _db.NewContext()) {
            var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 1, Language = "en", FileRemovedAt = removedAt });
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 2, Language = "en" });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("cm raws", "Chainsaw Man 002.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); True(result.Success, result.Error); }
        await using (var db = _db.NewContext()) { Null((await db.Chapters.SingleAsync(c => c.Number == 1)).FileRemovedAt); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        await using var check = _db.NewContext();
        var first = await check.Chapters.SingleAsync(c => c.Number == 1);
        Null(first.ChapterFileId);
        Equal(removedAt, DateTime.SpecifyKind(first.FileRemovedAt!.Value, DateTimeKind.Utc));
        Null((await check.Chapters.SingleAsync(c => c.Number == 2)).FileRemovedAt);
    }
    [Fact] public async Task Undo_into_an_existing_series_removes_the_chapters_its_files_built() {
        var rootId = SeedRoot();
        await using (var db = _db.NewContext()) {
            var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, };
            var mapping = new SourceMapping { SourceName = "test", SourceSeriesId = "cm" };
            series.SourceMappings.Add(mapping);
            db.Series.Add(series);
            await db.SaveChangesAsync();
            var listed = new Chapter { SeriesId = series.Id, Number = 1, Language = "en" };
            db.Chapters.Add(listed);
            await db.SaveChangesAsync();
            db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = listed.Id, SourceMappingId = mapping.Id, SourceChapterId = "c1" });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("cm raws", "Chainsaw Man 002.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); True(result.Success, result.Error); Equal(2, await db.Chapters.CountAsync()); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        await using var check = _db.NewContext();
        var left = await check.Chapters.SingleAsync();
        Equal((1m, (int?)null), (left.Number, left.ChapterFileId));
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_keeps_a_chapter_added_by_hand_after_the_import(bool deferredLink) {
        var rootId = SeedRoot();
        int seriesId;
        await using (var db = _db.NewContext()) {
            var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            if (!deferredLink) {
                db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 1, Language = "en" });
                await db.SaveChangesAsync();
            }
            seriesId = series.Id;
        }
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); True(result.Success, result.Error); Equal(deferredLink, result.LinkPending); }
        if (deferredLink) {
            await using (var db = _db.NewContext()) {
                db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en" });
                (await db.Series.SingleAsync()).SourceMatchPending = false;
                await db.SaveChangesAsync();
            }
            await Worker().LinkAsync(seriesId, default);
        }
        int handMade;
        await using (var db = _db.NewContext()) {
            var file = await db.ChapterFiles.SingleAsync();
            var chapter = new Chapter { SeriesId = seriesId, Number = 1.5m, Language = "en", ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync();
            handMade = chapter.Id;
        }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        await using var check = _db.NewContext();
        var kept = await check.Chapters.SingleAsync(c => c.Id == handMade);
        Null(kept.ChapterFileId);
    }
    [Fact] public async Task Undo_of_an_import_that_restored_an_archived_series_archives_it_again() {
        var rootId = SeedRoot();
        var archivedAt = Utc(2026, 9, 1, 12, 0, 0);
        await using (var db = _db.NewContext()) {
            db.Series.Add(new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = "Chainsaw Man", RootFolderId = rootId, MangaBakaId = 42, ArchivedAt = archivedAt, ArchivedByUserId = 1, });
            await db.SaveChangesAsync();
        }
        WriteZip(At("cm raws", "Chainsaw Man 001.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("cm raws", "42"), updateComicInfo: false, operationId: "batch-1"); True(result.Success, result.Error); Null((await db.Series.IgnoreQueryFilters().SingleAsync()).ArchivedAt); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        await using var check = _db.NewContext();
        var series = await check.Series.IgnoreQueryFilters().SingleAsync();
        Equal((archivedAt, (int?)1), (DateTime.SpecifyKind(series.ArchivedAt!.Value, DateTimeKind.Utc), series.ArchivedByUserId));
    }
    [Fact] public async Task A_refused_undo_keeps_a_rematch_queued_on_a_series_that_already_has_mappings() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "chainsaw raws");
        var seriesId = result.SeriesId!.Value;
        while (_queue.TryReadMatch(out _)) {
        }
        await using (var db = _db.NewContext()) {
            db.SourceMappings.Add(new SourceMapping { SeriesId = seriesId, SourceName = "mangadex", SourceSeriesId = "x", Url = "https://example.invalid/x", });
            var series = await db.Series.SingleAsync();
            series.SourceMatchPending = true;
            series.PendingImportLink = PendingImportLink.None;
            db.Series.Add(new Series { Title = "Other", SortTitle = "Other", FolderName = "chainsaw raws", RootFolderId = rootId, });
            await db.SaveChangesAsync();
        }
        var outcome = await UndoAsync(await RecordIdAsync());
        StartsWith("error.libraryImport.folderOwnedByOtherSeries", outcome.Error);
        await using var check = _db.NewContext();
        True((await check.Series.SingleAsync(s => s.Id == seriesId)).SourceMatchPending);
        True(_queue.TryReadMatch(out var requeued));
        Equal(seriesId, requeued);
    }
    [Fact] public async Task Undoing_a_batch_leaves_out_folders_whose_series_was_removed_since() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("monster raws", "Monster 001.cbz"));
        await ImportAsync(rootId, "chainsaw raws");
        var monster = await ImportAsync(rootId, "monster raws", providerId: "43");
        await using (var db = _db.NewContext()) { await db.Series.Where(s => s.Id == monster.SeriesId).ExecuteDeleteAsync(); }
        await using var undo = _db.NewContext();
        var outcomes = await UndoService(undo).UndoBatchAsync("batch-1", default);
        var only = Single(outcomes!);
        Equal("chainsaw raws", only.FolderName);
        True(only.Undone, only.Error);
    }
    private async Task EditOperationsAsync(Action<ImportOperations> edit) { await using var db = _db.NewContext(); var row = await db.ImportBatchFolders.SingleAsync(); var operations = ImportOperations.Parse(row.OperationsJson); edit(operations); row.OperationsJson = operations.Serialize(); await db.SaveChangesAsync(); }
    private static string HashOf(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    [Fact] public async Task Undo_removes_the_cover_Maki_wrote_but_keeps_one_the_user_replaced_it_with() {
        var rootId = SeedRoot();
        WriteZip(At("chainsaw raws", "Chainsaw Man 001.cbz"));
        WriteZip(At("monster raws", "Monster 001.cbz"));
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        await ImportAsync(rootId, "chainsaw raws");
        File.WriteAllText(At("chainsaw raws", "cover.jpg"), "the cover Maki wrote");
        await EditOperationsAsync(o => { o.WroteCover = true; o.CoverHashes = [HashOf(At("chainsaw raws", "cover.jpg"))]; });
        var removed = await UndoAsync(await RecordIdAsync());
        True(removed.Undone, removed.Error);
        Null(removed.Warnings);
        False(File.Exists(At("chainsaw raws", "cover.jpg")));
        await ImportAsync(rootId, "monster raws", batch: "batch-2", providerId: "43");
        File.WriteAllText(At("monster raws", "cover.jpg"), "the cover Maki wrote");
        int id;
        await using (var db = _db.NewContext()) {
            var row = await db.ImportBatchFolders.SingleAsync(r => r.BatchId == "batch-2");
            var operations = ImportOperations.Parse(row.OperationsJson);
            operations.WroteCover = true;
            operations.CoverHashes = [HashOf(At("monster raws", "cover.jpg"))];
            row.OperationsJson = operations.Serialize();
            await db.SaveChangesAsync();
            id = row.Id;
        }
        File.WriteAllText(At("monster raws", "cover.jpg"), "the user's own poster");
        var kept = await UndoAsync(id);
        True(kept.Undone, kept.Error);
        Contains(kept.Warnings!, w => w.StartsWith("error.libraryImport.undoKeptCover"));
        Equal("the user's own poster", File.ReadAllText(At("monster raws", "cover.jpg")));
    }
    private sealed class FailingSave : SaveChangesInterceptor { public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => throw new DbUpdateException("the database refused the save"); }
    [Fact] public async Task A_nested_folder_moves_up_to_the_root_and_undo_puts_it_back() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        WriteZip(At("A-Z", "chainsaw raws", "Chainsaw Man 001.cbz"));
        var result = await ImportAsync(rootId, "A-Z/chainsaw raws");
        Equal("chainsaw raws", result.NewFolderName);
        True(File.Exists(At("chainsaw raws", "Chainsaw Man 001.cbz")));
        await using (var db = _db.NewContext()) { Equal("chainsaw raws", (await db.Series.SingleAsync()).FolderName); }
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        True(File.Exists(At("A-Z", "chainsaw raws", "Chainsaw Man 001.cbz")));
        False(Directory.Exists(At("chainsaw raws")));
    }
    [Fact] public async Task Undo_recreates_a_grouping_folder_deleted_after_the_import() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        WriteZip(At("A-Z", "chainsaw raws", "Chainsaw Man 001.cbz"));
        await ImportAsync(rootId, "A-Z/chainsaw raws");
        Directory.Delete(At("A-Z"));
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        True(File.Exists(At("A-Z", "chainsaw raws", "Chainsaw Man 001.cbz")));
        False(Directory.Exists(At("chainsaw raws")));
    }
    [Fact] public async Task Loose_root_files_are_gathered_on_import_and_undo_puts_them_back_in_the_root() {
        _settings.Set(SettingKeys.LibraryFolderNamingMode, FolderNamingMode.KeepOriginal);
        var rootId = SeedRoot();
        WriteZip(At("Chainsaw Man 001.cbz"));
        WriteZip(At("Chainsaw Man 002.cbz"));
        await using (var db = _db.NewContext()) { var result = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("Chainsaw Man", "42", ["Chainsaw Man 001.cbz", "Chainsaw Man 002.cbz"]), operationId: "batch-1"); True(result.Success, result.Error); Equal(2, result.FilesAdded); }
        True(File.Exists(At("Chainsaw Man", "Chainsaw Man 001.cbz")));
        False(File.Exists(At("Chainsaw Man 001.cbz")));
        var outcome = await UndoAsync(await RecordIdAsync());
        True(outcome.Undone, outcome.Error);
        True(File.Exists(At("Chainsaw Man 001.cbz")));
        True(File.Exists(At("Chainsaw Man 002.cbz")));
        False(Directory.Exists(At("Chainsaw Man")));
    }
    [Fact] public async Task A_loose_import_that_fails_leaves_the_files_in_the_root() {
        var rootId = SeedRoot();
        WriteZip(At("Chainsaw Man 001.cbz"));
        Directory.CreateDirectory(At("Chainsaw Man"));
        WriteZip(At("Chainsaw Man", "other.cbz"));
        await using var db = _db.NewContext();
        var refused = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("Chainsaw Man", "42", ["Chainsaw Man 001.cbz"]));
        var traversal = await ImportService(db).ImportAsync(rootId, new ImportRequestItem("Fresh", "42", ["../outside.cbz"]));
        False(refused.Success);
        False(traversal.Success);
        True(File.Exists(At("Chainsaw Man 001.cbz")));
        False(Directory.Exists(At("Fresh")));
        Empty(db.Series);
    }
    private sealed class FixedProvider : IMetadataProvider {
        public string Name => "fake";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(new SeriesMetadata { ProviderId = providerId, Title = "Chainsaw Man", MangaBakaId = int.Parse(providerId), });
    }
}
