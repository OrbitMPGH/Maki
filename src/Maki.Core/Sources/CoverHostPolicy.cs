namespace Maki.Core.Sources;

public static class CoverHostPolicy {
    public static bool Allows(ISource source, Uri target) {
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return false;

        if (!Uri.TryCreate(source.BaseUrl, UriKind.Absolute, out var baseUri)) return false;
        return IsWithin(target.Host, StripWww(baseUri.Host)) ||
               source.CoverHosts.Any(extra => IsWithin(target.Host, StripWww(extra)));
    }

    static string StripWww(string host) => host.StartsWith("www.", OrdinalIgnoreCase) ? host[4..] : host;

    static bool IsWithin(string host, string domain) =>
        host.Equals(domain, OrdinalIgnoreCase) ||
        host.EndsWith('.' + domain, OrdinalIgnoreCase);
}
