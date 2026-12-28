using Maki.Core.Sources;
using Maki.Sources.Rawkuma;

namespace Maki.Sources.Tests;

public class RawkumaSourceTests
{
    private static RawkumaSource SourceFor(Dictionary<string, string> pages, out FakeHtmlFetcher fetcher, string? baseUrl = null)
    {
        fetcher = new FakeHtmlFetcher(pages);
        return new RawkumaSource(fetcher, baseUrl);
    }

    private static Dictionary<string, string> LibraryPage() =>
        new() { ["/library?q="] = FakeHttpClientFactory.Fixture("rawkuma-library.html") };

    private static Dictionary<string, string> SeriesPage() =>
        new() { ["/series/one-piece"] = FakeHttpClientFactory.Fixture("rawkuma-series.html") };

    private static SourceChapter ChapterOf(string id, string? url = null) =>
        new("rawkuma", "one-piece", id, "1193", 1193m, null, null, "ja", null, url);

    /// <summary>A page whose state holds one fetch, written the way Nuxt writes it.</summary>
    private static string NuxtPage(string fetch, string entries) =>
        "<html><body><script type=\"application/json\" id=\"__NUXT_DATA__\">[{\"data\":1},[\"ShallowReactive\",2],{\"k\":3}," +
        fetch + "," + entries + "]</script></body></html>";

    [Fact]
    public async Task Search_parses_slug_title_and_cover_and_skips_novels()
    {
        var source = SourceFor(LibraryPage(), out var fetcher);

        var result = Assert.Single(await source.SearchAsync("One Piece"));

        Assert.Equal("https://rawkuma.net/library?q=One%20Piece", Assert.Single(fetcher.Requested));
        Assert.Equal("one-piece", result.SourceSeriesId);
        Assert.Equal("One Piece", result.Title);
        Assert.Equal("https://rawkuma.net/series/one-piece", result.Url);
        Assert.Equal("https://cdn.rawkuma.com/cover/01a2ae0b-07d0-7f26-8d2b-550774f55930.jpg", result.CoverUrl);
    }

    [Fact]
    public async Task Search_covers_are_on_an_allowed_host_and_the_unrelated_rawkuma_com_is_not()
    {
        var source = SourceFor(LibraryPage(), out _);

        var result = Assert.Single(await source.SearchAsync("One Piece"));

        Assert.True(CoverHostPolicy.Allows(source, new Uri(result.CoverUrl!)));
        Assert.False(CoverHostPolicy.Allows(source, new Uri("https://rawkuma.com/cover.jpg")));
    }

    [Theory]
    [InlineData(55099564912, "pb8uwds")]
    [InlineData(35, "z")]
    [InlineData(36, "10")]
    public void ToBase36_matches_mangaupdates_slug_form(long value, string expected) =>
        Assert.Equal(expected, RawkumaSource.ToBase36(value));

    [Fact]
    public async Task GetSeries_parses_detail()
    {
        var source = SourceFor(SeriesPage(), out _);

        var detail = await source.GetSeriesAsync("one-piece");

        Assert.Equal("one-piece", detail.SourceSeriesId);
        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("https://rawkuma.net/series/one-piece", detail.Url);
        Assert.StartsWith("https://cdn.rawkuma.com/cover/", detail.CoverUrl);
        Assert.Equal("Ongoing", detail.Status);
        Assert.Contains("Monkey D. Luffy", detail.Description);
    }

    [Fact]
    public async Task GetExternalIds_turns_the_mangaupdates_number_into_its_slug()
    {
        var ids = await SourceFor(SeriesPage(), out _).GetExternalIdsAsync("one-piece");

        Assert.Equal("pb8uwds", Assert.Single(ids!).Value);
        Assert.Equal(ExternalIdService.MangaUpdates, ids!.Single().Key);
    }

