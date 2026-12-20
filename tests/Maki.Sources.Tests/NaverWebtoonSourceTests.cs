using Maki.Sources.NaverWebtoon;
namespace Maki.Sources.Tests;
public class NaverWebtoonSourceTests {
    [Fact] public async Task SearchAsync_ParsesIdAndTitle() {
        var source = new NaverWebtoonSource(Http(new() { ["api/search/webtoon"] = Fix("naverwebtoon-search.json"), }));
        var results = await source.SearchAsync("화산귀환");
        var hit = Single(results);
        Equal("769209", hit.SourceSeriesId);
        Equal("화산귀환", hit.Title);
        Equal("https://comic.naver.com/webtoon/list?titleId=769209", hit.Url);
        Contains("thumbnail_IMAG21", hit.CoverUrl);
    }
    [Fact] public async Task SearchAsync_DropsAdultHits() {
        var source = new NaverWebtoonSource(Http(new() { ["api/search/webtoon"] = Fix("naverwebtoon-search-adult.json"), }));
        var results = await source.SearchAsync("복수");
        Equal(9, results.Count);
        DoesNotContain(results, r => r.SourceSeriesId == "852164");
    }
    [Fact] public async Task GetSeriesAsync_MapsOngoingStatus() {
        var source = new NaverWebtoonSource(Http(new() { ["api/article/list/info"] = Fix("naverwebtoon-info.json"), }));
        var detail = await source.GetSeriesAsync("769209");
        Equal("화산귀환", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://comic.naver.com/webtoon/list?titleId=769209", detail.Url);
        Contains("thumbnail_IMAG21", detail.CoverUrl);
    }
    [Fact] public async Task ListChaptersAsync_WalksPagesAndFiltersLockedChapters() {
        var source = new NaverWebtoonSource(Http(new() { ["api/article/list?titleId=769209&page=1"] = Fix("naverwebtoon-list-1.json"), ["api/article/list?titleId=769209&page=2"] = Fix("naverwebtoon-list-last.json"), }));
        var chapters = await source.ListChaptersAsync("769209");
        Equal(22, chapters.Count);
        All(chapters, c => Equal("ko", c.Language));
        Contains(chapters, c => c.Number == 1);
        Contains(chapters, c => c.Number == 182);
        DoesNotContain(chapters, c => c.Number is >= 183 and <= 187);
        var ch182 = Single(chapters, c => c.Number == 182);
        Equal("182", ch182.SourceChapterId);
        Equal("176화", ch182.Title);
        Equal(Utc(2026, 9, 21, 15, 0, 0), ch182.ReleaseDate);
        Equal("https://comic.naver.com/webtoon/detail?titleId=769209&no=182", ch182.Url);
    }
    [Fact] public async Task ListChaptersAsync_AdultTitle_ThrowsInvalidOperation() { var source = new NaverWebtoonSource(new UnauthorizedHttpClientFactory()); await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("852164")); }
    [Fact] public async Task GetPagesAsync_ReturnsAllPagesWithReferer() {
        var source = new NaverWebtoonSource(Http(new() { ["webtoon/detail?titleId=769209&no=182"] = Fix("naverwebtoon-detail.html"), }));
        var chapter = new SourceChapter("naverwebtoon", "769209", "182", "182", 182, null, "176화", "ko", null, "https://comic.naver.com/webtoon/detail?titleId=769209&no=182");
        var pages = await source.GetPagesAsync(chapter);
        Equal(104, pages.Pages.Count);
        All(pages.Pages, p => Equal("https://comic.naver.com/", p.Headers?["Referer"]));
        StartsWith("https://image-comic.pstatic.net/", pages.Pages[0].Url);
    }
    [Fact] public async Task GetPagesAsync_LockedChapter_ThrowsChapterLocked() {
        var handler = new FixedFinalUriHandler(new Uri("https://fixture.test/webtoon/list?titleId=769209"));
        var source = new NaverWebtoonSource(new SingleHandlerHttpClientFactory(handler));
        var chapter = new SourceChapter("naverwebtoon", "769209", "187", "187", 187, null, "181화", "ko", null, null);
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
    [Fact] public async Task GetPagesAsync_AdultChapter_ThrowsInvalidOperation() {
        var handler = new FixedFinalUriHandler(new Uri("https://nid.naver.com/nidlogin.login"));
        var source = new NaverWebtoonSource(new SingleHandlerHttpClientFactory(handler));
        var chapter = new SourceChapter("naverwebtoon", "852164", "1", "1", 1, null, null, "ko", null, null);
        await ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(chapter));
    }
    private class FixedFinalUriHandler(Uri finalUri) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(OK) { RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUri), Content = new StringContent(string.Empty) });
    }
    private class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(handler) { BaseAddress = new Uri("https://fixture.test/") };
    }
    private class UnauthorizedHandler : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(Unauthorized)); }
    private class UnauthorizedHttpClientFactory : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(new UnauthorizedHandler()) { BaseAddress = new Uri("https://fixture.test/") };
    }
}
