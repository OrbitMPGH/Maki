using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

public sealed class EnhanceEndpointTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-enhance-" + Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "span-s")
        .Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly UpscaleModelStore _store;
    private readonly UpscaleQueue _queue = new();
    private readonly UpscaleCache _cache;
    private readonly RecordingBroadcaster _broadcaster = new();
    private readonly int _chapterId;
    private readonly int _rootId;
    private readonly int _seriesId;
    private readonly string _root;

    public EnhanceEndpointTests()
    {
        _paths = new AppPaths(_configDir);
        _store = UpscaleTestKit.StoreWithSpanS(_paths, _settings, _catalog);
        _cache = new UpscaleCache(_paths, _settings, NullLogger<UpscaleCache>.Instance);

        _root = Path.Combine(_configDir, "library");
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = _root };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        _rootId = folder.Id;
        var series = new Series { Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = folder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        _seriesId = series.Id;
        _chapterId = AddChapter(1);
    }

    private int AddChapter(int number)
    {
        var name = $"c{number}.cbz";
        UpscaleTestKit.WriteCbz(Path.Combine(_root, "S", name), pages: 3);
        using var db = _db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = _seriesId, RelativePath = $"S/{name}", Size = new FileInfo(Path.Combine(_root, "S", name)).Length,
            SourceName = "test", DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = _seriesId, Number = number, ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    public void Dispose()
    {
        _db.Dispose();
        UpscaleTestKit.TryDelete(_configDir);
    }

    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);

    private ReaderController Reader(MakiDbContext db, int userId, string? query = null)
    {
        var context = new DefaultHttpContext();
        if (query is not null)
        {
            context.Request.QueryString = new QueryString(query);
        }

        return new ReaderController(
            new TestLocalizer(), db,
            new ReaderService(db, _archives, null!, null!,
                new ReadingSessionService(db), NullLogger<ReaderService>.Instance),
            null!, null!, new ReadingProfileService(db, new UserSettingsService(db, new TestCurrentUser(userId))), null!, null!, _paths,
            new TestCurrentUser(userId), null!, _settings)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private Task<IActionResult> Post(MakiDbContext db, int userId, string model, params int[] pages) =>
        Reader(db, userId).Enhance(_chapterId, new EnhancePagesRequest(model, pages), _store, _queue, _cache, default);

    private static JsonElement Json(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static string Code(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value, Web).GetProperty("code").GetString()!;

    private int AddVolumeChapter(int number)
    {
        var id = AddChapter(number);
        using var db = _db.NewContext();
        var file = db.Chapters.Where(c => c.Id == id).Select(c => c.ChapterFile!).Single();
        file.Tier = Maki.Core.Quality.QualityTier.Volume;
        db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task Whole_chapter_queues_every_page_of_the_next_chapter_behind_this_one()
    {
        var next = AddChapter(2);
        using var db = _db.NewContext(1);

        await Reader(db, 1).Enhance(_chapterId, new EnhancePagesRequest("span-s", [0, 1, 2], next, [], WholeChapter: true),
            _store, _queue, _cache, default);

        var targets = new List<(int Chapter, int Page)>();
        while (_queue.TryDequeue() is { } job)
        {
            targets.AddRange(_queue.WaitersOf(job).Select(w => (w.Value.ChapterId, w.Value.Page)));
            _queue.Complete(job, Maki.Core.Images.Upscaling.UpscaleOutcome.Ready, null);
        }

        Assert.Equal([(_chapterId, 0), (_chapterId, 1), (_chapterId, 2), (next, 0), (next, 1), (next, 2)], targets);
    }

    [Fact]
    public async Task A_browser_without_jpeg_xl_says_so_and_an_older_client_that_says_nothing_keeps_it()
    {
        using var db = _db.NewContext(1);

        await Reader(db, 1).Enhance(_chapterId, new EnhancePagesRequest("span-s", [0], Session: "edge", JpegXl: false),
            _store, _queue, _cache, default);
        var edge = _queue.TryDequeue()!;
        await Post(db, 1, "span-s", 1);
        var older = _queue.TryDequeue()!;

        Assert.False(_queue.DecodesJpegXl(edge));
        Assert.True(_queue.DecodesJpegXl(older));
    }

    [Fact]
    public async Task A_next_chapter_whose_tier_is_skipped_is_not_queued()
    {
        var next = AddVolumeChapter(2);
        using var db = _db.NewContext(1);

        await Reader(db, 1).Enhance(_chapterId, new EnhancePagesRequest("span-s", [2], next, [0, 1], WholeChapter: true),
            _store, _queue, _cache, default);

        Assert.Equal(1, _queue.Snapshot().Pending);
    }

    [Fact]
    public async Task Both_endpoints_answer_409_while_the_tier_is_off()
    {
        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        using var db = _db.NewContext(1);

        var post = await Post(db, 1, "span-s", 0);
        var get = await Reader(db, 1).EnhancedPage(_chapterId, 0, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default);

        Assert.Equal(409, Assert.IsType<ConflictObjectResult>(post).StatusCode);
        Assert.Equal("error.enhance.disabled", Code(post));
        Assert.Equal("error.enhance.disabled", Code(get));
    }

    [Theory]
    [InlineData("realesrgan-av3", "span-s,realesrgan-av3")]
    [InlineData("realesrgan-av3", "span-s")]
    [InlineData("nonsense", "span-s")]
    public async Task A_model_not_enabled_or_not_downloaded_answers_409(string model, string enabled)
    {
        _settings.Set(SettingKeys.UpscalingModels, enabled);
        using var db = _db.NewContext(1);

        var post = await Post(db, 1, model, 0);

        Assert.IsType<ConflictObjectResult>(post);
        Assert.Equal("error.enhance.modelUnavailable", Code(post));
    }

    [Fact]
    public async Task A_page_is_404_until_the_worker_has_made_it_then_served_with_its_etag()
    {
        // This test pins the WebP file path; the JPEG XL ones have their own test.
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var db = _db.NewContext(1);
        var before = await Reader(db, 1).EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default);
        Assert.IsType<NotFoundResult>(before);
        Assert.Equal(0, _queue.Snapshot().Pending);

        var posted = Json(await Post(db, 1, "span-s", 1, 2, 99));
        Assert.Equal(
            """[{"page":1,"state":"queued"},{"page":2,"state":"queued"},{"page":99,"state":"skipped"}]""",
            posted.GetProperty("pages").GetRawText());

        using var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        var worker = new UpscaleWorker(_queue, _cache, upscaler, _store, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            _paths, _settings, _broadcaster, NullLogger<UpscaleWorker>.Instance);
        Assert.True(await worker.RunOnceAsync(default));
        await worker.Finishing;
        Assert.Equal([(1, _chapterId, 1, "span-s", "working"), (1, _chapterId, 1, "span-s", "ready")], _broadcaster.Sent);

        var slice = (await new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!,
            new ReadingSessionService(db), NullLogger<ReaderService>.Instance).PageSliceAsync(_chapterId, default))!;
        var version = $"{slice.ChapterFileId}-{slice.ArchiveVersion}";
        var controller = Reader(db, 1, $"?model=span-s&v={version}&g={UpscaleCache.Generation}");
        Assert.False(_archives.ReadWithin(slice.ArchivePath, PageConversionService.ReadingQuiet));
        var file = Assert.IsType<PhysicalFileResult>(await controller.EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.True(_archives.ReadWithin(slice.ArchivePath, PageConversionService.ReadingQuiet));
        Assert.Equal("image/webp", file.ContentType);
        Assert.Equal($"\"{slice.ChapterFileId}-{slice.ArchiveVersion}-1-span-s-{UpscaleCache.Generation}\"", file.EntityTag!.Tag.ToString());
        Assert.Equal("private, max-age=31536000, immutable", controller.Response.Headers.CacheControl.ToString());

        var olderGeneration = Reader(db, 1, $"?model=span-s&v={version}");
        Assert.IsType<PhysicalFileResult>(await olderGeneration.EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal("private, no-cache", olderGeneration.Response.Headers.CacheControl.ToString());

        var stale = Reader(db, 1, "?model=span-s&v=old");
        Assert.IsType<PhysicalFileResult>(await stale.EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal("private, no-cache", stale.Response.Headers.CacheControl.ToString());

        var again = Json(await Post(db, 1, "span-s", 1, 2));
        Assert.Equal("""[{"page":1,"state":"ready"},{"page":2,"state":"queued"}]""", again.GetProperty("pages").GetRawText());
    }

    [Fact]
    public async Task The_next_chapters_first_pages_queue_behind_the_window_and_carry_into_its_own_request()
    {
        var nextId = AddChapter(2);
        using var db = _db.NewContext(1);

        var posted = Json(await Reader(db, 1).Enhance(
            _chapterId, new EnhancePagesRequest("span-s", [2], nextId, [0, 1, 7]), _store, _queue, _cache, default));
        Assert.Equal("""[{"page":2,"state":"queued"}]""", posted.GetProperty("pages").GetRawText());
        Assert.Equal(3, _queue.Snapshot().Pending);

        var opened = Json(await Reader(db, 1).Enhance(nextId, new EnhancePagesRequest("span-s", [0]), _store, _queue, _cache, default));
        Assert.Equal("""[{"page":0,"state":"queued"}]""", opened.GetProperty("pages").GetRawText());
        Assert.Equal(2, _queue.Snapshot().Pending);

        using var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        var worker = new UpscaleWorker(_queue, _cache, upscaler, _store, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            _paths, _settings, _broadcaster, NullLogger<UpscaleWorker>.Instance);
        Assert.True(await worker.RunOnceAsync(default));
        await worker.Finishing;
        Assert.True(await worker.RunOnceAsync(default));
        await worker.Finishing;
        Assert.Equal(
            [(1, nextId, 0, "span-s", "working"), (1, nextId, 0, "span-s", "ready"), (1, nextId, 1, "span-s", "working"), (1, nextId, 1, "span-s", "ready")],
            _broadcaster.Sent);
    }

    [Fact]
    public async Task A_reader_cannot_enhance_or_fetch_pages_outside_their_root_folders()
    {
        var outsider = _db.SeedUser("outsider", MakiPermission.None, allRootFolders: false);
        using var db = _db.NewContext(outsider, allRootFolders: false);

        Assert.IsType<NotFoundResult>(await Post(db, outsider, "span-s", 0));
        Assert.IsType<NotFoundResult>(await Reader(db, outsider).EnhancedPage(_chapterId, 0, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal(0, _queue.Snapshot().Pending);

        using (var grant = _db.NewContext())
        {
            grant.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = outsider, RootFolderId = _rootId });
            grant.SaveChanges();
        }

        using var granted = _db.NewContext(outsider, allRootFolders: false);
        Assert.IsType<OkObjectResult>(await Post(granted, outsider, "span-s", 0));
    }

    private UpscalingController Admin() =>
        new(_settings, _catalog, _store, new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance),
            _cache, _queue, new TestLocalizer());

    [Theory]
    [InlineData(0, 1024, "error.upscaling.invalidThreads")]
    [InlineData(100000, 1024, "error.upscaling.invalidThreads")]
    [InlineData(1, 64, "error.upscaling.invalidCache")]
    [InlineData(1, 70000, "error.upscaling.invalidCache")]
    public async Task Settings_out_of_range_are_refused(int threads, int cacheMb, string key)
    {
        var result = await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s"], threads, cacheMb), default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(key, Code(result));
    }

    [Fact]
    public async Task An_unknown_model_is_refused()
    {
        var result = await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s", "esrgan-9000"], 1, 1024), default);

        Assert.Equal("error.upscaling.unknownModel", Code(result));
        Assert.Equal("span-s", await _settings.GetAsync(SettingKeys.UpscalingModels));
    }

    // Stored empty, the list was deleted and read back as never saved, which ticked Maki 2x again and
    // started its download (bug hunt L17-02).
    [Fact]
    public async Task An_empty_model_list_is_refused()
    {
        var result = await Admin().Save(new UpscalingController.SaveSettingsRequest(true, [], 1, 1024), default);

        Assert.Equal("error.upscaling.noModel", Code(result));
        Assert.Equal("span-s", await _settings.GetAsync(SettingKeys.UpscalingModels));
    }

    [Fact]
    public async Task A_jpeg_xl_page_goes_out_as_it_is_only_to_a_reader_that_decodes_it()
    {
        if (!Maki.Core.Images.JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            return;
        }

        using var db = _db.NewContext(1);
        var slice = (await new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!,
            new ReadingSessionService(db), NullLogger<ReaderService>.Instance).PageSliceAsync(_chapterId, default))!;
        var rgb = new byte[40 * 30 * 3];
        for (var i = 0; i < rgb.Length; i++) rgb[i] = (byte)(i * 7);
        var jxl = Maki.Core.Images.JpegXl.Encode(rgb, 40, 30, 3, 1.5f, 3);
        await _cache.WriteAsync(new UpscaleWorkKey(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage + 1, "span-s"), jxl, "jxl", default);
        var tag = $"\"{slice.ChapterFileId}-{slice.ArchiveVersion}-1-span-s-{UpscaleCache.Generation}";

        var direct = Assert.IsType<PhysicalFileResult>(
            await Reader(db, 1).EnhancedPage(_chapterId, 1, "span-s", "1", _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal("image/jxl", direct.ContentType);
        Assert.Equal($"{tag}-jxl\"", direct.EntityTag!.Tag.ToString());

        var converted = Assert.IsType<FileContentResult>(
            await Reader(db, 1).EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal("image/webp", converted.ContentType);
        Assert.Equal($"{tag}-webp\"", converted.EntityTag!.Tag.ToString());
        Assert.Equal(Maki.Core.Images.ImageFormat.Webp, Maki.Core.Images.ImageCodec.DetectFormat(converted.FileContents));

        var head = Reader(db, 1);
        head.Request.Method = "HEAD";
        Assert.IsType<OkResult>(
            await head.EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));
        Assert.Equal("image/webp", head.Response.ContentType);
        Assert.Equal($"{tag}-webp\"", head.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task An_unreadable_jpeg_xl_page_is_dropped_so_asking_again_queues_it_instead_of_looping()
    {
        if (!Maki.Core.Images.JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            return;
        }

        using var db = _db.NewContext(1);
        var slice = (await new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!,
            new ReadingSessionService(db), NullLogger<ReaderService>.Instance).PageSliceAsync(_chapterId, default))!;
        var key = new UpscaleWorkKey(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage + 1, "span-s");
        var path = await _cache.WriteAsync(key, [0xFF, 0x0A, 1, 2, 3, 4], "jxl", default);

        Assert.IsType<NotFoundResult>(
            await Reader(db, 1).EnhancedPage(_chapterId, 1, "span-s", null, _store, _cache, NullLogger<ReaderController>.Instance, default));

        Assert.False(File.Exists(path));
        Assert.Null(_cache.TryGet(key));
        Assert.Equal("""[{"page":1,"state":"queued"}]""", Json(await Post(db, 1, "span-s", 1)).GetProperty("pages").GetRawText());
    }

    [Fact]
    public async Task Without_libjxl_a_cached_jpeg_xl_page_counts_as_missing()
    {
        var key = new UpscaleWorkKey(1, "1-1", 0, "span-s");
        await _cache.WriteAsync(key, [0xFF, 0x0A], "jxl", default);
        Assert.NotNull(_cache.TryGet(key));

        _cache.JpegXlReadable = () => false;
        Assert.Null(_cache.TryGet(key));
    }

    [Fact]
    public async Task Jpeg_xl_is_on_until_turned_off_and_an_older_client_saving_leaves_it_alone()
    {
        Assert.True(Json(await Admin().Status(default)).GetProperty("settings").GetProperty("jpegXl").GetBoolean());

        await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s"], 1, 1024, JpegXl: false), default);
        Assert.Equal("false", await _settings.GetAsync(SettingKeys.UpscalingJpegXl));

        var status = Json(await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s"], 1, 1024), default));
        Assert.False(status.GetProperty("settings").GetProperty("jpegXl").GetBoolean());
        Assert.Equal(Maki.Core.Images.JpegXl.IsAvailable, status.GetProperty("settings").GetProperty("jpegXlAvailable").GetBoolean());
    }

    [Fact]
    public async Task The_admin_status_has_the_planned_shape_and_save_returns_it()
    {
        await _cache.WriteAsync(new UpscaleWorkKey(1, "1-1", 0, "span-s"), new byte[10], "webp", default);

        var saved = Json(await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s"], 1, 512), default));
        var status = Json(await Admin().Status(default));

        Assert.Equal(saved.GetRawText(), status.GetRawText());
        Assert.Equal(["settings", "catalog", "cache", "queue", "prepared", "engine", "setup"], status.EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            $$"""{"openVino":false,"forced":null,"gpus":[],"gpuRuntime":null,"models":[],"calibration":"idle","platform":"{{UpscaleEngines.Platform}}"}""",
            status.GetProperty("engine").GetRawText());
        Assert.Equal(
            """{"state":"notRun","device":null,"engine":null,"seconds":null,"ratio":null,"openVinoFailed":false,"pending":false,"gpuName":null,"defaultModel":null,"measure":null}""",
            status.GetProperty("setup").GetRawText());
        var settings = status.GetProperty("settings");
        Assert.Equal(("auto", "auto"), (settings.GetProperty("device").GetString(), settings.GetProperty("cpuEngine").GetString()));
        Assert.True(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal("""["span-s"]""", settings.GetProperty("models").GetRawText());
        Assert.Equal(1, settings.GetProperty("threads").GetInt32());
        Assert.Equal(512, settings.GetProperty("cacheMb").GetInt32());
        Assert.Equal(
            """{"enabled":false,"days":14,"series":8,"chapters":1,"mb":4096}""",
            settings.GetProperty("prepare").GetRawText());

        var catalog = status.GetProperty("catalog").EnumerateArray().ToList();
        Assert.Equal(["maki-2x", "maki-2x-pro", "span-s", "realesrgan-av3"], catalog.Select(c => c.GetProperty("id").GetString()));
        var span = catalog.Single(c => c.GetProperty("id").GetString() == "span-s");
        foreach (var name in (string[])["id", "bytes", "license", "author", "source", "status", "error"])
        {
            Assert.True(span.TryGetProperty(name, out _), name);
        }

        Assert.Equal("ready", span.GetProperty("status").GetString());
        Assert.Equal("missing", catalog.Single(c => c.GetProperty("id").GetString() == "realesrgan-av3").GetProperty("status").GetString());
        Assert.Equal(new FileInfo(UpscaleFixture.IdentityModelPath).Length, span.GetProperty("bytes").GetInt64());

        Assert.Equal(10, status.GetProperty("cache").GetProperty("bytes").GetInt64());
        Assert.Equal(1, status.GetProperty("cache").GetProperty("files").GetInt32());
        Assert.Equal(0, status.GetProperty("queue").GetProperty("pending").GetInt32());
        Assert.Equal(0, status.GetProperty("queue").GetProperty("working").GetInt32());
        Assert.Equal("""{"chapters":0,"pages":0,"waiting":0,"bytes":0}""", status.GetProperty("prepared").GetRawText());
    }

    [Fact]
    public async Task Save_stores_the_prepare_ahead_settings_and_refuses_out_of_range_ones()
    {
        var prepare = new UpscalingController.PrepareDto(true, 7, 3, 2, 1024);
        var saved = Json(await Admin().Save(new UpscalingController.SaveSettingsRequest(true, ["span-s"], 1, 512, Prepare: prepare), default));
        var refused = await Admin().Save(
            new UpscalingController.SaveSettingsRequest(true, ["span-s"], 1, 512, Prepare: prepare with { Chapters = 4 }), default);

        Assert.Equal("""{"enabled":true,"days":7,"series":3,"chapters":2,"mb":1024}""",
            saved.GetProperty("settings").GetProperty("prepare").GetRawText());
        Assert.Equal("error.upscaling.invalidPrepare", Code(refused));
        Assert.Equal("2", await _settings.GetAsync(SettingKeys.UpscalingPrepareChapters));
    }

    [Fact]
    public async Task A_bundled_model_is_flagged_and_refuses_deletion()
    {
        var bundle = Path.Combine(_configDir, "app", UpscaleModelStore.BundledFolder);
        Directory.CreateDirectory(bundle);
        File.Copy(UpscaleFixture.IdentityModelPath, Path.Combine(bundle, "maki-2x.onnx"));
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), _paths, _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundle);
        var admin = new UpscalingController(_settings, _catalog, store,
            new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance), _cache, _queue, new TestLocalizer());
        await _cache.WriteAsync(new UpscaleWorkKey(1, "1-1", 0, "maki-2x"), [1], "webp", default);

        var catalog = Json(await admin.Status(default)).GetProperty("catalog").EnumerateArray().ToList();
        var maki = catalog.Single(c => c.GetProperty("id").GetString() == "maki-2x");
        Assert.True(maki.GetProperty("bundled").GetBoolean());
        Assert.Equal("ready", maki.GetProperty("status").GetString());
        Assert.False(catalog.Single(c => c.GetProperty("id").GetString() == "span-s").GetProperty("bundled").GetBoolean());

        var result = await admin.Delete("maki-2x", default);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("error.upscaling.modelBundled", Code(result));
        Assert.True(store.IsReady(UpscaleModelId.Maki2x));
        Assert.Equal(1, _cache.Stats().Files);
    }

    [Fact]
    public async Task The_retired_maki_2x_hq_saves_and_queues_as_maki_2x()
    {
        var bundle = Path.Combine(_configDir, "app", UpscaleModelStore.BundledFolder);
        Directory.CreateDirectory(bundle);
        File.Copy(UpscaleFixture.IdentityModelPath, Path.Combine(bundle, "maki-2x.onnx"));
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), _paths, _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundle);
        var admin = new UpscalingController(_settings, _catalog, store,
            new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance), _cache, _queue, new TestLocalizer());

        var saved = Json(await admin.Save(new UpscalingController.SaveSettingsRequest(true, ["maki-2x-hq", "maki-2x", "span-s"], 1, 512), default));
        Assert.Equal("""["maki-2x","span-s"]""", saved.GetProperty("settings").GetProperty("models").GetRawText());

        using var db = _db.NewContext(1);
        var posted = Json(await Reader(db, 1).Enhance(_chapterId, new EnhancePagesRequest("maki-2x-hq", [1]), store, _queue, _cache, default));

        Assert.Equal("""[{"page":1,"state":"queued"}]""", posted.GetProperty("pages").GetRawText());
        var job = _queue.TryDequeue();
        Assert.Equal("maki-2x", job!.Key.Model);
        Assert.Null(_queue.TryDequeue());
    }

    [Fact]
    public async Task Deleting_a_model_removes_its_file_and_its_pages()
    {
        await _cache.WriteAsync(new UpscaleWorkKey(1, "1-1", 0, "span-s"), [1], "webp", default);

        var status = Json(await Admin().Delete("span-s", default));

        Assert.False(File.Exists(_store.PathOf(UpscaleModelId.SpanS)));
        Assert.Equal("missing", status.GetProperty("catalog").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "span-s").GetProperty("status").GetString());
        Assert.Equal(0, status.GetProperty("cache").GetProperty("files").GetInt32());
    }

    [Fact]
    public async Task The_benchmark_times_the_sample_page()
    {
        var result = Json(await Admin().Benchmark(new UpscalingController.BenchmarkRequest("span-s"), default));

        Assert.True(result.GetProperty("seconds").GetDouble() >= 0);
        Assert.Equal(("onnxruntime", "CPU"), (result.GetProperty("engine").GetString(), result.GetProperty("device").GetString()));
    }

    [Fact]
    public async Task The_benchmark_loads_the_model_before_it_starts_the_clock()
    {
        using var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance);

        var choice = await upscaler.PrepareAsync(UpscaleModelId.SpanS, Maki.Core.Images.Upscaling.UpscaleSamplePage.Width,
            Maki.Core.Images.Upscaling.UpscaleSamplePage.Height, default);

        Assert.Equal(EngineChoice.OnnxRuntime, choice);
        Assert.True(upscaler.IsLoaded(UpscaleModelId.SpanS));
    }
}
