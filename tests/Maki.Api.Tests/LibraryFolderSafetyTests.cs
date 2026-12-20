namespace Maki.Api.Tests;
public class LibraryFolderSafetyTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-folder-safety-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _configDir =
        Combine(GetTempPath(), "maki-folder-safety-config-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;
    public LibraryFolderSafetyTests() { Directory.CreateDirectory(_root); _paths = new AppPaths(_configDir); }
    public void Dispose() {
        _db.Dispose();
        foreach (var dir in new[] { _root, _configDir }) {
            if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); }
        }
    }
    private static void WriteComic(string path, string page = "page") { Directory.CreateDirectory(GetDirectoryName(path)!); using var archive = ZipFile.Open(path, ZipArchiveMode.Create); using var writer = new StreamWriter(archive.CreateEntry("001.png").Open()); writer.Write(page); }
    private CbzLinkService LinkService(MakiDbContext db) {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(db, registry, new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceAvailability(_settings, registry), TestQuality.Create(registry), _settings,
            NullLogger<CbzLinkService>.Instance);
    }
    private (int RootId, int SeriesId) Seed(string folderName, int? mangaBakaId = null, params string[] files) {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Chainsaw Man", SortTitle = "Chainsaw Man", FolderName = folderName, RootFolderId = root.Id, MangaBakaId = mangaBakaId };
        db.Series.Add(series);
        db.SaveChanges();
        db.Chapters.AddRange(Enumerable.Range(1, 2).Select(n => new Chapter { SeriesId = series.Id, Number = n, Language = "en" }));
        foreach (var file in files) {
            db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = file, SourceName = "import" });
        }
        db.SaveChanges();
        return (root.Id, series.Id);
    }
    [Fact] public void MergeKeepsTheSourceCopyOfEveryCollidingFile() {
        var source = Combine(_root, "old");
        var target = Combine(_root, "new");
        WriteComic(Combine(source, "c001.cbz"), "mine");
        WriteComic(Combine(source, "sub", "c002.cbz"));
        File.WriteAllText(Combine(source, "cover.jpg"), "user cover");
        Directory.CreateDirectory(target);
        File.WriteAllText(Combine(target, "cover.jpg"), "maki cover");
        var (collided, stuck) = LibraryImportService.MergeDirectory(source, target);
        Equal(["cover.jpg"], collided);
        Empty(stuck);
        Equal("user cover", File.ReadAllText(Combine(source, "cover.jpg")));
        Equal("maki cover", File.ReadAllText(Combine(target, "cover.jpg")));
        True(File.Exists(Combine(target, "c001.cbz")));
        True(File.Exists(Combine(target, "sub", "c002.cbz")));
        False(Directory.Exists(Combine(source, "sub")));
    }
    [Fact] public void MergeLeavesAFileThatWillNotMoveBehindAndRecordsTheRest() {
        var source = Combine(_root, "old");
        var target = Combine(_root, "new");
        WriteComic(Combine(source, "c001.cbz"));
        WriteComic(Combine(source, "c002.cbz"));
        Directory.CreateDirectory(Combine(target, "c002.cbz"));
        var moved = new List<string>();
        var (collided, stuck) = LibraryImportService.MergeDirectory(source, target, moved);
        Empty(collided);
        Equal(["c002.cbz"], stuck);
        Equal(["c001.cbz"], moved);
        True(File.Exists(Combine(source, "c002.cbz")));
    }
    [Fact] public void MergeRemovesTheSourceOnlyOnceEverythingMoved() {
        var source = Combine(_root, "old");
        var target = Combine(_root, "new");
        WriteComic(Combine(source, "nested", "c001.cbz"));
        Directory.CreateDirectory(target);
        var (collided, stuck) = LibraryImportService.MergeDirectory(source, target);
        Empty(collided);
        Empty(stuck);
        False(Directory.Exists(source));
        True(File.Exists(Combine(target, "nested", "c001.cbz")));
    }
    [Fact] public async Task ReimportIntoAFolderThatDiffersOnlyInCaseKeepsEveryFile() {
        var (rootId, seriesId) = Seed("Chainsaw Man", mangaBakaId: 42);
        WriteComic(Combine(_root, "chainsaw man", "Chainsaw Man c001.cbz"));
        WriteComic(Combine(_root, "chainsaw man", "Chainsaw Man c002.cbz"));
        ImportResult result;
        await using (var db = _db.NewContext()) {
            var service = new LibraryImportService(db, [new FixedProvider(42)], null!, LinkService(db), new SourceMatchQueue(), new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()), _settings, new NamingService(_settings), null!, null!, Loc, new TestCurrentUser(1), null!, NullLogger<LibraryImportService>.Instance);
            result = await service.ImportAsync(rootId, new ImportRequestItem("chainsaw man", "42"));
        }
        True(result.Success, result.Error);
        var comics = Directory.EnumerateFiles(_root, "*.cbz", SearchOption.AllDirectories).ToList();
        Equal(2, comics.Count);
        All(comics, c => Equal("Chainsaw Man", GetFileName(GetDirectoryName(c))));
        await using var check = _db.NewContext();
        Equal(2, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
        Equal("Chainsaw Man", (await check.Series.SingleAsync(s => s.Id == seriesId)).FolderName);
    }
    [Fact] public async Task RescanFreesRowsWhenTheSeriesFolderIsGoneFromAReadableRoot() {
        var (_, seriesId) = Seed("Gone", files: [Combine("Gone", "Chainsaw Man c001.cbz")]);
        Directory.CreateDirectory(Combine(_root, "Other Series"));
        RescanResult result;
        await using (var db = _db.NewContext()) { result = await LinkService(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        Equal(1, result.Removed);
        await using var check = _db.NewContext();
        Equal(0, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public async Task RescanReadsTheFolderAMoveLeftBeforeItTookTheLock() {
        var (_, seriesId) = Seed("Chainsaw Man", files: [Combine("Chainsaw Man", "Chainsaw Man c001.cbz")]);
        Directory.CreateDirectory(Combine(_root, "Other Series"));
        var moved = Combine(_root, "moved");
        WriteComic(Combine(moved, "Chainsaw Man", "Chainsaw Man c001.cbz"));
        await using var db = _db.NewContext();
        var stale = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
        await using (var mover = _db.NewContext()) {
            var destination = new RootFolder { Path = moved };
            mover.RootFolders.Add(destination);
            await mover.SaveChangesAsync();
            (await mover.Series.SingleAsync(s => s.Id == seriesId)).RootFolderId = destination.Id;
            await mover.SaveChangesAsync();
        }
        var result = await LinkService(db).RescanSeriesAsync(stale);
        Equal(0, result.Removed);
        await using var check = _db.NewContext();
        Equal(1, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public async Task RescanKeepsEveryRowWhenTheRootIsEmpty() {
        var (_, seriesId) = Seed("Gone", files: [Combine("Gone", "Chainsaw Man c001.cbz")]);
        RescanResult result;
        await using (var db = _db.NewContext()) { result = await LinkService(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        Equal(0, result.Removed);
        await using var check = _db.NewContext();
        Equal(1, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public async Task RescanChangesNothingWhenTheRootIsUnreachable() {
        var (_, seriesId) = Seed("Chainsaw Man", files: [Combine("Chainsaw Man", "Chainsaw Man c001.cbz")]);
        Directory.Delete(_root, recursive: true);
        RescanResult result;
        await using (var db = _db.NewContext()) { result = await LinkService(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        True(result.RootUnavailable);
        await using var check = _db.NewContext();
        Equal(1, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public async Task RescanMatchesARowStoredWithTheOtherSeparator() {
        var other = Path.DirectorySeparatorChar == '\\' ? '/' : '\\';
        var (_, seriesId) = Seed("Chainsaw Man", files: [$"Chainsaw Man{other}Chainsaw Man c001.cbz"]);
        WriteComic(Combine(_root, "Chainsaw Man", "Chainsaw Man c001.cbz"));
        RescanResult result;
        await using (var db = _db.NewContext()) { result = await LinkService(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        Equal(0, result.Removed);
        Equal(0, result.NewFiles);
        await using var check = _db.NewContext();
        Equal(1, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public async Task RescanLeavesComicInfoAloneWhenWritingItIsOff() {
        _settings.Set(SettingKeys.LibraryWriteComicInfo, "false");
        var (_, seriesId) = Seed("Chainsaw Man");
        var path = Combine(_root, "Chainsaw Man", "Chainsaw Man c001.cbz");
        WriteComic(path);
        var before = await File.ReadAllBytesAsync(path);
        await using (var db = _db.NewContext()) { await LinkService(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        Equal(before, await File.ReadAllBytesAsync(path));
        await using var check = _db.NewContext();
        Equal(1, await check.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
    }
    [Fact] public void AFolderNameAnotherSeriesUsesIsDisambiguated() {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Berserk", "Berserk [mb-7]" };
        Equal("Monster", SeriesCreationService.FreeFolderName("Monster", 7, n => !taken.Contains(n)));
        Equal("Berserk (2)", SeriesCreationService.FreeFolderName("Berserk", 7, n => !taken.Contains(n)));
        Equal("Berserk [mb-8]", SeriesCreationService.FreeFolderName("Berserk", 8, n => !taken.Contains(n)));
    }
    [Fact] public async Task ImportAppliesTheIncognitoRatingRules() {
        int rootId;
        await using (var db = _db.NewContext()) {
            var root = new RootFolder { Path = _root };
            db.RootFolders.Add(root);
            db.SaveChanges();
            rootId = root.Id;
        }
        WriteComic(Combine(_root, "Chainsaw Man", "Chainsaw Man c001.cbz"));
        ImportResult result;
        await using (var db = _db.NewContext()) {
            var service = new LibraryImportService(db, [new FixedProvider(42, contentRating: "pornographic")], new CoverService(null!, _paths, _settings, NullLogger<CoverService>.Instance), LinkService(db), new SourceMatchQueue(), new EventBroadcaster(new NoopHubContext(), _db.ScopeFactory()), _settings, new NamingService(_settings), new StatsEventService(db),
                new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), Loc,
                new TestCurrentUser(1), null!, NullLogger<LibraryImportService>.Instance);
            result = await service.ImportAsync(rootId, new ImportRequestItem("Chainsaw Man", "42"));
        }
        await using var check = _db.NewContext();
        var series = await check.Series.IgnoreQueryFilters().SingleAsync(s => s.MangaBakaId == 42);
        Equal(series.Id, result.SeriesId);
        Equal(IncognitoMode.Full, series.Incognito);
    }
    private sealed class FixedProvider(int mangaBakaId, string? contentRating = null) : IMetadataProvider {
        public string Name => "fake";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(new SeriesMetadata { ProviderId = providerId, Title = "Chainsaw Man", MangaBakaId = mangaBakaId, ContentRating = contentRating, });
    }
}
