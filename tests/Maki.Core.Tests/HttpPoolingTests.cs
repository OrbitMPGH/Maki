using Maki.Core.Http;
using Maki.Core.Http.Proxy;

namespace Maki.Core.Tests;

/// <summary>
/// Source-facing handlers keep their connections across a chapter batch: a pooled connection lives ten
/// minutes, and HTTP/2 may open a second connection when one is full.
/// </summary>
public class HttpPoolingTests
{
    [Fact]
    public void The_default_route_handler_pools_connections_for_ten_minutes()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(ProxyRoutingHandler.DefaultBuild(null));

        Assert.Equal(TimeSpan.FromMinutes(10), handler.PooledConnectionLifetime);
        Assert.True(handler.EnableMultipleHttp2Connections);
    }

    [Fact]
    public async Task A_request_with_its_own_cookies_goes_out_without_the_handlers()
    {
        var built = new List<SocketsHttpHandler>();
        using var client = new HttpClient(new ProxyRoutingHandler(_ =>
        {
            var handler = new SocketsHttpHandler { ConnectCallback = (_, _) => throw new IOException("offline") };
            built.Add(handler);
            return handler;
        }));

        foreach (var own in new[] { false, true, true })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://example.test/");
            if (own)
            {
                ProxyRoute.SendOnlyOwnCookies(request);
            }

            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request));
        }

        Assert.Equal([true, false], built.Select(h => h.UseCookies));
    }

    [Fact]
    public void A_proxied_default_route_handler_pools_the_same_way()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(ProxyRoutingHandler.DefaultBuild(new Uri("http://proxy.test:3128")));

        Assert.Equal(TimeSpan.FromMinutes(10), handler.PooledConnectionLifetime);
        Assert.True(handler.EnableMultipleHttp2Connections);
        Assert.NotNull(handler.Proxy);
    }

    [Fact]
    public void The_guarded_handler_pools_connections_for_ten_minutes()
    {
        using var handler = PublicAddressGuard.CreateHandler();
        using var manual = PublicAddressGuard.CreateManualRedirectHandler();

        Assert.Equal(TimeSpan.FromMinutes(10), handler.PooledConnectionLifetime);
        Assert.True(handler.EnableMultipleHttp2Connections);
        Assert.NotNull(handler.ConnectCallback);
        Assert.Equal(TimeSpan.FromMinutes(10), manual.PooledConnectionLifetime);
        Assert.False(manual.AllowAutoRedirect);
    }

    [Fact]
    public void A_routing_handler_lives_longer_than_the_factory_default()
    {
        Assert.True(ProxyRoutingHandler.HandlerLifetime > TimeSpan.FromMinutes(2));
    }
}
