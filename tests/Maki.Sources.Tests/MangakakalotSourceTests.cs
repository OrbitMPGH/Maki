using Maki.Sources.Mangakakalot;
namespace Maki.Sources.Tests;
public class MangakakalotSourceTests {
    private const string EmptyLastPage =
        """{"success":true,"data":{"chapters":[],"pagination":{"total":658,"limit":100,"offset":100,"has_more":false}}}""";
    [Theory] [InlineData("Tower of God", "tower_of_god")]
    [InlineData("  One   Piece  ", "one_piece")]
    [InlineData("Kaguya-sama: Love Is War", "kaguya_sama_love_is_war")]
    public void SearchKeyword_collapses_punctuation_to_underscores(string title, string expected) => Equal(expected, MangakakalotSource.SearchKeyword(title));
    [Fact] public async Task Search_parses_results() {
        var source = new MangakakalotSource(Html(new() { ["/search/story/"] = Fix("mangakakalot-search.html") }));
        var results = await source.SearchAsync("tower of god");
        NotEmpty(results);
        var first = results[0];
        Equal("tower-of-god", first.SourceSeriesId);
        Equal("Tower Of God", first.Title);
        Equal("https://www.mangakakalot.gg/manga/tower-of-god", first.Url);
        StartsWith("https://", first.CoverUrl);
        All(results, r => DoesNotContain('/', r.SourceSeriesId));
    }
    [Fact] public async Task Search_hits_the_keyword_path() {
        var fetcher = Html(new() { ["/search/story/"] = Fix("mangakakalot-search.html") });
        await new MangakakalotSource(fetcher).SearchAsync("Tower of God");
        Equal("https://www.mangakakalot.gg/search/story/tower_of_god", Single(fetcher.Requested));
    }
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new MangakakalotSource(Html(new() { ["/manga/"] = Fix("mangakakalot-series.html") }));
        var detail = await source.GetSeriesAsync("tower-of-god");
        Equal("tower-of-god", detail.SourceSeriesId);
        Equal("Tower Of God", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://imgs-2.2xstorage.com/thumb/tower-of-god.webp", detail.CoverUrl);
        Contains("Twenty-Fifth Baam", detail.Description);
        DoesNotContain("summary:", detail.Description);
        DoesNotContain("+ Berserk", detail.Description);
    }
    [Fact] public async Task ListChapters_parses_the_json_api_and_orders_ascending() {
        var source = new MangakakalotSource(Html(new() { ["offset=0&"] = Fix("mangakakalot-chapters.json"), ["offset=100&"] = EmptyLastPage }));
        var chapters = await source.ListChaptersAsync("tower-of-god");
        Equal(100, chapters.Count);
        All(chapters, c => Equal("en", c.Language));
        Equal(553m, chapters[0].Number);
        Equal(652m, chapters[^1].Number);
        var last = chapters[^1];
        Equal("chapter-652", last.SourceChapterId);
        Equal("Chapter 652", last.NumberRaw);
        Equal("https://www.mangakakalot.gg/manga/tower-of-god/chapter-652", last.Url);
        Equal(Utc(2025, 6, 19, 5, 51, 45), last.ReleaseDate);
    }
    [Fact] public async Task ListChapters_unwraps_a_flaresolverr_pre_wrapped_response() {
        var wrapped = "<html><head></head><body><pre style=\"word-wrap: break-word; white-space: pre-wrap;\">" + System.Net.WebUtility.HtmlEncode(Fix("mangakakalot-chapters.json")) + "</pre></body></html>";
        var source = new MangakakalotSource(Html(new() { ["offset=0&"] = wrapped, ["offset=100&"] = EmptyLastPage }));
        var chapters = await source.ListChaptersAsync("tower-of-god");
        Equal(100, chapters.Count);
        Equal(553m, chapters[0].Number);
    }
    [Fact] public async Task ListChapters_walks_offsets_until_has_more_is_false() {
        var fetcher = Html(new() { ["offset=0&"] = Fix("mangakakalot-chapters.json"), ["offset=100&"] = EmptyLastPage });
        await new MangakakalotSource(fetcher).ListChaptersAsync("tower-of-god");
        Equal(["https://www.mangakakalot.gg/api/manga/tower-of-god/chapters?offset=0&limit=100", "https://www.mangakakalot.gg/api/manga/tower-of-god/chapters?offset=100&limit=100"], fetcher.Requested);
    }
    [Fact] public async Task ListChapters_keeps_distinct_unnumbered_specials() {
        const string page =
            """{"success":true,"data":{"chapters":[{"chapter_name":"Oneshot","chapter_slug":"oneshot"},{"chapter_name":"Extra","chapter_slug":"extra"}],"pagination":{"total":2,"limit":100,"offset":0,"has_more":false}}}""";
        var source = new MangakakalotSource(Html(new() { ["offset=0&"] = page }));
        var chapters = await source.ListChaptersAsync("tower-of-god");
        Equal(2, chapters.Count);
        Contains(chapters, c => c.Title == "Oneshot");
        Contains(chapters, c => c.Title == "Extra");
        All(chapters, c => Null(c.Number));
    }
    [Fact] public async Task GetPages_returns_urls_with_referer() {
        var source = new MangakakalotSource(Html(new() { ["/chapter-0"] = Fix("mangakakalot-chapter.html") }));
        var pages = await source.GetPagesAsync(new SourceChapter("mangakakalot", "tower-of-god", "chapter-0", "Chapter 0", 0, null, null, "en", null));
        NotEmpty(pages.Pages);
        All(pages.Pages, p => { StartsWith("https://", p.Url); Equal("https://www.mangakakalot.gg/", p.Headers!["Referer"]); });
    }
}
