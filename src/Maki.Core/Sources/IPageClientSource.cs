namespace Maki.Core.Sources;

// Optional capability for admin-configured self-hosted origins. IsPageUrlAllowed replaces PublicAddressGuard (SSRF);
// only implement for admin-configured origins, never for scraped sites.
public interface IPageClientSource {
    string PageHttpClientName { get; }
    bool IsPageUrlAllowed(Uri url);
}
