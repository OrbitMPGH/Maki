using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Maki.Desktop;

internal static class DesktopPaths
{
    public static string ConfigDir { get; } =
        Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maki");

    public static string LogDir => Path.Combine(ConfigDir, "logs");
    // Must match HostRuntime.UpdateReadyFile in Maki.Api.
    public static string UpdateReadyFile => Path.Combine(ConfigDir, "update-ready");

    public static string ServerExecutable =>
        Environment.GetEnvironmentVariable("MAKI_DESKTOP_SERVER") is { Length: > 0 } dev
            ? dev
            : Path.Combine(AppContext.BaseDirectory, "server", "Maki.Api.exe");

    public static (string Host, int Port) Endpoint()
    {
        var host = "localhost";
        var port = 8990;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ConfigDir, "config.json")));
            foreach (var p in document.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("Port", StringComparison.OrdinalIgnoreCase) && p.Value.TryGetInt32(out var cfgPort) && cfgPort is > 0 and <= 65535)
                    port = cfgPort;
                else if (p.Name.Equals("BindAddress", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    host = ClientHost(p.Value.GetString());
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return (host, port);
    }

    public static string BaseUrl()
    {
        var (host, port) = Endpoint();
        return $"http://{host}:{port}";
    }

    private static string ClientHost(string? bindAddress)
    {
        var address = (bindAddress ?? string.Empty).Trim();
        if (address is "" or "*" || address.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return "localhost";
        if (!IPAddress.TryParse(address, out var ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return "localhost";
        return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
    }
}
