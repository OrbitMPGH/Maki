using Maki.Sources.TeamX;
namespace Maki.Sources.Tests;
public class TeamXSourceTests {
    private const string NotASeriesPage = "<!DOCTYPE html><html><body><p>Just a moment...</p></body></html>";
    private const string PageWithLockedChapter = """
        <!DOCTYPE html><html><body>
        <div class="author-info-title"><h1>Test Series</h1></div>
        <div class="chapter-card" data-date="1700000000" data-number="5">
            <a href="https://olympustaff.com/series/TS/5" class="chapter-link"></a>
            <span class="status-badge locked"></span>
            <div class="chapter-title">الفصل 5</div>
        </div>
        <div class="chapter-card" data-date="1700000100" data-number="6">
            <a href="https://olympustaff.com/series/TS/6" class="chapter-link"></a>
            <div class="chapter-title">فصل مميز</div>
        </div>
        </body></html>
        """;
    private const string PageOneOfThree = """
        <!DOCTYPE html><html><body>
        <div class="author-info-title"><h1>Test Series</h1></div>
        <div class="chapter-card" data-date="1700000300" data-number="10">
            <a href="https://olympustaff.com/series/TS/10" class="chapter-link"></a>
            <div class="chapter-title">فصل عاشر</div>
        </div>
        <ul class="pagination">
            <li class="page-item active"><span class="page-link">1</span></li>
            <li class="page-item"><a class="page-link" href="https://olympustaff.com/series/TS?page=2">2</a></li>
            <li class="page-item"><a class="page-link" href="https://olympustaff.com/series/TS?page=3">3</a></li>
        </ul>
        </body></html>
        """;
    private const string PageTwoAllLocked = """
        <!DOCTYPE html><html><body>
        <div class="author-info-title"><h1>Test Series</h1></div>
        <div class="chapter-card" data-date="1700000200" data-number="9">
            <a href="https://olympustaff.com/series/TS/9" class="chapter-link"></a>
            <span class="status-badge locked"></span>
            <div class="chapter-title">الفصل 9</div>
        </div>
        <div class="chapter-card" data-date="1700000150" data-number="8">
            <a href="https://olympustaff.com/series/TS/8" class="chapter-link"></a>
            <span class="status-badge locked"></span>
            <div class="chapter-title">الفصل 8</div>
        </div>
        </body></html>
        """;
    private const string PageThreeUnlocked = """
        <!DOCTYPE html><html><body>
        <div class="author-info-title"><h1>Test Series</h1></div>
        <div class="chapter-card" data-date="1700000000" data-number="1">
            <a href="https://olympustaff.com/series/TS/1" class="chapter-link"></a>
            <div class="chapter-title">فصل اول</div>
        </div>
        </body></html>
        """;
    private const string ChapterWithNoImages = """
        <!DOCTYPE html><html><body>
        <div class="image_list">
            <div class="mb-3 mt-2">
                <a href="https://truthnovel.top/">
                    <img src="https://i.ibb.co/XxgjtmZX/promo.png" alt="promo">
                </a>
            </div>
        </div>
        </body></html>
        """;
    [Fact] public async Task Search_parses_cards_and_strips_the_thumbnail_prefix() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/search?keyword="] = FakeHttpClientFactory.Fixture("teamx-search.html") }));
        var results = await source.SearchAsync("solo"); Assert.Equal(8, results.Count); var soloLeveling = results.Single(r => r.SourceSeriesId == "SL"); Assert.Equal("Solo Leveling", soloLeveling.Title);
        Assert.Equal("https://olympustaff.com/series/SL", soloLeveling.Url); Assert.Equal("https://olympustaff.com/images/manga/b05147568d52f22c663c084172fc0dac.png", soloLeveling.CoverUrl);
        Assert.Contains(results, r => r.SourceSeriesId == "SMN");
    }
    [Fact] public async Task GetSeries_parses_title_cover_status_and_description() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL"] = FakeHttpClientFactory.Fixture("teamx-series.html") }));
        var detail = await source.GetSeriesAsync("SL"); Assert.Equal("SL", detail.SourceSeriesId); Assert.Equal("Solo Leveling", detail.Title); Assert.Equal("https://olympustaff.com/series/SL", detail.Url);
        Assert.Equal("https://olympustaff.com/images/manga/b05147568d52f22c663c084172fc0dac.png", detail.CoverUrl); Assert.Equal("Completed", detail.Status); Assert.Contains("الباب", detail.Description);
    }
    [Fact] public async Task GetSeries_throws_on_a_page_that_does_not_look_like_a_series_page() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL"] = NotASeriesPage }));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("SL")); Assert.Contains("https://olympustaff.com/series/SL", ex.Message);
    }
    [Fact] public async Task ListChapters_walks_every_pagination_page_and_normalizes_ascending() {
        var lastPage = FakeHttpClientFactory.Fixture("teamx-series-page6.html");
        var fetcher = new FakeHtmlFetcher(new() { ["?page=2"] = lastPage, ["?page=3"] = lastPage, ["?page=4"] = lastPage, ["?page=5"] = lastPage, ["?page=6"] = lastPage, ["/series/SL"] = FakeHttpClientFactory.Fixture("teamx-series.html"), });
        var chapters = await new TeamXSource(fetcher).ListChaptersAsync("SL"); Assert.Equal(41, chapters.Count); Assert.All(chapters, c => Assert.Equal("ar", c.Language)); Assert.Equal(1m, chapters[0].Number);
        Assert.Equal(200.5m, chapters[^1].Number); Assert.Contains("https://olympustaff.com/series/SL?page=6", fetcher.Requested); Assert.Contains("https://olympustaff.com/series/SL?page=2", fetcher.Requested);
    }
    [Fact] public async Task ListChapters_reads_number_date_and_drops_a_bare_number_title() {
        var lastPage = FakeHttpClientFactory.Fixture("teamx-series-page6.html");
        var fetcher = new FakeHtmlFetcher(new() { ["?page=2"] = lastPage, ["?page=3"] = lastPage, ["?page=4"] = lastPage, ["?page=5"] = lastPage, ["?page=6"] = lastPage, ["/series/SL"] = FakeHttpClientFactory.Fixture("teamx-series.html"), });
        var chapters = await new TeamXSource(fetcher).ListChaptersAsync("SL"); var one = chapters.Single(c => c.Number == 1m); Assert.Null(one.Title); Assert.Equal("1", one.NumberRaw);
        Assert.Equal(new DateTime(2023, 1, 10, 20, 0, 0, DateTimeKind.Utc), one.ReleaseDate); Assert.Equal("https://olympustaff.com/series/SL/1", one.Url); var afterword = chapters.Single(c => c.Number == 200.5m);
        Assert.Equal("رسالة الخاتمة من الاستوديو", afterword.Title); var special = chapters.Single(c => c.Number == 200m); Assert.Equal("سولو 200: النهاية", special.Title);
    }
    [Fact] public async Task ListChapters_skips_cards_marked_locked() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/TS"] = PageWithLockedChapter }));
        var chapters = await source.ListChaptersAsync("TS"); var chapter = Assert.Single(chapters); Assert.Equal(6m, chapter.Number); Assert.Equal("فصل مميز", chapter.Title);
    }
    [Fact] public async Task ListChapters_does_not_stop_at_a_page_of_only_locked_chapters() {
        var fetcher = new FakeHtmlFetcher(new() { ["?page=2"] = PageTwoAllLocked, ["?page=3"] = PageThreeUnlocked, ["/series/TS"] = PageOneOfThree, });
        var chapters = await new TeamXSource(fetcher).ListChaptersAsync("TS"); Assert.Equal(2, chapters.Count); Assert.Contains(chapters, c => c.Number == 1m); Assert.Contains(chapters, c => c.Number == 10m);
        Assert.DoesNotContain(chapters, c => c.Number is 9m or 8m); Assert.Contains("https://olympustaff.com/series/TS?page=3", fetcher.Requested);
    }
    [Fact] public async Task ListChapters_throws_on_a_page_that_does_not_look_like_a_series_page() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL"] = NotASeriesPage }));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("SL")); Assert.Contains("https://olympustaff.com/series/SL", ex.Message);
    }
    [Fact] public async Task GetPages_returns_images_scoped_to_image_list_only() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL/200"] = FakeHttpClientFactory.Fixture("teamx-chapter.html") }));
        var pages = await source.GetPagesAsync(new SourceChapter("teamx", "SL", "200", "200", 200m, null, null, "ar", null)); Assert.Equal(13, pages.Pages.Count);
        Assert.All(pages.Pages, p => { Assert.StartsWith("https://olympustaff.com/uploads/", p.Url); Assert.Equal("https://olympustaff.com/", p.Headers!["Referer"]); });
        Assert.DoesNotContain(pages.Pages, p => p.Url.Contains("i.ibb.co"));
    }
    [Fact] public async Task GetPages_throws_when_the_chapter_page_has_no_image_list() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL/200"] = NotASeriesPage }));
        var chapter = new SourceChapter("teamx", "SL", "200", "200", 200m, null, null, "ar", null); var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(chapter));
        Assert.Contains("https://olympustaff.com/series/SL/200", ex.Message);
    }
    [Fact] public async Task GetPages_throws_locked_when_image_list_has_no_images() {
        var source = new TeamXSource(new FakeHtmlFetcher(new() { ["/series/SL/200"] = ChapterWithNoImages }));
        var chapter = new SourceChapter("teamx", "SL", "200", "200", 200m, null, null, "ar", null); await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
    [Fact] public void ResolveSeriesIdFromUrl_accepts_series_and_rejects_chapter_and_query_urls() {
        var source = new TeamXSource(new FakeHtmlFetcher([])); Assert.Equal("SL", source.ResolveSeriesIdFromUrl(new Uri("https://olympustaff.com/series/SL")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri("https://olympustaff.com/series/SL/200"))); Assert.Null(source.ResolveSeriesIdFromUrl(new Uri("https://olympustaff.com/search?keyword=solo")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri("https://example.com/series/SL")));
    }
}
