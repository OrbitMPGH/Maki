using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Maki.Desktop;

internal static class DesktopPaths
{
    /// <summary>
    /// Maki's data, kept out of the install folder: Velopack deletes that folder on uninstall, and
    /// out of the roaming profile, which some setups copy on every sign-in.
    /// </summary>
    public static string ConfigDir { get; } =
        Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maki");

    public static string LogDir => Path.Combine(ConfigDir, "logs");

    /// <summary>Must match <c>HostRuntime.UpdateReadyFile</c> in Maki.Api.</summary>
    public static string UpdateReadyFile => Path.Combine(ConfigDir, "update-ready");

    /// <summary><c>server\Maki.Api.exe</c> beside the tray, or <c>MAKI_DESKTOP_SERVER</c> when
    /// running from a development build.</summary>
    public static string ServerExecutable =>
        Environment.GetEnvironmentVariable("MAKI_DESKTOP_SERVER") is { Length: > 0 } dev
            ? dev
            : Path.Combine(AppContext.BaseDirectory, "server", "Maki.Api.exe");

    /// <summary>The host and port in config.json, which Maki writes on its first start.</summary>
    public static (string Host, int Port) Endpoint()
    {
        var host = "localhost";
        var port = 8990;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ConfigDir, "config.json")));
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("Port", StringComparison.OrdinalIgnoreCase)
                    && property.Value.TryGetInt32(out var configuredPort)
                    && configuredPort is > 0 and <= 65535)
                {
                    port = configuredPort;
                }
                else if (property.Name.Equals("BindAddress", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    host = ClientHost(property.Value.GetString());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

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
        if (address is "" or "*" || address.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return "localhost";

        if (!IPAddress.TryParse(address, out var ip))
            return "localhost";

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return "localhost";

        return ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : ip.ToString();
    }
}
