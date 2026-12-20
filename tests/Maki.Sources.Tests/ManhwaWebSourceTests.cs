using Maki.Sources.ManhwaWeb;
namespace Maki.Sources.Tests;
public class ManhwaWebSourceTests {
    private static ManhwaWebSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static ManhwaWebSource WithSearch() => SourceFor(new() { ["library?buscar="] = Fix("manhwaweb-search.json") });
    private static ManhwaWebSource WithSeries() => SourceFor(new() { ["manhwa/see/solo-leveling-ragnarok"] = Fix("manhwaweb-series.json") });
    private static ManhwaWebSource WithRenamedSeries() => SourceFor(new() { ["manhwa/see/comic-solo"] = Fix("manhwaweb-series-renamed.json") });
    [Fact] public async Task Search_drops_novels() { var results = await WithSearch().SearchAsync("solo leveling"); DoesNotContain(results, r => r.SourceSeriesId == "sololevelingragnarok_1717177581046"); Equal(4, results.Count); }
    [Fact] public async Task Search_maps_hits_to_series_results() {
        var results = await WithSearch().SearchAsync("solo leveling");
        var hit = results.Single(r => r.SourceSeriesId == "solo-leveling-ragnarok_1783909089054");
        Equal("Solo Leveling: Ragnarok", hit.Title);
        Equal("https://manhwaweb.com/manhwa/solo-leveling-ragnarok_1783909089054", hit.Url);
        StartsWith("https://img2mw.xyz/", hit.CoverUrl);
    }
    [Fact] public async Task Search_stops_paging_once_next_is_false() {
        var factory = Http(new() { ["library?buscar="] = Fix("manhwaweb-search.json") });
        var source = new ManhwaWebSource(factory);
        await source.SearchAsync("solo leveling");
        Single(factory.Requests);
    }
    [Fact] public async Task GetSeries_reads_title_synopsis_status_and_cover() {
        var detail = await WithSeries().GetSeriesAsync("solo-leveling-ragnarok_1783909089054");
        Equal("solo-leveling-ragnarok_1783909089054", detail.SourceSeriesId);
        Equal("Solo Leveling: Ragnarok", detail.Title);
        Equal("https://manhwaweb.com/manhwa/solo-leveling-ragnarok_1783909089054", detail.Url);
        Equal("publicandose", detail.Status);
        False(string.IsNullOrEmpty(detail.Description));
        StartsWith("https://img2mw.xyz/", detail.CoverUrl);
    }
    [Fact] public async Task ListChapters_orders_ascending_and_keeps_fractional_numbers() {
        var chapters = await WithSeries().ListChaptersAsync("solo-leveling-ragnarok_1783909089054");
        Equal(70, chapters.Count);
        Equal(0.01m, chapters[0].Number);
        Equal(68.05m, chapters[^1].Number);
        All(chapters, c => Equal("es", c.Language));
        All(chapters, c => Null(c.Volume));
        All(chapters, c => NotNull(c.ReleaseDate));
    }
    [Fact] public async Task ListChapters_builds_ids_and_urls_on_the_series_own_id_when_it_matches_real_id() {
        var chapters = await WithSeries().ListChaptersAsync("solo-leveling-ragnarok_1783909089054");
        var first = chapters[0];
        Equal("solo-leveling-ragnarok_1783909089054-0.01_01", first.SourceChapterId);
        Equal("https://manhwaweb.com/leer/solo-leveling-ragnarok_1783909089054-0.01_01", first.Url);
    }
    [Fact] public async Task ListChapters_rewrites_ids_from_the_internal_id_to_real_id_when_they_differ() {
        var chapters = await WithRenamedSeries().ListChaptersAsync("comic-solo_leveling_1691379040764");
        Equal(202, chapters.Count);
        All(chapters, c => StartsWith("comic-solo_leveling_1691379040764-", c.SourceChapterId));
        All(chapters, c => StartsWith("https://manhwaweb.com/leer/comic-solo_leveling_1691379040764-", c.Url ?? string.Empty));
        var five = chapters.Single(c => c.Number == 5m);
        Equal("comic-solo_leveling_1691379040764-5_01", five.SourceChapterId);
    }
    [Fact] public async Task ListChapters_keeps_the_raw_label_as_title_when_the_number_is_unparseable() {
        var source = SourceFor(new() { ["manhwa/see/test-series"] = Fix("manhwaweb-series-oddchapter.json") });
        var chapters = await source.ListChaptersAsync("test-series_1");
        var numbered = chapters.Single(c => c.Number == 1m);
        Null(numbered.Title);
        var special = chapters.Single(c => c.Number is null);
        Equal("Especial", special.Title);
    }
    [Fact] public async Task GetPages_orders_pages_and_carries_the_referer() {
        var source = SourceFor(new() { ["chapters/see/"] = Fix("manhwaweb-pages.json") });
        var pages = await source.GetPagesAsync(new SourceChapter("manhwaweb", "solo-leveling-ragnarok_1783909089054", "solo-leveling-ragnarok_1783909089054-1_01", "1", 1m, null, null, "es", null));
        Equal(25, pages.Pages.Count);
        Equal("https://img2mw.xyz/manhwas/solo-leveling-ragnarok_1783909089054/chapter_1/ver_01/001.webp", pages.Pages[0].Url);
        All(pages.Pages, p => Equal("https://manhwaweb.com/", p.Headers!["Referer"]));
    }
    [Fact] public async Task GetPages_throws_on_the_plain_text_error_body_a_wrong_id_returns() {
        var source = SourceFor(new() { ["chapters/see/"] = "errorrgaarotosi" });
        await ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(new SourceChapter("manhwaweb", "comic-el-chetado_1691379040764", "comic-el-chetado_1691379040764-5_01", "5", 5m, null, null, "es", null)));
    }
    [Fact] public async Task GetPages_throws_locked_rather_than_returning_empty_when_img_is_empty() {
        var source = SourceFor(new() { ["chapters/see/"] = Fix("manhwaweb-pages-empty.json") });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("manhwaweb", "solo-leveling-ragnarok_1783909089054", "solo-leveling-ragnarok_1783909089054-999_01", "999", 999m, null, null, "es", null)));
    }
    [Fact] public async Task GetPages_throws_locked_and_names_the_roto_flag_when_the_chapter_is_marked_broken() {
        var source = SourceFor(new() { ["chapters/see/"] = Fix("manhwaweb-pages-broken.json") });
        var ex = await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("manhwaweb", "solo-leveling-ragnarok_1783909089054", "solo-leveling-ragnarok_1783909089054-999_01", "999", 999m, null, null, "es", null)));
        Contains("roto=si", ex.Message);
    }
}
