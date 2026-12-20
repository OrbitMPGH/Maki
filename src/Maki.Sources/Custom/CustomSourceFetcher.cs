namespace Maki.Sources.Custom;

public sealed class CustomSourceFetcher(
    IHttpClientFactory httpClientFactory, FlareSolverrClient flareSolverr, IAppSettings settings,
    ILogger<ChallengeAwareFetcher> logger, ISourceProxyResolver? proxies = null) : ChallengeAwareFetcher(httpClientFactory, flareSolverr, settings, logger, proxies) {
    public new const string HttpClientName = "custom-sources";
    public const string RepositoryHttpClientName = "custom-source-repositories";
    public const long MaxDocumentBytes = 8 * 1024 * 1024;
    protected override string ClientName => HttpClientName;
    protected override async Task BeforeFlareSolverrAsync(Uri url, CancellationToken ct) {
        if (!PublicAddressGuard.IsAllowedUrl(url) || !await PublicAddressGuard.IsPublicHostAsync(url, ct))
            throw new BlockedDestinationException($"Refusing to hand '{url.Host}' to FlareSolverr: not a public address");
    }

    protected override async Task AfterFlareSolverrAsync(Uri requested, Uri? landed, CancellationToken ct) {
        if (landed is null) return;
        if (!SameSiteRedirectHandler.SameSite(requested.Host, landed.Host)
            || !PublicAddressGuard.IsAllowedUrl(landed) || !await PublicAddressGuard.IsPublicHostAsync(landed, ct))
            throw new BlockedDestinationException($"FlareSolverr was redirected from '{requested.Host}' to '{landed.Host}'; refusing the page");
    }
}
