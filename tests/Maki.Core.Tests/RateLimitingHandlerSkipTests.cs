namespace Maki.Core.Tests;
public class RateLimitingHandlerSkipTests {
    private sealed class Ok : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(OK)); }
    [Fact] public async Task A_request_marked_skip_does_not_wait_for_a_permit() {
        var limiter = new System.Threading.RateLimiting.ConcurrencyLimiter(new System.Threading.RateLimiting.ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 10, });
        using var held = await limiter.AcquireAsync(1);
        using var client = new HttpClient(new RateLimitingHandler(limiter) { InnerHandler = new Ok() });
        var queued = client.GetAsync("http://lan.test/a");
        using var probe = new HttpRequestMessage(HttpMethod.Get, "http://lan.test/b");
        probe.Options.Set(RateLimitingHandler.Skip, true);
        using var answered = await client.SendAsync(probe).WaitAsync(Secs(5));
        Equal(OK, answered.StatusCode);
        False(queued.IsCompleted);
        held.Dispose();
        (await queued.WaitAsync(Secs(5))).Dispose();
    }
}
