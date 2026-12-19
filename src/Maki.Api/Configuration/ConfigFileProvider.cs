using System.Net;
using System.Net.Sockets;

namespace Maki.Api.Configuration;

public class ConfigFile
{
    public int Port { get; set; } = 8990;
    // Desktop defaults to localhost so laptops do not expose Maki on public networks; containers bind *.
    public string BindAddress { get; set; } = DefaultBindAddress;
    public static string DefaultBindAddress => HostRuntime.Kind == HostRuntimeKind.Desktop ? "localhost" : "*";
    public string LogLevel { get; set; } = "Information";
    public string HttpRequestLogging { get; set; } = "Minimal";
    public int SlowRequestMs { get; set; } = 1000;
    public int LogFileSizeMb { get; set; } = 20;
    public int RetainedLogFiles { get; set; } = 7;
    public bool AccessLog { get; set; }
}

public class ConfigFileProvider
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly AppPaths _paths;
    private readonly Lock _writeGate = new();

    public ConfigFile Config { get; }

    public ConfigFileProvider(AppPaths paths)
    {
        _paths = paths;
        var raw = File.Exists(paths.ConfigFile) ? File.ReadAllText(paths.ConfigFile) : null;
        try
        {
            Config = raw is null
                ? new ConfigFile()
                : JsonSerializer.Deserialize<ConfigFile>(raw, ReadOptions) ?? new ConfigFile();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{paths.ConfigFile} is not valid JSON: {ex.Message}", ex);
        }

        // Rewrite when missing, when carrying the retired apiKey, or when newer releases added keys.
        if (raw is null || raw.Contains("\"apiKey\"", StringComparison.OrdinalIgnoreCase) || IsMissingKeys(raw))
            Write(Config);
    }

    public ConfigFile UpdateOnDisk(Action<ConfigFile> change)
    {
        // Serialize concurrent saves from Network and Logs cards sharing one temp path.
        lock (_writeGate)
        {
            var onDisk = ReadOnDisk();
            change(onDisk);
            Write(onDisk);
            return onDisk;
        }
    }

    public ConfigFile ReadOnDisk() =>
        File.Exists(_paths.ConfigFile)
            ? JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(_paths.ConfigFile), ReadOptions) ?? new ConfigFile()
            : new ConfigFile();

    public static string ListenUrl(ConfigFile config)
    {
        var address = (config.BindAddress ?? ConfigFile.DefaultBindAddress).Trim();
        if (address is "*" or "" || address.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return $"http://{(address is "" ? "*" : address.ToLowerInvariant())}:{config.Port}";

        if (!IPAddress.TryParse(address, out var ip))
            throw new InvalidOperationException(
                $"BindAddress \"{config.BindAddress}\" in config.json must be *, localhost or an IP address.");

        return ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[{ip}]:{config.Port}"
            : $"http://{ip}:{config.Port}";
    }

    private void Write(ConfigFile config)
    {
        var temp = _paths.ConfigFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, WriteOptions));
        File.Move(temp, _paths.ConfigFile, overwrite: true);
    }

    private static bool IsMissingKeys(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var present = document.RootElement.EnumerateObject()
                .Select(p => p.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return typeof(ConfigFile).GetProperties().Any(p => !present.Contains(p.Name));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
