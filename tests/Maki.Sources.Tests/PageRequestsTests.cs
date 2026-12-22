using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class PageRequestsTests
{
    [Fact]
    public void Skips_missing_urls_keeps_order_and_sends_the_site_root_as_referer()
    {
        var pages = new[] { "https://cdn.test/2.jpg", null, "", "https://cdn.test/1.jpg" }.ToPageRequests("https://site.test");

        Assert.Equal(["https://cdn.test/2.jpg", "https://cdn.test/1.jpg"], pages.Select(p => p.Url));
        Assert.All(pages, p => Assert.Equal("https://site.test/", Assert.Single(p.Headers!, h => h.Key == "Referer").Value));
    }

    [Fact]
    public void Without_a_base_url_no_headers_are_sent()
    {
        var page = Assert.Single(new[] { "", "https://cdn.test/1.jpg" }.ToPageRequests());

        Assert.Equal("https://cdn.test/1.jpg", page.Url);
        Assert.Null(page.Headers);
    }

    [Fact]
    public void No_urls_give_an_empty_list() => Assert.Empty(Array.Empty<string?>().ToPageRequests("https://site.test"));
}
