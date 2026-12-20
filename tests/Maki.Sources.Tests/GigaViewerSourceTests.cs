using Maki.Sources.GigaViewer;
namespace Maki.Sources.Tests;
public class GigaViewerSourceTests {
    [Fact] public async Task SearchAsync_ParsesClassicMarkup() {
        var factory = Http(new() { ["search?q="] = Fix("gigaviewer-search-classic.html") });
        var results = await new ShonenJumpPlusSource(factory).SearchAsync("SPY");
        var hit = Single(results);
        Equal("10834108156648240735", hit.SourceSeriesId);
        Equal("SPY×FAMILY", hit.Title);
        Equal("https://shonenjumpplus.com/episode/10834108156648240735", hit.Url);
        NotNull(hit.CoverUrl);
    }
    [Fact] public async Task SearchAsync_ReturnsEmptyForABlankQueryWithoutRequesting() { var factory = new FakeHttpClientFactory(new()); var results = await new ShonenJumpPlusSource(factory).SearchAsync("   "); Empty(results); Empty(factory.Requests); }
    [Fact] public async Task SearchAsync_ParsesNextJsMarkup() {
        var factory = Http(new() { ["search?q="] = Fix("gigaviewer-search-next.html") });
        var results = await new MagcomiSource(factory).SearchAsync("ノヴァ");
        var hit = Single(results);
        Equal("2550912964888518822", hit.SourceSeriesId);
        Equal("魔物ノ森ノ少女ノヴァ", hit.Title);
    }
    [Fact] public async Task SearchAsync_StripsQueryAndFragmentAndRejectsNonDigitIds() {
        const string html =
            "<ul class='series-list'>" + "<li data-title='Clean'><a href='/episode/123?ref=search'>1</a></li>" + "<li data-title='Fragment'><a href='/episode/456#top'>1</a></li>" + "<li data-title='Bad'><a href='/episode/not-a-number'>1</a></li>" + "</ul>";
        var factory = Http(new() { ["search?q="] = html });
        var results = await new ShonenJumpPlusSource(factory).SearchAsync("x");
        Equal(2, results.Count);
        Contains(results, r => r.SourceSeriesId == "123");
        Contains(results, r => r.SourceSeriesId == "456");
        DoesNotContain(results, r => r.Title == "Bad");
    }
    [Fact] public async Task GetSeriesAsync_ParsesDetailFromEpisodePage() {
        var factory = Http(new() { ["episode/10834108156648240735"] = Fix("gigaviewer-episode.html") });
        var detail = await new ShonenJumpPlusSource(factory).GetSeriesAsync("10834108156648240735");
        Equal("SPY×FAMILY", detail.Title);
        Equal("https://shonenjumpplus.com/episode/10834108156648240735", detail.Url);
        Contains("cdn-ak-img.shonenjumpplus.com", detail.CoverUrl);
        False(string.IsNullOrWhiteSpace(detail.Description));
    }
    [Fact] public async Task ListChaptersAsync_FiltersFreeAndParsesNumbers() {
        var factory = Http(new() { ["episode/10834108156648240735"] = Fix("gigaviewer-episode.html"), ["offset=0"] = Fix("gigaviewer-episodes-0.json"), ["offset=50"] = Fix("gigaviewer-episodes-150.json") });
        var chapters = await new ShonenJumpPlusSource(factory).ListChaptersAsync("10834108156648240735");
        Equal(14, chapters.Count);
        Contains(chapters, c => c.Number == 1m);
        Contains(chapters, c => c.Number == 2m);
        Contains(chapters, c => c.Number == 140m);
        Contains(chapters, c => c.Number == 139.3m);
        var specials = chapters.Where(c => c.Number is null).ToList();
        Equal(10, specials.Count);
        Equal(10, specials.Select(c => c.Title).Distinct().Count());
        All(chapters, c => Equal("ja", c.Language));
        All(chapters, c => Equal("shonenjumpplus", c.SourceName));
        Null(chapters[0].Number);
        Equal(1m, chapters[10].Number);
    }
    [Fact] public async Task ListChaptersAsync_TreatsPurchaseInfoFreeAsFreeWhenStatusIsNull() {
        var factory = Http(new() { ["episode/12207421984255619382"] = Fix("gigaviewer-episode.html"), ["offset=0"] = Fix("gigaviewer-episodes-statusnull.json"), ["offset=1"] = "[]" });
        var chapters = await new SundayWebrySource(factory).ListChaptersAsync("12207421984255619382");
        var chapter = Single(chapters);
        Equal("12207421984255619382", chapter.SourceChapterId);
        Equal("ja", chapter.Language);
    }
    [Fact] public async Task GetPagesAsync_ThrowsChapterLockedExceptionForALockedEpisode() {
        var factory = Http(new() { ["episode/9253191255607512279"] = Fix("gigaviewer-episode-locked.html") });
        var chapter = new SourceChapter("shonenjumpplus", "10834108156648240735", "9253191255607512279", "141話", 141m, null, null, "ja", null, "https://shonenjumpplus.com/episode/9253191255607512279");
        await ThrowsAsync<ChapterLockedException>(() => new ShonenJumpPlusSource(factory).GetPagesAsync(chapter));
    }
    [Fact] public async Task GetPagesAsync_DescramblesEveryPageThroughTheDataHatch() {
        var factory = Http(new() { ["episode/10834108156648240735"] = Fix("gigaviewer-episode.html") }, new() { ["cdn-ak-img.shonenjumpplus.com/public/page/2/"] = BuildSyntheticPagePng() });
        var chapter = new SourceChapter("shonenjumpplus", "10834108156648240735", "10834108156648240735", "1話", 1m, null, null, "ja", null, "https://shonenjumpplus.com/episode/10834108156648240735");
        var pages = await new ShonenJumpPlusSource(factory).GetPagesAsync(chapter);
        Equal(71, pages.Pages.Count);
        All(pages.Pages, p => Equal(chapter.Url, p.Headers?["Referer"]));
        var fetched = await WhenAll(pages.Pages.Select(p => p.Fetch!(default)));
        All(fetched, NotEmpty);
        Equal(ImageFormat.Jpeg, ImageCodec.Identify(fetched[0]).Format);
    }
    [Fact] public async Task GetPagesAsync_ReturnsPlainPageRequestsWhenChoJuGigaIsNotBaku() {
        const string html =
            "<html><body><script id='episode-json' type='text/json' data-value='" + "{&quot;readableProduct&quot;:{&quot;pageStructure&quot;:{" + "&quot;choJuGiga&quot;:&quot;plain&quot;,&quot;pages&quot;:[" + "{&quot;type&quot;:&quot;main&quot;,&quot;src&quot;:&quot;https://cdn.example.test/page1.jpg&quot;}]}}}" + "'></script></body></html>";
        var factory = Http(new() { ["episode/1"] = html });
        var chapter = new SourceChapter("shonenjumpplus", "1", "1", "1話", 1m, null, null, "ja", null, "https://shonenjumpplus.com/episode/1");
        var pages = await new ShonenJumpPlusSource(factory).GetPagesAsync(chapter);
        var page = Single(pages.Pages);
        Equal("https://cdn.example.test/page1.jpg", page.Url);
        Null(page.Data);
        Null(page.Fetch);
        Equal("https://shonenjumpplus.com/episode/1", page.Headers?["Referer"]);
    }
    [Fact] public async Task GetPagesAsync_ThrowsInvalidOperationExceptionWhenEpisodeJsonIsMissing() {
        var factory = Http(new() { ["episode/1"] = "<html><body>not a gigaviewer page any more</body></html>" });
        var chapter = new SourceChapter("shonenjumpplus", "1", "1", "1話", 1m, null, null, "ja", null, "https://shonenjumpplus.com/episode/1");
        await ThrowsAsync<InvalidOperationException>(() => new ShonenJumpPlusSource(factory).GetPagesAsync(chapter));
    }
    [Fact] public async Task ListChaptersAsync_ReadsAggregateIdFromThePaginationDivWhenJsValveIsAbsent() {
        var factory = Http(new() { ["episode/2550912965114131371"] = Fix("gigaviewer-zenon-episode.html"), ["offset=0"] = "[]" });
        Empty(await new ComicZenonSource(factory).ListChaptersAsync("2550912965114131371"));
        Contains(factory.Requests, url => url.Contains("aggregate_id=2550912965114108244"));
    }
    public static TheoryData<string> OtherSites => ["comicdays", "tonarinoyj", "kuragebunch"];
    private static GigaViewerSource SiteSource(string name, FakeHttpClientFactory factory) => name switch { "comicdays" => new ComicDaysSource(factory), "tonarinoyj" => new TonarinoYjSource(factory), "kuragebunch" => new KurageBunchSource(factory), _ => throw new ArgumentOutOfRangeException(nameof(name)) };
    [Theory] [MemberData(nameof(OtherSites))]
    public async Task EachSite_SearchesAndListsUnderItsOwnNameAndHost(string name) {
        var factory = Http(new() { ["search?q="] = Fix("gigaviewer-search-classic.html"), ["episode/12207421984255619382"] = Fix("gigaviewer-episode.html"), ["offset=0"] = Fix("gigaviewer-episodes-statusnull.json"), ["offset=1"] = "[]" });
        var source = SiteSource(name, factory);
        Equal(name, source.Name);
        Equal($"source-{name}", source.HttpClientName);
        Equal("10834108156648240735", source.ResolveSeriesIdFromUrl(new Uri($"{source.BaseUrl}/episode/10834108156648240735")));
        var hit = Single(await source.SearchAsync("SPY"));
        Equal("10834108156648240735", hit.SourceSeriesId);
        var chapter = Single(await source.ListChaptersAsync("12207421984255619382"));
        Equal(name, chapter.SourceName);
        StartsWith(source.BaseUrl, chapter.Url);
    }
    private static byte[] BuildSyntheticPagePng() {
        var image = new Raster(64, 64);
        var color = new Rgba(200, 100, 50);
        for (var y = 0; y < 64; y++) {
            for (var x = 0; x < 64; x++) { image[x, y] = color; }
        }
        return image.EncodePng();
    }
}
