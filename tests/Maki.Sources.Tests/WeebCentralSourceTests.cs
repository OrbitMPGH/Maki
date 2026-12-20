using Maki.Sources.WeebCentral;
namespace Maki.Sources.Tests;
public class WeebCentralSourceTests {
    private static string ChallengePage() => Fix("cloudflare-challenge.html");
    private static WeebCentralSource SourceFor(Dictionary<string, string> responses) => new(new FakeHtmlFetcher(responses));
    [Fact] public async Task Search_parses_results() {
        var source = SourceFor(new() { ["search/data"] = Fix("weebcentral-search.html") });
        var results = await source.SearchAsync("berserk");
        NotEmpty(results);
        Contains(results, r => r.Title == "Berserk" && r.SourceSeriesId.StartsWith("01J76XY7EF75DJNQCV04HTPDZK"));
    }
    [Fact] public async Task Search_asks_the_site_for_the_absolute_search_url() {
        var fetcher = Html(new() { ["search/data"] = Fix("weebcentral-search.html") });
        await new WeebCentralSource(fetcher).SearchAsync("berserk");
        var url = Single(fetcher.Requested);
        StartsWith("https://weebcentral.com/search/data?", url);
        Contains("text=berserk", url);
    }
    [Fact] public async Task Search_throws_on_a_challenge_page_rather_than_reading_no_results() {
        var source = SourceFor(new() { ["search/data"] = ChallengePage() });
        await ThrowsAsync<SourceErrorException>(() => source.SearchAsync("berserk"));
    }
    [Fact] public async Task GetExternalIds_reads_the_tracker_row_on_the_series_page() {
        var source = SourceFor(new() { ["series/"] = Fix("weebcentral-series.html") });
        var ids = await source.GetExternalIdsAsync("01J76XY7E9FNDZ1DBBM6PBJPFK");
        NotNull(ids);
        Equal("30013", ids[ExternalIdService.AniList]);
        Equal("pb8uwds", ids[ExternalIdService.MangaUpdates]);
        DoesNotContain(ExternalIdService.Mal, ids.Keys);
        Equal(2, ids.Count);
    }
    [Fact] public async Task ListChapters_parses_numbers_and_dates() {
        var source = SourceFor(new() { ["full-chapter-list"] = Fix("weebcentral-chapters.html") });
        var chapters = await source.ListChaptersAsync("01J76XY7EF75DJNQCV04HTPDZK/Berserk");
        NotEmpty(chapters);
        var ch385 = chapters.FirstOrDefault(c => c.Number == 385m);
        NotNull(ch385);
        Equal("01KVZQCN6YH5S98R99YMEA5X29", ch385.SourceChapterId);
        NotNull(ch385.ReleaseDate);
    }
    [Fact] public async Task ListChapters_throws_on_a_challenge_page_rather_than_reading_no_chapters() {
        var source = SourceFor(new() { ["full-chapter-list"] = ChallengePage() });
        await ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync("01J76XY7EF75DJNQCV04HTPDZK/Berserk"));
    }
    [Fact] public async Task ListChapters_keeps_distinct_unnumbered_specials() {
        var source = SourceFor(new() { ["full-chapter-list"] = Fix("weebcentral-chapters-unnumbered.html") });
        var chapters = await source.ListChaptersAsync("01J76XY7EF75DJNQCV04HTPDZK/Berserk");
        Equal(2, chapters.Count);
        Contains(chapters, c => c.Title == "Oneshot");
        Contains(chapters, c => c.Title == "Extra");
        All(chapters, c => Null(c.Number));
    }
    [Theory] [InlineData("Chapter 12", 12)]
    [InlineData("Episode 124", 124)]
    [InlineData("Plot 49", 49)]
    [InlineData("Mischief 10.5", 10.5)]
    public void ParseLabel_takes_the_number_whatever_the_series_calls_its_chapters(string label, double expected) { Equal((decimal)expected, WeebCentralSource.ParseLabel(label).Number); }
    [Theory] [InlineData("Oneshot")]
    [InlineData("Extra")]
    public void ParseLabel_leaves_unnumbered_labels_unnumbered(string label) { Null(WeebCentralSource.ParseLabel(label).Number); }
    [Fact] public async Task GetPages_returns_urls_with_referer() {
        var source = SourceFor(new() { ["/images"] = Fix("weebcentral-images.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("weebcentral", "x", "01KVZQCN6YH5S98R99YMEA5X29", "385", 385, null, null, "en", null));
        NotEmpty(pages.Pages);
        All(pages.Pages, p => { StartsWith("https://", p.Url); Equal("https://weebcentral.com/", p.Headers!["Referer"]); });
        DoesNotContain(pages.Pages, p => p.Url.Contains("broken_image"));
    }
}
