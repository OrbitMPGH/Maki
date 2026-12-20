using Maki.Core.Http;
namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class CoverClientAddressGuardTests(ConfigDirCollection.SharedHostFixture shared) {
    [Fact] public async Task The_covers_client_refuses_to_connect_to_loopback() {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = shared.Factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("covers");
        var ex = await ThrowsAnyAsync<HttpRequestException>(() => client.GetAsync($"http://127.0.0.1:{port}/a.jpg"));
        Exception? e = ex;
        while (e is not null and not BlockedDestinationException) { e = e.InnerException; }
        NotNull(e);
    }
}
