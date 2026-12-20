using System.Net.Http.Headers;
namespace Maki.Core.Tests;
public class MalTrackerRateLimitTests {
    private sealed class RecordingHandler : HttpMessageHandler {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<HttpRequestMessage> Requests { get; } = [];
        public RecordingHandler Then(Func<HttpResponseMessage> respond) { _responses.Enqueue(respond); return this; }
        public RecordingHandler Then(HttpStatusCode status, string json) => Then(() => new HttpResponseMessage(status) { Content = new StringContent(json, UTF8, "application/json"), });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Requests.Add(request); return FromResult(_responses.Count > 0 ? _responses.Dequeue()() : new HttpResponseMessage(InternalServerError)); }
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Settings : IAppSettings { public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null); public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask; }
    private sealed class TokenStore : IScrobbleTokenStore {
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => Task.FromResult<ScrobbleToken?>(new ScrobbleToken { UserId = userId, Service = service, AccessToken = "token", ExpiresAt = DateTime.UtcNow.AddDays(1), });
        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) => CompletedTask;
        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) => CompletedTask;
    }
    private readonly List<TimeSpan> _waits = [];
    private MalTracker Build(RecordingHandler handler) => new(new Factory(handler), new Settings(), new TokenStore(), new ScrobbleTrackerOptions("https://anilist.test/graphql", "https://anilist.test/oauth", "https://mal.test", "https://mal.test/oauth", "https://mangabaka.test", "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth"), NullLogger<MalTracker>.Instance) {
        Delay = (wait, _) => { _waits.Add(wait); return CompletedTask; },
    };
    private const string MangaJson = """{"id":1,"title":"Test"}""";
    private static HttpResponseMessage TooManyRequests(TimeSpan? retryAfter) {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is { } delta) { response.Headers.RetryAfter = new RetryConditionHeaderValue(delta); }
        return response;
    }
    private static HttpResponseMessage TooManyRequestsAt(DateTimeOffset retryAfterDate) { var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests); response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfterDate); return response; }
    [Fact] public async Task A_short_Retry_After_is_waited_out_and_then_retried() {
        var handler = new RecordingHandler().Then(() => TooManyRequests(Ms(1))).Then(OK, MangaJson);
        var result = await Build(handler).GetEntryAsync(userId: 1, remoteId: "1");
        Equal("Test", result.Title);
        Equal(2, handler.Requests.Count);
        Equal(Ms(1), Single(_waits));
    }
    [Fact] public async Task No_Retry_After_falls_back_to_a_short_fixed_wait() {
        var handler = new RecordingHandler().Then(() => TooManyRequests(null)).Then(OK, MangaJson);
        var result = await Build(handler).GetEntryAsync(userId: 1, remoteId: "1");
        Equal("Test", result.Title);
        Equal(2, handler.Requests.Count);
        InRange(Single(_waits), Secs(1), Secs(30));
    }
    [Fact] public async Task A_Retry_After_date_already_in_the_past_does_not_wait_forever() {
        var handler = new RecordingHandler().Then(() => TooManyRequestsAt(DateTimeOffset.UtcNow.AddSeconds(-30))).Then(OK, MangaJson);
        var result = await Build(handler).GetEntryAsync(userId: 1, remoteId: "1");
        Equal("Test", result.Title);
        Equal(2, handler.Requests.Count);
        Equal(TimeSpan.Zero, Single(_waits));
    }
    [Fact]
    public async Task A_Retry_After_beyond_the_cap_throws_immediately_without_retrying() { var handler = new RecordingHandler().Then(() => TooManyRequests(Secs(31))); await ThrowsAsync<TrackerUnreachableException>(() => Build(handler).GetEntryAsync(userId: 1, remoteId: "1")); Single(handler.Requests); Empty(_waits); }
}
