using Maki.Core.Http.Proxy;
using Microsoft.Extensions.Http;

namespace Maki.Api.Http;

// Routes source-facing clients through ProxyRoutingHandler. Non-source clients never opt in.
public static class SourceProxyHttpClientExtensions
{
    public static IHttpClientBuilder RoutesByProxy(this IHttpClientBuilder builder, Func<Uri?, HttpMessageHandler>? build = null) =>
        builder.ConfigurePrimaryHttpMessageHandler(() => new ProxyRoutingHandler(build ?? ProxyRoutingHandler.DefaultBuild))
            .SetHandlerLifetime(ProxyRoutingHandler.HandlerLifetime);

    public static IHttpClientBuilder ForSource(this IHttpClientBuilder builder, string sourceName, Func<Uri?, HttpMessageHandler>? build = null)
    {
        builder.RoutesByProxy(build);
        // Tag handler goes outermost so guard and rate-limit handlers below it see the route.
        builder.Services.Configure<HttpClientFactoryOptions>(builder.Name, options =>
            options.HttpMessageHandlerBuilderActions.Add(handlers =>
                handlers.AdditionalHandlers.Insert(0, new SourceProxyTagHandler(
                    handlers.Services.GetRequiredService<ISourceProxyResolver>(), sourceName))));
        return builder;
    }
}