    [Fact]
    public async Task ListChapters_parses_numbers_dates_and_language_normalized_ascending()
    {
        var source = SourceFor(SeriesPage(), out var fetcher);

        var chapters = await source.ListChaptersAsync("one-piece");

        Assert.Single(fetcher.Requested);
        Assert.Equal([1m, 2m, 1200m, 1201m, 1202m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Equal("ja", c.Language));
        var newest = chapters[^1];
        Assert.Equal("1202", newest.SourceChapterId);
        Assert.Equal("https://rawkuma.net/series/one-piece/chapter/1202", newest.Url);
        Assert.Equal(new DateTime(2026, 12, 20, 15, 38, 40, DateTimeKind.Utc), newest.ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_keeps_a_decimal_number_in_the_address()
    {
        var source = SourceFor(new()
        {
            ["/series/s"] = NuxtPage("""{"data":4,"message":9}""",
                """[5],{"id":6,"number":7,"publishedAt":8},447949,7.1,"2026-12-27T09:20:01.000Z","Chapter list" """)
        }, out _);

        var chapter = Assert.Single(await source.ListChaptersAsync("s"));

        Assert.Equal((7.1m, "7.1"), (chapter.Number, chapter.SourceChapterId));
        Assert.Equal("https://rawkuma.net/series/s/chapter/7.1", chapter.Url);
    }

    [Fact]
    public async Task ListChapters_reads_an_empty_chapter_list_as_empty()
    {
        var source = SourceFor(new() { ["/series/s"] = NuxtPage("""{"data":4,"message":5}""", """[],"Chapter list" """) }, out _);

        Assert.Empty(await source.ListChaptersAsync("s"));
    }

    [Fact]
    public async Task A_page_without_the_expected_data_throws_instead_of_reading_as_empty()
    {
        var other = SourceFor(new() { ["/series/s"] = NuxtPage("""{"data":4,"message":5}""", """[],"OK" """) }, out _);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ListChaptersAsync("s"));

        var plain = SourceFor(new() { ["rawkuma.net"] = "<html><body>Maintenance</body></html>" }, out _);
        await Assert.ThrowsAsync<SourceErrorException>(() => plain.SearchAsync("s"));
        await Assert.ThrowsAsync<SourceErrorException>(() => plain.ListChaptersAsync("s"));
    }

    [Fact]
    public async Task A_payload_that_points_at_itself_ends()
    {
        const string page = """<html><body><script id="__NUXT_DATA__">[["Reactive",0]]</script></body></html>""";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SourceFor(new() { ["/series/s"] = page }, out _).ListChaptersAsync("s"));
    }

    [Theory]
    [InlineData("1193", null, "https://rawkuma.net/series/one-piece/chapter/1193")]
    // Stored before the site was rebuilt; the old address redirects to the chapter.
    [InlineData("chapter-1193.407873", "https://rawkuma.net/manga/one-piece/chapter-1193.407873/",
        "https://rawkuma.net/manga/one-piece/chapter-1193.407873/")]
    public async Task GetPages_returns_every_image_in_order_for_new_and_old_chapter_ids(string id, string? url, string requested)
    {
        var source = SourceFor(new() { ["one-piece/chapter"] = FakeHttpClientFactory.Fixture("rawkuma-chapter.html") }, out var fetcher);

        var pages = await source.GetPagesAsync(ChapterOf(id, url));

        Assert.Equal(requested, Assert.Single(fetcher.Requested));
        Assert.Equal(
            Enumerable.Range(1, 3).Select(i => $"https://cdn.rawkuma.com/kuma/scr/o/one-piece-raw/1193/{i}.jpg"),
            pages.Pages.Select(p => p.Url));
        Assert.All(pages.Pages, p => Assert.Equal("https://rawkuma.net/", p.Headers!["Referer"]));
    }

    [Fact]
    public async Task A_configured_mirror_is_used_for_every_address()
    {
        var pages = SeriesPage();
        pages["/library?q="] = LibraryPage().Values.Single();
        pages["one-piece/chapter"] = FakeHttpClientFactory.Fixture("rawkuma-chapter.html");
        var source = SourceFor(pages, out var fetcher, "https://mirror.example");

        Assert.StartsWith("https://mirror.example/", Assert.Single(await source.SearchAsync("One Piece")).Url);
        var newest = (await source.ListChaptersAsync("one-piece"))[^1];
        Assert.StartsWith("https://mirror.example/", newest.Url);
        await source.GetPagesAsync(ChapterOf("chapter-1193.407873", "https://rawkuma.net/manga/one-piece/chapter-1193.407873/"));

        Assert.All(fetcher.Requested, url => Assert.StartsWith("https://mirror.example/", url));
    }

    [Fact]
    public async Task GetPages_throws_locked_when_no_images_are_present()
    {
        var source = SourceFor(new()
        {
            ["/chapter/1193"] = NuxtPage("""{"data":4}""", """{"images":5},[]""")
        }, out _);

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("1193")));
    }
}
