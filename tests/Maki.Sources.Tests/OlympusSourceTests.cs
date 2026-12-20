using Maki.Sources.Olympus;
namespace Maki.Sources.Tests;
public class OlympusSourceTests {
    private const string SeriesUrl = "api/series/10-05-2025-nivel-solo5324?type=comic";
    private const string ChaptersPage1 = "chapters?page=1&direction=desc&type=comic";
    private const string ChaptersPage5 = "chapters?page=5&direction=desc&type=comic";
    private static Dictionary<string, string> HappyPathFixtures() => new() {
        ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json"),
        [SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series.json"),
        [ChaptersPage1] = FakeHttpClientFactory.Fixture("olympus-chapters-1.json"),
        ["chapters?page=2&direction=desc&type=comic"] = FakeHttpClientFactory.Fixture("olympus-chapters-1.json"),
        ["chapters?page=3&direction=desc&type=comic"] = FakeHttpClientFactory.Fixture("olympus-chapters-1.json"),
        ["chapters?page=4&direction=desc&type=comic"] = FakeHttpClientFactory.Fixture("olympus-chapters-1.json"),
        [ChaptersPage5] = FakeHttpClientFactory.Fixture("olympus-chapters-5.json"),
        ["api/capitulo/"] = FakeHttpClientFactory.Fixture("olympus-pages.json"),
    };
    [Fact] public async Task Search_matches_the_catalog_by_title() {
        var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); var results = await source.SearchAsync("Subo de nivel solo"); Assert.NotEmpty(results); var first = results[0]; Assert.Equal("10", first.SourceSeriesId);
        Assert.Equal("Subo de nivel solo", first.Title); Assert.Equal("https://olympusxyz.com/series/comic-10-05-2025-nivel-solo5324", first.Url); Assert.StartsWith("https://", first.CoverUrl);
    }
    [Fact] public async Task Search_excludes_novels() { var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); var results = await source.SearchAsync("Muchas Torres (Novela)"); Assert.Empty(results); }
    [Fact] public async Task GetSeries_parses_detail_by_numeric_id() {
        var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); var detail = await source.GetSeriesAsync("10"); Assert.Equal("10", detail.SourceSeriesId); Assert.Equal("Subo de nivel solo", detail.Title);
        Assert.Equal("Finalizado", detail.Status); Assert.Equal("https://olympusxyz.com/series/comic-10-05-2025-nivel-solo5324", detail.Url); Assert.Contains("Hanyeol", detail.Description); Assert.EndsWith("-xl.webp", detail.CoverUrl);
    }
    [Fact] public async Task GetSeries_throws_for_an_id_not_in_the_catalog() { var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("999999999")); }
    [Fact] public async Task GetSeries_retries_once_on_error_then_gives_up() {
        var fetcher = new FakeHtmlFetcher(new() { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json"), [SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series-404.json"), });
        var source = new OlympusSource(fetcher); await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("10")); Assert.Equal(2, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        Assert.Equal(2, fetcher.Requested.Count(u => u.Contains(SeriesUrl)));
    }
    [Theory] [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_404_or_400_status_takes_the_same_refresh_and_retry_path_as_an_error_body(HttpStatusCode status) {
        var fetcher = new StatusFetcher(new() { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json") }, SeriesUrl, status);
        var source = new OlympusSource(fetcher); await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("10")); Assert.Equal(2, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        Assert.Equal(2, fetcher.Requested.Count(u => u.Contains(SeriesUrl)));
    }
    [Fact] public async Task GetPages_throws_on_a_page_entry_that_is_not_a_string() {
        var source = new OlympusSource(new FakeHtmlFetcher(new() { ["api/capitulo/"] = """{"chapter":{"pages":["https://img.test/1.jpg",7]}}""" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(new SourceChapter("olympus", "10", "1", "1", 1m, null, null, "es", null)));
    }
    [Fact] public async Task GetPages_maps_a_404_status_to_not_found() {
        var fetcher = new StatusFetcher(new(), "api/capitulo/", HttpStatusCode.NotFound); var source = new OlympusSource(fetcher);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(new SourceChapter("olympus", "10", "1", "1", 1m, null, null, "es", null))); Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }
    [Fact] public async Task A_server_error_status_is_not_mistaken_for_a_missing_series() {
        var fetcher = new StatusFetcher(new() { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json") }, SeriesUrl, HttpStatusCode.InternalServerError);
        var source = new OlympusSource(fetcher); var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetSeriesAsync("10")); Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Equal(1, fetcher.Requested.Count(u => u.Contains("api/series/list")));
    }
    private sealed class StatusFetcher(Dictionary<string, string> fixtures, string failing, HttpStatusCode status) : IHtmlFetcher {
        private readonly FakeHtmlFetcher _inner = new(fixtures);
        public List<string> Requested { get; } = [];
        public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);
        public Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) {
            Requested.Add(request.Url);
            if (request.Url.Contains(failing, StringComparison.OrdinalIgnoreCase)) {
                throw new HttpRequestException($"HTTP {(int)status}", null, status);
            }
            return _inner.FetchAsync(request, ct);
        }
    }
    [Fact] public async Task ListChapters_retries_once_on_error_then_gives_up() {
        var fetcher = new FakeHtmlFetcher(new() { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json"), [ChaptersPage1] = FakeHttpClientFactory.Fixture("olympus-series-404.json"), });
        var source = new OlympusSource(fetcher); await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("10")); Assert.Equal(2, fetcher.Requested.Count(u => u.Contains("api/series/list")));
        Assert.Equal(2, fetcher.Requested.Count(u => u.Contains(ChaptersPage1)));
    }
    [Fact] public async Task ListChapters_throws_when_a_later_page_returns_an_error() {
        var fixtures = HappyPathFixtures(); fixtures["chapters?page=2&direction=desc&type=comic"] = FakeHttpClientFactory.Fixture("olympus-series-404.json"); var source = new OlympusSource(new FakeHtmlFetcher(fixtures));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("10"));
    }
    [Fact] public async Task ListChapters_throws_when_a_page_has_no_data_array() {
        var fixtures = HappyPathFixtures();
        fixtures["chapters?page=3&direction=desc&type=comic"] = """{"meta":{"last_page":5}}""";
        var source = new OlympusSource(new FakeHtmlFetcher(fixtures)); await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("10"));
    }
    [Fact] public async Task ListChapters_walks_every_page_and_parses_numbers_and_language() {
        var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); var chapters = await source.ListChaptersAsync("10"); Assert.Equal(66, chapters.Count); Assert.All(chapters, c => Assert.Equal("es", c.Language));
        Assert.All(chapters, c => Assert.Null(c.Volume)); Assert.All(chapters, c => Assert.Null(c.Title)); Assert.Contains(chapters, c => c.Number == 183.05m); Assert.Contains(chapters, c => c.Number == 160.01m);
        Assert.Contains(chapters, c => c.Number == 1m); Assert.DoesNotContain(chapters, c => c.Number is null); Assert.Equal(1m, chapters[0].Number); Assert.Equal(183.05m, chapters[^1].Number);
    }
    [Fact] public async Task ListChapters_stops_at_last_page() { var fetcher = new FakeHtmlFetcher(HappyPathFixtures()); await new OlympusSource(fetcher).ListChaptersAsync("10"); Assert.Equal(5, fetcher.Requested.Count(u => u.Contains("/chapters?page="))); }
    [Fact] public async Task GetPages_returns_the_page_list_with_referer() {
        var source = new OlympusSource(new FakeHtmlFetcher(HappyPathFixtures())); var pages = await source.GetPagesAsync(new SourceChapter("olympus", "10", "114575", "183.05", 183.05m, null, null, "es", null));
        var page = Assert.Single(pages.Pages); Assert.Equal("https://media.imagesolymp.xyz/comics/10/114575/c-10-1.webp", page.Url); Assert.Equal("https://olympusxyz.com/", page.Headers!["Referer"]);
    }
    [Fact] public async Task GetPages_uses_the_real_slug_once_the_catalog_knows_it() {
        var fetcher = new FakeHtmlFetcher(HappyPathFixtures()); var source = new OlympusSource(fetcher); await source.GetSeriesAsync("10");
        await source.GetPagesAsync(new SourceChapter("olympus", "10", "114575", "183.05", 183.05m, null, null, "es", null)); Assert.Contains(fetcher.Requested, u => u.Contains("api/capitulo/comic-10-05-2025-nivel-solo5324/114575"));
    }
    [Fact] public async Task GetPages_falls_back_to_a_placeholder_slug_while_the_catalog_is_cold() {
        var fetcher = new FakeHtmlFetcher(new() { ["api/capitulo/"] = FakeHttpClientFactory.Fixture("olympus-pages.json"), });
        var source = new OlympusSource(fetcher); await source.GetPagesAsync(new SourceChapter("olympus", "10", "114575", "183.05", 183.05m, null, null, "es", null));
        Assert.Contains(fetcher.Requested, u => u.Contains("api/capitulo/comic-x/114575"));
    }
    [Fact] public async Task GetPages_throws_locked_when_there_are_no_pages() {
        var fetcher = new FakeHtmlFetcher(new() { ["api/capitulo/"] = """{"chapter":{"id":1,"name":"1","pages":[]},"series_id":10}""", });
        var source = new OlympusSource(fetcher); await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("olympus", "10", "1", "1", 1m, null, null, "es", null)));
    }
    [Fact] public async Task GetPages_throws_not_found_on_an_error_response() {
        var fetcher = new FakeHtmlFetcher(new() { ["api/capitulo/"] = FakeHttpClientFactory.Fixture("olympus-series-404.json"), });
        var source = new OlympusSource(fetcher); var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(new SourceChapter("olympus", "10", "1", "1", 1m, null, null, "es", null)));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }
    [Fact] public async Task A_failed_forced_catalog_refresh_keeps_the_last_good_slug_map() {
        var fixtures = new Dictionary<string, string> { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json"), [SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series.json"), };
        var source = new OlympusSource(new FakeHtmlFetcher(fixtures)); await source.GetSeriesAsync("10"); fixtures["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-series-404.json");
        fixtures[SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series-404.json"); await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("10"));
        fixtures[SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series.json"); var detail = await source.GetSeriesAsync("10"); Assert.Equal("Subo de nivel solo", detail.Title);
    }
    [Fact] public async Task Search_reflects_a_slug_rotated_by_a_forced_refresh() {
        var list = FakeHttpClientFactory.Fixture("olympus-list.json");
        var fixtures = new Dictionary<string, string> { ["api/series/list"] = list, [SeriesUrl] = FakeHttpClientFactory.Fixture("olympus-series-404.json"), ["api/series/rotated-slug?type=comic"] = FakeHttpClientFactory.Fixture("olympus-series.json"), };
        var source = new OlympusSource(new FakeHtmlFetcher(fixtures)); await source.SearchAsync("Subo de nivel solo"); fixtures["api/series/list"] = list.Replace("\"10-05-2025-nivel-solo5324\"", "\"rotated-slug\"");
        await source.GetSeriesAsync("10"); var results = await source.SearchAsync("Subo de nivel solo"); Assert.Equal("https://olympusxyz.com/series/comic-rotated-slug", results[0].Url);
    }
    [Fact] public async Task GetJson_unwraps_a_FlareSolverr_pre_tag() {
        var wrapped = $"<html><head></head><body><pre>{FakeHttpClientFactory.Fixture("olympus-series.json")}</pre></body></html>";
        var fetcher = new FakeHtmlFetcher(new() { ["api/series/list"] = FakeHttpClientFactory.Fixture("olympus-list.json"), [SeriesUrl] = wrapped, });
        var source = new OlympusSource(fetcher); var detail = await source.GetSeriesAsync("10"); Assert.Equal("Subo de nivel solo", detail.Title);
    }
}
