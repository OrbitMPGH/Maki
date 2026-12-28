using System.Net;
using Maki.Api.Auth;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Api.Services.NeedsYou;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Metadata;
using Maki.Core.Quality;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Common;
using Maki.Sources.Custom;
using Maki.Sources.Suwayomi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/search")]
public class SearchController(
    ILocalizer localizer,
    IEnumerable<IMetadataProvider> metadataProviders,
    SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability,
    ICurrentUser currentUser,
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    ILogger<SearchController> logger,
    ISourceProxyResolver? proxies = null) : ControllerBase
{
    /// <summary>Search a specific site source, for manually linking a series.</summary>
    [HttpGet("source")]
    [Authorize(Policy = Policies.ManageSources)]
    public async Task<IActionResult> SearchSource(
        [FromQuery] string sourceName, [FromQuery] string query, CancellationToken ct)
    {
        var source = sourceRegistry.Find(sourceName);
        if (source is null)
        {
            return this.Fail(localizer, "error.search.unknownSource", new { sourceName });
        }

        if (!await sourceAvailability.IsEnabledAsync(source.Name, ct))
        {
            return this.Fail(localizer, "error.sourceMapping.sourceDisabled", new { name = source.Name });
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest();
        }

        IReadOnlyList<SourceSeriesResult> results;
        try
        {
            results = await source.SearchAsync(query, ct);
        }
        catch (SourceProxyException ex)
        {
            logger.LogWarning("Search on {Source} failed at its proxy: {Message}", source.Name, ex.Message);
            return this.BadGateway(localizer, "error.search.sourceProxyFailed", new { source = source.DisplayName });
        }

        // Source CDNs often block hotlinking (e.g. MangaPill requires its own Referer,
        // which a browser <img> can't send), so covers are rewritten through our proxy.
        return Ok(results.Select(r => r with { CoverUrl = ProxiedCoverUrl(source.Name, r.CoverUrl) }));
    }

    /// <summary>
    /// Resolves a pasted series-page URL to a source + series id, bypassing search.
    /// Fetches the series detail so the UI can show what will be linked.
    /// </summary>
    [HttpGet("resolvesource")]
    [Authorize(Policy = Policies.ManageSources)]
    public async Task<IActionResult> ResolveSource([FromQuery] string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            return this.Fail(localizer, "error.search.invalidUrl");
        }

        var disabled = await sourceAvailability.DisabledAsync(ct);
        foreach (var source in sourceRegistry.All)
        {
            string? seriesId;
            try
            {
                seriesId = await source.ResolveSeriesIdFromUrlAsync(target, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not resolve {Url} on {Source}", target, source.Name);
                return this.BadGateway(localizer, "error.search.seriesPageFailed", new { source = source.DisplayName });
            }

            if (seriesId is null)
            {
                continue;
            }

            // Recognised but switched off: say so, rather than claiming no source knows the URL.
            if (disabled.Contains(source.Name))
            {
                return this.Fail(localizer, "error.sourceMapping.sourceDisabled", new { name = source.Name });
            }

            try
            {
                var detail = await source.GetSeriesAsync(seriesId, ct);
                return Ok(new
                {
                    SourceName = source.Name,
                    source.DisplayName,
                    detail.SourceSeriesId,
                    detail.Title,
                    detail.Url,
                    CoverUrl = ProxiedCoverUrl(source.Name, detail.CoverUrl)
                });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not fetch the series page {Url} from {Source}", target, source.Name);
                return this.BadGateway(localizer, "error.search.seriesPageFailed", new { source = source.DisplayName });
            }
        }

        return this.NotFoundMessage(localizer, "error.search.noSourceRecognizesUrl");
    }

    /// <summary>
    /// Fetches a source cover with the source's Referer so <c>&lt;img&gt;</c> tags can display it
    /// (several CDNs hotlink-block every other referrer).
    /// <para>
    /// This is a server-side fetch of a caller-supplied URL — a textbook SSRF primitive — so the host
    /// is checked against the requested source's own domain before anything is sent. Without that,
    /// any authenticated user could aim Maki at <c>http://169.254.169.254/</c> or at a service on the
    /// host's private network and read the response back through this endpoint.
    /// </para>
    /// </summary>
    [HttpGet("cover")]
    public async Task<IActionResult> SourceCover(
        [FromQuery] string sourceName, [FromQuery] string url, CancellationToken ct)
    {
        var source = sourceRegistry.Find(sourceName);
        if (source is null ||
            !Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            return BadRequest();
        }

        // A Suwayomi source's "own domain" is the admin's Suwayomi host, so the host check would let any
        // signed-in user fetch arbitrary image-typed paths from it. Its thumbnails use the dedicated relay.
        if (source is SuwayomiSource || !CoverHostPolicy.Allows(source, target))
        {
            logger.LogWarning("Blocked cover proxy request for {Host} via source {Source}", target.Host, sourceName);
            return this.Fail(localizer, "error.search.hostNotServed");
        }

        var client = httpClientFactory.CreateClient("covers");
        var referer = new Uri($"{source.BaseUrl}/");

        // A source behind a proxy often has its cover host blocked the same way, so covers go
        // through the source's proxy too, every redirect hop included.
        ProxyRoute route;
        try
        {
            route = await (proxies ?? NoSourceProxies.Instance).ResolveAsync(source.Name, ct);
        }
        catch (SourceProxyException ex)
        {
            logger.LogDebug(ex, "No proxy route for covers of {Source}", sourceName);
            return this.BadGateway(localizer, "error.search.coverUnavailable");
        }

        // Redirects are followed by hand so the allowlist can be re-checked at every hop. Letting
        // HttpClient follow them automatically would make the check above decorative: any open
        // redirect on an allowed CDN would bounce the request to an arbitrary host — including one on
        // the server's private network — and hand the response back through this endpoint.
        var current = target;
        for (var hop = 0; hop <= MaxCoverRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            route.ApplyTo(request);
            request.Headers.Referrer = referer;
            // This stands in for the browser's <img> request, and some CDNs (cdn.atsu.moe) 403 the Maki UA.
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent.Value);

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (IsBlockedDestination(ex))
            {
                logger.LogWarning(
                    "Blocked cover proxy connection to {Host} via source {Source}: not a public address",
                    current.Host, sourceName);
                return this.Fail(localizer, "error.search.hostNotServed");
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogDebug(ex, "Cover fetch from {Host} via source {Source} failed", current.Host, sourceName);
                return this.BadGateway(localizer, "error.search.coverUnavailable");
            }

            using var _ = response;

            if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest &&
                response.Headers.Location is { } location)
            {
                // Relative Locations resolve against the current URL, so the host can only stay the
                // same or change to whatever an absolute Location names — which is then re-checked.
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!CoverHostPolicy.Allows(source, next))
                {
                    logger.LogWarning(
                        "Blocked cover proxy redirect to {Host} via source {Source}", next.Host, sourceName);
                    return this.Fail(localizer, "error.search.hostNotServed");
                }

                current = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "Cover fetch from {Host} via source {Source} answered {Status}",
                    current.Host, sourceName, (int)response.StatusCode);
                return this.BadGateway(localizer, "error.search.coverUnavailable");
            }

            var bytes = await ReadCappedAsync(response.Content, MaxCoverBytes, ct);
            if (bytes is null)
            {
                logger.LogWarning(
                    "Cover from {Host} via source {Source} exceeds {Max} bytes; refused",
                    current.Host, sourceName, MaxCoverBytes);
                return this.BadGateway(localizer, "error.search.coverUnavailable");
            }

            // The bytes decide the type, never the upstream's Content-Type header. This response is
            // served from Maki's own origin with the reader's session, and the global CSP allows
            // same-origin scripts, so an upstream answering text/html or image/svg+xml would run as
            // Maki. Anything that is not a raster image is refused outright, and the per-response
            // CSP below keeps even a crafted image inert if a browser ever sniffs it differently.
            var mediaType = ImageValidator.SniffMediaType(bytes);
            if (mediaType is null)
            {
                logger.LogWarning(
                    "Cover from {Host} via source {Source} is not an image ({Declared}); refused",
                    current.Host, sourceName, response.Content.Headers.ContentType?.MediaType ?? "no content type");
                return this.BadGateway(localizer, "error.search.notAnImage");
            }

            // private, not public: the endpoint needs a session, so a shared cache in front of Maki
            // must not hand one reader's proxied response to another.
            var acceptsWebp = MediaCoverController.AcceptsWebp(Request);
            (bytes, mediaType) = await ShrinkProxiedCoverAsync(bytes, mediaType, acceptsWebp, ct);
            Response.Headers.Append(Microsoft.Net.Http.Headers.HeaderNames.Vary, Microsoft.Net.Http.Headers.HeaderNames.Accept);
            Response.Headers.CacheControl = "private,max-age=86400";
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return File(bytes, mediaType);
        }

        return this.Fail(localizer, "error.search.tooManyRedirects");
    }

    private const int ProxiedCoverMaxWidth = 400;
    private const int ProxiedCoverShrinkMinBytes = 24 * 1024;

    internal static async Task<(byte[] Bytes, string MediaType)> ShrinkProxiedCoverAsync(
        byte[] bytes, string mediaType, bool acceptsWebp, CancellationToken ct)
    {
        if (bytes.Length <= ProxiedCoverShrinkMinBytes || mediaType == "image/gif")
        {
            return (bytes, mediaType);
        }

        try
        {
            var encoded = await ImageWorkGate.RunAsync(() =>
            {
                // Some loaders (AVIF) decode the whole frame before shrinking, so a remote cover declaring
                // a huge canvas is passed through as it came rather than decoded.
                if (ImageCodec.IsAnimated(bytes) ||
                    ImageCodec.TryShape(bytes) is not { } shape ||
                    (long)shape.Width * shape.Height > Maki.Core.Reading.ArchiveHealthAnalyzer.MaxPixels)
                {
                    return Task.FromResult<byte[]?>(null);
                }

                return Task.FromResult<byte[]?>(acceptsWebp
                    ? ImageCodec.WebpThumbnail(bytes, ProxiedCoverMaxWidth, 80, enlarge: false)
                    : ImageCodec.JpegThumbnail(bytes, ProxiedCoverMaxWidth, 85, enlarge: false));
            }, ImageWorkGate.Weigh(bytes), ct);
            if (encoded is not null && encoded.Length < bytes.Length)
            {
                return (encoded, acceptsWebp ? "image/webp" : "image/jpeg");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return (bytes, mediaType);
    }

    private static bool IsBlockedDestination(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is BlockedDestinationException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Redirect hops the cover proxy will follow before giving up.</summary>
    private const int MaxCoverRedirects = 3;

    /// <summary>
    /// Ceiling on a proxied cover. Real covers are well under a megabyte; the cap stops a reader from
    /// making the server buffer an arbitrarily large file from an allowed host.
    /// </summary>
    internal const int MaxCoverBytes = 10 * 1024 * 1024;

    /// <summary>The whole body, or null once it would exceed <paramref name="max"/> bytes.</summary>
    internal static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > max)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        return await PooledStreams.ReadAllBytesCappedAsync(
            stream, max, "cover-proxy", ct, expectedLength: content.Headers.ContentLength);
    }

    /// <summary>A source's own measurements count once there are this many samples from this many series.</summary>
    private const int LibraryQualityMinSamples = 10;
    private const int LibraryQualityMinSeries = 2;

    [HttpGet("sources")]
    public async Task<IActionResult> ListSources(
        [FromServices] MakiDbContext db, [FromServices] CustomRepositoryStore repositoryStore, CancellationToken ct)
    {
        // Enabled is the global switch, not a per-series one: a disabled source can't be
        // linked and none of its existing mappings run, but those mappings keep their flags.
        var disabled = await sourceAvailability.DisabledAsync(ct);
        var instanceLanguage = Core.Localization.SupportedLanguages.Resolve(
            await settings.GetAsync(SettingKeys.UiDefaultLanguage, ct));
        var library = await SourceQualitySamples.LibraryEstimatesAsync(db, ct);
        var defaultRank = SourceMatchService.OrderSources(sourceRegistry.All, null)
            .Select((s, i) => (s.Name, i))
            .ToDictionary(x => x.Name, x => x.i, StringComparer.OrdinalIgnoreCase);
        // The custom source health job's last verdict, so the row can say "Not working" before a
        // linked series stalls. Only the verdict: the reason is on the Health page, for admins.
        var failing = (await db.HealthChecks.AsNoTracking()
                .Where(r => r.Id.StartsWith(Jobs.CustomSourceHealthJob.Prefix) && r.Status == "error")
                .Select(r => r.Id)
                .ToListAsync(ct))
            .Select(id => id[Jobs.CustomSourceHealthJob.Prefix.Length..])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var repositories = await repositoryStore.ReadAsync(ct);
        // Every signed-in user reads this list, and a private repository's URL can carry a token.
        var isAdmin = currentUser.Has(MakiPermission.Admin);
        // What only Settings shows, so nobody else's list pays for it.
        var seriesCounts = isAdmin ? await SeriesPerSourceAsync(db, ct) : null;
        var notAnswering = isAdmin ? await NotAnsweringAsync(db, disabled, ct) : null;
        object? OriginOf(CustomSource custom)
        {
            if (custom.Definition.Origin is not { } origin)
            {
                return null;
            }

            var repository = repositories.FirstOrDefault(r => CustomRepositoryStore.SameUrl(r.Url, origin.Repository));
            var latest = repository?.Index?.Definitions.FirstOrDefault(d => d.Id == custom.Definition.Id)?.Version;
            return new
            {
                Repository = isAdmin ? origin.Repository : null,
                RepositoryName = repository?.Name,
                origin.Version,
                UpdateAvailable = !custom.Definition.Detached && latest > origin.Version,
                LatestVersion = latest
            };
        }

        var loggedIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sourceRegistry.All)
        {
            if (await SourceAvailability.HasLoginAsync(source, ct))
            {
                loggedIn.Add(source.Name);
            }
        }

        return Ok(sourceRegistry.All.Select(s => new
        {
            s.Name,
            s.DisplayName,
            // A Suwayomi source's BaseUrl is the Suwayomi server, usually a LAN address, and every
            // signed-in user reads this list. The UI shows Provider for those instead of a host.
            BaseUrl = s is SuwayomiSource ? "" : s.BaseUrl,
            Provider = s switch
            {
                SuwayomiSource => "suwayomi",
                CustomSource or InvalidCustomSource => "custom",
                _ => null
            },
            Custom = s switch
            {
                CustomSource custom => new
                {
                    custom.Definition.Id, custom.HasSearch, Invalid = false, Problem = (string?)null, Failing = failing.Contains(custom.Name),
                    Origin = OriginOf(custom), custom.Definition.Detached, CanRevert = custom.Definition.Previous is not null
                },
                InvalidCustomSource invalid => new
                {
                    invalid.Id, HasSearch = false, Invalid = true, Problem = (string?)invalid.Reason, Failing = true,
                    Origin = (object?)null, Detached = false, CanRevert = false
                },
                _ => null
            },
            Suwayomi = s is SuwayomiSource suwayomi
                ? new { suwayomi.SourceId, suwayomi.SiteName, suwayomi.Lang, suwayomi.MixedLanguage, suwayomi.ChapterLanguage, suwayomi.NeedsSetup, suwayomi.Missing }
                : null,
            NeedsFlareSolverr = s.Capabilities.HasFlag(SourceCapabilities.NeedsFlareSolverr),
            NeedsLogin = s.Capabilities.HasFlag(SourceCapabilities.NeedsLogin),
            // Whether ListChaptersAsync honours SourceMapping.LanguageFilter, so the mappings card
            // only offers a language picker where one does something. A multi-language source that
            // serves each language as its own series id (MANGA Plus) answers false: there is
            // nothing to filter, a second language is a second mapping.
            SupportsLanguageFilter = s.Capabilities.HasFlag(SourceCapabilities.SupportsLanguageFilter),
            // Lists several groups' uploads of a chapter, so the preferred and blocked groups apply to it.
            ScanlationGroups = s is IScanlationGroupSource,
            s.SupportedLanguages,
            Enabled = !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase),
            Kind = s.Kind.ToString().ToLowerInvariant(),
            Content = ContentFlagNames(s.Content),
            Rating = s.Rating.ToString().ToLowerInvariant(),
            DefaultEnabled = SourceAvailability.DefaultsOn(s, instanceLanguage, loggedIn.Contains(s.Name)),
            // Position in the order a fresh install uses, so "Reset to defaults" restores it.
            DefaultRank = defaultRank[s.Name],
            Quality = QualityOf(s.Name, library),
            SeriesCount = seriesCounts is null ? (int?)null : seriesCounts.GetValueOrDefault(s.Name),
            NotAnswering = notAnswering?.Contains(s.Name)
        }));
    }

    /// <summary>How many series that aren't archived have each source linked and switched on.</summary>
    private static async Task<Dictionary<string, int>> SeriesPerSourceAsync(MakiDbContext db, CancellationToken ct) =>
        (await db.Series.AsNoTracking().Active().SelectMany(s => s.SourceMappings).Where(m => m.Enabled)
            .GroupBy(m => m.SourceName)
            .Select(g => new { Source = g.Key, Series = g.Count() })
            .ToListAsync(ct))
        .GroupBy(c => c.Source, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Sum(c => c.Series), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sources whose linked series have not listed for a day, by the rule of <see cref="SourceFailingCollector"/>,
    /// except that hiding the problem on the Health page doesn't make the source answer again.
    /// </summary>
    private static async Task<HashSet<string>> NotAnsweringAsync(
        MakiDbContext db, IReadOnlyCollection<string> disabled, CancellationToken ct)
    {
        const string sourcePrefix = "legacy:source:";
        const string mappingPrefix = "legacy:mapping:";
        var before = DateTime.UtcNow - SourceFailingCollector.Patience;
        var checks = (await db.HealthChecks.AsNoTracking()
                .Where(c => (c.Id.StartsWith(sourcePrefix) || c.Id.StartsWith(mappingPrefix)) && c.ChangedAt <= before &&
                            (c.Status == "warning" || c.Status == "error" || c.Status == "unavailable"))
                .Select(c => c.Id)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (checks.Count == 0)
        {
            return [];
        }

        var failing = await db.Series.AsNoTracking().Active()
            .SelectMany(s => s.SourceMappings)
            .Where(m => m.Enabled && m.LastError != null)
            .Select(m => new { m.Id, m.SourceName })
            .ToListAsync(ct);
        return failing
            .Where(m => checks.Contains(sourcePrefix + m.SourceName) || checks.Contains($"{mappingPrefix}{m.Id}"))
            .Select(m => m.SourceName)
            .Where(name => !disabled.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="Basis">"library" when this instance's own samples decide it, "baseline" for <see cref="SourceQualityBaseline"/>.</param>
    public record SourceQualitySummary(string Rating, double BitsPerPixel, string Basis, int Samples, int Series);

    /// <summary>Null when neither this library nor the baseline has measured the source.</summary>
    private static SourceQualitySummary? QualityOf(
        string sourceName, Dictionary<string, (SourceQualityEstimate Estimate, int Series)> library)
    {
        if (library.TryGetValue(sourceName, out var own) &&
            own.Estimate.Samples >= LibraryQualityMinSamples && own.Series >= LibraryQualityMinSeries)
        {
            return Summary(own.Estimate.BitsPerPixel, "library", own.Estimate.Samples, own.Series);
        }

        return SourceQualityBaseline.BitsPerPixel.TryGetValue(sourceName, out var baseline)
            ? Summary(baseline, "baseline", 0, 0)
            : null;

        static SourceQualitySummary Summary(double bpp, string basis, int samples, int series) => new(
            SourceQualityBaseline.Rate(bpp).ToString().ToLowerInvariant(), Math.Round(bpp, 2), basis, samples, series);
    }

    /// <summary>Lowercase flag names set on <paramref name="content"/>, in declaration order.</summary>
    private static string[] ContentFlagNames(SourceContent content) =>
        new[]
        {
            (SourceContent.Manga, "manga"),
            (SourceContent.Manhwa, "manhwa"),
            (SourceContent.Manhua, "manhua"),
            (SourceContent.Webtoon, "webtoon"),
            (SourceContent.Doujinshi, "doujinshi")
        }
        .Where(pair => content.HasFlag(pair.Item1))
        .Select(pair => pair.Item2)
        .ToArray();

    [HttpGet("metadata")]
    public async Task<IActionResult> SearchMetadata([FromQuery] string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return this.Fail(localizer, "error.search.queryRequired");
        }

        // The caller's own ceiling, not an instance setting: an account created at "safe" and denied
        // ChangeContentRating is the whole point of the column, and it is the only thing standing
        // between that account and every rating MangaBaka carries.
        var provider = metadataProviders.First();
        var results = await provider.SearchAsync(query, currentUser.MaxContentRating, ct);
        return Ok(results);
    }

    // No credential in the URL. These land in <img src>, which cannot send a header — but the
    // request is same-origin, so the browser attaches the session cookie by itself. The instance API
    // key used to be appended here, which put it in the JSON of an ordinary search response and from
    // there into browser history and any proxy log the image request passed through.
    // Suwayomi's thumbnail relay is already a same-origin path and passes as is, but only from a
    // Suwayomi source and only in its exact shape: a scraper handing back some other relative URL,
    // dot segments included, must not point readers at arbitrary Maki paths.
    internal static string? ProxiedCoverUrl(string sourceName, string? coverUrl) =>
        coverUrl is null ? null
        : sourceName.StartsWith(SuwayomiSource.NamePrefix, StringComparison.OrdinalIgnoreCase) &&
          SuwayomiSource.IsThumbnailPath(coverUrl) ? coverUrl
        : $"/api/v1/search/cover?sourceName={Uri.EscapeDataString(sourceName)}" +
          $"&url={Uri.EscapeDataString(coverUrl)}";
}
