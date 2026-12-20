namespace Maki.Core.Tests;
public class ChallengeAwareFetcherTests {
    private const string Target = "https://example.test/wp-admin/admin-ajax.php";
    private static readonly Dictionary<string, string> Mature = new() { ["toonily-mature"] = "1" };
    private sealed class Handler : HttpMessageHandler {
        public Func<HttpRequestMessage, HttpResponseMessage> OnTarget { get; set; } =
            _ => new HttpResponseMessage(OK) { Content = new StringContent("<html>direct</html>") };
        public List<HttpRequestMessage> TargetRequests { get; } = [];
        public List<string> TargetBodies { get; } = [];
        public List<JsonDocument> FlarePayloads { get; } = [];
        public int FlareStatus { get; set; } = 200;
        public string FlareCookies { get; set; } =
            """[{"name":"cf_clearance","value":"abc"},{"name":"toonily-mature","value":"1"}]""";
        public Func<int, Task>? FlareGate { get; set; }
        public int MaxFlareInFlight;
        private int _flareInFlight;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (request.RequestUri!.AbsoluteUri.EndsWith("/v1", Ordinal)) {
                var inFlight = Interlocked.Increment(ref _flareInFlight);
                try {
                    var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    lock (FlarePayloads) { MaxFlareInFlight = Math.Max(MaxFlareInFlight, inFlight); FlarePayloads.Add(payload); }
                    if (FlareGate is { } gate) { await gate(inFlight).WaitAsync(ct); }
                    var solution = $$"""{"status":"ok","solution":{"status":{{FlareStatus}},"response":"<html>solved</html>","userAgent":"FlareUA","cookies":"""
                        + FlareCookies + "}}";
                    return new HttpResponseMessage(OK) { Content = new StringContent(solution, UTF8, "application/json") };
                } finally { Interlocked.Decrement(ref _flareInFlight); }
            }
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (TargetRequests) { TargetRequests.Add(request); TargetBodies.Add(body); }
            return OnTarget(request);
        }
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Settings(string? flareUrl) : IAppSettings { public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(key == SettingKeys.FlareSolverrUrl ? flareUrl : null); public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask; }
    private static (ChallengeAwareFetcher Fetcher, Handler Handler) Build(string? flareUrl = "http://flare.test:8191") {
        var handler = new Handler();
        var factory = new Factory(handler);
        var fetcher = new ChallengeAwareFetcher(factory, new FlareSolverrClient(factory), new Settings(flareUrl), NullLogger<ChallengeAwareFetcher>.Instance);
        return (fetcher, handler);
    }
    [Fact] public async Task Direct_post_sends_form_body_and_request_cookies() {
        var (fetcher, handler) = Build();
        var html = await fetcher.FetchAsync(new HtmlFetchRequest(Target, Mature, "action=search&q=x"));
        Equal("<html>direct</html>", html);
        var sent = Single(handler.TargetRequests);
        Equal(HttpMethod.Post, sent.Method);
        Equal("application/x-www-form-urlencoded", sent.Content!.Headers.ContentType!.MediaType);
        Equal("action=search&q=x", handler.TargetBodies[0]);
        Equal("toonily-mature=1", sent.Headers.GetValues("Cookie").Single());
        Empty(handler.FlarePayloads);
    }
    [Fact] public async Task Plain_get_stays_a_get_without_cookie_header() { var (fetcher, handler) = Build(); await fetcher.GetHtmlAsync(Target); var sent = Single(handler.TargetRequests); Equal(HttpMethod.Get, sent.Method); Null(sent.Content); False(sent.Headers.Contains("Cookie")); }
    [Fact] public async Task Challenge_hands_form_body_and_cookies_to_flaresolverr_as_request_post() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(Forbidden);
        var html = await fetcher.FetchAsync(new HtmlFetchRequest(Target, Mature, "action=search&q=x"));
        Equal("<html>solved</html>", html);
        var payload = Single(handler.FlarePayloads).RootElement;
        Equal("request.post", payload.GetProperty("cmd").GetString());
        Equal(Target, payload.GetProperty("url").GetString());
        Equal("action=search&q=x", payload.GetProperty("postData").GetString());
        var cookie = Single(payload.GetProperty("cookies").EnumerateArray());
        Equal("toonily-mature", cookie.GetProperty("name").GetString());
        Equal("1", cookie.GetProperty("value").GetString());
    }
    [Fact] public async Task Challenge_on_a_plain_get_sends_request_get_without_post_or_cookie_keys() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(ServiceUnavailable);
        await fetcher.GetHtmlAsync(Target);
        var payload = Single(handler.FlarePayloads).RootElement;
        Equal("request.get", payload.GetProperty("cmd").GetString());
        False(payload.TryGetProperty("postData", out _));
        False(payload.TryGetProperty("cookies", out _));
    }
    [Fact] public async Task Solved_session_cookies_are_merged_under_the_request_cookies_on_the_next_direct_call() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(Forbidden);
        await fetcher.GetHtmlAsync(Target);
        handler.OnTarget = _ => new HttpResponseMessage(OK) { Content = new StringContent("<html>ok</html>") };
        await fetcher.FetchAsync(new HtmlFetchRequest(Target, new Dictionary<string, string> { ["toonily-mature"] = "2" }));
        var second = handler.TargetRequests[^1];
        var cookies = second.Headers.GetValues("Cookie").Single().Split("; ");
        Contains("cf_clearance=abc", cookies);
        Contains("toonily-mature=2", cookies);
        DoesNotContain("toonily-mature=1", cookies);
        Equal("FlareUA", second.Headers.UserAgent.ToString());
    }
    [Fact] public async Task Unchallenged_fetch_works_without_a_flaresolverr_url() { var (fetcher, handler) = Build(flareUrl: null); Equal("<html>direct</html>", await fetcher.GetHtmlAsync(Target)); Empty(handler.FlarePayloads); }
    [Fact] public async Task Challenge_without_a_flaresolverr_url_throws_instead_of_returning_the_shell() { var (fetcher, handler) = Build(flareUrl: null); handler.OnTarget = _ => new HttpResponseMessage(Forbidden); await ThrowsAnyAsync<InvalidOperationException>(() => fetcher.FetchAsync(new HtmlFetchRequest(Target, Mature, "a=b"))); }
    private static HttpResponseMessage Ok(string body) => new(OK) { Content = new StringContent(body) };
    [Theory] [InlineData(NotFound)]
    [InlineData(InternalServerError)]
    public async Task A_non_challenge_error_status_is_rethrown_without_flaresolverr(HttpStatusCode status) {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(status);
        var ex = await ThrowsAsync<HttpRequestException>(() => fetcher.GetHtmlAsync(Target));
        Equal(status, ex.StatusCode);
        Empty(handler.FlarePayloads);
    }
    [Fact] public async Task A_transport_error_is_rethrown_without_flaresolverr() { var (fetcher, handler) = Build(); handler.OnTarget = _ => throw new HttpRequestException("connection refused"); await ThrowsAsync<HttpRequestException>(() => fetcher.GetHtmlAsync(Target)); Empty(handler.FlarePayloads); }
    [Fact] public async Task A_challenge_body_on_a_200_goes_to_flaresolverr() { var (fetcher, handler) = Build(); handler.OnTarget = _ => Ok("<html><head><title>Just a moment...</title></head></html>"); Equal("<html>solved</html>", await fetcher.GetHtmlAsync(Target)); Single(handler.FlarePayloads); }
    [Fact] public async Task A_cf_mitigated_challenge_header_goes_to_flaresolverr() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => { var response = Ok("<html>looks fine</html>"); response.Headers.Add("cf-mitigated", "challenge"); return response; };
        Equal("<html>solved</html>", await fetcher.GetHtmlAsync(Target));
        Single(handler.FlarePayloads);
    }
    [Fact] public async Task A_healthy_page_carrying_the_js_detections_script_is_not_a_challenge() {
        var (fetcher, handler) = Build();
        const string page = """<html><body>results</body><script src="/cdn-cgi/challenge-platform/scripts/jsd/main.js"></script></html>""";
        handler.OnTarget = _ => Ok(page);
        Equal(page, await fetcher.GetHtmlAsync(Target));
        Empty(handler.FlarePayloads);
    }
    [Fact] public async Task A_flaresolverr_error_status_throws_instead_of_returning_the_page() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(Forbidden);
        handler.FlareStatus = 404;
        var ex = await ThrowsAsync<HttpRequestException>(() => fetcher.GetHtmlAsync(Target));
        Equal(NotFound, ex.StatusCode);
    }
    [Fact] public async Task A_404_keeps_the_cached_clearance_for_the_next_call() {
        var (fetcher, handler) = Build();
        handler.OnTarget = _ => new HttpResponseMessage(Forbidden);
        await fetcher.GetHtmlAsync(Target);
        handler.OnTarget = _ => new HttpResponseMessage(NotFound);
        await ThrowsAsync<HttpRequestException>(() => fetcher.GetHtmlAsync(Target));
        handler.OnTarget = _ => Ok("<html>ok</html>");
        Equal("<html>ok</html>", await fetcher.GetHtmlAsync(Target));
        Contains("cf_clearance=abc", handler.TargetRequests[^1].Headers.GetValues("Cookie").Single());
        Single(handler.FlarePayloads);
    }
    [Fact] public async Task Duplicate_cookie_names_prefer_the_one_scoped_to_the_target_host() {
        var (fetcher, handler) = Build();
        handler.FlareCookies = """
            [{"name":"cf_clearance","value":"right","domain":".example.test"},
             {"name":"cf_clearance","value":"wrong","domain":".elsewhere.test"},
             {"name":"consent","value":"old","domain":"example.test"},
             {"name":"consent","value":"new","domain":".example.test"}]
            """;
        var session = await fetcher.GetBrowserSessionAsync(Target, Maki.Core.Http.Proxy.ProxyRoute.Direct);
        Equal("right", session.Cookies["cf_clearance"]);
        Equal("new", session.Cookies["consent"]);
    }
    [Fact] public async Task Concurrent_fetches_on_a_cold_host_share_one_solve() {
        var (fetcher, handler) = Build();
        var challenged = 0;
        var allChallenged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.FlareGate = _ => allChallenged.Task;
        handler.OnTarget = request => {
            if (request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Single().Contains("cf_clearance")) { return Ok("<html>ok</html>"); }
            if (Interlocked.Increment(ref challenged) == 6) { allChallenged.TrySetResult(); }
            return new HttpResponseMessage(Forbidden);
        };
        var results = await WhenAll(Enumerable.Range(0, 6).Select(_ => fetcher.GetHtmlAsync(Target))).WaitAsync(Secs(10));
        Single(handler.FlarePayloads);
        Equal(5, results.Count(r => r == "<html>ok</html>"));
    }
    [Fact] public async Task Flaresolverr_runs_at_most_two_solves_at_once() {
        var (fetcher, handler) = Build();
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.FlareGate = inFlight => {
            if (inFlight >= 2) { two.TrySetResult(); }
            return two.Task;
        };
        handler.OnTarget = _ => new HttpResponseMessage(Forbidden);
        await WhenAll(Enumerable.Range(0, 5).Select(i => fetcher.GetHtmlAsync($"https://host{i}.test/"))).WaitAsync(Secs(10));
        Equal(5, handler.FlarePayloads.Count);
        Equal(2, handler.MaxFlareInFlight);
    }
    private sealed class FixedRoutes(ProxyRoute route) : ISourceProxyResolver {
        public List<string> Asked { get; } = [];
        public Task<ProxyRoute> ResolveAsync(string sourceName, CancellationToken ct = default) { Asked.Add(sourceName); return FromResult(route); }
    }
    private static readonly ProxyRoute Lan = ProxyRoute.Via(new Uri("http://192.168.1.20:3128"));
    private static (ChallengeAwareFetcher Fetcher, Handler Handler) BuildRouted(ProxyRoute route) {
        var handler = new Handler();
        var factory = new Factory(handler);
        var fetcher = new ChallengeAwareFetcher(factory, new FlareSolverrClient(factory), new Settings("http://flare.test:8191"), NullLogger<ChallengeAwareFetcher>.Instance, new FixedRoutes(route));
        return (fetcher, handler);
    }
    private static HttpResponseMessage ChallengeUntilCookie(HttpRequestMessage request) => request.Headers.Contains("Cookie") ? new HttpResponseMessage(OK) { Content = new StringContent("<html>direct</html>") }
            : new HttpResponseMessage(Forbidden) { Content = new StringContent("blocked") };
    [Fact] public async Task A_bound_fetcher_sends_its_route_to_the_site_and_to_flaresolverr() {
        var (fetcher, handler) = BuildRouted(Lan);
        handler.OnTarget = ChallengeUntilCookie;
        var bound = fetcher.For("mangafire");
        Equal("<html>solved</html>", await bound.GetHtmlAsync(Target));
        Equal("<html>direct</html>", await bound.GetHtmlAsync(Target));
        All(handler.TargetRequests, request => Equal(Lan, ProxyRoute.Of(request)));
        var payload = Single(handler.FlarePayloads).RootElement;
        Equal("http://192.168.1.20:3128", payload.GetProperty("proxy").GetProperty("url").GetString());
    }
    [Fact] public async Task An_unrouted_fetch_sends_no_proxy_to_flaresolverr() {
        var (fetcher, handler) = Build();
        handler.OnTarget = ChallengeUntilCookie;
        await fetcher.GetHtmlAsync(Target);
        False(Single(handler.FlarePayloads).RootElement.TryGetProperty("proxy", out _));
        All(handler.TargetRequests, request => True(ProxyRoute.Of(request).IsDirect));
    }
    [Fact] public async Task Clearance_earned_through_one_route_is_never_sent_through_another() {
        var (fetcher, handler) = Build();
        handler.OnTarget = ChallengeUntilCookie;
        await fetcher.FetchAsync(new HtmlFetchRequest(Target, Route: Lan));
        handler.TargetRequests.Clear();
        await fetcher.FetchAsync(new HtmlFetchRequest(Target));
        False(handler.TargetRequests[0].Headers.Contains("Cookie"));
        Equal(2, handler.FlarePayloads.Count);
        DoesNotContain("Cookie", fetcher.SessionHeadersFor("example.test", "https://example.test/", Lan).Keys);
        Contains("Cookie", fetcher.SessionHeadersFor("example.test", "https://example.test/", ProxyRoute.Direct).Keys);
    }
    [Fact] public async Task Invalidating_a_routed_session_drops_exactly_that_session() {
        var (fetcher, handler) = Build();
        handler.OnTarget = ChallengeUntilCookie;
        await fetcher.GetBrowserSessionAsync(Target, Lan);
        Contains("Cookie", fetcher.SessionHeadersFor("example.test", "r", Lan).Keys);
        fetcher.InvalidateSession("example.test", Lan);
        DoesNotContain("Cookie", fetcher.SessionHeadersFor("example.test", "r", Lan).Keys);
        await fetcher.GetBrowserSessionAsync(Target, Lan);
        Equal(2, handler.FlarePayloads.Count);
    }
}
