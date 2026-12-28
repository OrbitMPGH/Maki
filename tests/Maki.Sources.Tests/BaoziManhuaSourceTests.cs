using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Sources;
using Maki.Sources.BaoziManhua;

namespace Maki.Sources.Tests;

public class BaoziManhuaSourceTests
{
    private static BaoziManhuaSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses), new FakeHtmlFetcher(responses));

    [Fact]
    public async Task ListChapters_parses_the_number_from_the_label_not_chapter_slot()
    {
        var source = SourceFor(new()
        {
            ["comic/"] = FakeHttpClientFactory.Fixture("baozimanhua-chapters.html")
        });

        var chapters = await source.ListChaptersAsync("test-comic_a1b2c");

        // chapter_slot for 第1话 is 0 (zero-based); the site's own displayed number is 1.
        var first = chapters.Single(c => c.Number == 1m);
        Assert.Equal("第1话", first.NumberRaw);
        Assert.Equal("0_0", first.SourceChapterId);
        Assert.Null(first.Title);
    }

    [Fact]
    public async Task ListChapters_keeps_the_label_as_title_when_it_has_no_number()
    {
        var source = SourceFor(new()
        {
            ["comic/"] = FakeHttpClientFactory.Fixture("baozimanhua-chapters.html")
        });

        var chapters = await source.ListChaptersAsync("test-comic_a1b2c");

        var special = chapters.Single(c => c.Number is null);
        Assert.Equal("番外篇", special.Title);
        Assert.Equal("番外篇", special.NumberRaw);
        Assert.Equal("0_1", special.SourceChapterId);
    }

    [Fact]
    public async Task Search_reads_the_result_cards()
    {
        var factory = new FakeHttpClientFactory(new() { ["search?q="] = FakeHttpClientFactory.Fixture("baozimanhua-search.html") });

        var results = await new BaoziManhuaSource(factory, new FakeHtmlFetcher([])).SearchAsync("海贼王");

        Assert.Equal(["haizeiwang-weitianrongyilang", "haizeiwangaisi-boichi"], results.Select(r => r.SourceSeriesId));
        Assert.Equal("海贼王", results[0].Title);
        Assert.Equal("https://cn.baozimh.com/comic/haizeiwang-weitianrongyilang", results[0].Url);
        Assert.StartsWith("https://static-tw.baozimh.com/cover/haizeiwang", results[0].CoverUrl);
    }

    [Fact]
    public async Task Search_throws_when_the_page_has_no_result_list()
    {
        var source = SourceFor(new() { ["search"] = "<html><body>Just a moment...</body></html>" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("test"));
    }

    private static SourceChapter Chapter(string seriesId) =>
        new("baozimanhua", seriesId, "0_1203", "番外", null, null, "番外", "zh-Hans", null);

    [Fact]
    public async Task GetPages_reads_the_app_reader_and_leaves_its_adverts_out()
    {
        var factory = new FakeHttpClientFactory(new()
        {
            ["appcn.baozimh.com/baozimhapp/comic/chapter/hanghaiwang_i6wg8y/0_1203.html"] =
                FakeHttpClientFactory.Fixture("baozimanhua-reader.html")
        });

        var pages = await new BaoziManhuaSource(factory, new FakeHtmlFetcher([])).GetPagesAsync(Chapter("hanghaiwang_i6wg8y"));

        Assert.Equal(
            [
                "https://static-tw.baozimh.com/scomic/hanghaiwang-weitianrongyilang/0/1203-09an/1.jpg",
                "https://static-tw.baozimh.com/scomic/hanghaiwang-weitianrongyilang/0/1203-09an/2.jpg"
            ],
            pages.Pages.Select(p => p.Url));
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task GetPages_goes_through_the_fetcher_when_the_reader_refuses_the_client()
    {
        var refused = new ScriptedHttpClientFactory(
            (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<title>Just a moment...</title>") });
        var fetcher = new FakeHtmlFetcher(new() { ["/baozimhapp/"] = FakeHttpClientFactory.Fixture("baozimanhua-reader.html") });

        var pages = await new BaoziManhuaSource(refused, fetcher).GetPagesAsync(Chapter("hanghaiwang_i6wg8y"));

        Assert.Equal(2, pages.Pages.Count);
        Assert.Equal("https://cn.baozimh.com/", Assert.Single(fetcher.Requests).Headers!["Referer"]);
    }

    [Fact]
    public async Task GetPages_asks_the_reader_for_the_id_an_alias_redirects_to()
    {
        var site = new Gatekeeper(challenged: false);
        var source = new BaoziManhuaSource(site, new FakeHtmlFetcher([]));

        await source.GetPagesAsync(Chapter("haizeiwang-weitianrongyilang"));
        await source.GetPagesAsync(Chapter("haizeiwang-weitianrongyilang"));

        Assert.Equal(
            [
                "/comic/haizeiwang-weitianrongyilang",
                "/baozimhapp/comic/chapter/hanghaiwang_i6wg8y/0_1203.html",
                "/baozimhapp/comic/chapter/hanghaiwang_i6wg8y/0_1203.html"
            ],
            site.Paths);
    }

    [Fact]
    public async Task GetPages_throws_when_the_reader_shows_no_pages()
    {
        var source = SourceFor(new() { ["appcn"] = "<html><body><ul class='comic-contain'></ul></body></html>" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(Chapter("hanghaiwang_i6wg8y")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_browser_check_is_solved_once_and_its_cookies_are_reused(bool asPage)
    {
        var site = new Gatekeeper(challenged: true, asPage);
        var source = new BaoziManhuaSource(site, new FakeHtmlFetcher([]));

        await source.SearchAsync("海贼王");
        await source.SearchAsync("海贼王");

        Assert.Equal(["/search", "/__gatekeeper_challenge/start", "/__gatekeeper_challenge/verify", "/search", "/search"], site.Paths);
    }

    [Fact]
    public async Task A_clearance_the_site_dropped_is_earned_again()
    {
        var site = new Gatekeeper(challenged: true);
        var source = new BaoziManhuaSource(site, new FakeHtmlFetcher([]));

        await source.SearchAsync("海贼王");
        site.Expire();
        await source.SearchAsync("海贼王");

        Assert.Equal(2, site.Paths.Count(p => p.EndsWith("/verify", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_403_that_is_no_browser_check_stays_a_403()
    {
        var source = new BaoziManhuaSource(new ScriptedHttpClientFactory(
            (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("blocked") }), new FakeHtmlFetcher([]));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchAsync("海贼王"));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    /// <summary>The site: its proof-of-work page in front, an alias that redirects, search and the app's reader.</summary>
    private sealed class Gatekeeper(bool challenged, bool asPage = true) : HttpMessageHandler, IHttpClientFactory
    {
        private int _cleared;

        public List<string> Paths { get; } = [];

        public void Expire() => _cleared++;

        public HttpClient CreateClient(string name) =>
            new(this, disposeHandler: false) { BaseAddress = new Uri("https://cn.baozimh.com/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Paths.Add(url.AbsolutePath);
            var cookies = request.Headers.TryGetValues("Cookie", out var sent) ? string.Join("; ", sent) : "";
            switch (url.AbsolutePath)
            {
                case "/__gatekeeper_challenge/start":
                    var page = Html("baozimanhua-challenge.html");
                    page.Headers.Add("Set-Cookie", "__Host-gk_browser_d0=browser; Path=/; HttpOnly; Secure");
                    return page;
                case "/__gatekeeper_challenge/verify":
                    Assert.Equal("__Host-gk_browser_d0=browser", cookies);
                    Assert.Equal("https://cn.baozimh.com", request.Headers.GetValues("Origin").Single());
                    var answer = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                    var id = answer.GetProperty("challenge_id").GetString();
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"gatekeeper-pow-v1:{id}:{answer.GetProperty("nonce").GetString()}"));
                    Assert.Equal([0, 0], hash[..2]);
                    Assert.Equal("AhD0gKOgF6D-CoDd2wFr.6o3PdSOlDpPH3JEf", answer.GetProperty("ticket").GetString());
                    var passed = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"passed"}""") };
                    passed.Headers.Add("Set-Cookie", $"__Host-gk_clearance_d0=clear{++_cleared}; Path=/; HttpOnly; Secure");
                    return passed;
            }

            if (challenged && cookies != $"__Host-gk_browser_d0=browser; __Host-gk_clearance_d0=clear{_cleared}")
            {
                var refused = asPage
                    ? Html("baozimanhua-challenge.html")
                    : new HttpResponseMessage
                    {
                        Content = new StringContent("""{"challenge_url":"/__gatekeeper_challenge/start?return=%2F","error":"challenge_required"}""")
                    };
                refused.StatusCode = HttpStatusCode.Forbidden;
                if (asPage)
                {
                    refused.Headers.Add("x-gatekeeper-challenge", "required");
                }

                return refused;
            }

            if (url.AbsolutePath == "/comic/haizeiwang-weitianrongyilang")
            {
                var redirected = Html("baozimanhua-chapters.html");
                redirected.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://cn.baozimh.com/comic/hanghaiwang_i6wg8y");
                return redirected;
            }

            return Html(url.AbsolutePath == "/search" ? "baozimanhua-search.html" : "baozimanhua-reader.html");
        }

        private static HttpResponseMessage Html(string fixture) =>
            new(HttpStatusCode.OK) { Content = new StringContent(FakeHttpClientFactory.Fixture(fixture)) };
    }
}
