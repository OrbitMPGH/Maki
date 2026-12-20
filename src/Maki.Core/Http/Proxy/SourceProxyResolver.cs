namespace Maki.Core.Http.Proxy;

public interface ISourceProxyResolver {
    Task<ProxyRoute> ResolveAsync(string sourceName, CancellationToken ct = default);
}

public sealed class SourceProxyResolver(IAppSettings settings) : ISourceProxyResolver {
    // One reference, swapped whole, so a reader never pairs a new raw value with the old config.
    private Parsed _parsed = new(null, SourceProxyConfig.Empty);
    public async Task<ProxyRoute> ResolveAsync(string sourceName, CancellationToken ct = default) {
        var config = await CurrentAsync(ct);
        if (!config.Sources.TryGetValue(sourceName, out var id)) return ProxyRoute.Direct;
        var entry = config.Proxies.FirstOrDefault(p => p.Id == id);
        var url = entry is null ? null : SourceProxyUrl.Parse(entry.Url, out _);
        return url is null
            ? throw new SourceProxyException(sourceName, SourceProxyFailure.Misconfigured, null, $"{sourceName} is set to use a proxy that is not configured")
            : ProxyRoute.Via(url);
    }

    public async Task<SourceProxyConfig> CurrentAsync(CancellationToken ct = default) {
        var raw = await settings.GetAsync(SettingKeys.SourceProxy, ct);
        var parsed = Volatile.Read(ref _parsed);
        if (parsed.Raw == raw) return parsed.Config;
        var config = SourceProxyConfig.Parse(raw);
        Volatile.Write(ref _parsed, new Parsed(raw, config));
        return config;
    }

    private sealed record Parsed(string? Raw, SourceProxyConfig Config);
}

public sealed class NoSourceProxies : ISourceProxyResolver {
    public static readonly NoSourceProxies Instance = new();
    public Task<ProxyRoute> ResolveAsync(string sourceName, CancellationToken ct = default) => Task.FromResult(ProxyRoute.Direct);
}
