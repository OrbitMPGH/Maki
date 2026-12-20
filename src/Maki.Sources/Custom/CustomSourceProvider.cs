namespace Maki.Sources.Custom;

public sealed class CustomSourceFactory(CustomSourceFetcher fetcher, IHttpClientFactory http, CustomSourceThrottle throttle, ISourceProxyResolver? proxies = null) {
    public CustomSource Create(CustomSourceDefinition definition) => Build(definition, throttle.For(definition.SourceName, definition.MinIntervalMs));
    public CustomSource CreateDraft(CustomSourceDefinition definition) => Build(definition, throttle.Shared(definition.SourceName, definition.MinIntervalMs));
    private CustomSource Build(CustomSourceDefinition definition, SpacingGate gate) =>
        new(definition, fetcher, http, gate, fetcher.SessionHeadersFor, proxies);
}

public sealed partial class CustomSourceProvider(CustomSourceStore store, CustomSourceFactory factory, ILogger<CustomSourceProvider> logger) : ISourceProvider {
    private volatile IReadOnlyList<ISource> _current = [];
    public IReadOnlyList<ISource> Current => _current;
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial Regex IdPattern();
    public async Task ReloadAsync(CancellationToken ct = default) {
        var sources = new List<ISource>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in await store.ReadAsync(ct)) {
            if (entry.Id is not { } id || !IdPattern().IsMatch(id) || !seen.Add(id)) {
                logger.LogWarning("Skipping a stored custom source with a missing, invalid or repeated id ({Id})", entry.Id);
                continue;
            }
            if (entry.Definition is { } definition) {
                sources.Add(factory.Create(definition));
                continue;
            }
            logger.LogWarning("Custom source {Id} is invalid and registered as not working: {Problem}", id, entry.Problem);
            var name = entry.Raw["name"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? entry.Raw["name"]!.GetValue<string>() : id;
            var baseUrl = entry.Raw["baseUrl"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? entry.Raw["baseUrl"]!.GetValue<string>() : "";
            sources.Add(new InvalidCustomSource(id, name, baseUrl, entry.Problem ?? "unreadable"));
        }
        _current = sources;
    }
}
