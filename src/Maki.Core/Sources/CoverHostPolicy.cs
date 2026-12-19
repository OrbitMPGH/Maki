namespace Maki.Core.Sources;

// SSRF guard for the cover proxy: fail closed unless target matches source.BaseUrl or source.CoverHosts.
public static class CoverHostPolicy
{
    public static bool Allows(ISource source, Uri target)
    {
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return false;
        // "BaseUrl host minus www" is tighter than registrable domain (e.g. mangaplus.shueisha.co.jp).
        if (!Uri.TryCreate(source.BaseUrl, UriKind.Absolute, out var baseUri)) return false;

        return IsWithin(target.Host, StripWww(baseUri.Host)) ||
               source.CoverHosts.Any(extra => IsWithin(target.Host, StripWww(extra)));
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    // Leading dot prevents suffix spoofing (e.g. "evil-mangadex.org").
    private static bool IsWithin(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith('.' + domain, StringComparison.OrdinalIgnoreCase);
}
