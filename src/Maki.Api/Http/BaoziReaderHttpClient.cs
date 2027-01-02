using System.Net;
using System.Net.Security;
using Maki.Core.Http;
using Maki.Sources.BaoziManhua;

namespace Maki.Api.Http;

public static class BaoziReaderHttpClient
{
    /// <summary>
    /// The client for the host Baozi's chapters are read from. Cloudflare refuses a connection there that
    /// resumes an earlier TLS session, so this one never does.
    /// </summary>
    public static void AddBaoziReaderClient(this IServiceCollection services) =>
        services.AddBrowserClient(BaoziManhuaSource.ReaderHttpClientName, "https://appcn.baozimh.com/")
            .ForSource("baozimanhua", proxy => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
                Proxy = proxy is null ? null : new WebProxy(proxy),
                UseProxy = true,
                SslOptions = new SslClientAuthenticationOptions { AllowTlsResume = false },
            })
            .RateLimited(RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2), TimeSpan.FromSeconds(30));
}
