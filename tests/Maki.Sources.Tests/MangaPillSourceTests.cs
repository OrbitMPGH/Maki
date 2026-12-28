using Maki.Sources.MangaPill;

namespace Maki.Sources.Tests;

public class MangaPillSourceTests
{
    private static MangaPillSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    [Fact]
    public async Task Search_parses_results()
    {
        var source = SourceFor(new() { ["search"] = FakeHttpClientFactory.Fixture("mangapill-search.html") });

        var results = await source.SearchAsync("berserk");

        Assert.NotEmpty(results);
        var berserk = results[0];
        Assert.Equal("1/berserk", berserk.SourceSeriesId);
        Assert.Equal("Berserk", berserk.Title);
        Assert.Contains("/manga/1/berserk", berserk.Url);
        Assert.StartsWith("https://", berserk.CoverUrl);
    }

    [Fact]
    public async Task ListChapters_parses_and_orders_ascending()
    {
        var source = SourceFor(new() { ["manga/"] = FakeHttpClientFactory.Fixture("mangapill-series.html") });

        var chapters = await source.ListChaptersAsync("1/berserk");

        Assert.NotEmpty(chapters);
        Assert.All(chapters, c => Assert.Equal("en", c.Language));
        Assert.True(chapters.First().Number < chapters.Last().Number);
        Assert.Contains(chapters, c => c.Number == 385m);
    }

    [Fact]
    public async Task GetPages_returns_urls_with_referer()
    {
        var source = SourceFor(new() { ["chapters/"] = FakeHttpClientFactory.Fixture("mangapill-chapter.html") });

        var pages = await source.GetPagesAsync(new Maki.Core.Sources.SourceChapter(
            "mangapill", "1/berserk", "1-20385000/berserk-chapter-385", "385", 385, null, null, "en", null));

        Assert.NotEmpty(pages.Pages);
        Assert.All(pages.Pages, p =>
        {
            Assert.StartsWith("https://", p.Url);
            Assert.Equal("https://mangapill.com/", p.Headers!["Referer"]);
        });
    }

    [Fact]
    public async Task GetPages_throws_when_the_chapter_page_has_no_images()
    {
        var source = SourceFor(new() { ["chapters/1-20385000/berserk-chapter-385"] = "<html><body></body></html>" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(
            new Maki.Core.Sources.SourceChapter(
                "mangapill", "1/berserk", "1-20385000/berserk-chapter-385", "385", 385, null, null, "en", null)));
    }

    [Fact]
    public async Task Search_leaves_the_alternative_title_out_of_the_title()
    {
        var source = SourceFor(new()
        {
            ["search"] = """
                <div><a href="/manga/5674/one-piece-episode-a" class="mb-2">
                  <div class="mt-3 font-black leading-tight line-clamp-2">One Piece: Episode A</div>
                  <div class="line-clamp-2 text-xs text-secondary mt-1">One Piece: Ace&#39;Story Manga</div>
                </a></div>
                """
        });

        Assert.Equal("One Piece: Episode A", Assert.Single(await source.SearchAsync("one piece")).Title);
    }

    [Fact]
    public async Task GetSeries_reads_the_cover()
    {
        var source = SourceFor(new() { ["manga/"] = FakeHttpClientFactory.Fixture("mangapill-series.html") });

        var detail = await source.GetSeriesAsync("1/berserk");

        Assert.Equal("https://cdn.readdetectiveconan.com/file/mangapill/i/1.jpeg", detail.CoverUrl);
    }
}
