namespace Maki.Api.Tests;
public sealed class OpdsControllerTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    private readonly AppPaths _paths;
    public OpdsControllerTests() { _paths = new AppPaths(_configDir); }
    [Fact] public async Task ServesACoverForASeriesInAGrantedRootFolder() { var (granted, _, token) = Seed(); var result = await Controller().Cover(token, granted, default); IsType<PhysicalFileResult>(result); }
    [Fact] public async Task RefusesACoverForASeriesInAFolderTheTokensOwnerWasNotGranted() { var (_, ungranted, token) = Seed(); var result = await Controller().Cover(token, ungranted, default); NotFoundRes(result); True(File.Exists(Combine(_paths.MediaCoverDir, ungranted.ToString(), "cover.jpg"))); }
    [Fact] public async Task RefusesACoverForAnArchivedSeries() {
        var (granted, _, token) = Seed();
        _db.Do(db => db.Series.Single(s => s.Id == granted).ArchivedAt = DateTime.UtcNow);
        NotFoundRes(await Controller().Cover(token, granted, default));
    }
    [Fact] public async Task ServesEveryCoverToATokenWhoseOwnerHoldsAllRootFolders() {
        var (granted, ungranted, _) = Seed();
        var admin = _db.SeedUser("admin", MakiPermission.Admin, allRootFolders: true);
        var token = _db.SeedApiKey(admin, UserApiKeyScope.Opds);
        EnableCatalogue(admin);
        IsType<PhysicalFileResult>(await Controller().Cover(token, granted, default));
        IsType<PhysicalFileResult>(await Controller().Cover(token, ungranted, default));
    }
    [Fact] public async Task APdfPageIsRenderedOnceAndServedFromTheDiskCacheAfterwards() {
        var reader = _db.SeedUser("pdfreader", MakiPermission.UseOpds, allRootFolders: true);
        EnableCatalogue(reader);
        var token = _db.SeedApiKey(reader, UserApiKeyScope.Opds);
        var root = Combine(GetTempPath(), "maki-opds-pdf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try {
            var pdf = Combine(root, "Volume.pdf");
            PdfFixture.Write(pdf, count: 3);
            int chapterId, fileId;
            using (var db = _db.NewContext()) {
                var folder = new RootFolder { Path = root };
                db.RootFolders.Add(folder);
                db.SaveChanges();
                var series = new Series { Title = "Pdf", SortTitle = "pdf", FolderName = "", RootFolderId = folder.Id };
                db.Series.Add(series);
                db.SaveChanges();
                var file = new ChapterFile { SeriesId = series.Id, RelativePath = "Volume.pdf", Size = new FileInfo(pdf).Length, SourceName = "test", DateAdded = DateTime.UtcNow };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                var chapter = new Chapter { SeriesId = series.Id, Number = 1, ChapterFileId = file.Id };
                db.Chapters.Add(chapter);
                db.SaveChanges();
                (chapterId, fileId) = (chapter.Id, file.Id);
            }
            IsAssignableFrom<FileResult>(await Controller(withReader: true).Page(token, chapterId, 0, default));
            var dir = Combine(_paths.ReaderCacheDir, fileId.ToString());
            var cached = Single(Directory.GetFiles(dir, "*.full.jpg"));
            var written = File.GetLastWriteTimeUtc(cached);
            IsAssignableFrom<FileResult>(await Controller(withReader: true).Page(token, chapterId, 0, default));
            Equal(written, File.GetLastWriteTimeUtc(cached));
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public async Task AThumbnailFetchRecordsNoProgressWhereAPageFetchDoes() {
        var user = _db.SeedUser("grid", MakiPermission.UseOpds, allRootFolders: true);
        EnableCatalogue(user);
        var token = _db.SeedApiKey(user, UserApiKeyScope.Opds);
        var root = Combine(GetTempPath(), "maki-opds-thumb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try {
            var chapterId = SeedCbzChapter(root, pages: 2);
            var writer = Writer();
            var controller = Controller(withReader: true, writer);
            IsType<PhysicalFileResult>(await controller.Thumbnail(token, chapterId, default));
            await writer.FlushAsync(default);
            Null(Progress(chapterId));
            IsAssignableFrom<FileResult>(await controller.Page(token, chapterId, 0, default));
            await writer.FlushAsync(default);
            NotNull(Progress(chapterId));
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public async Task AThumbnailIsImmutableOnlyAtItsCurrentVersion() {
        var user = _db.SeedUser("grid", MakiPermission.UseOpds, allRootFolders: true);
        EnableCatalogue(user);
        var token = _db.SeedApiKey(user, UserApiKeyScope.Opds);
        var root = Combine(GetTempPath(), "maki-opds-thumb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try {
            var chapterId = SeedCbzChapter(root, pages: 1);
            var unversioned = Controller(withReader: true);
            var first = IsType<PhysicalFileResult>(await unversioned.Thumbnail(token, chapterId, default));
            Equal("private, no-cache", unversioned.Response.Headers.CacheControl.ToString());
            var versioned = Controller(withReader: true);
            versioned.Request.QueryString = new QueryString($"?v={first.EntityTag!.Tag.ToString().Trim('"')}");
            IsType<PhysicalFileResult>(await versioned.Thumbnail(token, chapterId, default));
            Equal("private, max-age=31536000, immutable", versioned.Response.Headers.CacheControl.ToString());
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public async Task AnUnreadableFirstPageFallsBackToTheSeriesCover() {
        var user = _db.SeedUser("grid", MakiPermission.UseOpds, allRootFolders: true);
        EnableCatalogue(user);
        var token = _db.SeedApiKey(user, UserApiKeyScope.Opds);
        var root = Combine(GetTempPath(), "maki-opds-thumb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try {
            var chapterId = SeedCbzChapter(root, pages: 1, page: [0x00, 0x01, 0x02]);
            int seriesId;
            using (var db = _db.NewContext()) { seriesId = db.Chapters.IgnoreQueryFilters().Single(c => c.Id == chapterId).SeriesId; }
            var redirect = IsType<LocalRedirectResult>(await Controller(withReader: true).Thumbnail(token, chapterId, default));
            EndsWith($"/{token}/cover/{seriesId}", redirect.Url);
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public async Task AJpegXlPageAlwaysGoesOutAsWebp() {
        if (!JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1") { return; }
        var user = _db.SeedUser("jxl", MakiPermission.UseOpds, allRootFolders: true);
        EnableCatalogue(user);
        var token = _db.SeedApiKey(user, UserApiKeyScope.Opds);
        var root = Combine(GetTempPath(), "maki-opds-jxl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try {
            var chapterId = SeedCbzChapter(root, pages: 1, page: ReaderPageFormatTests.JxlPage(80, 120), extension: "jxl");
            var controller = Controller(withReader: true);
            controller.Request.Headers.Accept = "image/jxl";
            var page = IsType<FileContentResult>(await controller.Page(token, chapterId, 0, default));
            Equal("image/webp", page.ContentType);
            Equal(new ImageHeader(80, 120, ImageFormat.Webp), ImageCodec.Identify(page.FileContents));
            EndsWith("-webp\"", page.EntityTag!.Tag.ToString());
        } finally { Directory.Delete(root, recursive: true); }
    }
    private int SeedCbzChapter(string root, int pages, byte[]? page = null, string extension = "png") {
        var cbz = Combine(root, "Chapter.cbz");
        using (var archive = ZipFile.Open(cbz, ZipArchiveMode.Create)) {
            for (var i = 1; i <= pages; i++) {
                using var stream = archive.CreateEntry($"{i:000}.{extension}").Open();
                stream.Write(page ?? new Raster(150, 300).EncodePng());
            }
        }
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        var series = new Series { Title = "Cbz", SortTitle = "cbz", FolderName = "", RootFolderId = folder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile { SeriesId = series.Id, RelativePath = "Chapter.cbz", Size = new FileInfo(cbz).Length, SourceName = "test", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }
    private ChapterProgress? Progress(int chapterId) { return _db.Query(db => db.ChapterProgress.IgnoreQueryFilters().AsNoTracking().SingleOrDefault(p => p.ChapterId == chapterId));}
    private OpdsProgressWriter Writer() {
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var gate = new ReadingProgressGate();
        var services = new ServiceCollection();
        services.AddScoped<DataScope>();
        services.AddScoped(sp => new MakiDbContext(_db.Options, sp.GetRequiredService<DataScope>()));
        services.AddScoped(sp => { var context = sp.GetRequiredService<MakiDbContext>(); return new ReaderService(context, archives, new ReadingProgressService(context, gate, NullLogger<ReadingProgressService>.Instance), InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(context), NullLogger<ReaderService>.Instance); });
        return new OpdsProgressWriter(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<OpdsProgressWriter>.Instance);
    }
    private (int Granted, int Ungranted, string Token) Seed() {
        var granted = _db.SeedSeries("Granted");
        var ungranted = _db.SeedSeries("Ungranted");
        var reader = _db.SeedUser("reader", MakiPermission.UseOpds, allRootFolders: false);
        _db.Do(db =>
{
var grantedFolder = db.Series.Single(s => s.Id == granted).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedFolder });
});
        EnableCatalogue(reader);
        WriteCover(granted);
        WriteCover(ungranted);
        return (granted, ungranted, _db.SeedApiKey(reader, UserApiKeyScope.Opds));
    }
    private void EnableCatalogue(int userId) => _db.SetUserConfig(userId, (SettingKeys.OpdsEnabled, "true"));
    private void WriteCover(int seriesId) { var dir = Combine(_paths.MediaCoverDir, seriesId.ToString()); Directory.CreateDirectory(dir); File.WriteAllBytes(Combine(dir, "cover.jpg"), [0xFF, 0xD8, 0xFF]); }
    private OpdsController Controller(bool withReader = false, OpdsProgressWriter? writer = null) {
        var nobody = new DataScope();
        nobody.SetNobody();
        var db = new MakiDbContext(_db.Options, nobody);
        var reader = withReader ? new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!, new ReadingSessionService(db), NullLogger<ReaderService>.Instance) : null;
        return new OpdsController(catalog: null!, access: new OpdsAccessService(db, TimeProvider.System), reader: reader!, thumbnails: reader is null ? null! : new ReaderThumbnailCache(_paths, reader, NullLogger<ReaderThumbnailCache>.Instance), progressWriter: writer ?? (withReader ? new OpdsProgressWriter(_db.ScopeFactory(), NullLogger<OpdsProgressWriter>.Instance) : null!),
            koreaderDocuments: null!,
            db: db,
            paths: _paths,
            localizer: Loc,
            logger: NullLogger<OpdsController>.Instance) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
}
