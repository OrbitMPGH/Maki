using System.Reflection;
using Karambolo.PO;
using Maki.Core.Localization;

namespace Maki.Api.Localization;

// Embedded server.po catalogues (Maki.Locales.{locale}.po), parsed once and cached for process lifetime.
public sealed class ServerCatalogs(ILogger<ServerCatalogs> logger)
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string? Lookup(string locale, string key) =>
        Load(locale).TryGetValue(key, out var value) && !string.IsNullOrEmpty(value) ? value : null;

    private IReadOnlyDictionary<string, string> Load(string locale) => _cache.GetOrAdd(locale, ParseEmbedded);

    private IReadOnlyDictionary<string, string> ParseEmbedded(string locale)
    {
        var resource = $"Maki.Locales.{locale}.po";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
        if (stream is null)
        {
            logger.LogWarning("No embedded message catalogue {Resource}; falling back to English", resource);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var result = new POParser().Parse(stream);
        if (!result.Success)
        {
            logger.LogError(
                "Message catalogue {Resource} failed to parse; falling back to English. {Diagnostics}",
                resource, string.Join(" | ", result.Diagnostics.Select(d => d.ToString())));
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in result.Catalog)
            if (entry.Count > 0) map[entry.Key.Id] = entry[0];
        return map;
    }

    internal IReadOnlyCollection<string> Keys(string locale) => Load(locale).Keys.ToArray();

    internal bool Exists(string locale) =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo($"Maki.Locales.{locale}.po") is not null;

    internal static IReadOnlyList<string> Shipped => SupportedLanguages.All;
}
