namespace Maki.Core.Tests;
public class HttpPoolingTests {
    [Fact] public void The_default_route_handler_pools_connections_for_ten_minutes() { using var handler = IsType<SocketsHttpHandler>(ProxyRoutingHandler.DefaultBuild(null)); Equal(Mins(10), handler.PooledConnectionLifetime); True(handler.EnableMultipleHttp2Connections); }
    [Fact]
    public void A_proxied_default_route_handler_pools_the_same_way() { using var handler = IsType<SocketsHttpHandler>(ProxyRoutingHandler.DefaultBuild(new Uri("http://proxy.test:3128"))); Equal(Mins(10), handler.PooledConnectionLifetime); True(handler.EnableMultipleHttp2Connections); NotNull(handler.Proxy); }
    [Fact] public void The_guarded_handler_pools_connections_for_ten_minutes() {
        using var handler = PublicAddressGuard.CreateHandler();
        using var manual = PublicAddressGuard.CreateManualRedirectHandler();
        Equal(Mins(10), handler.PooledConnectionLifetime);
        True(handler.EnableMultipleHttp2Connections);
        NotNull(handler.ConnectCallback);
        Equal(Mins(10), manual.PooledConnectionLifetime);
        False(manual.AllowAutoRedirect);
    }
    [Fact] public void A_routing_handler_lives_longer_than_the_factory_default() { True(ProxyRoutingHandler.HandlerLifetime > Mins(2)); }
}
