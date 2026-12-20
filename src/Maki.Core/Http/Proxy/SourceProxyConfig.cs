namespace Maki.Core.Http.Proxy;

public sealed record SourceProxyConfig(IReadOnlyList<SourceProxyConfig.Entry> Proxies, IReadOnlyDictionary<string, string> Sources) {
    public const string DefaultId = "default";
    public sealed record Entry(string Id, string Url);
    public static readonly SourceProxyConfig Empty = new([], new Dictionary<string, string>());
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, };
    public string? DefaultUrl => Proxies.FirstOrDefault(p => p.Id == DefaultId)?.Url;
    public static SourceProxyConfig Parse(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;
        try {
            var stored = JsonSerializer.Deserialize<Stored>(raw, Json);
            return new SourceProxyConfig(
                stored?.Proxies?.Where(p => !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Url)).ToList() ?? [],
                new Dictionary<string, string>(stored?.Sources ?? [], StringComparer.OrdinalIgnoreCase));
        } catch (JsonException) { return Empty; }
    }

    public string? Serialize() =>
        Proxies.Count == 0 && Sources.Count == 0
            ? null
            : JsonSerializer.Serialize(new Stored { Proxies = [.. Proxies], Sources = new Dictionary<string, string>(Sources) }, Json);
    private sealed class Stored {
        public List<Entry>? Proxies { get; set; }
        public Dictionary<string, string>? Sources { get; set; }
    }
}

public static class SourceProxyUrl {
    public static Uri? Parse(string? value, out string? errorKey) {
        errorKey = null;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) {
            errorKey = "error.settings.sourceProxyInvalidUrl";
            return null;
        }
        if (uri.Scheme != Uri.UriSchemeHttp) {
            errorKey = "error.settings.sourceProxyHttpOnly";
            return null;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo)) {
            errorKey = "error.settings.sourceProxyNoCredentials";
            return null;
        }
        if (string.IsNullOrEmpty(uri.Host) || !HasExplicitPort(value.Trim()) || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0) {
            errorKey = "error.settings.sourceProxyInvalidUrl";
            return null;
        }
        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    public static string Format(Uri proxy) =>
        $"{proxy.Scheme}://{(proxy.HostNameType == UriHostNameType.IPv6 ? proxy.Host : proxy.IdnHost)}:{proxy.Port}";
    // Uri fills in 80 for a bare host, but a proxy on port 80 is rare enough that a missing port is
    // far more likely a mistake.
    private static bool HasExplicitPort(string value) {
        var authority = value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var slash = authority.IndexOf('/');
        if (slash >= 0) authority = authority[..slash];
        var colon = authority.LastIndexOf(':');
        return colon > authority.LastIndexOf(']') && colon < authority.Length - 1 && authority[(colon + 1)..].All(char.IsAsciiDigit);
    }
}
