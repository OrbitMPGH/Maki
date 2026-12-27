using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Maki.Api.Services;
using Maki.Core.Sources;

namespace Maki.Api.Tests;

/// <summary>
/// Every download failure used to be stored as <c>error.download.unexpected</c> with no detail, so a
/// MANGA Plus "Invalid user" answer read as "Failed" in Activity with nothing to say why.
/// </summary>
public class DownloadFailureReasonTests
{
    [Fact]
    public void A_site_error_body_keeps_the_sites_own_words() =>
        Assert.Equal(
            (DownloadFailureReason.SourceError, "Invalid user: Invalid user access(11302)"),
            DownloadFailureReason.Classify(new SourceErrorException("Invalid user: Invalid user access(11302)")));

    [Fact]
    public void A_block_page_where_the_site_answers_with_data_counts_against_the_source() =>
        Assert.Equal(DownloadFailureReason.SourceError,
            DownloadFailureReason.Classify(new System.Text.Json.JsonException("'<' is an invalid start of a value")).Key);

    [Fact]
    public void A_placeholder_chapter_is_its_own_reason_and_names_the_error_page() =>
        Assert.Equal(
            (DownloadFailureReason.GhostChapter, "HTTP 403, 5051 B, 10/20"),
            DownloadFailureReason.Classify(new Maki.Core.Download.GhostChapterException(
                new Maki.Core.Download.PageFailure(403, 5051), 10, 20,
                new HttpRequestException("boom", null, HttpStatusCode.Forbidden))));

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, DownloadFailureReason.SourceRejected, "HTTP 403")]
    [InlineData(HttpStatusCode.BadGateway, DownloadFailureReason.SourceError, "HTTP 502")]
    public void An_http_status_names_the_status(HttpStatusCode status, string key, string detail) =>
        Assert.Equal((key, detail),
            DownloadFailureReason.Classify(new HttpRequestException("boom", null, status)));

    [Fact]
    public void A_connection_failure_is_a_network_failure_and_says_what_broke()
    {
        var ssl = new HttpRequestException(
            "The SSL connection could not be established, see inner exception.",
            new AuthenticationException("The remote certificate is invalid"));

        Assert.Equal((DownloadFailureReason.Network, "The remote certificate is invalid"),
            DownloadFailureReason.Classify(ssl));
        Assert.Equal(DownloadFailureReason.Network,
            DownloadFailureReason.Classify(new HttpRequestException("refused", new SocketException())).Key);
        Assert.Equal(DownloadFailureReason.Network,
            DownloadFailureReason.Classify(new TaskCanceledException("HttpClient.Timeout of 60 seconds elapsing")).Key);
    }

    /// <summary>A Playwright navigation timeout was a TimeoutException; PuppeteerSharp wraps the timeout
    /// and Chromium's network errors in a NavigationException, and a selector wait throws its own.</summary>
    [Fact]
    public void A_browser_navigation_timeout_or_network_error_is_a_network_failure()
    {
        var timeout = new PuppeteerSharp.NavigationException(
            "Navigation timeout of 45000 ms exceeded", new TimeoutException("Navigation timeout of 45000 ms exceeded"));

        Assert.Equal((DownloadFailureReason.Network, "Navigation timeout of 45000 ms exceeded"),
            DownloadFailureReason.Classify(timeout));
        Assert.Equal(DownloadFailureReason.Network,
            DownloadFailureReason.Classify(new PuppeteerSharp.NavigationException("net::ERR_CONNECTION_RESET", "https://mangafire.to/")).Key);
        Assert.Equal(DownloadFailureReason.Network,
            DownloadFailureReason.Classify(new PuppeteerSharp.WaitTaskTimeoutException("Waiting for selector `.x` failed: timeout 8000ms exceeded")).Key);
    }

    [Fact]
    public void A_browser_navigation_that_failed_for_another_reason_stays_unexpected() =>
        Assert.Equal(DownloadFailureReason.Unexpected,
            DownloadFailureReason.Classify(new PuppeteerSharp.NavigationException(
                "Protocol error", new PuppeteerSharp.TargetClosedException("Target closed", "gone"))).Key);

    [Fact]
    public void A_write_failure_is_a_disk_failure() =>
        Assert.Equal(DownloadFailureReason.Disk,
            DownloadFailureReason.Classify(new IOException("No space left on device")).Key);

    [Fact]
    public void A_chapter_no_source_lists_says_what_each_source_answered()
    {
        var (key, detail) = DownloadFailureReason.Classify(new ChapterUnavailableException(
            ChapterUnavailableException.NotListed, "Chapter 3 unavailable on all sources (mangaplus: chapter not listed)"));

        Assert.Equal("error.download.notListed", key);
        Assert.Contains("mangaplus: chapter not listed", detail);
    }

    [Fact]
    public void Anything_else_is_unexpected_and_carries_its_message()
    {
        var (key, detail) = DownloadFailureReason.Classify(new InvalidOperationException(new string('x', 400)));

        Assert.Equal(DownloadFailureReason.Unexpected, key);
        Assert.Equal(303, detail!.Length);
    }

    [Theory]
    [InlineData(Maki.Core.Http.Proxy.SourceProxyFailure.Unreachable)]
    public void A_proxy_failure_is_the_proxy_not_the_site(Maki.Core.Http.Proxy.SourceProxyFailure failure)
    {
        var inner = new HttpRequestException("Connection refused", null, HttpStatusCode.BadGateway);
        var (key, detail) = DownloadFailureReason.Classify(
            new Maki.Core.Http.Proxy.SourceProxyException("mangafire", failure, inner, "Could not go through the proxy http://192.168.1.20:3128"));

        Assert.Equal(DownloadFailureReason.Proxy, key);
        Assert.Contains("192.168.1.20:3128", detail);
        Assert.True(SourceFailover.CountsAgainstSource(key));
    }
}
