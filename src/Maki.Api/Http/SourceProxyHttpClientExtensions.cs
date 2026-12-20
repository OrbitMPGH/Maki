using Microsoft.Extensions.Http;

namespace Maki.Api.Http;

public static class SourceProxyHttpClientExtensions {
    public static IHttpClientBuilder RoutesByProxy(this IHttpClientBuilder builder, Func<Uri?, HttpMessageHandler>? build = null) =>
        builder.ConfigurePrimaryHttpMessageHandler(() => new ProxyRoutingHandler(build ?? ProxyRoutingHandler.DefaultBuild))
            .SetHandlerLifetime(ProxyRoutingHandler.HandlerLifetime);
    public static IHttpClientBuilder ForSource(this IHttpClientBuilder builder, string sourceName, Func<Uri?, HttpMessageHandler>? build = null) {
        builder.RoutesByProxy(build);

        builder.Services.Configure<HttpClientFactoryOptions>(builder.Name, options =>
            options.HttpMessageHandlerBuilderActions.Add(handlers =>
                handlers.AdditionalHandlers.Insert(0, new SourceProxyTagHandler(handlers.Services.GetRequiredService<ISourceProxyResolver>(), sourceName))));
        return builder;
    }
}
