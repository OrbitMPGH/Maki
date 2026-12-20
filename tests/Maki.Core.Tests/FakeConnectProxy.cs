using System.Net.Sockets;
namespace Maki.Core.Tests;
internal sealed class FakeConnectProxy : IAsyncDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public FakeConnectProxy(int status = 403) { Status = status; _listener.Start(); _loop = Task.Run(AcceptLoopAsync); }
    public int Status { get; set; }
    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
    public List<string> Requests { get; } = [];
    private async Task AcceptLoopAsync() {
        while (!_stop.IsCancellationRequested) {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }
    private async Task ServeAsync(TcpClient client) {
        using (client) {
            try {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);
                if (head is null) { return; }
                lock (Requests) { Requests.Add(head.Split("\r\n")[0]); }
                if (Status == 0) { return; }
                var reason = Status == 407 ? "Proxy Authentication Required" : "Status";
                var extra = Status == 407 ? "Proxy-Authenticate: Basic realm=\"test\"\r\n" : "";
                var response = $"HTTP/1.1 {Status} {reason}\r\n{extra}Content-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            } catch (Exception) {
            }
        }
    }
    private static async Task<string?> ReadHeadAsync(NetworkStream stream) {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length) {
            var read = await stream.ReadAsync(buffer.AsMemory(total));
            if (read == 0) { return null; }
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n")) { return text; }
        }
        return null;
    }
    public async ValueTask DisposeAsync() {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; }
        catch (Exception) {
        }
        _stop.Dispose();
    }
}
