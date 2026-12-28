using Maki.Core.Sources;
using Maki.Sources.MangaWorld;

namespace Maki.Sources.Tests;

public class MangaWorldSourceTests
{
    [Fact]
    public async Task Search_parses_results()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/archive?keyword="] = FakeHttpClientFactory.Fixture("mangaworld-search.html")
        }));

        var results = await source.SearchAsync("one piece");

        Assert.NotEmpty(results);
        var onePiece = Assert.Single(results, r => r.SourceSeriesId == "1708/one-piece");
        Assert.Equal("One Piece", onePiece.Title);
        Assert.Equal("https://www.mangaworld.me/manga/1708/one-piece", onePiece.Url);
        Assert.StartsWith("https://cdn.mangaworld.me/", onePiece.CoverUrl);

        var oneshot = Assert.Single(results, r => r.SourceSeriesId == "3294/nami-vs-kalifa");
        Assert.Equal("Nami VS Kalifa", oneshot.Title);
    }

    [Fact]
    public async Task GetSeries_parses_detail()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/manga/1708/one-piece"] = FakeHttpClientFactory.Fixture("mangaworld-series.html")
        }));

        var detail = await source.GetSeriesAsync("1708/one-piece");

        Assert.Equal(["ODA Eiichiro"], detail.Authors!);
        Assert.Equal("1708/one-piece", detail.SourceSeriesId);
        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("Ongoing", detail.Status);
        Assert.Equal(
            "https://cdn.mangaworld.me/mangas/5fa0c9e2c9f2201ee55d3bd4.jpg?1795202132526", detail.CoverUrl);
        Assert.Contains("Monkey D. Rufy", detail.Description);
    }

    [Fact]
    public async Task ListChapters_parses_volume_grouped_numbers_and_orders_ascending()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/manga/1708/one-piece"] = FakeHttpClientFactory.Fixture("mangaworld-series.html")
        }));

        var chapters = await source.ListChaptersAsync("1708/one-piece");

        Assert.Equal(36, chapters.Count);
        Assert.All(chapters, c => Assert.Equal("it", c.Language));
        Assert.All(chapters, c => Assert.Null(c.Title));

        // Site lists newest first; Normalize orders ascending.
        Assert.Equal(1167m, chapters[0].Number);
        Assert.Equal(1202m, chapters[^1].Number);

        var last = chapters[^1];
        Assert.Equal(117, last.Volume);
        Assert.Equal("6b2820006d104ce89f0af563", last.SourceChapterId);
        Assert.Equal("Capitolo 1202", last.NumberRaw);
        Assert.Equal(
            "https://www.mangaworld.me/manga/1708/one-piece/read/6b2820006d104ce89f0af563", last.Url);
        Assert.Equal(new DateTime(2026, 12, 20), last.ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_flat_list_gives_null_number_chapter_a_title()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/manga/3294/nami-vs-kalifa"] = FakeHttpClientFactory.Fixture("mangaworld-series-flat.html")
        }));

        var chapters = await source.ListChaptersAsync("3294/nami-vs-kalifa");

        var chapter = Assert.Single(chapters);
        Assert.Null(chapter.Number);
        Assert.Null(chapter.Volume);
        // Null-number chapters need a non-null title so ChapterIdentity can dedupe by it: the
        // span label the site itself shows for this chapter, never an invented English literal.
        Assert.Equal("Oneshot", chapter.Title);
        Assert.Equal("649af99e8e54383f7f49f1ff", chapter.SourceChapterId);
        Assert.Equal(new DateTime(2023, 6, 27), chapter.ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_null_number_chapter_with_no_span_falls_back_to_anchor_text_without_the_date()
    {
        // Synthetic markup: no span.ch-name, so the fallback moves past it to the anchor's
        // own text, with the span.ch-date descendant stripped out first.
        const string html = """
            <html><body><div class="volume-list">
              <li class="ch-row">
                <a class="ch" href="https://www.mangaworld.me/manga/1/foo/read/cccccccccccccccccccccccc">Extra<span class="ch-date">01 Gennaio 2024</span></a>
              </li>
            </div></body></html>
            """;
        var source = new MangaWorldSource(new FakeHtmlFetcher(new() { ["/manga/1/foo"] = html }));

        var chapter = Assert.Single(await source.ListChaptersAsync("1/foo"));

        Assert.Null(chapter.Number);
        Assert.Equal("Extra", chapter.Title);
    }

    [Fact]
    public async Task ListChapters_null_number_chapter_with_no_anchor_text_falls_back_to_the_volume_name()
    {
        // Synthetic markup: a chapter row carrying no span (so ChapterNumberParser sees a null
        // number, and the anchor itself has no text to fall back to).
        const string html = """
            <html><body><div class="volume-list">
              <div class="volume">
                <span class="volume-name">Volume 7</span>
                <ul class="ch-list volume-chapters">
                  <li class="ch-row">
                    <a class="ch" href="https://www.mangaworld.me/manga/1/foo/read/aaaaaaaaaaaaaaaaaaaaaaaa"></a>
                  </li>
                </ul>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(new FakeHtmlFetcher(new() { ["/manga/1/foo"] = html }));

        var chapter = Assert.Single(await source.ListChaptersAsync("1/foo"));

        Assert.Null(chapter.Number);
        Assert.Equal(7, chapter.Volume);
        Assert.Equal("Volume 7", chapter.Title);
    }

    [Fact]
    public async Task ListChapters_null_number_chapter_with_no_text_or_volume_falls_back_to_the_chapter_id()
    {
        // No span, no enclosing div.volume, no text anywhere in the anchor: the last resort
        // is the chapter id itself, never an invented English word.
        const string html = """
            <html><body><div class="volume-list">
              <li class="ch-row">
                <a class="ch" href="https://www.mangaworld.me/manga/1/foo/read/bbbbbbbbbbbbbbbbbbbbbbbb"></a>
              </li>
            </div></body></html>
            """;
        var source = new MangaWorldSource(new FakeHtmlFetcher(new() { ["/manga/1/foo"] = html }));

        var chapter = Assert.Single(await source.ListChaptersAsync("1/foo"));

        Assert.Null(chapter.Number);
        Assert.Null(chapter.Volume);
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbb", chapter.Title);
    }

    [Fact]
    public async Task ListChapters_keeps_two_distinct_unnumbered_chapters_in_one_volume()
    {
        const string html = """
            <html><body><div class="volume-list">
              <div class="volume">
                <span class="volume-name">Volume 3</span>
                <ul class="ch-list volume-chapters">
                  <li class="ch-row">
                    <a class="ch" href="https://www.mangaworld.me/manga/1/foo/read/dddddddddddddddddddddddd"><span class="ch-name">Extra</span><span class="ch-date">02 Gennaio 2024</span></a>
                  </li>
                  <li class="ch-row">
                    <a class="ch" href="https://www.mangaworld.me/manga/1/foo/read/eeeeeeeeeeeeeeeeeeeeeeee"><span class="ch-name">Oneshot</span><span class="ch-date">01 Gennaio 2024</span></a>
                  </li>
                </ul>
              </div>
            </div></body></html>
            """;
        var source = new MangaWorldSource(new FakeHtmlFetcher(new() { ["/manga/1/foo"] = html }));

        var chapters = await source.ListChaptersAsync("1/foo");

        Assert.Equal(2, chapters.Count);
        Assert.All(chapters, c => Assert.Null(c.Number));
        Assert.All(chapters, c => Assert.Equal(3, c.Volume));
        Assert.Equal(new[] { "Extra", "Oneshot" }, chapters.Select(c => c.Title));
    }

    [Fact]
    public async Task GetPages_returns_urls_with_referer()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/read/6b2820006d104ce89f0af563"] = FakeHttpClientFactory.Fixture("mangaworld-chapter.html")
        }));

        var chapter = new SourceChapter(
            "mangaworld", "1708/one-piece", "6b2820006d104ce89f0af563", "Capitolo 1202", 1202m, 117,
            null, "it", null);

        var pages = await source.GetPagesAsync(chapter);

        Assert.Equal(20, pages.Pages.Count);
        Assert.All(pages.Pages, p =>
        {
            Assert.StartsWith("https://cdn.mangaworld.me/", p.Url);
            Assert.Equal("https://www.mangaworld.me/", p.Headers!["Referer"]);
        });
    }

    [Fact]
    public async Task GetPages_throws_locked_when_the_page_list_is_empty()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/read/"] = "<html><body><div class=reader-stage></div></body></html>"
        }));

        var chapter = new SourceChapter(
            "mangaworld", "1708/one-piece", "deadbeef", "Capitolo 1", 1m, null, null, "it", null);

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }

    [Fact]
    public async Task ListChapters_throws_on_the_cookie_interstitial_instead_of_reading_no_chapters()
    {
        var source = new MangaWorldSource(new FakeHtmlFetcher(new()
        {
            ["/manga/"] = FakeHttpClientFactory.Fixture("mangaworld-cookie-shell.html")
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1708/one-piece"));
    }
}
