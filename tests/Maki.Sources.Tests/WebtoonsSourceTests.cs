using Maki.Sources.Webtoons;
namespace Maki.Sources.Tests;
public class WebtoonsSourceTests {
    private static WebtoonsSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static (WebtoonsSource Source, FakeHttpClientFactory Factory) SourceWithFactory(Dictionary<string, string> responses) { var factory = new FakeHttpClientFactory(responses); return (new WebtoonsSource(factory), factory); }
    private sealed class RateLimitedLocaleFactory(string rateLimitedUrlSubstring, Dictionary<string, string> responses) : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(new RateLimitDetectingHandler { InnerHandler = new RoutingHandler(rateLimitedUrlSubstring, responses) }) { BaseAddress = new Uri("https://fixture.test/") };
        private sealed class RoutingHandler(string rateLimitedUrlSubstring, Dictionary<string, string> responses) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
                var url = request.RequestUri!.ToString();
                if (url.Contains(rateLimitedUrlSubstring, OrdinalIgnoreCase)) { return FromResult(new HttpResponseMessage((HttpStatusCode)429)); }
                foreach (var (substring, body) in responses) {
                    if (url.Contains(substring, OrdinalIgnoreCase)) {
                        return FromResult(new HttpResponseMessage(OK) { Content = new StringContent(body) });
                    }
                }
                return FromResult(new HttpResponseMessage(NotFound));
            }
        }
    }
    [Fact] public async Task Search_parses_originals_and_canvas() {
        var source = SourceFor(new() { ["en/search"] = Fix("webtoons-search.html") });
        var results = await source.SearchAsync("tower of god");
        var original = Single(results, r => r.Title == "Tower of God");
        Equal("fantasy/tower-of-god/95", original.SourceSeriesId);
        Contains("title_no=95", original.Url);
        Contains(results, r => r.SourceSeriesId == "canvas/tower-of-god-no-mans-tower/726081");
    }
    [Fact] public async Task Search_flags_canvas_as_user_made_and_reads_the_author() {
        var source = SourceFor(new() { ["en/search"] = Fix("webtoons-search.html") });
        var results = await source.SearchAsync("tower of god");
        var original = Single(results, r => r.Title == "Tower of God");
        False(original.UserGenerated);
        Equal("SIU", original.Author);
        var canvas = Single(results, r => r.SourceSeriesId == "canvas/tower-of-god-no-mans-tower/726081");
        True(canvas.UserGenerated);
        Equal("Bovelle", canvas.Author);
    }
    [Fact] public async Task Search_strips_the_image_transform_from_covers() {
        var source = SourceFor(new() { ["en/search"] = Fix("webtoons-search.html") });
        var results = await source.SearchAsync("tower of god");
        All(results, r => { StartsWith("https://", r.CoverUrl); DoesNotContain("?type=", r.CoverUrl); });
    }
    [Fact] public async Task Search_merges_locales_english_first_and_survives_a_failing_locale() {
        var source = SourceFor(new() { ["en/search"] = Fix("webtoons-search.html"), ["es/search"] = Fix("webtoons-search-es.html") });
        var results = await source.SearchAsync("tower of god");
        var list = results.ToList();
        var englishIndex = list.FindIndex(r => r.SourceSeriesId == "fantasy/tower-of-god/95");
        var spanishIndex = list.FindIndex(r => r.SourceSeriesId == "es/fantasy/tower-of-god/1718");
        True(englishIndex >= 0);
        True(spanishIndex >= 0);
        True(englishIndex < spanishIndex);
    }
    [Fact] public async Task Search_tolerates_a_locale_that_is_rate_limited() {
        var factory = new RateLimitedLocaleFactory("id/search", new() { ["en/search"] = Fix("webtoons-search.html") });
        var source = new WebtoonsSource(factory);
        var results = await source.SearchAsync("tower of god");
        Contains(results, r => r.SourceSeriesId == "fantasy/tower-of-god/95");
    }
    [Fact] public async Task Search_throws_when_every_locale_fails() { var source = SourceFor(new()); await ThrowsAsync<HttpRequestException>(() => source.SearchAsync("tower of god")); }
    [Fact] public async Task GetSeries_reads_the_open_graph_block_and_schedule() {
        var source = SourceFor(new() { ["title_no=95"] = Fix("webtoons-list-page1.html") });
        var detail = await source.GetSeriesAsync("fantasy/tower-of-god/95");
        Equal("Tower of God", detail.Title);
        Equal("Ongoing", detail.Status);
        Contains("What do you desire?", detail.Description);
        DoesNotContain("?type=", detail.CoverUrl);
    }
    [Fact] public async Task GetSeries_reads_status_from_the_icon_class_on_the_es_fixture() {
        var source = SourceFor(new() { ["title_no=1718"] = Fix("webtoons-list-es.html") });
        var detail = await source.GetSeriesAsync("es/fantasy/tower-of-god/1718");
        Equal("Tower of God", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://www.webtoons.com/es/fantasy/tower-of-god/list?title_no=1718", detail.Url);
    }
    [Fact] public async Task ListChapters_walks_pages_until_one_adds_nothing() {
        var source = SourceFor(new() { ["page=1"] = Fix("webtoons-list-page1.html"), ["page="] = Fix("webtoons-list-last.html") });
        var chapters = await source.ListChaptersAsync("fantasy/tower-of-god/95");
        Equal(13, chapters.Count);
        All(chapters, c => Equal("en", c.Language));
        True(chapters.First().Number < chapters.Last().Number);
        Equal(1m, chapters.First().Number);
        Equal(653m, chapters.Last().Number);
    }
    [Fact] public async Task ListChapters_keeps_the_episode_slug_and_metadata() {
        var source = SourceFor(new() { ["page=1"] = Fix("webtoons-list-page1.html"), ["page="] = Fix("webtoons-list-last.html") });
        var chapters = await source.ListChaptersAsync("fantasy/tower-of-god/95");
        var latest = chapters.Last();
        Equal("653|season-3-ep-235-season-3-finale", latest.SourceChapterId);
        Equal("[Season 3] Ep. 235 (Season 3 Finale)", latest.Title);
        Equal(new DateTime(2025, 2, 23), latest.ReleaseDate!.Value.Date);
    }
    [Fact] public async Task ListChapters_reads_canvas_rows() {
        var source = SourceFor(new() { ["page=1"] = Fix("webtoons-canvas-list.html"), ["page="] = Fix("webtoons-canvas-list.html") });
        var chapters = await source.ListChaptersAsync("canvas/tower-of-god-no-mans-tower/726081");
        Equal(10, chapters.Count);
        Equal(165m, chapters.Last().Number);
        Equal("The Ending Of No Man's Tower Completed", chapters.Last().Title);
    }
    [Fact] public async Task ListChapters_uses_the_mobile_api_for_a_locale() {
        var source = SourceFor(new() { ["webtoon/1718/episodes"] = Fix("webtoons-episodes-es.json") });
        var chapters = await source.ListChaptersAsync("es/fantasy/tower-of-god/1718");
        Equal(30, chapters.Count);
        All(chapters, c => Equal("es", c.Language));
        Equal(1m, chapters.First().Number);
        True(chapters.First().Number < chapters.Last().Number);
    }
    [Fact] public async Task ListChapters_tags_zh_hant_language_from_the_series_id_locale() {
        var source = SourceFor(new() { ["webtoon/1718/episodes"] = Fix("webtoons-episodes-es.json") });
        var chapters = await source.ListChaptersAsync("zh-hant/fantasy/tower-of-god/1718");
        NotEmpty(chapters);
        All(chapters, c => Equal("zh-Hant", c.Language));
    }
    [Fact] public async Task ListChapters_reads_canvas_locale_via_the_api_with_reading_language_code() {
        var (source, factory) = SourceWithFactory(new() { ["canvas/155834/episodes"] = Fix("webtoons-episodes-canvas-th.json") });
        var chapters = await source.ListChaptersAsync("th/canvas/sky-tower-moon-tower-the-aureum-path/155834");
        Equal(11, chapters.Count);
        All(chapters, c => Equal("th", c.Language));
        Contains(factory.Requests, r => r.Contains("readingLanguageCode=th"));
    }
    [Fact] public async Task ListChapters_falls_back_to_html_when_the_api_reports_failure() {
        var source = SourceFor(new() { ["webtoon/95/episodes"] = Fix("webtoons-episodes-missing.json"), ["page=1"] = Fix("webtoons-list-page1.html"), ["page="] = Fix("webtoons-list-last.html") });
        var chapters = await source.ListChaptersAsync("fantasy/tower-of-god/95");
        Equal(13, chapters.Count);
        All(chapters, c => Equal("en", c.Language));
    }
    [Fact] public async Task ListChapters_falls_back_to_html_when_the_api_answers_html() {
        var source = SourceFor(new() { ["webtoon/95/episodes"] = "<html><body>Access denied</body></html>", ["page=1"] = Fix("webtoons-list-page1.html"), ["page="] = Fix("webtoons-list-last.html") });
        var chapters = await source.ListChaptersAsync("fantasy/tower-of-god/95");
        Equal(13, chapters.Count);
    }
    [Fact] public async Task GetPages_returns_only_the_viewer_strip_with_a_referer() {
        var source = SourceFor(new() { ["viewer"] = Fix("webtoons-viewer.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("webtoons", "fantasy/tower-of-god/95", "1|season-1-ep-0", "1", 1, null, null, "en", null));
        NotEmpty(pages.Pages);
        DoesNotContain(pages.Pages, p => p.Url.Contains("decoy"));
        All(pages.Pages, p => { StartsWith("https://", p.Url); DoesNotContain("?type=", p.Url); Equal("https://www.webtoons.com/", p.Headers!["Referer"]); });
    }
    [Fact] public async Task GetPages_builds_the_locale_viewer_url() {
        var (source, factory) = SourceWithFactory(new() { ["viewer"] = Fix("webtoons-viewer-es.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("webtoons", "es/fantasy/tower-of-god/1718", "1|t-1-ep-000", "1", 1, null, null, "es", null));
        NotEmpty(pages.Pages);
        DoesNotContain(pages.Pages, p => p.Url.Contains("decoy"));
        Contains(factory.Requests, r => r.Contains("es/fantasy/tower-of-god/t-1-ep-000/viewer"));
    }
    [Fact] public async Task GetPages_throws_chapter_locked_when_the_viewer_has_no_images() {
        var source = SourceFor(new() { ["viewer"] = "<html><body><div id=\"_imageList\"></div></body></html>" });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("webtoons", "fantasy/tower-of-god/95", "1|episode", "1", 1, null, null, "en", null)));
    }
}
