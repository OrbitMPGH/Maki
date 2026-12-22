using Maki.Core.Http;
using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class HtmlReadTests
{
    private static readonly AngleSharp.Html.Dom.IHtmlDocument Doc = HtmlRead.Parse(
        """<h1> Title </h1><p></p><img alt="a"><img src=" /b.jpg "><a href="">x</a>""");

    [Fact]
    public void TextOf_trims_and_tells_an_empty_match_from_no_match()
    {
        Assert.Equal("Title", Doc.TextOf("h1"));
        Assert.Equal("", Doc.TextOf("p"));
        Assert.Null(Doc.TextOf("h2"));
    }

    [Fact]
    public void AttrOf_reads_the_first_match_only_and_does_not_trim()
    {
        Assert.Null(Doc.AttrOf("img", "src"));
        Assert.Equal(" /b.jpg ", Doc.AttrOf("img[src]", "src"));
        Assert.Equal("", Doc.AttrOf("a", "href"));
        Assert.Null(Doc.AttrOf("video", "src"));
    }

    [Fact]
    public async Task GetDocumentAsync_lets_a_failed_fetch_through()
    {
        IHtmlFetcher fetcher = new ThrowingFetcher();
        await Assert.ThrowsAsync<HttpRequestException>(() => fetcher.GetDocumentAsync("https://x.test/", default));
    }

    [Fact]
    public async Task GetDocumentAsync_passes_the_callers_token_to_the_fetch_and_the_parse()
    {
        var fetcher = new TokenIgnoringFetcher();
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.GetDocumentAsync("https://x.test/", cancelled));
        Assert.Equal(cancelled, fetcher.Received);
    }

    private sealed class TokenIgnoringFetcher : IHtmlFetcher
    {
        public CancellationToken Received { get; private set; }

        public Task<string> GetHtmlAsync(string url, CancellationToken ct = default)
        {
            Received = ct;
            return Task.FromResult("<p>x</p>");
        }

        public Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingFetcher : IHtmlFetcher
    {
        public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) =>
            throw new HttpRequestException("503");

        public Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
