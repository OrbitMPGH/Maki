using Maki.Sources.MangaTube;
namespace Maki.Sources.Tests;
public class MangaTubeSourceTests {
    private static MangaTubeSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    [Fact] public async Task Search_maps_hits_to_series_results() {
        var source = SourceFor(new() { ["quick-search"] = Fix("mangatube-search.json") });
        var results = await source.SearchAsync("one piece");
        Equal(9, results.Count);
        Contains(results, r => r.SourceSeriesId == "one_piece" && r.Title == "One Piece");
        var onePiece = results.Single(r => r.SourceSeriesId == "one_piece");
        Equal("https://manga-tube.me/series/one_piece", onePiece.Url);
        NotNull(onePiece.CoverUrl);
    }
    [Fact] public async Task GetSeries_reads_title_status_and_cover() {
        var source = SourceFor(new() { ["api/manga/one_piece"] = Fix("mangatube-series.json") });
        var detail = await source.GetSeriesAsync("one_piece");
        Equal("One Piece", detail.Title);
        Equal("https://manga-tube.me/series/one_piece", detail.Url);
        Null(detail.Status);
        NotNull(detail.CoverUrl);
        NotNull(detail.Description);
    }
    [Fact] public async Task ListChapters_parses_numbers_language_and_dates_and_normalizes_ascending() {
        var source = SourceFor(new() { ["one_piece/chapters"] = Fix("mangatube-chapters.json") });
        var chapters = await source.ListChaptersAsync("one_piece");
        Equal(5, chapters.Count);
        Equal([1189m, 1190m, 1191m, 1192m, 1193m], chapters.Select(c => c.Number));
        All(chapters, c => Equal("de", c.Language));
        All(chapters, c => Equal("mangatube", c.SourceName));
        All(chapters, c => NotNull(c.Title));
        var first = chapters.Single(c => c.Number == 1193m);
        Equal("19830", first.SourceChapterId);
        Equal("Ich arbeite noch daran", first.Title);
        Equal("https://manga-tube.me/series/one_piece/read/19830", first.Url);
        Equal(Utc(2026, 9, 13, 10, 53, 6), first.ReleaseDate);
    }
    [Fact] public async Task ListChapters_drops_hidden_and_unpublished_rows_and_handles_subnumbers() {
        const string body = """
        {
            "success": true,
            "data": {
                "chapters": [
                    { "id": 1, "number": 5, "subNumber": 0, "volume": 0, "name": "Visible", "hidden": false, "published": true, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 2, "number": 6, "subNumber": 0, "volume": 0, "name": "Hidden", "hidden": true, "published": true, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 3, "number": 7, "subNumber": 0, "volume": 0, "name": "Unpublished", "hidden": false, "published": false, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 4, "number": 5, "subNumber": 1, "volume": 2, "name": "", "hidden": false, "published": true, "publishedAt": "2026-01-01 00:00:00" }
                ]
            }
        }
        """;
        var source = SourceFor(new() { ["edge_series/chapters"] = body });
        var chapters = await source.ListChaptersAsync("edge_series");
        Equal(2, chapters.Count);
        DoesNotContain(chapters, c => c.SourceChapterId is "2" or "3");
        var subChapter = chapters.Single(c => c.SourceChapterId == "4");
        Equal(5.1m, subChapter.Number);
        Equal(2, subChapter.Volume);
        Null(subChapter.Title);
    }
    [Fact] public async Task ListChapters_treats_a_licence_check_401_as_zero_chapters() {
        var handler = new StatusCodeHandler(Unauthorized, Fix("mangatube-chapters-licensed.json"));
        var licensedSource = new MangaTubeSource(new SingleHandlerFactory(handler));
        Empty(await licensedSource.ListChaptersAsync("solo_leveling"));
    }
    [Fact] public async Task ListChapters_surfaces_a_429_as_a_rate_limit() {
        var handler = new StatusCodeHandler(TooManyRequests, """{"success":false,"error":["too-many-requests"]}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        var ex = await ThrowsAsync<HttpRequestException>(() => source.ListChaptersAsync("one_piece"));
        True(RateLimitDetector.IsRateLimit(ex, out _));
    }
    [Fact] public async Task ListChapters_throws_when_data_chapters_is_missing() {
        var source = SourceFor(new() { ["one_piece/chapters"] = """{"success":true,"data":{}}""" });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("one_piece"));
    }
    [Fact] public async Task GetSeries_and_Search_throw_on_a_rate_limit_status() {
        var handler = new StatusCodeHandler(ServiceUnavailable, """{"success":false}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        var seriesEx = await ThrowsAsync<HttpRequestException>(() => source.GetSeriesAsync("one_piece"));
        var searchEx = await ThrowsAsync<HttpRequestException>(() => source.SearchAsync("one piece"));
        True(RateLimitDetector.IsRateLimit(seriesEx, out _));
        True(RateLimitDetector.IsRateLimit(searchEx, out _));
    }
    [Fact] public async Task GetPages_throws_a_rate_limit_rather_than_ChapterLocked_on_429() {
        var handler = new StatusCodeHandler(TooManyRequests, """{"success":false}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        var ex = await ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(new SourceChapter("mangatube", "one_piece", "19830", "1193", 1193m, null, "Ch. 1193", "de", null)));
        True(RateLimitDetector.IsRateLimit(ex, out _));
    }
    [Fact] public async Task GetPages_orders_by_page_number_and_sets_referer() {
        var source = SourceFor(new() { ["one_piece/chapter/19830"] = Fix("mangatube-pages.json") });
        var pages = await source.GetPagesAsync(new SourceChapter("mangatube", "one_piece", "19830", "1193", 1193m, null, "Ich arbeite noch daran", "de", null));
        Equal(16, pages.Pages.Count);
        Equal("https://a.mtcdn.org/m/4-one_piece/7cc60240-7d4f-4ad4-a808-ecabd3805b0f/processed/001_Q6NCQI.png", pages.Pages[0].Url);
        Equal("https://a.mtcdn.org/m/4-one_piece/7cc60240-7d4f-4ad4-a808-ecabd3805b0f/processed/016_vaBf7B.png", pages.Pages[^1].Url);
        All(pages.Pages, p => Equal("https://manga-tube.me/", p.Headers!["Referer"]));
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_when_the_chapter_is_licence_restricted() {
        var handler = new StatusCodeHandler(Unauthorized, """{"success":false,"error":["licence-check"]}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("mangatube", "solo_leveling", "1", "1", 1m, null, "Ch. 1", "de", null)));
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_instead_of_returning_an_empty_list() {
        const string body = """{"success":true,"data":{"chapter":{"pages":[]}}}""";
        var source = SourceFor(new() { ["chapter/1"] = body });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("mangatube", "some_series", "1", "1", 1m, null, "Ch. 1", "de", null)));
    }
    [Theory] [InlineData("https://manga-tube.me/series/one_piece", "one_piece")]
    [InlineData("https://manga-tube.me/series/one_piece/", "one_piece")]
    [InlineData("https://manga-tube.me/series/one_piece/read/19830/1", null)]
    [InlineData("https://manga-tube.me/api/manga/one_piece", null)]
    [InlineData("https://example.com/series/one_piece", null)]
    public void ResolveSeriesIdFromUrl_accepts_only_bare_series_pages(string url, string? expected) { ISource source = SourceFor([]); Equal(expected, source.ResolveSeriesIdFromUrl(new Uri(url))); }
    [Fact] public async Task Session_solves_the_arithmetic_challenge_once_and_reuses_the_pass() {
        var handler = new ChallengeHandler(challengeHtml: Fix("mangatube-challenge.html"), realResponsesByPathSubstring: new() { ["one_piece/chapters"] = Fix("mangatube-chapters.json"), ["api/manga/one_piece"] = Fix("mangatube-series.json"), });
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        var detail = await source.GetSeriesAsync("one_piece");
        var chapters = await source.ListChaptersAsync("one_piece");
        Equal("One Piece", detail.Title);
        Equal(5, chapters.Count);
        Equal(1, handler.ShellFetches);
        Equal(1, handler.SolveAttempts);
        True(source.ChallengeState.Solved);
        Equal("-476", handler.LastSolutionSubmitted);
    }
    [Fact] public async Task Session_re_solves_when_the_server_rejects_an_unexpired_pass() {
        var handler = new ChallengeHandler(challengeHtml: Fix("mangatube-challenge.html"), realResponsesByPathSubstring: new() { ["api/manga/one_piece"] = Fix("mangatube-series.json"), });
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));
        await source.GetSeriesAsync("one_piece");
        handler.RevokeCurrentPass();
        var detail = await source.GetSeriesAsync("one_piece");
        Equal("One Piece", detail.Title);
        Equal(2, handler.SolveAttempts);
    }
    [Fact] public void Solve_divides_and_formats_like_JavaScript_Number_toString() { var solution = MangaTubeSession.Solve(new MangaTubeChallenge("ea", "1c7", "a", "token")); Equal("0.5142857142857142", solution); }
    [Fact] public void Solve_multiplies_and_formats_integral_results_without_a_decimal_point() { var solution = MangaTubeSession.Solve(new MangaTubeChallenge("4f", "379", "b", "token")); Equal("70231", solution); }
    [Fact] public void Solve_adds() { var solution = MangaTubeSession.Solve(new MangaTubeChallenge("d2", "2ae", "d", "token")); Equal("896", solution); }
    [Fact] public void ParseChallenge_reads_the_shell_page_markers() { var challenge = MangaTubeSession.ParseChallenge(Fix("mangatube-challenge.html")); Equal("d2", challenge.Arg1); Equal("2ae", challenge.Arg2); Equal("c", challenge.Arg3); Equal(64, challenge.Token.Length); }
    private sealed class StatusCodeHandler(HttpStatusCode status, string body) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, UTF8, "application/json") });
    }
    private sealed class ChallengeHandler(string challengeHtml, Dictionary<string, string> realResponsesByPathSubstring) : HttpMessageHandler {
        private string? _passCookie;
        public int ShellFetches { get; private set; }
        public int SolveAttempts { get; private set; }
        public string? LastSolutionSubmitted { get; private set; }
        public void RevokeCurrentPass() => _passCookie = null;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/") {
                SolveAttempts++;
                LastSolutionSubmitted = request.Headers.GetValues("x-challange-arg4").Single();
                _passCookie = $"__mtbpass=4102444800000:solved-{SolveAttempts}";
                var response = new HttpResponseMessage(OK) {
                    Content = new StringContent("""{"responseCode":0}""", UTF8, "application/json")
                };
                response.Headers.TryAddWithoutValidation("Set-Cookie", $"{_passCookie}; HttpOnly; path=/");
                return FromResult(response);
            }
            if (request.Method == HttpMethod.Get && path == "/") {
                ShellFetches++;
                return FromResult(new HttpResponseMessage(OK) { Content = new StringContent(challengeHtml) });
            }
            var hasPass = _passCookie is not null && request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Any(c => c.Contains(_passCookie, Ordinal));
            if (!hasPass) {
                return FromResult(new HttpResponseMessage(OK) { Content = new StringContent(challengeHtml) });
            }
            foreach (var (substring, body) in realResponsesByPathSubstring) {
                if (path.Contains(substring, OrdinalIgnoreCase) || request.RequestUri!.ToString().Contains(substring, OrdinalIgnoreCase)) {
                    return FromResult(new HttpResponseMessage(OK) { Content = new StringContent(body, UTF8, "application/json") });
                }
            }
            return FromResult(new HttpResponseMessage(NotFound) { Content = new StringContent($"No fixture for {path}") });
        }
    }
    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://manga-tube.me/") };
    }
    [Fact] public void A_release_time_in_the_skipped_spring_hour_is_read_as_the_hour_after() { Equal(Utc(2026, 3, 29, 1, 30, 0), MangaTubeSource.ParseReleaseDate("2026-03-29 02:30:00")); }
}
