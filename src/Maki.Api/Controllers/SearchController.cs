namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/search")]
public class SearchController(
    ILocalizer localizer, IEnumerable<IMetadataProvider> metadataProviders, SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability, ICurrentUser currentUser, IHttpClientFactory httpClientFactory, IAppSettings settings,
    ILogger<SearchController> logger, ISourceProxyResolver? proxies = null) : MakiControllerBase(localizer) {
    [HttpGet("source"), Authorize(ManageSources)]
    public async Task<IActionResult> SearchSource(string sourceName, string query, CancellationToken ct) {
        var source = sourceRegistry.Find(sourceName);
        if (source is null) return Fail("error.search.unknownSource", new { sourceName });
        if (!await sourceAvailability.IsEnabledAsync(source.Name, ct))
            return Fail("error.sourceMapping.sourceDisabled", new { name = source.Name });
        if (Blank(query)) return BadRequest();
        IReadOnlyList<SourceSeriesResult> results;
        try { results = await source.SearchAsync(query, ct); } catch (SourceProxyException ex) {
            logger.LogWarning("Search on {Source} failed at its proxy: {Message}", source.Name, ex.Message);
            return BadGatewayMsg("error.search.sourceProxyFailed", new { source = source.DisplayName });
        }

        return Ok(results.Select(r => r with { CoverUrl = ProxiedCoverUrl(source.Name, r.CoverUrl) }));
    }

    [HttpGet("resolvesource"), Authorize(ManageSources)]
    public async Task<IActionResult> ResolveSource(string url, CancellationToken ct) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            return Fail("error.search.invalidUrl");
        var disabled = await sourceAvailability.DisabledAsync(ct);
        foreach (var source in sourceRegistry.All) {
            var seriesId = await source.ResolveSeriesIdFromUrlAsync(target, ct);
            if (seriesId is null) continue;

            if (disabled.Contains(source.Name))
                return Fail("error.sourceMapping.sourceDisabled", new { name = source.Name });
            try {
                var detail = await source.GetSeriesAsync(seriesId, ct);
                return Ok(
        new { SourceName = source.Name, source.DisplayName, detail.SourceSeriesId, detail.Title, detail.Url, CoverUrl = ProxiedCoverUrl(source.Name, detail.CoverUrl)});
            } catch (Exception ex) {
                logger.LogWarning(ex, "Could not fetch the series page {Url} from {Source}", target, source.Name);
                return BadGatewayMsg("error.search.seriesPageFailed", new { source = source.DisplayName });
            }
        }
        return NotFoundMsg("error.search.noSourceRecognizesUrl");
    }

    [HttpGet("cover")]
    public async Task<IActionResult> SourceCover(string sourceName, string url, CancellationToken ct) {
        var source = sourceRegistry.Find(sourceName);
        if (source is null || !Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            return BadRequest();

        if (source is SuwayomiSource || !CoverHostPolicy.Allows(source, target)) {
            logger.LogWarning("Blocked cover proxy request for {Host} via source {Source}", target.Host, sourceName);
            return Fail("error.search.hostNotServed");
        }
        var client = httpClientFactory.CreateClient("covers");
        var referer = new Uri($"{source.BaseUrl}/");

        ProxyRoute route;
        try { route = await (proxies ?? NoSourceProxies.Instance).ResolveAsync(source.Name, ct); } catch (SourceProxyException ex) {
            logger.LogDebug(ex, "No proxy route for covers of {Source}", sourceName);
            return BadGatewayMsg("error.search.coverUnavailable");
        }

        var current = target;
        for (var hop = 0; hop <= MaxCoverRedirects; hop++) {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            route.ApplyTo(request);
            request.Headers.Referrer = referer;

            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent.Value);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); } catch (HttpRequestException ex) when (IsBlockedDestination(ex)) {
                logger.LogWarning(
                    "Blocked cover proxy connection to {Host} via source {Source}: not a public address", current.Host, sourceName);
                return Fail("error.search.hostNotServed");
            } catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) {
                logger.LogDebug(ex, "Cover fetch from {Host} via source {Source} failed", current.Host, sourceName);
                return BadGatewayMsg("error.search.coverUnavailable");
            }
            using var _ = response;

            if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest &&
                response.Headers.Location is { } location) {

                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!CoverHostPolicy.Allows(source, next)) {
                    logger.LogWarning("Blocked cover proxy redirect to {Host} via source {Source}", next.Host, sourceName);
                    return Fail("error.search.hostNotServed");
                }
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode) {
                logger.LogDebug(
                    "Cover fetch from {Host} via source {Source} answered {Status}",
                    current.Host, sourceName, (int)response.StatusCode);
                return BadGatewayMsg("error.search.coverUnavailable");
            }
            var bytes = await ReadCappedAsync(response.Content, MaxCoverBytes, ct);
            if (bytes is null) {
                logger.LogWarning(
                    "Cover from {Host} via source {Source} exceeds {Max} bytes; refused", current.Host, sourceName, MaxCoverBytes);
                return BadGatewayMsg("error.search.coverUnavailable");
            }

            var mediaType = ImageValidator.SniffMediaType(bytes);
            if (mediaType is null) {
                logger.LogWarning(
                    "Cover from {Host} via source {Source} is not an image ({Declared}); refused",
                    current.Host, sourceName, response.Content.Headers.ContentType?.MediaType ?? "no content type");
                return BadGatewayMsg("error.search.notAnImage");
            }

            var acceptsWebp = MediaCoverController.AcceptsWebp(Request);
            (bytes, mediaType) = await ShrinkProxiedCoverAsync(bytes, mediaType, acceptsWebp, ct);
            Response.Headers.Append(Microsoft.Net.Http.Headers.HeaderNames.Vary, Microsoft.Net.Http.Headers.HeaderNames.Accept);
            Response.Headers.CacheControl = "private,max-age=86400";
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return File(bytes, mediaType);
        }
        return Fail("error.search.tooManyRedirects");
    }

    const int ProxiedCoverMaxWidth = 400;
    const int ProxiedCoverShrinkMinBytes = 24 * 1024;
    internal static async Task<(byte[] Bytes, string MediaType)> ShrinkProxiedCoverAsync(byte[] bytes, string mediaType, bool acceptsWebp, CancellationToken ct) {
        if (bytes.Length <= ProxiedCoverShrinkMinBytes || mediaType == "image/gif") return (bytes, mediaType);
        try {
            var encoded = await ImageWorkGate.RunAsync(() => {

                if (ImageCodec.IsAnimated(bytes) || ImageCodec.TryShape(bytes) is not { } shape ||
                    (long)shape.Width * shape.Height > ArchiveHealthAnalyzer.MaxPixels)
                    return Task.FromResult<byte[]?>(null);
                return Task.FromResult<byte[]?>(
                    acceptsWebp ? ImageCodec.WebpThumbnail(bytes, ProxiedCoverMaxWidth, 80, enlarge: false) : ImageCodec.JpegThumbnail(bytes, ProxiedCoverMaxWidth, 85, enlarge: false));
            }, ImageWorkGate.Weigh(bytes), ct);
            if (encoded is not null && encoded.Length < bytes.Length) return (encoded, acceptsWebp ? "image/webp" : "image/jpeg");
        } catch (Exception ex) when (ex is not OperationCanceledException) { }
        return (bytes, mediaType);
    }

    static bool IsBlockedDestination(Exception? ex) {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is BlockedDestinationException) return true;
        return false;
    }

    const int MaxCoverRedirects = 3;
    internal const int MaxCoverBytes = 10 * 1024 * 1024;
    internal static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken ct) {
        if (content.Headers.ContentLength is > 0 and var declared && declared > max) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        return await PooledStreams.ReadAllBytesCappedAsync(stream, max, "cover-proxy", ct, expectedLength: content.Headers.ContentLength);
    }

    const int LibraryQualityMinSamples = 10;
    const int LibraryQualityMinSeries = 2;
    [HttpGet("sources")]
    public async Task<IActionResult> ListSources([FromServices] MakiDbContext db, [FromServices] CustomRepositoryStore repositoryStore, CancellationToken ct) {

        var disabled = await sourceAvailability.DisabledAsync(ct);
        var instanceLanguage = Core.Localization.SupportedLanguages.Resolve(await settings.GetAsync(UiDefaultLanguage, ct));
        var library = await SourceQualitySamples.LibraryEstimatesAsync(db, ct);
        var defaultRank = SourceMatchService.OrderSources(sourceRegistry.All, null).Select((s, i) => (s.Name, i))
            .ToDictionary(x => x.Name, x => x.i, OrdIgnoreCase);

        var failing = (await db.HealthChecks.AsNoTracking()
                .Where(r => r.Id.StartsWith(Jobs.CustomSourceHealthJob.Prefix) && r.Status == "error")
                .Select(r => r.Id)
                .ToListAsync(ct))
            .Select(id => id[Jobs.CustomSourceHealthJob.Prefix.Length..])
            .ToHashSet(OrdIgnoreCase);
        var repositories = await repositoryStore.ReadAsync(ct);

        var isAdmin = currentUser.Has(MakiPermission.Admin);
        object? OriginOf(CustomSource custom) {
            if (custom.Definition.Origin is not { } origin) return null;
            var repository = repositories.FirstOrDefault(r => CustomRepositoryStore.SameUrl(r.Url, origin.Repository));
            var latest = repository?.Index?.Definitions.FirstOrDefault(d => d.Id == custom.Definition.Id)?.Version;
            return new {
                Repository = isAdmin ? origin.Repository : null, RepositoryName = repository?.Name, origin.Version,
                UpdateAvailable = !custom.Definition.Detached && latest > origin.Version, LatestVersion = latest};
        }
        return Ok(sourceRegistry.All.Select(s => new {
            s.Name,
            s.DisplayName,

            BaseUrl = s is SuwayomiSource ? "" : s.BaseUrl,
            Provider = s switch {
                SuwayomiSource => "suwayomi",
                CustomSource or InvalidCustomSource => "custom",
                _ => null
            },
            Custom = s switch {
                CustomSource custom => new {
            custom.Definition.Id, custom.HasSearch, Invalid = false, Problem = (string?)null,
            Failing = failing.Contains(custom.Name), Origin = OriginOf(custom), custom.Definition.Detached,
            CanRevert = custom.Definition.Previous is not null},
                InvalidCustomSource invalid => new {
            invalid.Id, HasSearch = false, Invalid = true, Problem = (string?)invalid.Reason, Failing = true,
            Origin = (object?)null, Detached = false, CanRevert = false},
                _ => null
            },
            Suwayomi = s is SuwayomiSource suwayomi
                ? new { suwayomi.SourceId, suwayomi.SiteName, suwayomi.Lang, suwayomi.MixedLanguage, suwayomi.ChapterLanguage, suwayomi.NeedsSetup, suwayomi.Missing }
                : null,
            NeedsFlareSolverr = s.Capabilities.HasFlag(SourceCapabilities.NeedsFlareSolverr),

            SupportsLanguageFilter = s.Capabilities.HasFlag(SourceCapabilities.SupportsLanguageFilter),

            ScanlationGroups = s is IScanlationGroupSource,
            s.SupportedLanguages,
            Enabled = !disabled.Contains(s.Name, OrdIgnoreCase),
            Kind = s.Kind.ToString().ToLowerInvariant(),
            Content = ContentFlagNames(s.Content),
            Rating = s.Rating.ToString().ToLowerInvariant(),
            DefaultEnabled = SourceAvailability.DefaultsOn(s, instanceLanguage),

            DefaultRank = defaultRank[s.Name],
            Quality = QualityOf(s.Name, library)
        }));
    }

    public record SourceQualitySummary(string Rating, double BitsPerPixel, string Basis, int Samples, int Series);
    static SourceQualitySummary? QualityOf(string sourceName, Dictionary<string, (SourceQualityEstimate Estimate, int Series)> library) {
        if (library.TryGetValue(sourceName, out var own) && own.Estimate.Samples >= LibraryQualityMinSamples && own.Series >= LibraryQualityMinSeries)
            return Summary(own.Estimate.BitsPerPixel, "library", own.Estimate.Samples, own.Series);
        return SourceQualityBaseline.BitsPerPixel.TryGetValue(sourceName, out var baseline)
            ? Summary(baseline, "baseline", 0, 0)
            : null;
        static SourceQualitySummary Summary(double bpp, string basis, int samples, int series) => new(SourceQualityBaseline.Rate(bpp).ToString().ToLowerInvariant(), Round(bpp, 2), basis, samples, series);
    }

    static string[] ContentFlagNames(SourceContent content) =>
        new[] {
        (SourceContent.Manga, "manga"), (SourceContent.Manhwa, "manhwa"), (SourceContent.Manhua, "manhua"),
        (SourceContent.Webtoon, "webtoon"), (SourceContent.Doujinshi, "doujinshi")}
        .Where(pair => content.HasFlag(pair.Item1))
        .Select(pair => pair.Item2)
        .ToArray();
    [HttpGet("metadata")]
    public async Task<IActionResult> SearchMetadata(string query, CancellationToken ct) {
        if (Blank(query)) return Fail("error.search.queryRequired");

        var provider = metadataProviders.First();
        var results = await provider.SearchAsync(query, currentUser.MaxContentRating, ct);
        return Ok(results);
    }

    internal static string? ProxiedCoverUrl(string sourceName, string? coverUrl) =>
        coverUrl is null ? null
        : sourceName.StartsWith(SuwayomiSource.NamePrefix, OrdinalIgnoreCase) &&
          SuwayomiSource.IsThumbnailPath(coverUrl) ? coverUrl
        : $"/api/v1/search/cover?sourceName={Uri.EscapeDataString(sourceName)}" +
          $"&url={Uri.EscapeDataString(coverUrl)}";
}
