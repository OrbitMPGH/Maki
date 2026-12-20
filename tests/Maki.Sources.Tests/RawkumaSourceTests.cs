using Maki.Sources.Rawkuma;
namespace Maki.Sources.Tests;
public class RawkumaSourceTests {
    [Fact] public async Task Search_parses_slug_title_cover_and_mangaupdates_id() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?search="] = Fix("rawkuma-search.json") }));
        var results = await source.SearchAsync("One Piece");
        var first = Single(results, r => r.SourceSeriesId == "one-piece");
        Equal("One Piece", first.Title);
        Equal("https://rawkuma.net/manga/one-piece/", first.Url);
        Equal("https://rawkuma.net/wp-content/uploads/2025/09/i491609.jpg", first.CoverUrl);
        NotNull(first.ExternalIds);
        Equal("pb8uwds", first.ExternalIds![ExternalIdService.MangaUpdates]);
        var decoded = Single(results, r => r.SourceSeriesId == "asagiro-asagi-ookami");
        Equal("Asagiro – Asagi Ookami", decoded.Title);
    }
    [Fact] public async Task Search_skips_novels() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?search="] = Fix("rawkuma-search.json") }));
        var results = await source.SearchAsync("One Piece");
        DoesNotContain(results, r => r.SourceSeriesId.EndsWith("-novel", Ordinal));
    }
    [Fact] public async Task Search_through_a_pre_wrapped_response_parses_identically() {
        var raw = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?search="] = Fix("rawkuma-search.json") }));
        var wrapped = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?search="] = Fix("rawkuma-search-pre.html") }));
        var rawResults = await raw.SearchAsync("One Piece");
        var wrappedResults = await wrapped.SearchAsync("One Piece");
        Equal(rawResults.Select(r => (r.SourceSeriesId, r.Title, r.Url, r.CoverUrl)), wrappedResults.Select(r => (r.SourceSeriesId, r.Title, r.Url, r.CoverUrl)));
    }
    [Theory] [InlineData(55099564912, "pb8uwds")]
    [InlineData(35, "z")]
    [InlineData(36, "10")]
    public void ToBase36_matches_mangaupdates_slug_form(long value, string expected) => Equal(expected, RawkumaSource.ToBase36(value));
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?slug="] = Fix("rawkuma-manga.json") }));
        var detail = await source.GetSeriesAsync("one-piece");
        Equal("one-piece", detail.SourceSeriesId);
        Equal("One Piece", detail.Title);
        Equal("https://rawkuma.net/manga/one-piece/", detail.Url);
        Equal("https://rawkuma.net/wp-content/uploads/2025/09/i491609.jpg", detail.CoverUrl);
        Equal("Ongoing", detail.Status);
        Contains("Monkey D. Luffy", detail.Description);
    }
    [Fact] public async Task GetSeries_throws_for_an_unknown_slug() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?slug="] = "[]" }));
        await ThrowsAsync<KeyNotFoundException>(() => source.GetSeriesAsync("no-such-series"));
    }
    [Fact] public async Task ListChapters_parses_numbers_dates_and_language_normalized_ascending() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?slug="] = Fix("rawkuma-manga.json"), ["action=chapter_list"] = Fix("rawkuma-chapters.html") }));
        var chapters = await source.ListChaptersAsync("one-piece");
        Equal(15, chapters.Count);
        All(chapters, c => Equal("ja", c.Language));
        Equal(1179m, chapters[0].Number);
        Equal(1193m, chapters[^1].Number);
        True(chapters.Zip(chapters.Skip(1)).All(pair => pair.First.Number <= pair.Second.Number));
        var newest = chapters[^1];
        Equal("chapter-1193.407873", newest.SourceChapterId);
        Equal("https://rawkuma.net/manga/one-piece/chapter-1193.407873/", newest.Url);
        NotNull(newest.ReleaseDate);
        Equal(DateTimeKind.Utc, newest.ReleaseDate!.Value.Kind);
    }
    [Fact] public async Task ListChapters_reads_a_chapter_number_padded_with_whitespace() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?slug="] = Fix("rawkuma-manga.json"), ["action=chapter_list"] = """<div data-chapter-number=" 12.5 "><a href="https://rawkuma.net/manga/one-piece/chapter-12.5.1/"></a></div>""" }));
        var chapter = Single(await source.ListChaptersAsync("one-piece"));
        Equal(12.5m, chapter.Number);
        Equal("12.5", chapter.NumberRaw);
    }
    [Fact] public async Task ListChapters_requests_the_numeric_manga_id_from_the_series_lookup() {
        var fetcher = Html(new() { ["/wp-json/wp/v2/manga?slug="] = Fix("rawkuma-manga.json"), ["action=chapter_list"] = Fix("rawkuma-chapters.html") });
        await new RawkumaSource(fetcher).ListChaptersAsync("one-piece");
        Contains(fetcher.Requested, url => url.Contains("manga_id=7", Ordinal));
    }
    [Fact] public async Task GetPages_returns_every_image_with_the_referer() {
        var source = new RawkumaSource(Html(new() { ["/manga/one-piece/chapter-1193.407873/"] = Fix("rawkuma-chapter.html") }));
        var chapter = new SourceChapter("rawkuma", "one-piece", "chapter-1193.407873", "1193", 1193m, null, null, "ja", null, "https://rawkuma.net/manga/one-piece/chapter-1193.407873/");
        var pages = await source.GetPagesAsync(chapter);
        Equal(17, pages.Pages.Count);
        All(pages.Pages, p => { StartsWith("https://kuma.kyut.dev/", p.Url); Equal("https://rawkuma.net/", p.Headers!["Referer"]); });
    }
    [Theory] [InlineData("https://mirror.example", "https://mirror.example")]
    public async Task Search_rebases_canonical_urls_onto_the_configured_base_url(string? baseUrlOverride, string expectedHost) {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?search="] = Fix("rawkuma-search.json") }), baseUrlOverride);
        var results = await source.SearchAsync("One Piece");
        var first = Single(results, r => r.SourceSeriesId == "one-piece");
        StartsWith($"{expectedHost}/", first.Url);
        StartsWith($"{expectedHost}/", first.CoverUrl);
    }
    [Fact] public async Task ListChapters_rebases_the_chapter_url_but_GetPages_leaves_the_image_host_alone() {
        var source = new RawkumaSource(Html(new() { ["/wp-json/wp/v2/manga?slug="] = Fix("rawkuma-manga.json"), ["action=chapter_list"] = Fix("rawkuma-chapters.html"), ["/manga/one-piece/chapter-1193.407873/"] = Fix("rawkuma-chapter.html") }), "https://mirror.example");
        var chapters = await source.ListChaptersAsync("one-piece");
        var newest = chapters[^1];
        StartsWith("https://mirror.example/", newest.Url);
        var pages = await source.GetPagesAsync(newest);
        Equal(17, pages.Pages.Count);
        All(pages.Pages, p => StartsWith("https://kuma.kyut.dev/", p.Url));
    }
    [Fact] public async Task GetPages_throws_locked_when_no_images_are_present() {
        var source = new RawkumaSource(Html(new() { ["/manga/one-piece/chapter-9999.0/"] = "<html><body><main></main></body></html>" }));
        var chapter = new SourceChapter("rawkuma", "one-piece", "chapter-9999.0", "9999", 9999m, null, null, "ja", null, "https://rawkuma.net/manga/one-piece/chapter-9999.0/");
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
}
