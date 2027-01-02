using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What Maki sends about a series after a scan, against a Kavita that keeps what it is sent.</summary>
public sealed class KavitaMetadataPushTests : IDisposable
{
    private static readonly DateTime T0 = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    private readonly string _cover = Path.GetTempFileName();
    private readonly FakeKavita _kavita = new();
    private readonly int _seriesId;

    public KavitaMetadataPushTests()
    {
        File.WriteAllBytes(_cover, [1, 2, 3]);
        _seriesId = _db.SeedSeries("Harbour Lights");
        Change(s => (s.CoverPath, s.Year, s.Status, s.AniListId, s.FolderName) = (_cover, 2014, SeriesStatus.Ongoing, 5, "Harbour Lights (2014)"));
    }

    public void Dispose()
    {
        _db.Dispose();
        File.Delete(_cover);
    }

    private sealed class FakeKavita : IHttpClientFactory
    {
        public List<string> Calls { get; } = [];
        public JsonObject Series { get; } = new()
        {
            ["id"] = 7, ["name"] = "Harbour Lights", ["libraryId"] = 3, ["coverImageLocked"] = false,
            ["folderPath"] = "/manga/Harbour Lights (2014)", ["lowestFolderPath"] = null,
        };
        public JsonObject Metadata { get; private set; } = new()
        {
            ["seriesId"] = 7, ["summary"] = "kept", ["webLinks"] = "", ["publicationStatus"] = 0,
            ["publicationStatusLocked"] = false, ["releaseYear"] = 0, ["releaseYearLocked"] = false,
        };
        public int CoverFailures { get; set; }
        public bool Known { get; set; } = true;

        public int Uploads => Calls.Count(c => c.EndsWith("Upload/series"));
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(FakeKavita kavita) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.PathAndQuery;
                kavita.Calls.Add($"{request.Method} {path}");
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
                switch (request.RequestUri.AbsolutePath)
                {
                    case "/api/Plugin/authenticate":
                        return Json("""{"token":"jwt"}""");
                    case "/api/Library/scan-folder" when body.Contains(".."):
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    case "/api/Library/libraries":
                        return Json("""[{"id":2,"name":"Novels","folders":["/novels"]},{"id":3,"name":"Manga","folders":["/manga/"]}]""");
                    case "/api/Series/all-v2":
                        return Json(kavita.Known ? $"[{kavita.Series.ToJsonString()}]" : "[]");
                    case "/api/Upload/series" when kavita.CoverFailures-- > 0:
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    case "/api/Upload/series":
                        kavita.Series["coverImageLocked"] = true;
                        break;
                    case "/api/Series/metadata" when request.Method == HttpMethod.Get:
                        return Json(kavita.Metadata.ToJsonString());
                    case "/api/Series/metadata":
                        kavita.Metadata = JsonNode.Parse(body)!["seriesMetadata"]!.DeepClone().AsObject();
                        break;
                }

                return Json("{}");
            }

            private static HttpResponseMessage Json(string body) =>
                new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private void Change(Action<Series> change)
    {
        using var db = _db.NewContext();
        change(db.Series.Single(s => s.Id == _seriesId));
        db.SaveChanges();
    }

    private KavitaScanService Service() => new(new KavitaClient(_kavita),
        new FakeAppSettings().Set(SettingKeys.KavitaUrl, "http://kavita.test").Set(SettingKeys.KavitaApiKey, "key"),
        _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);

    private async Task Push(bool newCover = false)
    {
        var service = Service();
        service.QueuePush("/manga/Harbour Lights (2014)", _seriesId, newCover);
        await service.FlushAsync(default, T0);
    }

    private (int Status, bool Locked) Status =>
        (_kavita.Metadata["publicationStatus"]!.GetValue<int>(), _kavita.Metadata["publicationStatusLocked"]!.GetValue<bool>());

