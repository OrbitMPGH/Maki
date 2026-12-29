using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http.Proxy;
using Maki.Core.Images;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Maki.Sources.MangaDex;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The covers on the volume shelf: which come from the volume's own file, what the sites are asked, how often, and who may see the answer.</summary>
public sealed class VolumeCoverTests : IDisposable
{
    private const string MangaDexId = "0f28d264-aa85-4576-9d4f-6e95268a7cd4";
    private const int MangaBakaId = 4627;
    private static readonly VolumeCoverIds Ids = new(null, MangaDexId);
    private static readonly VolumeCoverIds BothIds = new(MangaBakaId, MangaDexId);

    private readonly TestDb _db = new();
    private readonly AppPaths _paths = new(Path.Combine(Path.GetTempPath(), "maki-tests", "volume-covers-" + Guid.NewGuid().ToString("N")));
    private readonly FakeAppSettings _settings = new();
    private readonly Web _web = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private DateTime _now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_paths.ConfigDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class Web : IHttpClientFactory
    {
        public readonly List<(string? Volume, string Language, string File)> Covers = [];
        public readonly List<(decimal? Volume, string Language, string Url)> Baka = [];
        public readonly List<Uri> Requests = [];
        public HttpStatusCode ListStatus = HttpStatusCode.OK;
        public HttpStatusCode PictureStatus = HttpStatusCode.OK;
        public TaskCompletionSource? Hold;

        public int Lists => Requests.Count(r => r.Host == "api.mangadex.org");
        public int BakaLists => Requests.Count(r => r.Host == "api.mangabaka.org");
        public int Pictures => Requests.Count(r => r.Host == "uploads.mangadex.org");

        public HttpClient CreateClient(string name) =>
            new(new Handler(this))
            {
                BaseAddress = new Uri(name == MangaBakaVolumeCovers.HttpClientName ? "https://api.mangabaka.org/" : "https://api.mangadex.org/"),
            };

        private sealed class Handler(Web web) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                lock (web.Requests)
                {
                    web.Requests.Add(request.RequestUri!);
                }

                if (web.Hold is { } hold)
                {
                    await hold.Task.WaitAsync(ct);
                }

                if (request.RequestUri!.Host == "api.mangabaka.org")
                {
                    var page = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["page"]!);
                    return new HttpResponseMessage(web.ListStatus)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            data = web.Baka.Skip((page - 1) * 50).Take(50)
                                .Select(c => new { index_numeric = c.Volume, language = c.Language, type = "volume", image = new { raw = new { url = c.Url } } }),
                            pagination = new { next = web.Baka.Count > page * 50 ? "https://api.mangabaka.org/next" : null },
                        }), Encoding.UTF8, "application/json"),
                    };
                }

                if (request.RequestUri.Host != "cdn.mangabaka.dev" && request.Headers.UserAgent.ToString().Contains("Mozilla"))
                {
                    // What MangaDex answers a program that calls itself a browser: its challenge page.
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };
                }

                if (request.RequestUri.Host is "uploads.mangadex.org" or "cdn.mangabaka.dev")
                {
                    return new HttpResponseMessage(web.PictureStatus)
                    {
                        Content = new ByteArrayContent(new Raster(64, 90, new Rgba(190, 28, 46), bands: 3).EncodeJpeg(85)),
                    };
                }

                var offset = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["offset"]!);
                return new HttpResponseMessage(web.ListStatus)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        data = web.Covers.Skip(offset).Take(100)
                            .Select(c => new { attributes = new { volume = c.Volume, locale = c.Language, fileName = c.File } }),
                        total = web.Covers.Count,
                        limit = 100,
                    }), Encoding.UTF8, "application/json"),
                };
            }
        }
    }

    private VolumeCoverService Service()
    {
        var registry = new SourceRegistry([new MangaDexSource(_web)]);
        return new VolumeCoverService(
            _paths, registry, new SourceAvailability(_settings, registry), NoSourceProxies.Instance, new MangaBakaVolumeCovers(_web),
            new CoverFetcher(_web, NullLogger<CoverFetcher>.Instance), _archives, NullLogger<VolumeCoverService>.Instance)
        {
            Now = () => _now,
        };
    }

    private static async Task<Dictionary<string, string>> ShelfAsync(
        VolumeCoverService service, VolumeCoverIds ids, string language, params string[] volumes) =>
        (await service.ForShelfAsync(ids, volumes, language, default)).ToDictionary(c => c.Key, c => c.Value.File);

    private static Task<Dictionary<string, string>> ShelfAsync(VolumeCoverService service, params string[] volumes) =>
        ShelfAsync(service, Ids, "en", volumes);

    private static Task<string?> PictureAsync(VolumeCoverService service, string volume, string file) =>
        service.PictureAsync(Ids, volume, new VolumeCover("mangadex", file), default);

    [Fact]
    public async Task Doubles_half_volumes_and_covers_of_no_volume_give_one_cover_a_volume()
    {
        _web.Covers.AddRange(
        [
            ("1", "ja", "a1.jpg"), ("1", "ja", "a1-other.jpg"), ("01", "ja", "a1-third.jpg"),
            ("12.5", "ja", "a125.png"), (null, "ja", "none.jpg"), ("none", "ja", "word.jpg"),
        ]);

        var covers = await ShelfAsync(Service(), "1", "12.5", "2");

        Assert.Equal(new Dictionary<string, string> { ["1"] = "a1.jpg", ["12.5"] = "a125.png" }, covers);
    }

    [Theory]
    // English has them all, so an English reader gets English and nobody else's spine in between.
    [InlineData("en", "en1.jpg en2.jpg en3.jpg")]
    // French has two of three, so the shelf stays the original and is not a mix.
    [InlineData("fr", "ja1.jpg ja2.jpg ja3.jpg")]
    public async Task The_shelf_is_one_edition(string language, string expected)
    {
        foreach (var volume in new[] { "1", "2", "3" })
        {
            _web.Covers.Add((volume, "en", $"en{volume}.jpg"));
            _web.Covers.Add((volume, "ja", $"ja{volume}.jpg"));
        }

        _web.Covers.AddRange([("1", "fr", "fr1.jpg"), ("2", "fr", "fr2.jpg")]);

        var covers = await ShelfAsync(Service(), Ids, language, "1", "2", "3");

        Assert.Equal(expected, string.Join(' ', new[] { "1", "2", "3" }.Select(v => covers[v])));
    }

    [Fact]
    public async Task A_gap_in_the_edition_is_filled_from_another()
    {
        _web.Covers.AddRange([("1", "ja", "ja1.jpg"), ("2", "ja", "ja2.jpg"), ("3", "it", "it3.jpg")]);

        var covers = await ShelfAsync(Service(), "1", "2", "3");

        Assert.Equal(["it3.jpg", "ja1.jpg", "ja2.jpg"], covers.Values.Order());
    }

    [Fact]
    public async Task A_list_over_one_page_is_read_to_the_end()
    {
        for (var volume = 1; volume <= 130; volume++)
        {
            _web.Covers.Add((volume.ToString(), "ja", $"v{volume}.jpg"));
        }

        var covers = await ShelfAsync(Service(), "130");

        Assert.Equal("v130.jpg", covers["130"]);
        Assert.Equal(2, _web.Lists);
        Assert.All(_web.Requests, r => Assert.Contains(MangaDexId, r.Query));
    }

    [Fact]
    public async Task The_list_is_kept_for_a_month_and_asked_again_for_a_volume_it_does_not_know()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        await ShelfAsync(Service(), "1");
        await ShelfAsync(Service(), "1");
        await ShelfAsync(Service(), "1", "2");
        Assert.Equal(1, _web.Lists);

        _now += TimeSpan.FromDays(2);
        await ShelfAsync(Service(), "1");
        Assert.Equal(1, _web.Lists);
        _web.Covers.Add(("2", "ja", "v2.jpg"));
        Assert.Equal("v2.jpg", (await ShelfAsync(Service(), "1", "2"))["2"]);
        Assert.Equal(2, _web.Lists);

        _now += TimeSpan.FromDays(31);
        await ShelfAsync(Service(), "1");
        Assert.Equal(3, _web.Lists);
    }

    [Fact]
    public async Task An_empty_list_is_an_answer_too()
    {
        var service = Service();
        Assert.Empty(await ShelfAsync(service, "1"));
        Assert.Empty(await ShelfAsync(service, "1"));
        Assert.Equal(1, _web.Lists);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refused_list_is_left_alone_for_an_hour_and_the_old_one_stands(HttpStatusCode status)
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var service = Service();
        await ShelfAsync(service, "1");

        _now += TimeSpan.FromDays(40);
        _web.ListStatus = status;
        Assert.Equal("v1.jpg", (await ShelfAsync(service, "1"))["1"]);
        Assert.Equal("v1.jpg", (await ShelfAsync(service, "1"))["1"]);
        Assert.Equal(2, _web.Lists);

        _now += TimeSpan.FromMinutes(61);
        await ShelfAsync(service, "1");
        Assert.Equal(3, _web.Lists);
    }

    [Fact]
    public async Task Leaving_a_slow_shelf_does_not_throw_the_question_away()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        _web.Hold = new TaskCompletionSource();
        var service = Service();
        using var left = new CancellationTokenSource();
        var first = service.ForShelfAsync(Ids, ["1"], "en", left.Token);
        var second = ShelfAsync(service, "1");
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        _web.Hold.SetResult();
        Assert.Equal("v1.jpg", (await second)["1"]);
        Assert.Equal(1, _web.Lists);
    }

    [Fact]
    public async Task With_MangaDex_switched_off_nothing_is_asked()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        await ShelfAsync(Service(), "1");
        await _settings.SetAsync(SettingKeys.SourcesDisabled, "mangadex");
        await _settings.SetAsync(SettingKeys.SourcePriorityOrder, "mangadex");
        _now += TimeSpan.FromDays(40);
        _web.Requests.Clear();

        var service = Service();
        Assert.Equal("v1.jpg", (await ShelfAsync(service, "1"))["1"]);
        Assert.Null(await PictureAsync(service, "1", "v1.jpg"));
        Assert.Empty(_web.Requests);
    }

    [Fact]
    public async Task A_picture_is_fetched_once_from_the_address_the_list_gives()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var service = Service();
        await ShelfAsync(service, "1");

        var path = await PictureAsync(service, "1", "v1.jpg");
        Assert.Equal(path, await PictureAsync(service, "1", "v1.jpg"));

        Assert.NotNull(path);
        Assert.StartsWith(Path.Combine(_paths.VolumeCoverDir, "mangadex-" + MangaDexId), path);
        Assert.Equal(new Uri($"https://uploads.mangadex.org/covers/{MangaDexId}/v1.jpg.256.jpg"), Assert.Single(_web.Requests, r => r.Host == "uploads.mangadex.org"));
    }

    [Theory]
    [InlineData("1", "../../../maki.db")]
    [InlineData("1", "..\\..\\config.json")]
    [InlineData("1", "list.json")]
    [InlineData("../1", "v1.jpg")]
    [InlineData("2", "v1.jpg")]
    public async Task Only_a_cover_on_the_list_is_served(string volume, string file)
    {
        // The list itself is not trusted either: a name that is no file name never makes it in.
        _web.Covers.AddRange([("1", "ja", "v1.jpg"), ("1", "en", "../../../maki.db")]);
        var service = Service();
        await ShelfAsync(service, "1", "2");

        Assert.Null(await PictureAsync(service, volume, file));
        Assert.Equal(0, _web.Pictures);
    }

    [Fact]
    public async Task A_limited_picture_server_is_left_alone_for_an_hour()
    {
        _web.Covers.AddRange([("1", "ja", "v1.jpg"), ("2", "ja", "v2.jpg")]);
        _web.PictureStatus = HttpStatusCode.TooManyRequests;
        var service = Service();
        await ShelfAsync(service, "1", "2");

        Assert.Null(await PictureAsync(service, "1", "v1.jpg"));
        Assert.Null(await PictureAsync(service, "2", "v2.jpg"));
        Assert.Equal(1, _web.Pictures);

        _now += TimeSpan.FromMinutes(61);
        _web.PictureStatus = HttpStatusCode.OK;
        Assert.NotNull(await PictureAsync(service, "2", "v2.jpg"));
    }

    [Fact]
    public async Task The_sweep_keeps_the_folder_under_its_size()
    {
        _web.Covers.AddRange([("1", "ja", "v1.jpg"), ("2", "ja", "v2.jpg")]);
        var service = Service();
        await ShelfAsync(service, "1", "2");
        var old = (await PictureAsync(service, "1", "v1.jpg"))!;
        var fresh = (await PictureAsync(service, "2", "v2.jpg"))!;
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));

        VolumeCoverService.Sweep(_paths, maxBytes: new FileInfo(fresh).Length + 1);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    private static string Sha(int n) => n.ToString("x32");

    /// <summary>The address the way MangaBaka writes it: the picture's id cut into folders.</summary>
    private static string BakaUrl(string id) =>
        $"https://images.mangabaka.dev/{string.Join('/', id[..8].ToCharArray())}/{id[8..12]}/{id[12..16]}/{id[16..20]}/{id[20..]}";

    [Fact]
    public async Task MangaDex_is_asked_only_when_MangaBaka_has_no_edition_with_all_of_them()
    {
        _web.Baka.AddRange([(1, "ja", BakaUrl(Sha(1))), (2, "ja", BakaUrl(Sha(2))), (2.5m, "ja", BakaUrl(Sha(25))), (null, "ja", BakaUrl(Sha(9)))]);
        _web.Covers.AddRange([("2", "ja", "dex2.jpg"), ("3", "ja", "dex3.jpg"), ("3", "fr", "fr3.jpg")]);
        var service = Service();

        Assert.Equal([Sha(1), Sha(2), Sha(25)], (await ShelfAsync(service, BothIds, "en", "1", "2", "2.5")).Values.Order());
        Assert.Equal(0, _web.Lists);

        _now += TimeSpan.FromDays(2);
        var covers = await service.ForShelfAsync(BothIds, ["1", "2", "3"], "en", default);
        Assert.Equal(new VolumeCover("mangabaka", Sha(2)), covers["2"]);
        Assert.Equal(new VolumeCover("mangadex", "dex3.jpg"), covers["3"]);
    }

    [Fact]
    public async Task An_edition_that_puts_two_volumes_in_one_never_lends_its_covers()
    {
        _web.Baka.AddRange(Enumerable.Range(1, 32).Where(v => v != 4).Select(v => ((decimal?)v, "ja", BakaUrl(Sha(v)))));
        _web.Baka.AddRange(Enumerable.Range(1, 16).Select(v => ((decimal?)v, "en", BakaUrl(Sha(100 + v)))));

        // Three volumes, which both have, and one that only the English books seem to have.
        var covers = await ShelfAsync(Service(), new VolumeCoverIds(MangaBakaId, null), "en", "1", "2", "3", "4");

        Assert.Equal([Sha(1), Sha(2), Sha(3)], covers.Values.Order());
    }

    [Fact]
    public async Task An_edition_a_little_behind_still_counts_as_the_readers_own()
    {
        _web.Baka.AddRange(Enumerable.Range(1, 20).Select(v => ((decimal?)v, "ja", BakaUrl(Sha(v)))));
        _web.Baka.AddRange(Enumerable.Range(1, 15).Select(v => ((decimal?)v, "en", BakaUrl(Sha(100 + v)))));

        Assert.Equal([Sha(101), Sha(102)], (await ShelfAsync(Service(), new VolumeCoverIds(MangaBakaId, null), "en", "1", "2")).Values.Order());
    }

    [Fact]
    public async Task A_long_MangaBaka_list_is_read_to_the_end_and_its_picture_comes_from_the_address_its_id_makes()
    {
        _web.Baka.AddRange(Enumerable.Range(1, 60).Select(v => ((decimal?)v, "ja", BakaUrl(Sha(v)))));
        _web.Baka.Add((61, "ja", "https://example.com/61.jpg"));
        _web.Baka.Add((62, "ja", "https://images.mangabaka.dev/../maki.db"));
        var service = Service();
        var ids = new VolumeCoverIds(MangaBakaId, null);

        var covers = await ShelfAsync(service, ids, "ja", "60", "61", "62");

        Assert.Equal(["60"], covers.Keys);
        Assert.Equal(2, _web.BakaLists);
        var path = await service.PictureAsync(ids, "60", new VolumeCover("mangabaka", covers["60"]), default);
        Assert.StartsWith(Path.Combine(_paths.VolumeCoverDir, $"mangabaka-{MangaBakaId}"), path);
        var asked = Assert.Single(_web.Requests, r => r.Host == "cdn.mangabaka.dev").AbsolutePath.Split('/')[^1];
        Assert.Equal(BakaUrl(Sha(60)), Encoding.ASCII.GetString(Convert.FromBase64String(asked.PadRight((asked.Length + 3) / 4 * 4, '='))));
        Assert.Null(await service.PictureAsync(ids, "60", new VolumeCover("mangadex", covers["60"]), default));
    }

    private VolumeCoverController Controller(int userId, bool allRootFolders, VolumeCoverService service)
    {
        var db = _db.NewContext(userId, allRootFolders);
        var reader = new ReaderService(db, _archives, null!, null!, new ReadingSessionService(db), NullLogger<ReaderService>.Instance);
        return new VolumeCoverController(db, service, reader, new Locale())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private sealed class Locale : IRequestLocale
    {
        string IRequestLocale.Locale => "en";
    }

    private void WriteVolume(int seriesId, string name, int width, int height)
    {
        using var db = _db.NewContext();
        var series = db.Series.Single(s => s.Id == seriesId);
        db.RootFolders.Single(r => r.Id == series.RootFolderId).Path = _paths.ConfigDir;
        db.SaveChanges();
        using var zip = ZipFile.Open(Path.Combine(_paths.ConfigDir, name), ZipArchiveMode.Create);
        foreach (var page in new[] { "000.jpg", "001.jpg" })
        {
            using var entry = zip.CreateEntry(page).Open();
            entry.Write(new Raster(width, height, new Rgba(20, 120, 200), bands: 3).EncodeJpeg(85));
        }
    }

    private int SeedVolumes(string title, string? mangaDexId, params (int? Volume, decimal? Number, string? File)[] chapters)
    {
        var seriesId = _db.SeedSeries(title, mangaDexUuid: mangaDexId);
        using var db = _db.NewContext();
        var files = chapters.Where(c => c.File is not null).Select(c => c.File!).Distinct()
            .ToDictionary(f => f, f => new ChapterFile { SeriesId = seriesId, RelativePath = f, DateAdded = _now });
        db.ChapterFiles.AddRange(files.Values);
        db.SaveChanges();
        db.Chapters.AddRange(chapters.Select(c => new Chapter
        {
            SeriesId = seriesId, Volume = c.Volume, Number = c.Number, ChapterFileId = c.File is null ? null : files[c.File].Id,
        }));
        db.SaveChanges();
        return seriesId;
    }

    private static IReadOnlyDictionary<string, string> Covers(IActionResult result) =>
        Assert.IsType<VolumeCoversDto>(Assert.IsType<OkObjectResult>(result).Value).Covers;

    [Fact]
    public async Task A_file_named_after_its_volume_shows_its_own_cover_and_nobody_is_asked()
    {
        var seriesId = SeedVolumes("Vagabond", MangaDexId,
            (1, 1, "Vagabond v01.cbz"), (1, 2, "Vagabond v01.cbz"),
            (2, 3, "Vagabond v02.cbz"), (2, 4, "Vagabond Ch. 4.cbz"));
        WriteVolume(seriesId, "Vagabond v01.cbz", 600, 900);
        var controller = Controller(1, true, Service());

        var shelf = Assert.IsType<VolumeCoversDto>(Assert.IsType<OkObjectResult>(await controller.Covers(seriesId, default)).Value);

        using var db = _db.NewContext();
        var first = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 1).Id;
        Assert.False(shelf.More);
        Assert.Equal(["1", "2"], shelf.Covers.Keys.Order());
        Assert.Equal($"/api/v1/series/{seriesId}/volume-cover/1?chapter={first}&v=0-{_now.Ticks:x}", shelf.Covers["1"]);
        var picture = Assert.IsType<PhysicalFileResult>(await controller.Cover(seriesId, "1", null, null, first, default));
        var shape = ImageCodec.TryShape(await File.ReadAllBytesAsync(picture.FileName));
        Assert.Equal((320, 480), (shape!.Value.Width, shape.Value.Height));
        Assert.Contains("immutable", controller.Response.Headers.CacheControl.ToString());
        Assert.Empty(_web.Requests);
    }

    [Theory]
    [InlineData(1800, 900)]
    [InlineData(400, 3000)]
    public async Task A_jacket_laid_flat_or_a_strip_gives_way_to_a_site(int width, int height)
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var seriesId = SeedVolumes("Freezing", MangaDexId, (1, 1, "Freezing v01.cbz"));
        WriteVolume(seriesId, "Freezing v01.cbz", width, height);
        var controller = Controller(1, true, Service());
        using var db = _db.NewContext();
        var chapter = db.Chapters.Single(c => c.SeriesId == seriesId).Id;

        var picture = Assert.IsType<PhysicalFileResult>(await controller.Cover(seriesId, "1", null, null, chapter, default));

        Assert.StartsWith(Path.Combine(_paths.VolumeCoverDir, "mangadex-" + MangaDexId), picture.FileName);
        Assert.DoesNotContain("immutable", controller.Response.Headers.CacheControl.ToString());
        _web.Covers.Clear();
        _now += TimeSpan.FromDays(40);
        Assert.IsType<NotFoundResult>(await controller.Cover(seriesId, "1", null, null, chapter, default));
    }

    [Fact]
    public async Task A_volume_no_site_has_shows_its_first_page_only_when_the_file_is_the_whole_volume()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var seriesId = SeedVolumes("Vagabond", MangaDexId,
            (1, 1, "one.cbz"), (1, 11, "one.cbz"),
            (2, 2, "two.cbz"), (2, 3, "two.cbz"),
            (3, 4, "Vagabond Ch. 4.cbz"), (3, 5, null),
            (4, 6, "both.cbz"), (5, 7, "both.cbz"),
            (6, 8, null));
        var controller = Controller(1, true, Service());

        var atOnce = Assert.IsType<VolumeCoversDto>(Assert.IsType<OkObjectResult>(await controller.Covers(seriesId, default)).Value);
        Assert.Empty(atOnce.Covers);
        Assert.True(atOnce.More);
        var covers = Covers(await controller.SiteCovers(seriesId, default));

        Assert.Equal(["1", "2"], covers.Keys.Order());
        Assert.Equal($"/api/v1/series/{seriesId}/volume-cover/1?site=mangadex&file=v1.jpg", covers["1"]);
        using var db = _db.NewContext();
        var first = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2).Id;
        Assert.Equal($"/api/v1/series/{seriesId}/volume-cover/2?chapter={first}&v=0-{_now.Ticks:x}", covers["2"]);
    }

    [Fact]
    public async Task A_picture_the_site_no_longer_has_gives_way_to_the_file()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var seriesId = SeedVolumes("Vagabond", MangaDexId, (1, 1, "one.cbz"), (1, 2, "one.cbz"));
        WriteVolume(seriesId, "one.cbz", 600, 900);
        var controller = Controller(1, true, Service());
        Assert.Contains("file=v1.jpg", Covers(await controller.SiteCovers(seriesId, default))["1"]);
        _web.PictureStatus = HttpStatusCode.NotFound;

        var picture = Assert.IsType<PhysicalFileResult>(await controller.Cover(seriesId, "1", "mangadex", "v1.jpg", null, default));

        Assert.DoesNotContain("mangadex", picture.FileName);
        Assert.DoesNotContain("immutable", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Chapters_take_the_volume_their_file_names_when_none_is_stored()
    {
        var seriesId = SeedVolumes("Dandadan", MangaDexId,
            (null, 6, "Dandadan Vol. 2.cbz"), (null, 7, "Dandadan Vol. 2.cbz"),
            (null, 15, "Dandadan Vol. 3-4.cbz"),
            (null, 90, "Dandadan Ch. 90.cbz"), (null, 91, null));

        var covers = Covers(await Controller(1, true, Service()).Covers(seriesId, default));

        Assert.Equal(["2", "3"], covers.Keys.Order());
    }

    [Fact]
    public async Task A_series_without_an_id_asks_nobody()
    {
        var seriesId = SeedVolumes("Local", null, (1, 1, null));

        Assert.Empty(Covers(await Controller(1, true, Service()).SiteCovers(seriesId, default)));
        Assert.Empty(_web.Requests);
    }

    [Fact]
    public async Task A_member_without_the_folder_gets_neither_the_list_nor_a_picture()
    {
        _web.Covers.Add(("1", "ja", "v1.jpg"));
        var seriesId = SeedVolumes("Hidden", MangaDexId, (1, 1, null), (2, 2, "Hidden v02.cbz"));
        WriteVolume(seriesId, "Hidden v02.cbz", 600, 900);
        int chapter;
        using (var db = _db.NewContext())
        {
            chapter = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == 2).Id;
        }

        var member = _db.SeedUser("member", MakiPermission.None, allRootFolders: false);
        var service = Service();

        Assert.IsType<NotFoundResult>(await Controller(member, false, service).Covers(seriesId, default));
        Assert.IsType<NotFoundResult>(await Controller(member, false, service).SiteCovers(seriesId, default));
        Assert.IsType<NotFoundResult>(await Controller(member, false, service).Cover(seriesId, "2", null, null, chapter, default));
        Assert.Empty(_web.Requests);

        await Controller(1, true, service).SiteCovers(seriesId, default);
        Assert.IsType<PhysicalFileResult>(await Controller(1, true, service).Cover(seriesId, "1", "mangadex", "v1.jpg", null, default));
        Assert.IsType<NotFoundResult>(await Controller(member, false, service).Cover(seriesId, "1", "mangadex", "v1.jpg", null, default));

        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder { UserId = member, RootFolderId = db.Series.Single(s => s.Id == seriesId).RootFolderId });
            db.SaveChanges();
        }

        Assert.IsType<PhysicalFileResult>(await Controller(member, false, service).Cover(seriesId, "1", "mangadex", "v1.jpg", null, default));
    }
}
