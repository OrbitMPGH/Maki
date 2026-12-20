namespace Maki.Core.Http.Proxy;

public sealed class ProxyRoute : IEquatable<ProxyRoute> {
    public static readonly ProxyRoute Direct = new(null);
    public static readonly HttpRequestOptionsKey<ProxyRoute> Option = new("maki.proxy-route");
    private ProxyRoute(Uri? proxy) {
        Proxy = proxy;
        Fingerprint = proxy is null ? "direct" : proxy.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    public static ProxyRoute Via(Uri proxy) => new(proxy);
    public Uri? Proxy { get; }
    public string Fingerprint { get; }
    public bool IsDirect => Proxy is null;
    public static ProxyRoute Of(HttpRequestMessage request) =>
        request.Options.TryGetValue(Option, out var route) ? route : Direct;
    public void ApplyTo(HttpRequestMessage request) => request.Options.Set(Option, this);
    public bool Equals(ProxyRoute? other) => other is not null && Fingerprint == other.Fingerprint;
    public override bool Equals(object? obj) => Equals(obj as ProxyRoute);
    public override int GetHashCode() => Fingerprint.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => Fingerprint;
}
