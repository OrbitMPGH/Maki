using Maki.Api.Http;
using Maki.Core.Http.Proxy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Maki.Api.Tests;

/// <summary>
/// A routed client keeps its handler, and every route's pool in it, for <see cref="ProxyRoutingHandler.HandlerLifetime"/>
/// rather than the factory's two minutes, which closed every connection twice in a chapter batch.
/// </summary>
public class SourceProxyHandlerLifetimeTests
{
    [Fact]
    public void Routed_and_single_source_clients_keep_their_handler_for_the_routing_lifetime()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("shared").RoutesByProxy();
        services.AddHttpClient("one-source").ForSource("mangadex");
        services.AddHttpClient("plain");
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();

        Assert.Equal(ProxyRoutingHandler.HandlerLifetime, options.Get("shared").HandlerLifetime);
        Assert.Equal(ProxyRoutingHandler.HandlerLifetime, options.Get("one-source").HandlerLifetime);
        Assert.Equal(TimeSpan.FromMinutes(2), options.Get("plain").HandlerLifetime);
    }
}