    [Fact]
    public async Task A_link_a_year_and_a_status_set_in_kavita_stay_and_makis_own_follow_maki()
    {
        await Push();
        Assert.Equal("https://anilist.co/manga/5", _kavita.Metadata["webLinks"]!.GetValue<string>());
        Assert.Equal(2014, _kavita.Metadata["releaseYear"]!.GetValue<int>());

        Change(s => (s.AniListId, s.Year, s.Status) = (6, 2015, SeriesStatus.Hiatus));
        _kavita.Metadata["webLinks"] = "https://anilist.co/manga/5,https://example.org/x";
        await Push();
        Assert.Equal("https://anilist.co/manga/6,https://example.org/x", _kavita.Metadata["webLinks"]!.GetValue<string>());
        Assert.Equal(2015, _kavita.Metadata["releaseYear"]!.GetValue<int>());
        Assert.Equal((1, true), Status);

        Change(s => s.Status = SeriesStatus.Ongoing);
        await Push();
        Assert.Equal((0, false), Status);

        // Locked by hand: neither is a value Maki sent.
        (_kavita.Metadata["publicationStatus"], _kavita.Metadata["publicationStatusLocked"], _kavita.Metadata["releaseYear"]) = (3, true, 1999);
        await Push();
        Assert.Equal((3, true), Status);
        Assert.Equal(1999, _kavita.Metadata["releaseYear"]!.GetValue<int>());
        Assert.Equal("kept", _kavita.Metadata["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_first_push_keeps_a_link_to_a_site_maki_links_to_as_well()
    {
        _kavita.Metadata["webLinks"] = "https://anilist.co/manga/77";
        await Push();
        Assert.Equal("https://anilist.co/manga/5,https://anilist.co/manga/77", _kavita.Metadata["webLinks"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_first_push_drops_the_links_an_earlier_match_left_and_keeps_the_rest()
    {
        Change(s => s.MangaBakaId = 50);
        _kavita.Metadata["webLinks"] =
            "https://mangabaka.org/77,https://anilist.co/manga/77,https://myanimelist.net/manga/77,https://example.org/x";
        await Push();
        Assert.Equal("https://mangabaka.org/50,https://anilist.co/manga/5,https://example.org/x",
            _kavita.Metadata["webLinks"]!.GetValue<string>());
    }

    [Fact]
    public async Task Completed_in_kavita_is_not_turned_back_into_ended()
    {
        Change(s => s.Status = SeriesStatus.Completed);
        await Push();
        Assert.Equal((4, false), Status);

        _kavita.Metadata["publicationStatus"] = 2;
        await Push();
        Assert.Equal((2, false), Status);
    }

    [Fact]
    public async Task Nothing_is_written_when_nothing_changed()
    {
        await Push();
        _kavita.Calls.Clear();
        await Push();

        Assert.DoesNotContain(_kavita.Calls, c => c.StartsWith("POST /api/Series/metadata") || c.EndsWith("Upload/series"));
    }

    [Fact]
    public async Task Only_a_cover_chosen_in_maki_goes_over_a_locked_one()
    {
        await Push();
        await Push();
        Assert.Equal(1, _kavita.Uploads);

        await Push(newCover: true);
        Assert.Equal(2, _kavita.Uploads);
    }

    [Fact]
    public async Task A_refused_cover_is_tried_again_and_holds_nothing_else_up()
    {
        _kavita.CoverFailures = 1;
        var service = Service();
        service.QueuePush("/manga/Harbour Lights (2014)", _seriesId);

        await service.FlushAsync(default, T0);
        Assert.Equal(2014, _kavita.Metadata["releaseYear"]!.GetValue<int>());

        await service.FlushAsync(default, T0.AddSeconds(30));
        await service.FlushAsync(default, T0.AddSeconds(60));
        Assert.Equal(2, _kavita.Uploads);
    }

    [Theory]
    [InlineData("/novels/Harbour Lights", false)]
    [InlineData("/library/Harbour Lights (2014)", true)]
    [InlineData(null, true)]
    public async Task A_series_of_the_same_name_in_another_folder_is_left_alone(string? folder, bool pushed)
    {
        _kavita.Series["folderPath"] = folder;

        await Push();

        Assert.Equal(pushed ? 1 : 0, _kavita.Uploads);
    }

    [Theory]
    [InlineData(true, "POST /api/Series/scan")]
    [InlineData(false, "POST /api/Library/scan?libraryId=3")]
    public async Task A_folder_with_two_dots_is_scanned_without_its_path(bool known, string call)
    {
        _kavita.Known = known;
        _kavita.Series["folderPath"] = "/manga/Harbour Lights... (2014)";
        var service = Service();
        service.QueueScan("/manga/Harbour Lights... (2014)", _seriesId);

        await service.FlushAsync(default, T0);
        Assert.Contains(call, _kavita.Calls);
        Assert.Empty(service.PendingScans);

        await service.FlushAsync(default, T0.AddMinutes(1));
        Assert.Equal(known ? 1 : 0, _kavita.Uploads);
    }
}
