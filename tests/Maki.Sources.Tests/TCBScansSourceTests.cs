using Maki.Sources.TCBScans;

namespace Maki.Sources.Tests;

public class TCBScansSourceTests
{
    private static TCBScansSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    [Fact]
    public async Task ListChapters_parses_numbers_from_the_series_page()
    {
        const string html =
            """
            <html><body>
            <a href="/chapters/7991/one-piece-chapter-1187">Chapter 1187</a>
            <a href="/chapters/7991/one-piece-chapter-1186">Chapter 1186</a>
            </body></html>
            """;

        var chapters = await SourceFor(new() { ["mangas/"] = html }).ListChaptersAsync("5/one-piece");

        Assert.Equal(2, chapters.Count);
        Assert.Equal(1186m, chapters[0].Number);
        Assert.Equal(1187m, chapters[1].Number);
        Assert.All(chapters, c => Assert.Equal("en", c.Language));
    }

    [Fact]
    public async Task ListChapters_keeps_distinct_unnumbered_specials()
    {
        const string html =
            """
            <html><body>
            <a href="/chapters/7991/one-piece-oneshot">Oneshot</a>
            <a href="/chapters/7991/one-piece-extra">Extra</a>
            </body></html>
            """;

        var chapters = await SourceFor(new() { ["mangas/"] = html }).ListChaptersAsync("5/one-piece");

        Assert.Equal(2, chapters.Count);
        Assert.Contains(chapters, c => c.Title == "Oneshot");
        Assert.Contains(chapters, c => c.Title == "Extra");
        Assert.All(chapters, c => Assert.Null(c.Number));
    }

    [Fact]
    public async Task Search_throws_when_the_catalog_page_lists_no_series()
    {
        var source = SourceFor(new() { ["projects"] = "<html><body>Just a moment...</body></html>" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("one piece"));
    }

    [Fact]
    public async Task ListChapters_splits_the_heading_from_the_chapter_title()
    {
        const string html =
            """
            <html><body>
            <a href="/chapters/8018/one-piece-chapter-1203">
                <div class="text-lg font-bold">One Piece  Chapter 1203</div>
                <div class="text-gray-500">Heroic Steps Vol. 2</div>
            </a>
            <a href="/chapters/8/one-piece-chapter-8">
                <div class="text-lg font-bold">One Piece  Chapter 8</div>
                <div class="text-gray-500"></div>
            </a>
            <a href="/chapters/9/one-piece-extra">
                <div class="text-lg font-bold">One Piece Extra</div>
                <div class="text-gray-500">Party</div>
            </a>
            </body></html>
            """;

        var chapters = await SourceFor(new() { ["mangas/"] = html }).ListChaptersAsync("5/one-piece");

        Assert.Equal([null, 8m, 1203m], chapters.Select(c => c.Number));
        Assert.Equal("Heroic Steps Vol. 2", chapters[2].Title);
        Assert.Equal("One Piece  Chapter 1203", chapters[2].NumberRaw);
        Assert.Null(chapters[2].Volume);
        Assert.Null(chapters[1].Title);

        // Unnumbered chapters are told apart by title, so theirs stays the whole text of the row.
        Assert.StartsWith("One Piece Extra", chapters[0].Title);
        Assert.EndsWith("Party", chapters[0].Title);
    }

    [Fact]
    public async Task Search_and_GetSeries_read_the_cover()
    {
        var source = SourceFor(new()
        {
            ["projects"] = """
                <div><a href="/mangas/5/one-piece"><img src="https://cdn.onepiecechapters.com/file/op.png"></a></div>
                <div><a class="font-bold" href="/mangas/5/one-piece">One Piece</a></div>
                """,
            ["mangas/5"] = """
                <img src="/logo.png"><div class="order-1"><img src="https://cdn.onepiecechapters.com/file/op.png"><h1>One Piece </h1></div>
                """
        });

        var hit = Assert.Single(await source.SearchAsync("one piece"));

        Assert.Equal("One Piece", hit.Title);
        Assert.Equal("https://cdn.onepiecechapters.com/file/op.png", hit.CoverUrl);
        Assert.Equal(hit.CoverUrl, (await source.GetSeriesAsync("5/one-piece")).CoverUrl);
        Assert.Contains("onepiecechapters.com", source.CoverHosts);
    }
}
