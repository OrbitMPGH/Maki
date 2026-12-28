using Maki.Core.Sources;
using Maki.Sources.Mangakakalot;

namespace Maki.Sources.Tests;

public class MangakakalotSourceTests
{
    private static SourceChapter ChapterOf(string seriesId, string id) =>
        new("mangakakalot", seriesId, id, null, null, null, null, "en", null);

    [Fact]
    public async Task Search_parses_results()
    {
        var fetcher = new FakeHtmlFetcher(new()
        {
            ["/search?"] = FakeHttpClientFactory.Fixture("mangakakalot-search.html")
        });

        var results = await new MangakakalotSource(fetcher).SearchAsync(" One Piece ");

        Assert.Equal("https://www.mangagoku.com/search?q=One%20Piece&page=1", Assert.Single(fetcher.Requested));
        Assert.Equal(3, results.Count);
        var first = results[0];
        Assert.Equal("one-piece", first.SourceSeriesId);
        Assert.Equal("One Piece", first.Title);
        Assert.Equal("https://www.mangagoku.com/manga/one-piece", first.Url);
        Assert.Equal("https://img-r1.2xstorage.com/thumb/one-piece.webp", first.CoverUrl);
        Assert.Equal(3, results.Select(r => r.CoverUrl).Distinct().Count());
        Assert.All(results, r => Assert.DoesNotContain('/', r.SourceSeriesId));
    }

    [Theory]
    [InlineData("one-piece")]
    [InlineData("https://www.mangakakalot.gg/manga/one-piece")]
    public async Task GetSeries_parses_detail_for_ids_stored_before_and_after_the_move(string storedId)
    {
        var fetcher = new FakeHtmlFetcher(new()
        {
            ["/manga/"] = FakeHttpClientFactory.Fixture("mangakakalot-series.html")
        });

        var detail = await new MangakakalotSource(fetcher).GetSeriesAsync(storedId);

        Assert.Equal(["Eiichirou Oda"], detail.Authors!);
        Assert.Equal("https://www.mangagoku.com/manga/one-piece", Assert.Single(fetcher.Requested));
        Assert.Equal("one-piece", detail.SourceSeriesId);
        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("Ongoing", detail.Status);
        Assert.Equal("https://img-r1.2xstorage.com/thumb/one-piece.webp", detail.CoverUrl);
        Assert.StartsWith("As a child, Monkey D. Luffy", detail.Description);
    }

    [Fact]
    public async Task ListChapters_asks_for_every_chapter_at_once_and_orders_ascending()
    {
        var fetcher = new FakeHtmlFetcher(new()
        {
            ["/chapters?"] = FakeHttpClientFactory.Fixture("mangakakalot-chapters.json")
        });

        var chapters = await new MangakakalotSource(fetcher).ListChaptersAsync("one-piece");

        Assert.Equal("https://www.mangagoku.com/api/manga/one-piece/chapters?limit=-1", Assert.Single(fetcher.Requested));
        Assert.Equal([0m, 0.1m, 1080.1m, 1200.5m, 1201m, 1202m, 1203m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Equal("en", c.Language));
        var last = chapters[^1];
        Assert.Equal("chapter-1203", last.SourceChapterId);
        Assert.Equal("Chapter 1203: Heroic Steps", last.NumberRaw);
        Assert.Equal("https://www.mangagoku.com/manga/one-piece/chapter-1203", last.Url);
        Assert.Equal(new DateTime(2026, 12, 26, 5, 24, 40, DateTimeKind.Utc), last.ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_unwraps_a_flaresolverr_pre_wrapped_response()
    {
        var wrapped = "<html><head></head><body><pre style=\"word-wrap: break-word; white-space: pre-wrap;\">" +
            System.Net.WebUtility.HtmlEncode(FakeHttpClientFactory.Fixture("mangakakalot-chapters.json")) +
            "</pre></body></html>";
        var source = new MangakakalotSource(new FakeHtmlFetcher(new() { ["/chapters?"] = wrapped }));

        Assert.Equal(7, (await source.ListChaptersAsync("one-piece")).Count);
    }

    [Fact]
    public async Task ListChapters_goes_on_from_the_received_count_when_the_site_caps_the_answer()
    {
        var fetcher = new FakeHtmlFetcher(new()
        {
            ["offset=2"] = Page("""{"chapter_name":"Chapter 1","chapter_slug":"chapter-1","chapter_num":1}""", hasMore: false),
            ["/chapters?"] = Page(
                """{"chapter_name":"Chapter 3","chapter_slug":"chapter-3","chapter_num":3},{"chapter_name":"Chapter 2","chapter_slug":"chapter-2","chapter_num":2}""",
                hasMore: true)
        });

        var chapters = await new MangakakalotSource(fetcher).ListChaptersAsync("s");

        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.Equal(2, fetcher.Requested.Count);
    }

    [Fact]
    public async Task ListChapters_throws_when_the_site_has_more_but_repeats_itself()
    {
        var source = new MangakakalotSource(new FakeHtmlFetcher(new()
        {
            ["/chapters?"] = Page("""{"chapter_name":"Chapter 3","chapter_slug":"chapter-3","chapter_num":3}""", hasMore: true)
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("s"));
    }

    [Theory]
    [InlineData("""{"success":false,"message":"Comic not found"}""")]
    [InlineData("""{"success":false,"data":{"chapters":[]}}""")]
    [InlineData("""{"success":true,"data":{}}""")]
    public async Task ListChapters_throws_on_an_error_body_instead_of_reading_it_as_no_chapters(string body)
    {
        var source = new MangakakalotSource(new FakeHtmlFetcher(new() { ["/chapters?"] = body }));

        await Assert.ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync("gone"));
    }

    [Fact]
    public async Task ListChapters_keeps_distinct_unnumbered_specials()
    {
        var source = new MangakakalotSource(new FakeHtmlFetcher(new()
        {
            ["/chapters?"] = Page(
                """{"chapter_name":"Oneshot","chapter_slug":"oneshot"},{"chapter_name":"Extra","chapter_slug":"extra"}""",
                hasMore: false)
        }));

        var chapters = await source.ListChaptersAsync("tower-of-god");

        Assert.Equal(["Extra", "Oneshot"], chapters.Select(c => c.Title).Order());
        Assert.All(chapters, c => Assert.Null(c.Number));
    }

    [Fact]
    public async Task GetPages_returns_the_reader_images_with_referer()
    {
        var source = new MangakakalotSource(new FakeHtmlFetcher(new()
        {
            ["https://www.mangagoku.com/manga/one-piece/chapter-1203"] = FakeHttpClientFactory.Fixture("mangakakalot-chapter.html")
        }));

        var pages = await source.GetPagesAsync(ChapterOf("one-piece", "chapter-1203"));

        Assert.Equal(
            Enumerable.Range(0, 3).Select(i => $"https://img-r1.2xstorage.com/one-piece/1203/{i}.webp"),
            pages.Pages.Select(p => p.Url));
        // The CDN 403s a page request that arrives without one.
        Assert.All(pages.Pages, p => Assert.Equal("https://www.mangagoku.com/", p.Headers!["Referer"]));
    }

    private static string Page(string chapters, bool hasMore) =>
        $$"""{"success":true,"data":{"chapters":[{{chapters}}],"pagination":{"has_more":{{(hasMore ? "true" : "false")}} } } }""";
}
