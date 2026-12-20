using Maki.Sources.FlameComics;
namespace Maki.Sources.Tests;
public class FlameComicsSourceTests {
    private static string ChallengePage() => Fix("cloudflare-challenge.html");
    private static FlameComicsSource SourceFor(Dictionary<string, string> responses) => new(new FakeHtmlFetcher(responses));
    private static FlameComicsSource WithCatalog() => SourceFor(new() { ["browse"] = Fix("flamecomics-browse.html") });
    private static FlameComicsSource WithSeries() => SourceFor(new() { ["series/2"] = Fix("flamecomics-series.html") });
    [Fact] public async Task Search_ranks_the_catalog_by_title() {
        var results = await WithCatalog().SearchAsync("omniscient reader");
        var hit = Single(results);
        Equal("2", hit.SourceSeriesId);
        Equal("Omniscient Reader's Viewpoint", hit.Title);
        Equal("https://flamecomics.xyz/series/2", hit.Url);
        StartsWith("https://cdn.flamecomics.xyz/uploads/images/series/2/thumbnail", hit.CoverUrl);
    }
    [Fact] public async Task Search_reads_the_catalog_from_the_absolute_browse_url() {
        var fetcher = Html(new() { ["browse"] = Fix("flamecomics-browse.html") });
        await new FlameComicsSource(fetcher).SearchAsync("omniscient reader");
        Equal("https://flamecomics.xyz/browse", Single(fetcher.Requested));
    }
    [Fact] public async Task Search_throws_on_a_challenge_page_rather_than_an_empty_catalog() {
        var source = SourceFor(new() { ["browse"] = ChallengePage() });
        var ex = await ThrowsAsync<SourceErrorException>(() => source.SearchAsync("omniscient reader"));
        Contains("challenge", ex.Message, OrdinalIgnoreCase);
    }
    [Fact] public async Task Search_skips_the_prose_novels_the_catalog_also_lists() { var results = await WithCatalog().SearchAsync("omniscient reader"); Single(results); All(results, r => Matches("^[0-9]+$", r.SourceSeriesId)); }
    [Fact] public async Task Search_strips_the_html_the_descriptions_are_stored_as() { var results = await WithCatalog().SearchAsync("omniscient reader"); DoesNotContain("<p", results[0].Description); DoesNotContain("mantine", results[0].Description); }
    [Fact] public async Task GetSeries_reads_title_status_and_description() { var detail = await WithSeries().GetSeriesAsync("2"); Equal("Omniscient Reader's Viewpoint", detail.Title); Equal("Hiatus", detail.Status); Equal("https://flamecomics.xyz/series/2", detail.Url); DoesNotContain("<p", detail.Description); }
    [Fact] public async Task ListChapters_parses_numbers_tokens_and_dates_ascending() {
        var chapters = await WithSeries().ListChaptersAsync("2");
        NotEmpty(chapters);
        All(chapters, c => Equal("en", c.Language));
        All(chapters, c => Null(c.Volume));
        True(chapters.First().Number < chapters.Last().Number);
        var prologue = chapters.First();
        Equal(0m, prologue.Number);
        Equal("Prologue", prologue.Title);
        Equal("0c9db8012fbd1257", prologue.SourceChapterId);
        Equal(new DateTime(2021, 1, 28), prologue.ReleaseDate!.Value.Date);
        Equal("https://flamecomics.xyz/series/2/0c9db8012fbd1257", prologue.Url);
        Equal(311m, chapters.Last().Number);
    }
    [Fact] public async Task GetPages_orders_pages_numerically_not_as_text() {
        var source = SourceFor(new() { ["364db6fd6bef182e"] = Fix("flamecomics-chapter.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("flamecomics", "2", "364db6fd6bef182e", "311.00", 311m, null, null, "en", null));
        Equal(17, pages.Pages.Count);
        All(pages.Pages, p => StartsWith("https://cdn.flamecomics.xyz/uploads/images/series/2/364db6fd6bef182e/", p.Url));
        EndsWith("ORV-311-00.jpg?1779213574", pages.Pages[0].Url);
        EndsWith("ORV-311-01.jpg?1779213574", pages.Pages[1].Url);
        EndsWith("ORV-311-11.jpg?1779213574", pages.Pages[11].Url);
        EndsWith("ORV-311-16.jpg?1779213574", pages.Pages[^1].Url);
    }
    [Fact] public async Task Missing_next_data_is_an_error_rather_than_an_empty_result() {
        var source = SourceFor(new() { ["series/2"] = "<html><body>Just a Cloudflare page</body></html>" });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("2"));
    }
    [Fact] public async Task ListChapters_throws_when_next_data_has_no_chapters_array() {
        const string html = """
            <html><body><script id="__NEXT_DATA__" type="application/json">
            { "props": { "pageProps": { "series": { "title": "ORV" } } } }
            </script></body></html>
            """;
        var source = SourceFor(new() { ["series/2"] = html });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("2"));
    }
    [Fact] public async Task A_browse_page_without_the_series_array_is_an_error_not_an_empty_catalog() {
        const string html = """
            <html><body><script id="__NEXT_DATA__" type="application/json">
            { "props": { "pageProps": { "other": [] } } }
            </script></body></html>
            """;
        var source = SourceFor(new() { ["browse"] = html });
        await ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("orv"));
    }
    [Fact] public async Task A_next_data_blob_without_props_names_the_page() {
        const string html = """
            <html><body><script id="__NEXT_DATA__" type="application/json">{ "buildId": "x" }</script></body></html>
            """;
        var source = SourceFor(new() { ["series/2"] = html });
        var ex = await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("2"));
        Contains("series/2", ex.Message);
    }
}
