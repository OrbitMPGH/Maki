using Maki.Sources.MangaWorld;
namespace Maki.Sources.Tests;
public class MangaWorldSourceTests {
    [Fact] public async Task Search_parses_results() {
        var source = new MangaWorldSource(Html(new() { ["/archive?keyword="] = Fix("mangaworld-search.html") }));
        var results = await source.SearchAsync("one piece");
        NotEmpty(results);
        var onePiece = Single(results, r => r.SourceSeriesId == "1708/one-piece");
        Equal("One Piece", onePiece.Title);
        Equal("https://www.mangaworld.mx/manga/1708/one-piece", onePiece.Url);
        StartsWith("https://cdn.mangaworld.mx/", onePiece.CoverUrl);
        var oneshot = Single(results, r => r.SourceSeriesId == "3294/nami-vs-kalifa");
        Equal("Nami VS Kalifa", oneshot.Title);
    }
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new MangaWorldSource(Html(new() { ["/manga/1708/one-piece"] = Fix("mangaworld-series.html") }));
        var detail = await source.GetSeriesAsync("1708/one-piece");
        Equal("1708/one-piece", detail.SourceSeriesId);
        Equal("One Piece", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://cdn.mangaworld.mx/mangas/5fa0c9e2c9f2201ee55d3bd4.jpg?1790359543495", detail.CoverUrl);
        Contains("Monkey D. Rufy", detail.Description);
    }
    [Fact] public async Task ListChapters_parses_volume_grouped_numbers_and_orders_ascending() {
        var source = new MangaWorldSource(Html(new() { ["/manga/1708/one-piece"] = Fix("mangaworld-series.html") }));
        var chapters = await source.ListChaptersAsync("1708/one-piece");
        Equal(39, chapters.Count);
        All(chapters, c => Equal("it", c.Language));
        All(chapters, c => Null(c.Title));
        Equal(1156m, chapters[0].Number);
        Equal(1194m, chapters[^1].Number);
        var last = chapters[^1];
        Equal(116, last.Volume);
        Equal("6ab6b1f9c1f8362c329080c7", last.SourceChapterId);
        Equal("Capitolo 1194", last.NumberRaw);
        Equal("https://www.mangaworld.mx/manga/1708/one-piece/read/6ab6b1f9c1f8362c329080c7", last.Url);
        Equal(new DateTime(2026, 9, 25), last.ReleaseDate);
    }
    [Fact] public async Task ListChapters_flat_list_gives_null_number_chapter_a_title() {
        var source = new MangaWorldSource(Html(new() { ["/manga/3294/nami-vs-kalifa"] = Fix("mangaworld-series-flat.html") }));
        var chapters = await source.ListChaptersAsync("3294/nami-vs-kalifa");
        var chapter = Single(chapters);
        Null(chapter.Number);
        Null(chapter.Volume);
        Equal("Oneshot", chapter.Title);
        Equal("649af99e8e54383f7f49f1ff", chapter.SourceChapterId);
        Equal(new DateTime(2023, 6, 27), chapter.ReleaseDate);
    }
    [Fact] public async Task ListChapters_null_number_chapter_with_no_span_falls_back_to_anchor_text_without_the_date() {
        const string html = """
            <html><body><div class="chapters-wrapper">
              <div class="chapter">
                <a class="chap" href="https://www.mangaworld.mx/manga/1/foo/read/cccccccccccccccccccccccc">Extra<i class="text-right text-muted chap-date">01 Gennaio 2024</i></a>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(Html(new() { ["/manga/1/foo"] = html }));
        var chapter = Single(await source.ListChaptersAsync("1/foo"));
        Null(chapter.Number);
        Equal("Extra", chapter.Title);
    }
    [Fact] public async Task ListChapters_null_number_chapter_with_no_anchor_text_falls_back_to_the_volume_name() {
        const string html = """
            <html><body><div class="chapters-wrapper">
              <div class="volume-element">
                <p class="volume-name">Volume 7</p>
                <div class="volume-chapters">
                  <div class="chapter">
                    <a class="chap" href="https://www.mangaworld.mx/manga/1/foo/read/aaaaaaaaaaaaaaaaaaaaaaaa"></a>
                  </div>
                </div>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(Html(new() { ["/manga/1/foo"] = html }));
        var chapter = Single(await source.ListChaptersAsync("1/foo"));
        Null(chapter.Number);
        Equal(7, chapter.Volume);
        Equal("Volume 7", chapter.Title);
    }
    [Fact] public async Task ListChapters_null_number_chapter_with_no_text_or_volume_falls_back_to_the_chapter_id() {
        const string html = """
            <html><body><div class="chapters-wrapper">
              <div class="chapter">
                <a class="chap" href="https://www.mangaworld.mx/manga/1/foo/read/bbbbbbbbbbbbbbbbbbbbbbbb"></a>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(Html(new() { ["/manga/1/foo"] = html }));
        var chapter = Single(await source.ListChaptersAsync("1/foo"));
        Null(chapter.Number);
        Null(chapter.Volume);
        Equal("bbbbbbbbbbbbbbbbbbbbbbbb", chapter.Title);
    }
    [Fact] public async Task ListChapters_keeps_two_distinct_unnumbered_chapters_in_one_volume() {
        const string html = """
            <html><body><div class="chapters-wrapper">
              <div class="volume-element">
                <p class="volume-name">Volume 3</p>
                <div class="volume-chapters">
                  <div class="chapter">
                    <a class="chap" href="https://www.mangaworld.mx/manga/1/foo/read/dddddddddddddddddddddddd"><span class="d-inline-block">Extra</span><i class="text-right text-muted chap-date">02 Gennaio 2024</i></a>
                  </div>
                  <div class="chapter">
                    <a class="chap" href="https://www.mangaworld.mx/manga/1/foo/read/eeeeeeeeeeeeeeeeeeeeeeee"><span class="d-inline-block">Oneshot</span><i class="text-right text-muted chap-date">01 Gennaio 2024</i></a>
                  </div>
                </div>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(Html(new() { ["/manga/1/foo"] = html }));
        var chapters = await source.ListChaptersAsync("1/foo");
        Equal(2, chapters.Count);
        All(chapters, c => Null(c.Number));
        All(chapters, c => Equal(3, c.Volume));
        Equal(new[] { "Extra", "Oneshot" }, chapters.Select(c => c.Title));
    }
    [Fact] public async Task GetPages_returns_urls_with_referer() {
        var source = new MangaWorldSource(Html(new() { ["/read/6ab6b1f9c1f8362c329080c7"] = Fix("mangaworld-chapter.html") }));
        var chapter = new SourceChapter("mangaworld", "1708/one-piece", "6ab6b1f9c1f8362c329080c7", "Capitolo 1194", 1194m, 116, null, "it", null);
        var pages = await source.GetPagesAsync(chapter);
        Equal(12, pages.Pages.Count);
        All(pages.Pages, p => { StartsWith("https://cdn.mangaworld.mx/", p.Url); Equal("https://www.mangaworld.mx/", p.Headers!["Referer"]); });
    }
    [Fact] public async Task GetPages_throws_locked_when_the_page_list_is_empty() {
        var source = new MangaWorldSource(Html(new() { ["/read/"] = "<html><body><div id=page></div></body></html>" }));
        var chapter = new SourceChapter("mangaworld", "1708/one-piece", "deadbeef", "Capitolo 1", 1m, null, null, "it", null);
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
    [Fact] public async Task ListChapters_throws_on_the_cookie_interstitial_instead_of_reading_no_chapters() {
        var source = new MangaWorldSource(Html(new() { ["/manga/"] = Fix("mangaworld-cookie-shell.html") }));
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1708/one-piece"));
    }
}
