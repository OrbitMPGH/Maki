using Maki.Core.Http;
using Maki.Sources.Madokami;

namespace Maki.Api.Http;

public static class MadokamiHttpClients
{
    /// <summary>
    /// Madokami's three clients: HTML pages, the site's reader, and archives. They share one rate limit and
    /// one cap on open requests. The archive client streams the body (<c>RateLimited</c> buffers it under a
    /// 30 s deadline), bounded by a headers deadline here and an idle deadline in the source.
    /// </summary>
    public static void AddMadokamiClients(this IServiceCollection services)
    {
        const string baseUrl = "https://manga.madokami.al/";
        var limiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
        var open = new SemaphoreSlim(MadokamiSource.MaxOpenRequests);
        var openArchives = new SemaphoreSlim(MadokamiSource.MaxOpenArchives);

        services.AddBrowserClient(MadokamiSource.HttpClientName, baseUrl)
            .ForSource(MadokamiSource.SourceName)
            .AddHttpMessageHandler(() => new OpenRequestLimitHandler(open))
            .RateLimited(limiter, TimeSpan.FromSeconds(30));
        services.AddBrowserClient(MadokamiSource.ArchiveHttpClientName, baseUrl,
                configure: client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ForSource(MadokamiSource.SourceName)
            // The archive's own cap comes first, so one waiting for it holds none of the shared places.
            .AddHttpMessageHandler(() => new OpenRequestLimitHandler(openArchives))
            .AddHttpMessageHandler(() => new OpenRequestLimitHandler(open))
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(RateLimitedHttpClientExtensions.QueueTimeout))
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter))
            .AddHttpMessageHandler(() => new RequestTimeoutHandler(TimeSpan.FromSeconds(60)))
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler());
        services.AddBrowserClient(MadokamiSource.ReaderHttpClientName, baseUrl)
            .ForSource(MadokamiSource.SourceName, proxy =>
            {
                var handler = PublicAddressGuard.CreateManualRedirectHandler(proxy);
                handler.UseCookies = false;
                return handler;
            })
            .AddHttpMessageHandler(() => new OpenRequestLimitHandler(open))
            .RateLimited(limiter, TimeSpan.FromSeconds(30));
    }
}
