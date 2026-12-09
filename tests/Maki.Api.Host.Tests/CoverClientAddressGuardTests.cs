using System.Net;
using Maki.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Host.Tests;

/// <summary>
/// The host allowlist compares names only, so the real <c>covers</c> client must also refuse to
/// connect anywhere but a public address, or a source domain pointed at the LAN would be readable.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class CoverClientAddressGuardTests(ConfigDirCollection.SharedHostFixture shared)
{
    [Fact]
    public async Task The_covers_client_refuses_to_connect_to_loopback()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var client = shared.Factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("covers");

        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetAsync($"http://127.0.0.1:{port}/a.jpg"));
        Exception? e = ex;
        while (e is not null and not BlockedDestinationException)
        {
            e = e.InnerException;
        }

        Assert.NotNull(e);
    }
}
