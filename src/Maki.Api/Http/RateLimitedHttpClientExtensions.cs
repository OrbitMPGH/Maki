using System.Threading.RateLimiting;
using Maki.Core.Http;

namespace Maki.Api.Http;

// Outer timeout caps queue wait; inner timeout times the request+body after acquiring a permit,
// with RateLimitDetectingHandler inside so 429/503 headers trigger cooldown before body buffering.
public static class RateLimitedHttpClientExtensions
{
    public static readonly TimeSpan QueueTimeout = TimeSpan.FromMinutes(10);

    public static IHttpClientBuilder RateLimited(
        this IHttpClientBuilder builder, RateLimiter limiter, TimeSpan requestTimeout, bool treat503AsRateLimit = true) =>
        builder.RateLimited(() => new RateLimitingHandler(limiter), requestTimeout, treat503AsRateLimit);

    public static IHttpClientBuilder RateLimited(
        this IHttpClientBuilder builder, Func<DelegatingHandler> limiter, TimeSpan requestTimeout, bool treat503AsRateLimit = true) =>
        builder
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(QueueTimeout))
            .AddHttpMessageHandler(limiter)
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(requestTimeout, bufferBody: true))
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler(treat503AsRateLimit));
}
