using System.Threading.RateLimiting;
using Maki.Core.Http;

namespace Maki.Api.Http;

/// <summary>
/// Rate limits a source client without letting the wait for a permit spend the request's time
/// budget. <see cref="HttpClient.Timeout"/> would cover the queue too, so the client gets none: an
/// outer <see cref="RequestTimeoutHandler"/> caps the queue, and an inner one times each request,
/// body included, once it holds a permit. The <see cref="RateLimitDetectingHandler"/> sits inside
/// that timer so a 429 or 503 reaches the cooldown from its headers, before any body is buffered.
/// </summary>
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
