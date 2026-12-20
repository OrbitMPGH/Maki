using Maki.Sources.MangaPill;
namespace Maki.Sources.Tests;
public class MangaPillSourceTests {
    private static MangaPillSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    [Fact] public async Task Search_parses_results() {
        var source = SourceFor(new() { ["search"] = Fix("mangapill-search.html") });
        var results = await source.SearchAsync("berserk");
        NotEmpty(results);
        var berserk = results[0];
        Equal("1/berserk", berserk.SourceSeriesId);
        Equal("Berserk", berserk.Title);
        Contains("/manga/1/berserk", berserk.Url);
        StartsWith("https://", berserk.CoverUrl);
    }
    [Fact] public async Task ListChapters_parses_and_orders_ascending() {
        var source = SourceFor(new() { ["manga/"] = Fix("mangapill-series.html") });
        var chapters = await source.ListChaptersAsync("1/berserk");
        NotEmpty(chapters);
        All(chapters, c => Equal("en", c.Language));
        True(chapters.First().Number < chapters.Last().Number);
        Contains(chapters, c => c.Number == 385m);
    }
    [Fact] public async Task GetPages_returns_urls_with_referer() {
        var source = SourceFor(new() { ["chapters/"] = Fix("mangapill-chapter.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("mangapill", "1/berserk", "1-20385000/berserk-chapter-385", "385", 385, null, null, "en", null));
        NotEmpty(pages.Pages);
        All(pages.Pages, p => { StartsWith("https://", p.Url); Equal("https://mangapill.com/", p.Headers!["Referer"]); });
    }
    [Fact] public async Task GetPages_throws_when_the_chapter_page_has_no_images() {
        var source = SourceFor(new() { ["chapters/1-20385000/berserk-chapter-385"] = "<html><body></body></html>" });
        await ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(new SourceChapter("mangapill", "1/berserk", "1-20385000/berserk-chapter-385", "385", 385, null, null, "en", null)));
    }
}
