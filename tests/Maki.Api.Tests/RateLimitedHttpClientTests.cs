using System.Net;
using System.Net.Http.Headers;
using Maki.Api.Http;
using Maki.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

public class RateLimitedHttpClientTests
{
    private sealed class StalledBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) =>
            await Task.Delay(Timeout.Infinite, ct);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TooManyRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StalledBody() };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_429_with_a_stalled_body_reaches_the_cooldown_with_its_retry_interval()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("src")
            .ConfigurePrimaryHttpMessageHandler(() => new TooManyRequests())
            .RateLimited(RateLimitingHandler.TokenBucket(10, TimeSpan.FromSeconds(1)), TimeSpan.FromSeconds(5));
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("src");

        var send = client.GetAsync("http://example.test/page");
        var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(3)));

        Assert.Same(send, finished);
        var e = await Assert.ThrowsAsync<RateLimitException>(() => send);
        Assert.Equal(TimeSpan.FromSeconds(42), e.RetryAfter);
    }
}
