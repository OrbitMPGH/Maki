namespace Maki.Api.Controllers;

[ApiController, Route("api/v1")]
public partial class SuwayomiController(
    ILocalizer localizer, IAppSettings settings, SuwayomiSettings suwayomiSettings, SuwayomiClient client,
    SuwayomiTokenStore tokens, SuwayomiMangaIdCache cache, SuwayomiConnectionTester tester, SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability, MakiDbContext db, IHttpClientFactory httpClientFactory,
    ILogger<SuwayomiController> logger, ConnectionTestStore? connectionTests = null) : MakiControllerBase(localizer) {
    public record SuwayomiConnectionSettings(string? Url, string? AuthMode, string? Username, string? Password = null, bool PasswordSet = false);
    public record SuwayomiRefreshResult(bool Reachable, string? Error, int Installed);
    public record SuwayomiSourceLanguage(string? ChapterLanguage);
    static readonly SemaphoreSlim SnapshotGate = new(1, 1);
    [AdminOnly, HttpGet("settings/suwayomi")]
    public async Task<IActionResult> GetConnection(CancellationToken ct) => Ok(
        new SuwayomiConnectionSettings(
        await settings.GetAsync(SuwayomiUrl, ct),
        AuthModeName(SuwayomiSettings.ParseAuthMode(await settings.GetAsync(SettingKeys.SuwayomiAuthMode, ct))),
        await settings.GetAsync(SuwayomiUsername, ct),
        PasswordSet: !Empty(await settings.GetAsync(SuwayomiPassword, ct))));
    [AdminOnly, HttpPut("settings/suwayomi")]
    public async Task<IActionResult> SetConnection(SuwayomiConnectionSettings request, CancellationToken ct) {
        string? url = null;
        if (!Blank(request.Url)) {
            if (!SuwayomiSettings.TryParseBaseUri(request.Url, out var parsed))
                return Fail("error.settings.urlInvalid", new { service = "Suwayomi" });
            url = parsed.GetLeftPart(UriPartial.Authority) + parsed.AbsolutePath.TrimEnd('/');
        }
        if (ParseAuthMode(request.AuthMode) is not { } mode) return Fail("error.suwayomi.authModeInvalid");
        var username = Blank(request.Username) ? null : request.Username.Trim();
        if (mode != Maki.Sources.Suwayomi.SuwayomiAuthMode.None && username is null) return Fail("error.suwayomi.usernameRequired");

        var previousUrl = await settings.GetAsync(SuwayomiUrl, ct);

        var password = mode == Maki.Sources.Suwayomi.SuwayomiAuthMode.None
            ? null
            : request.Password is not null
            ? request.Password.Length == 0 ? null : request.Password
            : !Eq(previousUrl, url)
                ? null
                : await settings.GetAsync(SuwayomiPassword, ct);
        await settings.SetAsync(SuwayomiUrl, url, ct);
        await settings.SetAsync(SettingKeys.SuwayomiAuthMode, AuthModeName(mode), ct);
        await settings.SetAsync(SuwayomiUsername, username, ct);
        await settings.SetAsync(SuwayomiPassword, password, ct);
        tokens.Clear();
        await sourceRegistry.ReloadAsync(ct);
        if (url is not null)
            try { await RefreshSnapshotAsync(ct); } catch (Exception ex) when (IsUnreachable(ex, ct)) {

                logger.LogInformation(ex, "Could not list Suwayomi's sources after saving the connection");
            }
        return await GetConnection(ct);
    }

    [AdminOnly, HttpPost("settings/suwayomi/test")]
    public async Task<IActionResult> TestConnection(SuwayomiConnectionSettings request, CancellationToken ct) {
        var stored = await suwayomiSettings.GetAsync(ct);
        var url = Blank(request.Url) ? stored?.BaseUri.ToString() : request.Url.Trim();
        if (url is null) return Fail("error.suwayomi.notConfigured");
        if (!SuwayomiSettings.TryParseBaseUri(url, out var baseUri))
            return Fail("error.settings.urlInvalid", new { service = "Suwayomi" });
        var mode = request.AuthMode is null ? stored?.AuthMode ?? Maki.Sources.Suwayomi.SuwayomiAuthMode.None : ParseAuthMode(request.AuthMode);
        if (mode is null) return Fail("error.suwayomi.authModeInvalid");

        var sameServer = stored is not null && stored.BaseUri == baseUri;
        var connection = new SuwayomiConnection(
            baseUri, mode.Value, request.Username ?? stored?.Username, request.Password ?? (sameServer ? stored!.Password : null));
        var fingerprint = ConnectionTestStore.SuwayomiFingerprint(connection);
        SuwayomiTestResult result;
        try { result = await tester.TestAsync(connection, ct); } catch (SuwayomiVersionException ex) {
            var args = new { version = ex.Version, minimum = ex.Minimum };
            await RecordTestAsync(fingerprint, false, "error.suwayomi.versionUnsupported", args, ct);
            return Fail("error.suwayomi.versionUnsupported", args);
        } catch (Exception ex) when (IsUnreachable(ex, ct)) {
            logger.LogInformation(ex, "Suwayomi connection test against {Url} failed", baseUri);
            await RecordTestAsync(fingerprint, false, UnreachableKey(ex), null, ct);
            return FailedToReach(ex);
        }
        await RecordTestAsync(fingerprint, true, null, null, ct);
        return Ok(new {
            success = true, version = result.About.Version, buildType = result.About.BuildType, sourceCount = result.SourceCount});
    }

    async Task RecordTestAsync(string fingerprint, bool ok, string? code, object? args, CancellationToken ct) {
        if (connectionTests is null) return;
        try { await connectionTests.RecordAsync(ConnectionTestStore.Suwayomi, fingerprint, ok, code, args, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not record the Suwayomi connection test result");
        }
    }

    [AdminOnly, HttpPost("settings/suwayomi/sources/refresh")]
    public async Task<IActionResult> RefreshSources(CancellationToken ct) {
        if (await suwayomiSettings.GetAsync(ct) is null) return Fail("error.suwayomi.notConfigured");
        try { return Ok(new SuwayomiRefreshResult(true, null, await RefreshSnapshotAsync(ct))); } catch (Exception ex) when (IsUnreachable(ex, ct)) {
            logger.LogInformation(ex, "Could not list Suwayomi's sources");
            return Ok(new SuwayomiRefreshResult(false, Localizer.Get(UnreachableKey(ex)), 0));
        }
    }

    [AdminOnly, HttpPut("settings/suwayomi/sources/{id}")]
    public async Task<IActionResult> SetSourceLanguage(string id, SuwayomiSourceLanguage request, CancellationToken ct) {
        if (await suwayomiSettings.GetAsync(ct) is null) return Fail("error.suwayomi.notConfigured");
        await SnapshotGate.WaitAsync(ct);
        try {
            var stored = (await StoredAsync(ct)).ToList();
            var index = stored.FindIndex(e => e.Id == id);
            if (index < 0) return Fail("error.suwayomi.unknownSource", new { id });

            var entry = stored[index];
            if (!SuwayomiStoredSource.IsMixedLanguage(entry.Lang))
                return Fail("error.suwayomi.chapterLanguageFixed", new { source = entry.DisplayName });
            var language = request.ChapterLanguage?.Trim();
            if (Empty(language))
                return Fail("error.suwayomi.chapterLanguageRequired", new { source = entry.DisplayName });
            if (!LanguageCode().IsMatch(language))
                return Fail("error.suwayomi.chapterLanguageInvalid", new { language });
            stored[index] = entry with { ChapterLanguage = language };
            await settings.SetAsync(SuwayomiSources, SuwayomiSettings.Serialize(stored), ct);
        } finally { SnapshotGate.Release(); }
        await sourceRegistry.ReloadAsync(ct);
        return NoContent();
    }

    [HttpGet("suwayomi/thumbnail/{sourceId:long}/{mangaId:int}")]
    public async Task<IActionResult> Thumbnail(long sourceId, int mangaId, CancellationToken ct) {
        var id = sourceId.ToString(Inv);
        var name = SuwayomiSource.NamePrefix + id;
        if (sourceRegistry.Find(name) is not SuwayomiSource || !await sourceAvailability.IsEnabledAsync(name, ct) ||
            await suwayomiSettings.GetAsync(ct) is not { } connection)
            return NotFound();
        try {
            var owner = cache.Owner(connection.BaseUri, mangaId);
            if (owner is null) {
                owner = await client.MangaSourceIdAsync(mangaId, ct);
                if (owner is not null) cache.SetOwner(connection.BaseUri, mangaId, owner);
            }
            if (owner != id) return NotFound();
            using var response = await httpClientFactory.CreateClient(SuwayomiClient.PagesHttpClientName).GetAsync(connection.Resolve($"/api/v1/manga/{mangaId}/thumbnail"), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return BadGatewayMsg("error.search.coverUnavailable");
            var bytes = await SearchController.ReadCappedAsync(response.Content, SearchController.MaxCoverBytes, ct);
            if (bytes is null) return BadGatewayMsg("error.search.coverUnavailable");

            if (ImageValidator.SniffMediaType(bytes) is not { } mediaType)
                return BadGatewayMsg("error.search.notAnImage");
            var acceptsWebp = MediaCoverController.AcceptsWebp(Request);
            (bytes, mediaType) = await SearchController.ShrinkProxiedCoverAsync(bytes, mediaType, acceptsWebp, ct);
            Response.Headers.Append(Microsoft.Net.Http.Headers.HeaderNames.Vary, Microsoft.Net.Http.Headers.HeaderNames.Accept);
            Response.Headers.CacheControl = "private,max-age=86400";
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return File(bytes, mediaType);
        } catch (Exception ex) when (IsUnreachable(ex, ct)) {
            logger.LogDebug(ex, "Suwayomi thumbnail {MangaId} could not be fetched", mangaId);
            return BadGatewayMsg("error.search.coverUnavailable");
        }
    }

    async Task<int> RefreshSnapshotAsync(CancellationToken ct) {
        var live = (await client.ListSourcesAsync(ct)).DistinctBy(s => s.Id).ToList();
        var linked = (await db.SourceMappings.IgnoreQueryFilters().Where(m => m.SourceName.StartsWith(SuwayomiSource.NamePrefix))
                .Select(m => m.SourceName)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet(Ord);
        await SnapshotGate.WaitAsync(ct);
        try {
            var before = await settings.GetAsync(SuwayomiSources, ct);
            var stored = (await StoredAsync(ct)).DistinctBy(e => e.Id).ToDictionary(e => e.Id, Ord);
            var next = live.Select(
                source => new SuwayomiStoredSource(
                source.Id, source.Name, source.DisplayName, source.Lang,
                SuwayomiStoredSource.IsMixedLanguage(source.Lang) ? stored.GetValueOrDefault(source.Id)?.ChapterLanguage : null,
                source.ContentWarning, source.IsNsfw))
                .ToList();
            var liveIds = live.Select(s => s.Id).ToHashSet(Ord);
            next.AddRange(stored.Values.Where(e => !liveIds.Contains(e.Id) && linked.Contains(SuwayomiSource.NamePrefix + e.Id))
                .Select(e => e with { Missing = true }));
            var after = next.Count == 0
                ? null
                : SuwayomiSettings.Serialize(
                next.OrderBy(e => Blank(e.DisplayName) ? e.Name : e.DisplayName, OrdIgnoreCase).ThenBy(e => e.Id, Ord));
            if (Eq(before, after)) return live.Count;
            await settings.SetAsync(SuwayomiSources, after, ct);
        } finally { SnapshotGate.Release(); }
        await sourceRegistry.ReloadAsync(ct);
        return live.Count;
    }

    async Task<IReadOnlyList<SuwayomiStoredSource>> StoredAsync(CancellationToken ct) {
        try { return await suwayomiSettings.StoredAsync(ct); } catch (System.Text.Json.JsonException ex) {
            logger.LogWarning(ex, "The stored Suwayomi source list is not valid JSON; treating it as empty");
            return [];
        }
    }

    static SuwayomiAuthMode? ParseAuthMode(string? value) => value?.Trim().ToLowerInvariant() switch {
        null or "" or "none" => Maki.Sources.Suwayomi.SuwayomiAuthMode.None,
        "basic" => Maki.Sources.Suwayomi.SuwayomiAuthMode.Basic,
        "uilogin" => Maki.Sources.Suwayomi.SuwayomiAuthMode.UiLogin,
        _ => null
    };
    static string AuthModeName(SuwayomiAuthMode mode) => mode switch {
        Maki.Sources.Suwayomi.SuwayomiAuthMode.Basic => "basic",
        Maki.Sources.Suwayomi.SuwayomiAuthMode.UiLogin => "uilogin",
        _ => "none"
    };
    static bool IsUnreachable(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or SourceErrorException or InvalidOperationException or RateLimitException ||
        (ex is TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested);
    static string UnreachableKey(Exception ex) => ex switch {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "error.suwayomi.loginFailed",
        HttpRequestException { StatusCode: { } status } when (int)status is >= 300 and < 400 => "error.suwayomi.redirected",
        _ => "error.suwayomi.noResponse"
    };
    IActionResult FailedToReach(Exception ex) => BadGatewayMsg(UnreachableKey(ex));
    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguageCode();
}
