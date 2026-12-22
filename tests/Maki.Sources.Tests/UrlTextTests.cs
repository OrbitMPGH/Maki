using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class UrlTextTests
{
    [Theory]
    [InlineData("https://site.test/manga/one-piece/?page=2#top", "one-piece")]
    [InlineData("/manga/one-piece/", "one-piece")]
    [InlineData("/Manga/one-piece/chapter-1", "one-piece/chapter-1")]
    [InlineData("/manga/", null)]
    [InlineData("/manga//", null)]
    [InlineData("/novel/one-piece", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void PathAfter_reads_absolute_and_relative_hrefs(string? href, string? expected) =>
        Assert.Equal(expected, UrlText.PathAfter(href, "/manga/"));

    [Theory]
    [InlineData("https://site.test/manga/one-piece/", "one-piece")]
    [InlineData("https://www.site.test/manga/one-piece", "one-piece")]
    [InlineData("https://site.test/manga/one-piece/chapter-1", null)]
    [InlineData("https://site.test/manga/", null)]
    [InlineData("https://other.test/manga/one-piece", null)]
    public void OnlySegmentAfter_resolves_a_series_url_but_not_a_chapter_url(string url, string? expected) =>
        Assert.Equal(expected, UrlText.OnlySegmentAfter(new Uri(url), "https://site.test", "/manga/"));
}
