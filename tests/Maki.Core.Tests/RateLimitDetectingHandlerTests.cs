namespace Maki.Core.Tests;
public class RateLimitDetectingHandlerTests {
    private sealed class StubHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(responder()); }
    private static HttpClient ClientReturning(Func<HttpResponseMessage> responder, bool treat503AsRateLimit = true) => new(new RateLimitDetectingHandler(treat503AsRateLimit) { InnerHandler = new StubHandler(responder) });
    private static Task<HttpResponseMessage> Get(HttpClient client) => client.GetAsync("https://example.test/search?q=x");
    [Fact] public async Task Throws_On_429_Carrying_RetryAfter() {
        var client = ClientReturning(() => { var r = new HttpResponseMessage(TooManyRequests); r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(Secs(30)); return r; });
        var ex = await ThrowsAsync<RateLimitException>(() => Get(client));
        Equal(Secs(30), ex.RetryAfter);
        Contains("example.test", ex.Message);
    }
    [Fact] public async Task Throws_On_503_By_Default() { var client = ClientReturning(() => new HttpResponseMessage(ServiceUnavailable)); var ex = await ThrowsAsync<RateLimitException>(() => Get(client)); Null(ex.RetryAfter); }
    [Fact] public async Task Passes_503_Through_When_Challenge_Aware() { var client = ClientReturning(() => new HttpResponseMessage(ServiceUnavailable), treat503AsRateLimit: false); var response = await Get(client); Equal(ServiceUnavailable, response.StatusCode); }
    [Fact] public async Task Still_Throws_On_429_When_Challenge_Aware() { var client = ClientReturning(() => new HttpResponseMessage(TooManyRequests), treat503AsRateLimit: false); await ThrowsAsync<RateLimitException>(() => Get(client)); }
    [Theory] [InlineData(OK)]
    [InlineData(InternalServerError)]
    public async Task Leaves_Other_Statuses_Alone(HttpStatusCode status) { var client = ClientReturning(() => new HttpResponseMessage(status)); var response = await Get(client); Equal(status, response.StatusCode); }
}
