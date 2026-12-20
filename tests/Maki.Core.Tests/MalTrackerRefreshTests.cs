namespace Maki.Core.Tests;
public class MalTrackerRefreshTests {
    private sealed class Handler : HttpMessageHandler {
        private readonly HashSet<string> _spent = [];
        private int _issued;
        public int TokenCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", Ordinal)) {
                Interlocked.Increment(ref TokenCalls);
                var form = await request.Content!.ReadAsStringAsync(ct);
                await Task.Delay(100, ct);
                lock (_spent) {
                    if (!_spent.Add(form)) {
                        return new HttpResponseMessage(BadRequest) {
                            Content = new StringContent("""{"error":"invalid_grant"}"""),
                        };
                    }
                    _issued++;
                }
                return Json($$"""{"access_token":"fresh{{_issued}}","refresh_token":"refresh{{_issued}}","expires_in":2678400}""");
            }
            return Json("""{"id":1,"title":"Test"}""");
        }
        private static HttpResponseMessage Json(string body) => new(OK) { Content = new StringContent(body, UTF8, "application/json"), };
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Settings : IAppSettings { public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>("x"); public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask; }
    private sealed class TokenStore : IScrobbleTokenStore {
        private ScrobbleToken? _token;
        public TokenStore(ScrobbleToken token) => _token = token;
        public ScrobbleToken? Current => _token;
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => FromResult(_token is null ? null : Copy(_token));
        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) { _token = Copy(token); return CompletedTask; }
        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) { _token = null; return CompletedTask; }
        private static ScrobbleToken Copy(ScrobbleToken t) => new() { UserId = t.UserId, Service = t.Service, AccessToken = t.AccessToken, RefreshToken = t.RefreshToken, ExpiresAt = t.ExpiresAt, Username = t.Username, };
    }
    [Fact] public async Task Two_concurrent_refreshes_spend_the_refresh_token_once_and_keep_the_connection() {
        const int userId = 91_001;
        var handler = new Handler();
        var store = new TokenStore(new ScrobbleToken { UserId = userId, Service = "mal", AccessToken = "stale", RefreshToken = "refresh0", ExpiresAt = DateTime.UtcNow.AddMinutes(5), });
        var tracker = new MalTracker(new Factory(handler), new Settings(), store, new ScrobbleTrackerOptions("https://anilist.test/graphql", "https://anilist.test/oauth", "https://mal.test", "https://mal.test/oauth", "https://mangabaka.test", "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth"), NullLogger<MalTracker>.Instance);
        await WhenAll(tracker.GetEntryAsync(userId, "1"), tracker.GetEntryAsync(userId, "1"));
        Equal(1, handler.TokenCalls);
        NotNull(store.Current);
        Equal("fresh1", store.Current!.AccessToken);
        Equal("refresh1", store.Current.RefreshToken);
    }
    private sealed class StatusHandler(HttpStatusCode tokenStatus) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("/token", Ordinal) ? tokenStatus : OK) { Content = new StringContent("""{"id":1,"title":"Test"}""", UTF8, "application/json"), });
    }
    [Theory] [InlineData(ServiceUnavailable, 91_002, true)]
    [InlineData(TooManyRequests, 91_003, true)]
    [InlineData(BadRequest, 91_004, false)]
    public async Task A_failed_refresh_drops_the_token_only_when_the_refresh_token_is_refused(HttpStatusCode status, int userId, bool kept) {
        var store = new TokenStore(new ScrobbleToken { UserId = userId, Service = "mal", AccessToken = "stale", RefreshToken = "refresh0", ExpiresAt = DateTime.UtcNow.AddMinutes(5), });
        var tracker = new MalTracker(new Factory(new StatusHandler(status)), new Settings(), store, new ScrobbleTrackerOptions("https://anilist.test/graphql", "https://anilist.test/oauth", "https://mal.test", "https://mal.test/oauth", "https://mangabaka.test", "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth"), NullLogger<MalTracker>.Instance);
        await ThrowsAnyAsync<TrackerException>(() => tracker.GetEntryAsync(userId, "1"));
        Equal(kept, store.Current is not null);
    }
}
