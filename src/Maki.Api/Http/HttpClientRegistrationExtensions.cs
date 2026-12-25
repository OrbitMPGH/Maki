using System.Threading.RateLimiting;
using Maki.Core.Http;
using Maki.Sources.Common;

namespace Maki.Api.Http;

/// <summary>The named HTTP clients <c>Program.cs</c> registers many of with the same shape.</summary>
public static class HttpClientRegistrationExtensions
{
    public const string RepositoryUserAgent = "Maki/1.0 (+https://github.com/OrbitMPGH/Maki)";
    public const string UserAgent = "Maki/1.0 (+https://github.com/Maki)";

    /// <summary>
    /// A client for one large download. A caller that streams the body has this timeout only until the
    /// headers arrive; <c>StallTimeoutStream</c> or its own deadline covers the rest.
    /// </summary>
    public static IHttpClientBuilder AddDownloadClient(this IServiceCollection services, string name, int timeoutMinutes = 30) =>
        services.AddHttpClient(name, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(RepositoryUserAgent);
            client.Timeout = TimeSpan.FromMinutes(timeoutMinutes);
        });

    /// <summary>
    /// A client for user-triggered, cached lookups beside a series: one request per <paramref name="period"/>
    /// after a burst of three.
    /// </summary>
    public static IHttpClientBuilder AddReviewClient(
        this IServiceCollection services, string name, string baseUrl, string userAgent, TimeSpan period, string? accept = null)
    {
        var limiter = RateLimitingHandler.TokenBucket(1, period, burst: 3);
        return services.AddHttpClient(name, client =>
            {
                client.BaseAddress = new Uri(baseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
                if (accept is not null)
                {
                    client.DefaultRequestHeaders.Accept.ParseAdd(accept);
                }

                client.Timeout = TimeSpan.FromSeconds(20);
            })
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
    }

    /// <summary>
    /// A client one source uses for its site or API: a browser user agent, the source's proxy route and
    /// its rate limit, with 30 seconds per request once it holds a permit.
    /// </summary>
    /// <param name="baseUrl">Null when the source only calls absolute URLs.</param>
    /// <param name="configure">Headers beyond the user agent and <paramref name="referer"/>.</param>
    public static IHttpClientBuilder AddSourceClient(
        this IServiceCollection services, string name, string source, string? baseUrl, RateLimiter limiter,
        string? referer = null, Action<HttpClient>? configure = null, int timeoutSeconds = 30) =>
        services.AddBrowserClient(name, baseUrl, referer, configure)
            .ForSource(source)
            .RateLimited(limiter, TimeSpan.FromSeconds(timeoutSeconds));

    /// <summary>
    /// <see cref="AddSourceClient"/> for URLs the scraped site chose, page images above all: it only
    /// connects to public addresses, checking every redirect (SSRF).
    /// </summary>
    public static IHttpClientBuilder AddSourceImageClient(
        this IServiceCollection services, string name, string source, RateLimiter limiter, int timeoutSeconds = 30) =>
        services.AddBrowserClient(name)
            .ForSource(source, PublicAddressGuard.CreateManualRedirectHandler)
            .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
            .RateLimited(limiter, TimeSpan.FromSeconds(timeoutSeconds));

    /// <summary>A client that sends a browser's user agent, with no handlers of its own yet.</summary>
    public static IHttpClientBuilder AddBrowserClient(
        this IServiceCollection services, string name, string? baseUrl = null, string? referer = null, Action<HttpClient>? configure = null) =>
        services.AddHttpClient(name, client =>
        {
            if (baseUrl is not null)
            {
                client.BaseAddress = new Uri(baseUrl);
            }

            client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent.Value);
            if (referer is not null)
            {
                client.DefaultRequestHeaders.Referrer = new Uri(referer);
            }

            configure?.Invoke(client);
        });
}
