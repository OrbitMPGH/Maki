using Maki.Api.Http;
using Maki.Core.Http.Proxy;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
namespace Maki.Api.Tests;
public class SourceProxyHandlerLifetimeTests {
    [Fact] public void Routed_and_single_source_clients_keep_their_handler_for_the_routing_lifetime() {
        var services = new ServiceCollection();
        services.AddHttpClient("shared").RoutesByProxy();
        services.AddHttpClient("one-source").ForSource("mangadex");
        services.AddHttpClient("plain");
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        Equal(ProxyRoutingHandler.HandlerLifetime, options.Get("shared").HandlerLifetime);
        Equal(ProxyRoutingHandler.HandlerLifetime, options.Get("one-source").HandlerLifetime);
        Equal(Mins(2), options.Get("plain").HandlerLifetime);
    }
}
