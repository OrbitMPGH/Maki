namespace Maki.Core.Tests;
public class PageDownloaderRateLimitTests {
    private sealed class StubHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(responder()); }
    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler); }
    private static PageDownloader DownloaderReturning(Func<HttpResponseMessage> responder) => new(new StubFactory(new StubHandler(responder)), new FakeCooldown(), TimeProvider.System, NullLogger<PageDownloader>.Instance);
    private static ChapterPages OnePage() => new([new PageRequest("https://example.test/page/1.jpg")]);
    [Fact] public async Task Throws_RateLimitException_On_429_With_RetryAfter_Delta() {
        var downloader = DownloaderReturning(() => { var r = new HttpResponseMessage(TooManyRequests); r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(Secs(42)); return r; });
        var dir = Combine(GetTempPath(), "maki-pd-" + Guid.NewGuid().ToString("N"));
        try { var ex = await ThrowsAsync<RateLimitException>(() => downloader.DownloadAsync(OnePage(), "fake", dir)); Equal(Secs(42), ex.RetryAfter); }
        finally { Directory.Delete(dir, recursive: true); }
    }
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    [Fact] public async Task RetryAfter_Date_Counts_From_The_Injected_Clock_And_Never_Goes_Negative() {
        var now = UtcOff(2026, 10, 9, 12, 0, 0);
        var dir = Combine(GetTempPath(), "maki-pd-" + Guid.NewGuid().ToString("N"));
        try {
            foreach (var (date, expected) in new[] { (now.AddSeconds(30), Secs(30)), (now.AddMinutes(-5), TimeSpan.Zero) }) {
                var downloader = new PageDownloader(new StubFactory(new StubHandler(() => { var r = new HttpResponseMessage(TooManyRequests); r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(date); return r; })), new FakeCooldown(), new FixedClock(now), NullLogger<PageDownloader>.Instance);
                var ex = await ThrowsAsync<RateLimitException>(() => downloader.DownloadAsync(OnePage(), "fake", dir));
                Equal(expected, ex.RetryAfter);
            }
        } finally { Directory.Delete(dir, recursive: true); }
    }
    [Theory] [InlineData("https://cdn.test/a/001.png", ".png")]
    [InlineData("https://cdn.test/a/001.WEBP?x=1", ".WEBP")]
    [InlineData("https://cdn.test/image.php?id=7", ".jpg")]
    [InlineData("https://cdn.test/a/001", ".jpg")]
    public void Page_files_keep_only_image_extensions(string url, string expected) => Equal(expected, PageDownloader.ExtensionFor(url));
    [Fact] public async Task Throws_RateLimitException_On_503_Without_RetryAfter() {
        var downloader = DownloaderReturning(() => new HttpResponseMessage(ServiceUnavailable));
        var dir = Combine(GetTempPath(), "maki-pd-" + Guid.NewGuid().ToString("N"));
        try { var ex = await ThrowsAsync<RateLimitException>(() => downloader.DownloadAsync(OnePage(), "fake", dir)); Null(ex.RetryAfter); }
        finally { Directory.Delete(dir, recursive: true); }
    }
    [Fact] public async Task Ordinary_404_Throws_HttpRequestException_Not_RateLimit() {
        var downloader = DownloaderReturning(() => new HttpResponseMessage(NotFound));
        var dir = Combine(GetTempPath(), "maki-pd-" + Guid.NewGuid().ToString("N"));
        try { await ThrowsAsync<HttpRequestException>(() => downloader.DownloadAsync(OnePage(), "fake", dir)); }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
