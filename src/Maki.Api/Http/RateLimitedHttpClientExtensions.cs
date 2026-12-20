using System.Threading.RateLimiting;

namespace Maki.Api.Http;

public static class RateLimitedHttpClientExtensions {
    public static readonly TimeSpan QueueTimeout = Mins(10);
    public static IHttpClientBuilder RateLimited(this IHttpClientBuilder builder, RateLimiter limiter, TimeSpan requestTimeout, bool treat503AsRateLimit = true) =>
        builder.RateLimited(() => new RateLimitingHandler(limiter), requestTimeout, treat503AsRateLimit);
    public static IHttpClientBuilder RateLimited(
        this IHttpClientBuilder builder, Func<DelegatingHandler> limiter, TimeSpan requestTimeout, bool treat503AsRateLimit = true) =>
        builder.ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(QueueTimeout))
            .AddHttpMessageHandler(limiter)
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(requestTimeout, bufferBody: true))
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler(treat503AsRateLimit));
}
