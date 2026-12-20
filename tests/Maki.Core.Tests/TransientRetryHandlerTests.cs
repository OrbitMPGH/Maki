namespace Maki.Core.Tests;
public class TransientRetryHandlerTests {
    private sealed class ScriptedHandler(params Func<HttpResponseMessage>[] script) : HttpMessageHandler {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { var step = script[Math.Min(Calls, script.Length - 1)]; Calls++; return FromResult(step()); }
    }
    private static Func<HttpResponseMessage> Status(HttpStatusCode status) => () => new HttpResponseMessage(status);
    private static Func<HttpResponseMessage> Throws() => () => throw new HttpRequestException("connection refused");
    private static (HttpClient Client, ScriptedHandler Inner) Build(params Func<HttpResponseMessage>[] script) {
        var inner = new ScriptedHandler(script);
        var retry = new TransientRetryHandler(maxAttempts: 3, baseDelay: Ms(1)) { InnerHandler = inner, };
        return (new HttpClient(retry), inner);
    }
    [Fact] public async Task Retries_Until_Success_And_Returns_It() { var (client, inner) = Build(Throws(), Status(InternalServerError), Status(OK)); var response = await client.GetAsync("https://example.test/x"); Equal(OK, response.StatusCode); Equal(3, inner.Calls); }
    [Fact] public async Task Gives_Up_After_MaxAttempts_And_Returns_Last_Response() { var (client, inner) = Build(Status(BadGateway)); var response = await client.GetAsync("https://example.test/x"); Equal(BadGateway, response.StatusCode); Equal(3, inner.Calls); }
    [Theory] [InlineData(SourceProxyFailure.Rejected, 1)]
    [InlineData(SourceProxyFailure.Unreachable, 3)]
    public async Task Retries_a_proxy_failure_only_when_the_proxy_did_not_answer(SourceProxyFailure failure, int calls) { var (client, inner) = Build(() => throw new SourceProxyException("example", failure, null, "proxy")); await ThrowsAsync<SourceProxyException>(() => client.GetAsync("https://example.test/x")); Equal(calls, inner.Calls); }
    [Fact] public async Task Rethrows_When_Every_Attempt_Throws() { var (client, inner) = Build(Throws()); await ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://example.test/x")); Equal(3, inner.Calls); }
    [Fact] public async Task Does_Not_Retry_A_Blocked_Destination() { var (client, inner) = Build(() => throw new HttpRequestException("connect", new BlockedDestinationException("private"))); await ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://example.test/x")); Equal(1, inner.Calls); }
    [Fact] public async Task Does_Not_Retry_Success() { var (client, inner) = Build(Status(OK)); await client.GetAsync("https://example.test/x"); Equal(1, inner.Calls); }
    [Theory] [InlineData(NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Does_Not_Retry_Permanent_Failures(HttpStatusCode status) { var (client, inner) = Build(Status(status)); await client.GetAsync("https://example.test/x"); Equal(1, inner.Calls); }
    [Theory] [InlineData(TooManyRequests)]
    [InlineData(ServiceUnavailable)]
    public async Task Does_Not_Retry_Rate_Limits(HttpStatusCode status) { var (client, inner) = Build(Status(status)); await client.GetAsync("https://example.test/x"); Equal(1, inner.Calls); }
    [Fact] public async Task Does_Not_Retry_Post() { var (client, inner) = Build(Status(InternalServerError)); await client.PostAsync("https://example.test/x", new StringContent("body")); Equal(1, inner.Calls); }
    [Fact] public async Task Does_Not_Retry_When_Caller_Cancels() {
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedHandler(() => throw new OperationCanceledException(cts.Token));
        var retry = new TransientRetryHandler(maxAttempts: 3, baseDelay: Ms(1)) { InnerHandler = inner, };
        var client = new HttpClient(retry);
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("https://example.test/x", cts.Token));
        Equal(1, inner.Calls);
    }
}
