using Maki.Sources.Manhwa18Net;
namespace Maki.Sources.Tests;
public class Manhwa18NetSourceTests {
    private const string UnparseableChapterHtml =
        """
        <html><body><div id="app" data-page='{"component":"Manga","props":{"manga":{"id":1,"name":"Test Series","slug":"test-series","genres":[]},"chapters":[{"id":1,"name":"Extra","slug":"extra","order":1,"created_at":"2024-01-01T00:00:00.000000Z"}]}}'></div></body></html>
        """;
    private const string NoPagesChapterHtml =
        """
        <html><body><div id="app" data-page='{"component":"Chapter","props":{"mangaSlug":"secret-class","chapterName":"Chapter 999","chapterId":1,"chapterImages":[],"chapterContent":""}}'></div></body></html>
        """;
    private const string RawSuffixSearchHtml =
        """
        <html><body><div id="app" data-page='{"component":"Search","props":{"mangas":{"data":[{"name":"Quick Draw","slug":"quick-draw"},{"name":"The Last Straw","slug":"the-last-straw"},{"name":"Withdraw","slug":"withdraw"},{"name":"Some Title Raw","slug":"some-title"},{"name":"Other Title (RAW)","slug":"other-title"}]}}}'></div></body></html>
        """;
    [Fact] public async Task Search_keeps_titles_that_merely_end_in_the_letters_raw() {
        var source = new Manhwa18NetSource(Html(new() { ["/tim-kiem"] = RawSuffixSearchHtml }));
        var results = await source.SearchAsync("raw");
        Equal(["quick-draw", "the-last-straw", "withdraw"], results.Select(r => r.SourceSeriesId));
    }
    [Fact] public async Task Search_drops_raw_series_and_parses_the_rest() {
        var source = new Manhwa18NetSource(Html(new() { ["/tim-kiem"] = Fix("manhwa18net-search.html") }));
        var results = await source.SearchAsync("secret class");
        Equal(2, results.Count);
        DoesNotContain(results, r => r.SourceSeriesId.EndsWith("-raw", Ordinal));
        var first = results[0];
        Equal("secret-class", first.SourceSeriesId);
        Equal("Secret class", first.Title);
        Equal("https://manhwa18.net/manga/secret-class", first.Url);
        StartsWith("https://manhwa18.net/storage/images/", first.CoverUrl);
        Contains("cheating on her husband", first.Description);
    }
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new Manhwa18NetSource(Html(new() { ["manga/secret-class"] = Fix("manhwa18net-series.html") }));
        var detail = await source.GetSeriesAsync("secret-class");
        Equal("secret-class", detail.SourceSeriesId);
        Equal("Secret class", detail.Title);
        Equal("https://manhwa18.net/manga/secret-class", detail.Url);
        StartsWith("https://manhwa18.net/storage/images/", detail.CoverUrl);
        Contains("cheating on her husband", detail.Description);
    }
    [Fact] public async Task ListChapters_parses_numbers_dedupes_and_orders_ascending() {
        var source = new Manhwa18NetSource(Html(new() { ["manga/secret-class"] = Fix("manhwa18net-series.html") }));
        var chapters = await source.ListChaptersAsync("secret-class");
        Equal(325, chapters.Count);
        All(chapters, c => Equal("en", c.Language));
        Equal(1m, chapters[0].Number);
        Equal(318m, chapters[^1].Number);
        var first = chapters[0];
        Equal("chap-01-361", first.SourceChapterId);
        Equal("Chap 01", first.NumberRaw);
        var dup = Single(chapters, c => c.Number == 316m);
        Equal("Chapter 316 Uncensored", dup.NumberRaw);
        Contains(chapters, c => c.NumberRaw == "chap 10 ver2" && c.Number == 10m);
    }
    [Fact] public async Task ListChapters_tags_a_raw_series_ko() {
        var source = new Manhwa18NetSource(Html(new() { ["secret-class-raw"] = Fix("manhwa18net-series-raw.html") }));
        var chapters = await source.ListChaptersAsync("secret-class-raw");
        NotEmpty(chapters);
        All(chapters, c => Equal("ko", c.Language));
    }
    [Fact] public async Task ListChapters_sets_title_to_the_raw_name_when_the_number_is_unparseable() {
        var source = new Manhwa18NetSource(Html(new() { ["test-series"] = UnparseableChapterHtml }));
        var chapters = await source.ListChaptersAsync("test-series");
        var chapter = Single(chapters);
        Null(chapter.Number);
        Equal("Extra", chapter.Title);
        Equal("en", chapter.Language);
    }
    [Fact] public async Task GetPages_reads_the_new_cdn_via_chapterImages() {
        var source = new Manhwa18NetSource(Html(new() { ["chapter-318"] = Fix("manhwa18net-chapter.html") }));
        var pages = await source.GetPagesAsync(new SourceChapter("manhwa18net", "secret-class", "chapter-318", "Chapter 318", 318, null, null, "en", null));
        Equal(6, pages.Pages.Count);
        All(pages.Pages, p => { StartsWith("https://min.manhwa18.net/", p.Url); Equal("https://manhwa18.net/", p.Headers!["Referer"]); });
    }
    [Fact] public async Task GetPages_reads_the_old_cdn() {
        var source = new Manhwa18NetSource(Html(new() { ["chap-01-361"] = Fix("manhwa18net-chapter-old.html") }));
        var pages = await source.GetPagesAsync(new SourceChapter("manhwa18net", "secret-class", "chap-01-361", "Chap 01", 1, null, null, "en", null));
        Equal(16, pages.Pages.Count);
        All(pages.Pages, p => StartsWith("https://cdn.pornwa.us/", p.Url));
    }
    [Fact] public async Task GetPages_throws_chapter_locked_when_no_pages_are_found() {
        var source = new Manhwa18NetSource(Html(new() { ["chapter-999"] = NoPagesChapterHtml }));
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("manhwa18net", "secret-class", "chapter-999", "Chapter 999", 999, null, null, "en", null)));
    }
}
