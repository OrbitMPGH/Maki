namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/settings")]
// Admin per *action*, not per class, because a handful of reads here are things the app needs before
// it knows whether the user is an admin: which page "/" resolves to, whether Discover has its local
// database, the reader's display defaults. Those are listed explicitly below and require only a
// signed-in user; every other endpoint — and every write without exception — is admin-only.
//
// Reads matter as much as writes on the rest: these endpoints return the indexer and Kavita API keys,
// the download client password and the tracker client secrets, all stored in plaintext by design.
//
// "reader", "ui", "discover", "opds" and the per-tracker halves of "scrobble" are per-user, stored in
// UserSettings and read through the scoped IUserSettings — so their writes need no admin policy: a
// caller can only ever change their own. Everything else here describes the deployment (paths,
// indexer/download client/Kavita connections, source priority, updates) or an app registration shared by
// everyone (a tracker's client id and secret), and stays admin-only.
public class SettingsController(
    ILocalizer localizer, IUserLocaleResolver userLocales, SettingsService settings, NamingService naming,
    FlareSolverrClient flareSolverr, Maki.Core.Indexers.IndexerRegistry indexers,
    Maki.Core.Download.TorrentClientRegistry torrentClients, Maki.Core.Kavita.KavitaClient kavita, SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability, MangaBakaDumpService mangaBakaDump, EmbeddingModelStore embeddingModel,
    EmbeddingStore embeddingStore, EmbeddingIndexStatus embeddingStatus, SeriesEmbeddingIndexer embeddingIndexer,
    PrebuiltIndexInstaller prebuiltIndex, RecoGraphInstaller recoGraph, RecoGraphCache recoGraphCache,
    CoReadInstaller coReadInstaller, CoReadCache coReadCache, EaseInstaller easeInstaller, EaseCache easeCache,
    ReaderCohortInstaller readerCohortInstaller, ReaderCohortCache readerCohortCache, TasteVectorInstaller tasteVectorInstaller,
    VectorIndexCache vectorIndexCache, EmbeddingModelSwitcher modelSwitcher, Maki.Data.MakiDbContext db,
    UpdateCheckService updateCheck, ICurrentUser currentUser, IUserSettings userSettings, KavitaUserResolver kavitaUser,
    KavitaLiveReadSync kavitaLive, ISchedulerFactory schedulerFactory, IServiceScopeFactory scopeFactory,
    ILogger<SettingsController> logger, AccountSecurityAlerts? alerts = null, IScrobbleTokenStore? scrobbleTokens = null,
    MangaUpdatesTracker? mangaUpdates = null, KitsuTracker? kitsu = null, ConnectionTestStore? connectionTests = null) : ControllerBase {
    public record FlareSolverrSettings(string? Url);
    public record IndexerConnection(string? Backend, string? Url, string? ApiKey);
    public record DownloadClientSettings(string? Kind, string? Url, string? Username, string? Password, string? Label, string? PathMapFrom, string? PathMapTo);
    public record TorrentLifecycleSettings(int StallHours, double? SeedRatio, int? SeedMinutes);
    public record SeedLimitImport(double? SeedRatio, int? SeedMinutes, bool Found);
    public record MetadataSettingsResponse(bool DumpPresent, long? DumpSizeBytes, DateTime? DumpRefreshedAt, bool DumpDownloadFailed);
    public record MonitoringSettings(bool? UnmonitorSpecials, string? DefaultMode = null, bool? SkipChapterZero = null);
    public record LibrarySettings(
        bool WriteComicInfo, string FolderNamingMode, Dictionary<string, string>? IncognitoByRating = null,
        bool? WriteCoverToFolder = null, string? SeriesFolderFormat = null, string? ChapterFormat = null,
        bool? RenameImportedFiles = null, string? NewSeriesMonitorMode = null, string? ChapterTitleFormat = null);
    public record NamingTokenDto(
        string Token, string Category, string Description, string Example,
        bool AllowInDisplay = false, string? DisplayExample = null);
    public record NamingPreviewRequest(string? SeriesFolderFormat, string? ChapterFormat, string? ChapterTitleFormat = null);
    public record NamingPreviewResponse(
        string SeriesFolder, string ChapterFile, IReadOnlyList<string> SeriesFolderErrors, IReadOnlyList<string> ChapterErrors,
        string ChapterTitleTitled = "", string ChapterTitleUntitled = "", string ChapterTitleOneShot = "",
        IReadOnlyList<string>? ChapterTitleErrors = null);
    public record NameParsingSettings(IReadOnlyList<string> Languages);
    public record NameParsingLanguageDto(string Code, IReadOnlyList<string> VolumeWords, IReadOnlyList<string> ChapterWords);
    public record NameParsingSettingsDto(IReadOnlyList<string> Languages, IReadOnlyList<NameParsingLanguageDto> Available);
    public record SetupStatus(bool Completed);
    public record DownloadSettings(
        int ConcurrentChapters, bool RetryEnabled, int RetryMaxAttempts, int SmartDownloadChaptersLeft, int SmartDownloadChapters,
        int ItemTimeoutMinutes, bool UseHardlinks = true, int? BulkHoldThreshold = null, string? SourceOrder = null,
        bool? ScoutOnMatch = null, bool? AdaptiveRefresh = null, string? RemoveCompleted = null, bool? RemoveData = null,
        bool? VolumeFirst = null);
    public record UpgradeSettings(
        bool Enabled, int? DefaultProfileId, int ScanHour = 4, int MaxPerDay = 25, int MaxProbesPerRun = 50,
        int QuietPeriodDays = 7, int TrashRetentionDays = 14, bool ScanIncognito = true, bool VolumeSearch = true,
        long TorrentAutoGrabMaxBytes = UpgradeOptions.DefaultAutoGrabMaxBytes, int VolumeMissingTolerance = 3,
        int VolumeSearchesPerRun = 10, int ProposalExpiryDays = 30, bool AutoApprove = false,
        long AutoApproveMaxBytes = Maki.Core.Quality.ProposalAutoApproval.DefaultMaxBytes, bool MissingSearch = true,
        int TorrentMinSeeders = UpgradeOptions.DefaultMinSeeders, bool UnreadOnly = false);
    public record ReadFileCleanupSettings(bool Enabled, int Days, bool KeepLast);
    public record SignInPageSettings(bool CoverMosaic);
    public record UserModeSettings(bool SingleUser, bool Available);
    public record SetUserModeRequest(bool SingleUser);
    public record LoginNameSettings(bool Visible);
    public record BackupSettings(int Retention, bool? Scheduled = null);
    public record UpdateSettings(bool CheckForUpdates);
    public record DiscoverSettings(string MaxContentRating);
    public record KavitaSettings(string? Url, string? ApiKey, string? PathMapFrom, string? PathMapTo, int? UserId = null, int? ResolvedUserId = null);
    public record ReaderSettings(
        Maki.Core.Reading.ReaderPrefsSpec Defaults, bool PushToKavita, int? KavitaUserId = null,
        bool? PullFromKavita = null, KavitaLiveStatus? KavitaLive = null, string? EnhanceDefault = null);
    public record UiSettings(
        string StartPage, HomeLayoutSpec HomeLayout, SeriesSectionsSpec? SeriesSections = null,
        string? TitleLanguage = null, string? Language = null, DiscoverLayoutSpec? DiscoverLayout = null,
        string? CardProgress = null, string? CardProgressAuto = null);
    public record AnnouncementsResponse(bool Language, bool Appearance);
    public record OpdsSettings(bool Enabled, bool TrackProgress, string? Password = null, bool? Komga = null);
    public record SecuritySettings(bool RequireHttps, string TrustedProxies, int LockoutMaxAttempts, int LockoutMinutes, int SessionDays);
    public record OidcSettings(
        bool Enabled, string Authority, string ClientId, string ClientSecret, string Scopes, string DisplayName, bool OidcOnly,
        bool AutoProvision, string UsernameClaim, string AdminClaim, string PermissionClaim, string? RedirectPath = null,
        bool BreakGlassActive = false);
    public record OpdsSettingsResponse(bool Enabled, bool TrackProgress, bool HasToken, string? TokenPrefix, string? FeedUrl, bool Komga = false);
    private static bool IsValidServiceUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));
    private IActionResult UrlError(string service) => this.Fail(localizer, "error.settings.urlInvalid", new { service });
    private Task SetBoolAsync(string key, bool value, CancellationToken ct) => settings.SetAsync(key, value ? "true" : "false", ct);
    private Task SetIntAsync(string key, long value, CancellationToken ct) => settings.SetAsync(key, value.ToString(CultureInfo.InvariantCulture), ct);
    private async Task<bool> IsNotFalseAsync(string key, CancellationToken ct) =>
        !string.Equals(await settings.GetAsync(key, ct), "false", StringComparison.OrdinalIgnoreCase);
    private async Task<IActionResult> SetEnabledAsync(string key, bool enabled, CancellationToken ct) {
        await SetBoolAsync(key, enabled, ct);
        return Ok(new { Enabled = enabled });
    }

    private async Task SetManyAsync(CancellationToken ct, params (string Key, string? Value)[] pairs) {
        foreach (var (key, value) in pairs) await settings.SetAsync(key, value, ct);
    }

    private static string BoolStr(bool value) => value ? "true" : "false";
    private static string IntStr(long value) => value.ToString(CultureInfo.InvariantCulture);
    [Authorize(Policy = Policies.Admin), HttpGet("monitoring")]
    public async Task<IActionResult> GetMonitoring(CancellationToken ct) => Ok(
        new MonitoringSettings(
        await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true",
        MonitorDefaults.Parse(await settings.GetAsync(SettingKeys.MonitoringDefaultMode, ct)).ToString(),
        await settings.GetAsync(SettingKeys.MonitoringSkipChapterZero, ct) == "true"));
    [Authorize(Policy = Policies.Admin), HttpPut("monitoring")]
    public async Task<IActionResult> SetMonitoring([FromBody] MonitoringSettings request, CancellationToken ct) {
        if (request.DefaultMode is { } defaultMode) {
            if (!Enum.TryParse<NewChapterMonitorMode>(defaultMode, true, out var mode) ||
                !MonitorDefaults.Choosable.Contains(mode))
                return this.Fail(localizer, "error.settings.invalidMonitorMode");
            await settings.SetAsync(SettingKeys.MonitoringDefaultMode, mode.ToString(), ct);
        }
        if (request.UnmonitorSpecials is { } unmonitorSpecials)
            await settings.SetAsync(SettingKeys.MonitoringUnmonitorSpecials, unmonitorSpecials ? "true" : "false", ct);
        if (request.SkipChapterZero is { } skipChapterZero)
            await settings.SetAsync(SettingKeys.MonitoringSkipChapterZero, skipChapterZero ? "true" : "false", ct);
        return await GetMonitoring(ct);
    }

    [HttpGet("reader")]
    public async Task<IActionResult> GetReader([FromServices] Maki.Api.Services.Upscaling.UpscaleModelStore upscaleModels, CancellationToken ct) {
        var stored = await userSettings.GetManyAsync([SettingKeys.ReaderPrefs, SettingKeys.ReaderPushToKavita, SettingKeys.ReaderPullFromKavita], ct);
        return Ok(
        new ReaderSettings(Maki.Core.Reading.ReaderPrefsSpec.Parse(stored.GetValueOrDefault(SettingKeys.ReaderPrefs)).WithAutoWebtoon(true), stored.GetValueOrDefault(SettingKeys.ReaderPushToKavita) == "true", KavitaUserId: await kavitaUser.ResolveAsync(ct), PullFromKavita: stored.GetValueOrDefault(SettingKeys.ReaderPullFromKavita) == "true", KavitaLive: kavitaLive.Status, EnhanceDefault: (await Maki.Api.Services.Upscaling.UpscaleSetup.DefaultModelAsync(
            settings, upscaleModels, HttpContext?.RequestServices.GetService<Maki.Api.Services.Upscaling.UpscaleModelCatalog>(),
            HttpContext?.RequestServices.GetService<Maki.Api.Services.Upscaling.UpscaleEngines>(), ct))?.Value));
    }

    [HttpPut("reader")]
    public async Task<IActionResult> SetReader(
        [FromBody] ReaderSettings request, [FromServices] Maki.Api.Services.Upscaling.UpscaleModelStore upscaleModels, CancellationToken ct) {
        var defaults = (request.Defaults ?? new Maki.Core.Reading.ReaderPrefsSpec())
            .KeepingPick(await userSettings.GetAsync(SettingKeys.ReaderPrefs, ct)).Sanitized();
        await userSettings.SetAsync(SettingKeys.ReaderPrefs, Maki.Core.Reading.ReaderPrefsSpec.Serialize(defaults), ct);
        await userSettings.SetAsync(SettingKeys.ReaderPushToKavita, request.PushToKavita ? "true" : "false", ct);
        if (request.PullFromKavita is { } pull) {
            await userSettings.SetAsync(SettingKeys.ReaderPullFromKavita, pull ? "true" : "false", ct);
            kavitaLive.Nudge();
        }
        return await GetReader(upscaleModels, ct);
    }

    // Needs UseOpds, not admin: the catalogue, its switches and its token are all this user's own, and
    // a reader-only account being able to point a reading app at its own library is the point.
    [Authorize(Policy = Policies.UseOpds), HttpGet("opds")]
    public async Task<IActionResult> GetOpds(CancellationToken ct) {
        var existing = await CurrentOpdsKeyAsync(ct);
        var stored = await userSettings.GetManyAsync([SettingKeys.OpdsEnabled, SettingKeys.OpdsTrackProgress, SettingKeys.KomgaEnabled], ct);
        return Ok(
        new OpdsSettingsResponse(
            stored.GetValueOrDefault(SettingKeys.OpdsEnabled) == "true",
            stored.GetValueOrDefault(SettingKeys.OpdsTrackProgress) != "false", existing is not null, existing?.Prefix,
            FeedUrl: null, stored.GetValueOrDefault(SettingKeys.KomgaEnabled) == "true"));
    }

    [Authorize(Policy = Policies.UseOpds), CookieSessionOnly, LoginRateLimit, HttpPut("opds")]
    public async Task<IActionResult> SetOpds(
        [FromBody] OpdsSettings request, [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn, [FromServices] OidcRuntimeOptions oidc, CancellationToken ct) {
        var existing = await CurrentOpdsKeyAsync(ct);
        var mints = request.Enabled && existing is null;
        if (mints && await ConfirmOpdsPasswordAsync(users, signIn, oidc, request.Password) is { } refused) return refused;
        await userSettings.SetAsync(SettingKeys.OpdsEnabled, request.Enabled ? "true" : "false", ct);
        await userSettings.SetAsync(SettingKeys.OpdsTrackProgress, request.TrackProgress ? "true" : "false", ct);
        if (request.Komga is { } komga) await userSettings.SetAsync(SettingKeys.KomgaEnabled, komga ? "true" : "false", ct);
        OpdsAccessService.EvictUser(currentUser.UserId);
        var komgaEnabled = request.Komga ?? await userSettings.GetAsync(SettingKeys.KomgaEnabled, ct) == "true";
        if (mints) {
            var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
            return Ok(new OpdsSettingsResponse(true, request.TrackProgress, true, prefix, feedUrl, komgaEnabled));
        }
        return Ok(new OpdsSettingsResponse(request.Enabled, request.TrackProgress, existing is not null, existing?.Prefix, FeedUrl: null, komgaEnabled));
    }

    [Authorize(Policy = Policies.UseOpds), CookieSessionOnly, LoginRateLimit, HttpPost("opds/token")]
    public async Task<IActionResult> RotateOpdsToken(
        [FromBody] Maki.Api.Dtos.ConfirmPasswordRequest? request, [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn, [FromServices] OidcRuntimeOptions oidc, CancellationToken ct) {
        if (await ConfirmOpdsPasswordAsync(users, signIn, oidc, request?.Password) is { } refused) return refused;
        var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
        OpdsAccessService.EvictUser(currentUser.UserId);
        var stored = await userSettings.GetManyAsync([SettingKeys.OpdsEnabled, SettingKeys.OpdsTrackProgress, SettingKeys.KomgaEnabled], ct);
        return Ok(
        new OpdsSettingsResponse(
            stored.GetValueOrDefault(SettingKeys.OpdsEnabled) == "true",
            stored.GetValueOrDefault(SettingKeys.OpdsTrackProgress) != "false", true, prefix, feedUrl,
            stored.GetValueOrDefault(SettingKeys.KomgaEnabled) == "true"));
    }

    private async Task<IActionResult?> ConfirmOpdsPasswordAsync(UserManager<MakiUser> users, SignInManager<MakiUser> signIn, OidcRuntimeOptions oidc, string? password) {
        var user = await users.FindByIdAsync(currentUser.UserId.ToString(CultureInfo.InvariantCulture));
        if (user is null) return Unauthorized();
        if (await AccountCredentials.ConfirmForMintAsync(users, signIn, oidc, user, password, AccountCredentials.SessionSignedInAt(HttpContext), TimeProvider.System) is { } key)
            return key == AccountCredentials.RecentSignInRequiredKey ? this.Forbidden(localizer, key) : this.Fail(localizer, key);
        return null;
    }

    private Task<UserApiKey?> CurrentOpdsKeyAsync(CancellationToken ct) =>
        db.UserApiKeys.AsNoTracking()
            .Where(k => k.UserId == currentUser.UserId && k.Scope == UserApiKeyScope.Opds && k.RevokedAt == null)
            .OrderByDescending(k => k.Id)
            .FirstOrDefaultAsync(ct);
    private async Task<(string Prefix, string FeedUrl)> MintOpdsKeyAsync(CancellationToken ct) {
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var secret = ApiKeyCrypto.Generate();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var replaced = await db.UserApiKeys
            .Where(k => k.UserId == currentUser.UserId && k.Scope == UserApiKeyScope.Opds && k.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RevokedAt, now), ct);
        db.UserApiKeys.Add(
        new UserApiKey {
            UserId = currentUser.UserId, Name = "OPDS feed", KeyHash = ApiKeyCrypto.Hash(secret),
            Prefix = ApiKeyCrypto.Prefix(secret), Scope = UserApiKeyScope.Opds, CreatedAt = now});
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (alerts is not null)
            await alerts.RaiseAsync(currentUser.UserId,
                replaced > 0 ? AccountSecurityAlerts.OpdsTokenRotated : AccountSecurityAlerts.OpdsTokenCreated, ct: ct);
        // Root-relative on purpose. Building an absolute URL from Request.Scheme/Host hands out an
        // http:// link through any TLS-terminating proxy that doesn't rewrite it.
        return (ApiKeyCrypto.Prefix(secret), $"/api/v1/opds/{secret}");
    }

    [HttpGet("ui")]
    public async Task<IActionResult> GetUi(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync(
        [SettingKeys.UiStartPage, SettingKeys.UiHomeSections, SettingKeys.UiSeriesSections, SettingKeys.UiTitleLanguage, SettingKeys.UiLanguage, SettingKeys.UiDiscoverSections, SettingKeys.UiCardProgress],
        ct);
        var stored = rows.GetValueOrDefault(SettingKeys.UiStartPage);
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        var layout = HomeLayoutSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiHomeSections), homeRails);
        var discoverLayout = DiscoverLayoutSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiDiscoverSections), discoverRails);
        var seriesSections = SeriesSectionsSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiSeriesSections));
        // An unsupported stored language reads as "no preference" rather than erroring, the same way
        // an unrecognised start page does: a row written by a build that shipped a catalogue this one
        // does not must not leave the settings page unable to load.
        return Ok(
        new UiSettings(
            StartPage.IsValid(stored) ? stored! : StartPage.Default, layout, seriesSections,
            rows.GetValueOrDefault(SettingKeys.UiTitleLanguage),
            SupportedLanguages.Match(rows.GetValueOrDefault(SettingKeys.UiLanguage)), discoverLayout,
            Maki.Api.Services.CardProgress.Normalize(rows.GetValueOrDefault(SettingKeys.UiCardProgress)),
            await CardProgressAutoAsync(ct)));
    }

    private async Task<string> CardProgressAutoAsync(CancellationToken ct) =>
        await Maki.Api.Services.CardProgress.ResolveAutoAsync(
            db, currentUser.UserId,
            Maki.Api.Services.UserTimeZone.FromId(await userSettings.GetAsync(SettingKeys.UserTimeZone, ct)) ?? TimeZoneInfo.Utc,
            DateTime.UtcNow, ct);
    [HttpPut("ui")]
    public async Task<IActionResult> SetUi([FromBody] UiSettings request, CancellationToken ct) {
        if (!StartPage.IsValid(request.StartPage))
            return this.Fail(localizer, "error.settings.unknownStartPage", new { page = request.StartPage });
        // Turning Home off while it is the start page would leave "/" pointing at a page the client
        // then bounces away from. The client already falls back for exactly this, but storing the
        // contradiction means the setting silently disagrees with what the user sees; resolve it here.
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        var layout = (request.HomeLayout ?? HomeLayoutSpec.Default).Merge(homeRails);
        var discoverLayout = request.DiscoverLayout is { } requestedDiscover
            ? requestedDiscover.Merge(discoverRails)
            : DiscoverLayoutSpec.Parse(await userSettings.GetAsync(SettingKeys.UiDiscoverSections, ct), discoverRails);
        var startPage = !layout.Enabled && request.StartPage == StartPage.Home ? StartPage.Library : request.StartPage;
        var seriesSections = request.SeriesSections ?? SeriesSectionsSpec.Default;
        // Normalized rather than validated: any code the metadata provider might tag a title with is
        // legal, so there is no list to check against, and an unknown one simply matches nothing.
        // A blank value deletes the row (IUserSettings.SetAsync), which is what "no preference" is.
        var titleLanguage = string.Join(',', LocalizedTitle.ParsePreference(request.TitleLanguage).Select(c => c.ToLowerInvariant()));
        // Validated rather than normalized, the opposite of the line above: a title-language code
        // Maki does not know simply matches no title, but a UI language with no catalogue behind it
        // renders every string in the app as an internal hash. Anything unsupported is refused
        // outright instead of being quietly stored; blank deletes the row, which is "follow the
        // browser".
        // Resolved rather than exact-matched, so a client sending a regional tag gets the nearest
        // catalogue ("de-AT" stores as "de") instead of a 400. Only a code that resolves to nothing
        // is refused. The picker itself only ever sends codes straight off the list.
        var language = SupportedLanguages.Match(request.Language);
        if (!string.IsNullOrWhiteSpace(request.Language) && language is null)
            return this.Fail(localizer, "error.settings.unsupportedLanguage", new { language = request.Language });
        await userSettings.SetAsync(SettingKeys.UiStartPage, startPage, ct);
        await userSettings.SetAsync(SettingKeys.UiHomeSections, HomeLayoutSpec.Serialize(layout, homeRails), ct);
        await userSettings.SetAsync(SettingKeys.UiSeriesSections, SeriesSectionsSpec.Serialize(seriesSections), ct);
        await userSettings.SetAsync(SettingKeys.UiTitleLanguage, titleLanguage, ct);
        await userSettings.SetAsync(SettingKeys.UiLanguage, language, ct);
        if (request.DiscoverLayout is not null)
            await userSettings.SetAsync(SettingKeys.UiDiscoverSections, DiscoverLayoutSpec.Serialize(discoverLayout, discoverRails), ct);
        var cardProgress = request.CardProgress is null
            ? Maki.Api.Services.CardProgress.Normalize(await userSettings.GetAsync(SettingKeys.UiCardProgress, ct))
            : Maki.Api.Services.CardProgress.Normalize(request.CardProgress);
        if (request.CardProgress is not null) {
            // "auto" is the default, so it is stored as no row at all.
            await userSettings.SetAsync(SettingKeys.UiCardProgress, cardProgress == Maki.Api.Services.CardProgress.Auto ? "" : cardProgress, ct);
        }
        // Anything rendered outside a request (a webhook, a pushed notification) reads this through a
        // short cache, so without this a language change would not reach it for up to five minutes.
        userLocales.Forget(currentUser.UserId);
        return Ok(
            new UiSettings(startPage, layout, seriesSections, titleLanguage, language, discoverLayout, cardProgress, await CardProgressAutoAsync(ct)));
    }

    private async Task<(List<int> Home, List<int> Discover)> RailIdsAsync(CancellationToken ct) {
        var rails = await db.SavedFilters.Where(f => f.Scope == SavedFilter.HomeRailScope || f.Scope == SavedFilter.DiscoverRailScope)
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Id)
            .Select(f => new { f.Id, f.Scope })
            .ToListAsync(ct);
        return (
            rails.Where(r => r.Scope == SavedFilter.HomeRailScope).Select(r => r.Id).ToList(),
            rails.Where(r => r.Scope == SavedFilter.DiscoverRailScope).Select(r => r.Id).ToList());
    }

    [HttpGet("announcements")]
    public async Task<IActionResult> GetAnnouncements(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([SettingKeys.UiLanguageAnnouncement, SettingKeys.UiAppearanceAnnouncement], ct);
        return Ok(
            new AnnouncementsResponse(rows.GetValueOrDefault(SettingKeys.UiLanguageAnnouncement) == "pending", rows.GetValueOrDefault(SettingKeys.UiAppearanceAnnouncement) == "pending"));
    }

    [HttpPost("announcements/language/seen")]
    public async Task<IActionResult> SeenLanguageAnnouncement(CancellationToken ct) {
        await userSettings.SetAsync(SettingKeys.UiLanguageAnnouncement, "seen", ct);
        return NoContent();
    }

    public record RatingPromptsSettings(bool Enabled, bool Volumes = false);
    [HttpGet("rating-prompts")]
    public async Task<IActionResult> GetRatingPrompts(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([SettingKeys.RatingPrompts, SettingKeys.RatingPromptsVolumes], ct);
        return Ok(
            new RatingPromptsSettings(rows.GetValueOrDefault(SettingKeys.RatingPrompts) != "off", rows.GetValueOrDefault(SettingKeys.RatingPromptsVolumes) == "on"));
    }

    [HttpPut("rating-prompts")]
    public async Task<IActionResult> SetRatingPrompts([FromBody] RatingPromptsSettings request, CancellationToken ct) {
        // Each default is the absence of a row, so going back to it deletes the row.
        await userSettings.SetAsync(SettingKeys.RatingPrompts, request.Enabled ? "" : "off", ct);
        await userSettings.SetAsync(SettingKeys.RatingPromptsVolumes, request.Volumes ? "on" : "", ct);
        return Ok(request);
    }

    public record RatingCategoryRequest(string? Key, string? Name, bool Enabled, double Weight);
    public record RatingsSettingsRequest(string? Precision, List<RatingCategoryRequest?>? Categories);
    public record RatingsSettings(string Precision, IReadOnlyList<RatingCategory> Categories);
    [HttpGet("ratings")]
    public async Task<IActionResult> GetRatings(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([SettingKeys.RatingPrecision, SettingKeys.RatingCategories], ct);
        return Ok(
            new RatingsSettings(rows.GetValueOrDefault(SettingKeys.RatingPrecision) == "decimal" ? "decimal" : "whole", RatingCategoryDefaults.Parse(rows.GetValueOrDefault(SettingKeys.RatingCategories))));
    }

    [HttpPut("ratings")]
    public async Task<IActionResult> SetRatings([FromBody] RatingsSettingsRequest request, CancellationToken ct) {
        if (request.Precision is not ("whole" or "decimal")) return this.Fail(localizer, "error.settings.invalidRatingPrecision");
        var categories = request.Categories?
            .Select(c => c?.Key is null ? null : new RatingCategory(c.Key, c.Name, c.Enabled, c.Weight))
            .ToList();
        if (RatingCategoryDefaults.Normalize(categories) is not { } normalized)
            return this.Fail(localizer, "error.settings.invalidRatingCategories");
        // Each default is the absence of a row, so going back to it deletes the row.
        await userSettings.SetAsync(SettingKeys.RatingPrecision, request.Precision == "decimal" ? "decimal" : "", ct);
        await userSettings.SetAsync(SettingKeys.RatingCategories,
            normalized.SequenceEqual(RatingCategoryDefaults.Defaults) ? "" : RatingCategoryDefaults.Serialize(normalized), ct);
        return Ok(new RatingsSettings(request.Precision, normalized));
    }

    public record ReadingStatusSettings(int? AutoHoldDays, int? AutoDropDays);
    [HttpGet("reading-status")]
    public async Task<IActionResult> GetReadingStatus(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([SettingKeys.ReadingAutoHoldDays, SettingKeys.ReadingAutoDropDays], ct);
        return Ok(
            new ReadingStatusSettings(ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(SettingKeys.ReadingAutoHoldDays)), ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(SettingKeys.ReadingAutoDropDays))));
    }

    [HttpPut("reading-status")]
    public async Task<IActionResult> SetReadingStatus([FromBody] ReadingStatusSettings request, CancellationToken ct) {
        if (request.AutoHoldDays is < 1 or > ReadingStatusAutoService.MaxDays ||
            request.AutoDropDays is < 1 or > ReadingStatusAutoService.MaxDays)
            return this.Fail(localizer, "error.settings.readingStatusDays", new { max = ReadingStatusAutoService.MaxDays });
        await userSettings.SetAsync(SettingKeys.ReadingAutoHoldDays, request.AutoHoldDays?.ToString(CultureInfo.InvariantCulture) ?? "", ct);
        await userSettings.SetAsync(SettingKeys.ReadingAutoDropDays, request.AutoDropDays?.ToString(CultureInfo.InvariantCulture) ?? "", ct);
        return Ok(request);
    }

    public record ShortcutSettingsRequest(Dictionary<string, List<string>?>? Bindings);
    public record ShortcutSettings(IReadOnlyDictionary<string, IReadOnlyList<string>> Bindings);
    [HttpGet("shortcuts")]
    public async Task<IActionResult> GetShortcuts(CancellationToken ct) =>
        Ok(new ShortcutSettings(ShortcutBindings.Parse(await userSettings.GetAsync(SettingKeys.UiShortcuts, ct))));
    [HttpPut("shortcuts")]
    public async Task<IActionResult> SetShortcuts([FromBody] ShortcutSettingsRequest request, CancellationToken ct) {
        if (ShortcutBindings.Normalize(request.Bindings) is not { } normalized)
            return this.Fail(localizer, "error.settings.invalidShortcuts");
        await userSettings.SetAsync(SettingKeys.UiShortcuts, ShortcutBindings.Serialize(normalized), ct);
        return Ok(new ShortcutSettings(normalized));
    }

    [HttpPost("announcements/appearance/seen")]
    public async Task<IActionResult> SeenAppearanceAnnouncement(CancellationToken ct) {
        await userSettings.SetAsync(SettingKeys.UiAppearanceAnnouncement, "seen", ct);
        return NoContent();
    }

    public record CreditScanSettings(bool Enabled);
    [HttpGet("creditscan"), Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> GetCreditScan(CancellationToken ct) =>
        Ok(new CreditScanSettings(await settings.GetAsync(SettingKeys.CreditScanEnabled, ct) == "true"));
    [HttpPut("creditscan"), Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> SetCreditScan([FromBody] CreditScanSettings request, [FromServices] CreditScanWorker creditScan, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.CreditScanEnabled, request.Enabled ? "true" : "false", ct);
        creditScan.SetEnabled(request.Enabled);
        return Ok(request);
    }

    public record WatermarkSettings(
        bool Enabled, int Series = 0, int Files = 0, int Searched = 0, int Total = 0, WatermarkWorking? Working = null, bool Idle = false);
    public record WatermarkWorking(string Series, string Phase, int File, int Files, bool Holding);
    public record WatermarkSwitch(bool Enabled);
    [HttpGet("watermarks"), Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> GetWatermarks([FromServices] WatermarkScanWorker worker, CancellationToken ct) {
        var enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, ct) == "true";
        if (!enabled) return Ok(new WatermarkSettings(false));
        var marked = db.WatermarkScans.IgnoreQueryFilters().Where(r => r.Version == WatermarkScanWorker.Version && r.Hits != "");
        var series = await marked.Select(r => r.SeriesId).Distinct().CountAsync(ct);
        var files = await marked.CountAsync(ct);
        var (searched, total) = await worker.ProgressAsync(ct);
        var current = worker.Current;
        var working = current.Series is null || current.Idle
            ? null
            : new WatermarkWorking(current.Series,
                current.Phase == WatermarkScanWorker.ScanPhase.Searching ? "searching" : "learning",
                current.File, current.Files, current.Holding);
        return Ok(new WatermarkSettings(enabled, series, files, searched, total, working, current.Idle));
    }

    [HttpPut("watermarks"), Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> SetWatermarks([FromBody] WatermarkSwitch request, [FromServices] WatermarkScanWorker worker, CancellationToken ct) {
        await worker.SetEnabledAsync(request.Enabled, ct);
        return Ok(request);
    }

    [HttpGet("library")]
    public async Task<IActionResult> GetLibrary(CancellationToken ct) {
        var mode = await settings.GetAsync(SettingKeys.LibraryFolderNamingMode, ct);
        var incognito = IncognitoRatingRules.Parse(await settings.GetAsync(SettingKeys.LibraryIncognitoByRating, ct));
        // Every rating is spelled out, including the ones set to Off: the client renders one control
        // per rating either way, and a response that only carried the non-Off entries would make the
        // stored-but-off and never-configured cases indistinguishable on the way back in.
        return Ok(
        new LibrarySettings(
            await settings.GetAsync(SettingKeys.LibraryWriteComicInfo, ct) != "false",
            Maki.Core.Naming.FolderNamingMode.IsValid(mode) ? mode! : Maki.Core.Naming.FolderNamingMode.Default,
            ContentRating.All.ToDictionary(r => r, r => IncognitoRatingRules.Resolve(incognito, r).ToString()),
            await settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) == "true",
            await naming.SeriesFolderFormatAsync(ct), await naming.ChapterFormatAsync(ct),
            await settings.GetAsync(SettingKeys.LibraryRenameImportedFiles, ct) != "false",
            (await MonitorDefaults.ForNewSeriesAsync(settings, ct)).ToString(),
            await naming.ChapterTitleFormatAsync(ct) ?? string.Empty));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("library")]
    public async Task<IActionResult> SetLibrary([FromBody] LibrarySettings request, CancellationToken ct) {
        if (!Maki.Core.Naming.FolderNamingMode.IsValid(request.FolderNamingMode))
            return this.Fail(localizer, "error.settings.unknownFolderNamingMode", new { mode = request.FolderNamingMode });
        if (request.IncognitoByRating is { } rules) {
            var parsed = new Dictionary<string, IncognitoMode>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rating, mode) in rules) {
                if (!ContentRating.IsValid(rating))
                    return this.Fail(localizer, "error.settings.unknownContentRating", new { rating });
                if (!Enum.TryParse<IncognitoMode>(mode, true, out var parsedMode) || !Enum.IsDefined(parsedMode))
                    return this.Fail(localizer, "error.settings.unknownIncognitoMode", new { mode });
                parsed[rating] = parsedMode;
            }
            await settings.SetAsync(SettingKeys.LibraryIncognitoByRating, IncognitoRatingRules.Serialize(parsed), ct);
        }
        // Both formats validate before anything is written: a format that only fails at download
        // time fails inside a worker, hours later, with a half-named file already on disk.
        foreach (var (format, fieldKey) in new[] {
            (request.SeriesFolderFormat, "error.naming.fieldSeriesFolder"),
            (request.ChapterFormat, "error.naming.fieldChapterFormat")}) {
            if (format is null) continue;
            if (Maki.Core.Naming.NamingFormatter.Validate(format) is { Count: > 0 } errors) {
                var reason = string.Join("; ", errors.Select(e => localizer.Get(e.Key, e.Args)));
                return this.Fail(localizer, "error.naming.formatInvalid", new { field = localizer.Get(fieldKey), reason });
            }
        }
        if (request.ChapterTitleFormat is { } requestedTitleFormat &&
            Maki.Core.Naming.NamingFormatter.ValidateDisplay(requestedTitleFormat) is { Count: > 0 } titleErrors) {
            var reason = string.Join("; ", titleErrors.Select(e => localizer.Get(e.Key, e.Args)));
            return this.Fail(localizer, "error.naming.formatInvalid",
                new { field = localizer.Get("error.naming.fieldChapterTitleFormat"), reason });
        }
        var coverToFolderWasOff = await settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) != "true";
        await settings.SetAsync(SettingKeys.LibraryWriteComicInfo, request.WriteComicInfo ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.LibraryFolderNamingMode, request.FolderNamingMode, ct);
        if (request.WriteCoverToFolder is { } writeCoverToFolder)
            await settings.SetAsync(SettingKeys.LibraryWriteCoverToFolder, writeCoverToFolder ? "true" : "false", ct);
        if (request.RenameImportedFiles is { } renameImportedFiles)
            await settings.SetAsync(SettingKeys.LibraryRenameImportedFiles, renameImportedFiles ? "true" : "false", ct);
        if (request.SeriesFolderFormat is { } seriesFolderFormat)
            await settings.SetAsync(SettingKeys.LibrarySeriesFolderFormat, seriesFolderFormat, ct);
        if (request.ChapterFormat is { } chapterFormat)
            await settings.SetAsync(SettingKeys.LibraryChapterFormat, chapterFormat, ct);
        if (request.ChapterTitleFormat is { } chapterTitleFormat)
            await settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, chapterTitleFormat.Trim(), ct);
        // Backfill immediately on the off→on transition so series already in the library don't
        // have to wait for their next cover refresh. Detached rather than a Quartz job: it's pure
        // local file copies off the already-downloaded MediaCover cache, no network involved, so it
        // needs no durability or status tracking, just its own DI scope past the request lifetime.
        if (request.WriteCoverToFolder == true && coverToFolderWasOff)
            _ = Task.Run(async () => {
                try {
                    using var scope = scopeFactory.CreateScope();
                    var scopedDb = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
                    var scopedCovers = scope.ServiceProvider.GetRequiredService<CoverService>();
                    var all = await scopedDb.Series.IgnoreQueryFilters().Include(s => s.RootFolder).ToListAsync();
                    foreach (var series in all) await scopedCovers.WriteLibraryCoverAsync(series);
                } catch (Exception ex) { logger.LogWarning(ex, "Library cover backfill failed"); }
            });
        // Re-read rather than echoing the request: a caller that omitted a field (the setup wizard
        // does) would otherwise be told those settings are now null.
        return await GetLibrary(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("nameparsing")]
    public IActionResult GetNameParsing() => Ok(
        new NameParsingSettingsDto(NameParsingProfile.Current.Languages, ReleaseMarkers.Languages.Select(code => new NameParsingLanguageDto(code, ReleaseMarkers.VolumeWords(code), ReleaseMarkers.ChapterWords(code))).ToList()));
    [Authorize(Policy = Policies.Admin), HttpPut("nameparsing")]
    public async Task<IActionResult> SetNameParsing([FromBody] NameParsingSettings request, CancellationToken ct) {
        var languages = request.Languages ?? [];
        if (languages.FirstOrDefault(l => ReleaseMarkers.Language(l) is null) is { } unknown)
            return this.Fail(localizer, "error.nameParsing.unknownLanguage", new { language = unknown });
        var profile = new NameParsingProfile(languages);
        await settings.SetAsync(SettingKeys.ParsingLanguages, profile.Languages.Count > 0 ? profile.Fingerprint : null, ct);
        NameParsingProfile.Current = profile;
        return GetNameParsing();
    }

    [HttpGet("naming/tokens")]
    public IActionResult GetNamingTokens() {
        var sample = Maki.Core.Naming.NamingDefaults.SampleContext();
        return Ok(Maki.Core.Naming.NamingTokens.All.Select(
        t => new NamingTokenDto(
            t.Display, localizer.Get(t.Category), localizer.Get(t.DescriptionKey),
            Maki.Core.Naming.NamingFormatter.ExampleFor(t, sample), t.AllowInDisplay,
            t.AllowInDisplay ? Maki.Core.Naming.NamingFormatter.ExampleForDisplay(t, sample) : null)));
    }

    [Authorize(Policy = Policies.Admin), HttpPost("naming/preview")]
    public async Task<IActionResult> PreviewNaming([FromBody] NamingPreviewRequest request, CancellationToken ct) {
        var sample = Maki.Core.Naming.NamingDefaults.SampleContext();
        var untitledSample = Maki.Core.Naming.NamingDefaults.SampleUntitledContext();
        var oneShotSample = Maki.Core.Naming.NamingDefaults.SampleOneShotContext();
        var folderFormat = request.SeriesFolderFormat ?? await naming.SeriesFolderFormatAsync(ct);
        var chapterFormat = request.ChapterFormat ?? await naming.ChapterFormatAsync(ct);
        var titleFormat = request.ChapterTitleFormat ?? (await naming.ChapterTitleFormatAsync(ct) ?? string.Empty);
        string Render(Maki.Core.Naming.NamingValidationError e) => localizer.Get(e.Key, e.Args);
        var folderErrors = Maki.Core.Naming.NamingFormatter.Validate(folderFormat).Select(Render).ToList();
        var chapterErrors = Maki.Core.Naming.NamingFormatter.Validate(chapterFormat).Select(Render).ToList();
        var titleErrors = Maki.Core.Naming.NamingFormatter.ValidateDisplay(titleFormat).Select(Render).ToList();
        var effectiveTitleFormat = titleErrors.Count == 0 && !string.IsNullOrWhiteSpace(titleFormat) ? titleFormat.Trim() : null;
        return Ok(
        new NamingPreviewResponse(
            Maki.Core.Naming.NamingFormatter.Format(folderFormat, sample),
            Maki.Core.Naming.NamingFormatter.Format(chapterFormat, sample) + Maki.Core.Naming.NamingDefaults.ChapterExtension,
            folderErrors, chapterErrors,
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, sample.Series, sample.Chapter!),
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, untitledSample.Series, untitledSample.Chapter!),
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, oneShotSample.Series, oneShotSample.Chapter!),
            titleErrors));
    }

    [HttpGet("setup")]
    public async Task<IActionResult> GetSetup(CancellationToken ct) {
        var stored = await settings.GetAsync(SettingKeys.SetupCompleted, ct);
        if (stored is not null) return Ok(new SetupStatus(stored == "true"));
        var hasRootFolder = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(db.RootFolders, ct);
        return Ok(new SetupStatus(hasRootFolder));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("setup")]
    public async Task<IActionResult> SetSetup([FromBody] SetupStatus request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.SetupCompleted, request.Completed ? "true" : "false", ct);
        if (request.Completed && !mangaBakaDump.Progress().Running && !(await mangaBakaDump.GetStatusAsync(ct)).Present) {
            var scheduler = await schedulerFactory.GetScheduler(ct);
            await scheduler.TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        }
        return Ok(request);
    }

    [HttpGet("discover")]
    public IActionResult GetDiscover() =>
        Ok(new DiscoverSettings(ContentRating.IsValid(currentUser.MaxContentRating) ? currentUser.MaxContentRating : ContentRating.Default));
    [Authorize(Policy = Policies.ChangeContentRating), HttpPut("discover")]
    public async Task<IActionResult> SetDiscover(
        [FromBody] DiscoverSettings request, [FromServices] IUserSnapshotCache snapshots, [FromServices] AuthEventLogger auditLog,
        CancellationToken ct) {
        if (!ContentRating.IsValid(request.MaxContentRating))
            return this.Fail(localizer, "error.settings.unknownContentRating", new { rating = request.MaxContentRating });
        await db.Users.Where(u => u.Id == currentUser.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.MaxContentRating, request.MaxContentRating), ct);
        snapshots.Evict(currentUser.UserId);
        await auditLog.LogAsync(AuthEventType.UserUpdated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"content rating set to \"{request.MaxContentRating}\"", ct: ct);
        return Ok(new DiscoverSettings(request.MaxContentRating));
    }

    [Authorize(Policy = Policies.Admin), HttpGet("download")]
    public async Task<IActionResult> GetDownload(CancellationToken ct) => Ok(
        new DownloadSettings(
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadConcurrentChapters, ct), out var n) ? n : 2,
        await settings.GetAsync(SettingKeys.DownloadRetryEnabled, ct) != "false",
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var r) ? r : 5,
        SmartDownloadJob.ClampChaptersLeft(int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersLeft, ct), out var l) ? l : 5),
        SmartDownloadJob.ClampBatchSize(int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var c) ? c : 10),
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadItemTimeoutMinutes, ct), out var t) ? t : 120,
        await settings.GetAsync(SettingKeys.DownloadUseHardlinks, ct) != "false",
        await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct), await SourceOrderNameAsync(ct),
        await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true", await AdaptiveRefreshAsync(ct),
        await RemoveCompletedAsync(ct), await RemoveDataAsync(ct),
        await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true"));
    private async Task<string> RemoveCompletedAsync(CancellationToken ct) =>
        TorrentRemovalModes.Parse(await settings.GetAsync(SettingKeys.DownloadClientRemoveCompleted, ct)) ?? TorrentRemovalModes.Never;
    private async Task<bool> RemoveDataAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.DownloadClientRemoveData, ct) != "false";
    private async Task<bool> AdaptiveRefreshAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";
    private async Task<string> SourceOrderNameAsync(CancellationToken ct) => SourceOrderService.Name(SourceOrderService.Parse(await settings.GetAsync(SettingKeys.DownloadSourceOrder, ct)) ?? SourceOrderMode.Manual);
    [Authorize(Policy = Policies.Admin), HttpPut("download")]
    public async Task<IActionResult> SetDownload([FromBody] DownloadSettings request, [FromServices] DownloadQueueService queue, CancellationToken ct) {
        if (request.ConcurrentChapters is < 1 or > 8)
            return this.Fail(localizer, "error.settings.concurrentDownloadsRange", new { min = 1, max = 8 });
        if (request.RetryMaxAttempts is < 1 or > 20)
            return this.Fail(localizer, "error.settings.retryAttemptsRange", new { min = 1, max = 20 });
        // 0 is "no cap", the escape hatch for a source slower than any number worth defaulting to.
        // The lower bound is not 1: a cap under about ten minutes would abandon perfectly healthy
        // downloads on a rate-limited source, which looks exactly like the stall it exists to end.
        if (request.ItemTimeoutMinutes != 0 && request.ItemTimeoutMinutes is < 10 or > 1440)
            return this.Fail(localizer, "error.settings.downloadTimeoutRange", new { min = 10, max = 1440 });
        if (request.BulkHoldThreshold is < 0 or > 1000)
            return this.Fail(localizer, "error.settings.bulkHoldRange", new { max = 1000 });
        if (request.SmartDownloadChaptersLeft is < SmartDownloadJob.MinChapters or > SmartDownloadJob.MaxChaptersLeft)
            return this.Fail(localizer, "error.settings.smartChaptersLeftRange", new { min = SmartDownloadJob.MinChapters, max = SmartDownloadJob.MaxChaptersLeft });
        if (request.SmartDownloadChapters is < SmartDownloadJob.MinChapters or > SmartDownloadJob.MaxChaptersPerBatch)
            return this.Fail(localizer, "error.settings.smartChaptersRange", new { min = SmartDownloadJob.MinChapters, max = SmartDownloadJob.MaxChaptersPerBatch });
        var sourceOrder = SourceOrderService.Parse(request.SourceOrder);
        if (request.SourceOrder is not null && sourceOrder is null)
            return this.Fail(localizer, "error.sourceMapping.unknownOrderMode", new { mode = request.SourceOrder });
        var removeCompleted = TorrentRemovalModes.Parse(request.RemoveCompleted);
        if (request.RemoveCompleted is not null && removeCompleted is null)
            return this.Fail(localizer, "error.settings.torrentRemovalModeInvalid", new { mode = request.RemoveCompleted });
        await settings.SetAsync(SettingKeys.DownloadConcurrentChapters, request.ConcurrentChapters.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.DownloadRetryEnabled, request.RetryEnabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.DownloadRetryMaxAttempts, request.RetryMaxAttempts.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.SmartDownloadChaptersLeft, request.SmartDownloadChaptersLeft.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.SmartDownloadChaptersCount, request.SmartDownloadChapters.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.DownloadItemTimeoutMinutes, request.ItemTimeoutMinutes.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.DownloadUseHardlinks, request.UseHardlinks ? "true" : "false", ct);
        queue.WakePoll();
        if (request.BulkHoldThreshold is { } bulkHold)
            await settings.SetAsync(SettingKeys.MonitoringBulkHoldThreshold, bulkHold.ToString(CultureInfo.InvariantCulture), ct);
        if (sourceOrder is { } order)
            await settings.SetAsync(SettingKeys.DownloadSourceOrder, SourceOrderService.Name(order), ct);
        if (request.ScoutOnMatch is { } scoutOnMatch)
            await settings.SetAsync(SettingKeys.SourcesScoutOnMatch, scoutOnMatch ? "true" : "false", ct);
        if (request.RemoveCompleted is not null)
            await settings.SetAsync(SettingKeys.DownloadClientRemoveCompleted, removeCompleted, ct);
        if (request.RemoveData is { } removeData)
            await settings.SetAsync(SettingKeys.DownloadClientRemoveData, removeData ? "true" : "false", ct);
        if (request.VolumeFirst is { } volumeFirst)
            await settings.SetAsync(SettingKeys.DownloadsVolumeFirst, volumeFirst ? "true" : "false", ct);
        if (request.AdaptiveRefresh is { } adaptive && adaptive != await AdaptiveRefreshAsync(ct)) {
            await settings.SetAsync(SettingKeys.MonitoringAdaptiveRefresh, adaptive ? "true" : "false", ct);
            // Plans made under the old mode could be a day out; the next tick replans every series.
            await db.Series.Where(s => s.NextCheckAt != null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.NextCheckAt, (DateTime?)null), ct);
        }
        return Ok(
        request with {
            BulkHoldThreshold = await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct),
            SourceOrder = await SourceOrderNameAsync(ct),
            ScoutOnMatch = await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true",
            AdaptiveRefresh = await AdaptiveRefreshAsync(ct), RemoveCompleted = await RemoveCompletedAsync(ct),
            RemoveData = await RemoveDataAsync(ct),
            VolumeFirst = await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true"});
    }

    [Authorize(Policy = Policies.Admin), HttpGet("signin")]
    public async Task<IActionResult> GetSignInPage(CancellationToken ct) =>
        Ok(new SignInPageSettings(await settings.GetAsync(SettingKeys.SignInCoverMosaic, ct) == "true"));
    [Authorize(Policy = Policies.Admin), HttpPut("signin")]
    public async Task<IActionResult> SetSignInPage([FromBody] SignInPageSettings request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.SignInCoverMosaic, request.CoverMosaic ? "true" : "false", ct);
        return await GetSignInPage(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("usermode")]
    public async Task<IActionResult> GetUserMode(CancellationToken ct) => Ok(new UserModeSettings(await SingleUserMode.IsOnAsync(db, settings, ct), await SingleUserMode.EnabledAccountsAsync(db, ct) <= 1));
    [Authorize(Policy = Policies.Admin), HttpPut("usermode")]
    public async Task<IActionResult> SetUserMode([FromBody] SetUserModeRequest request, CancellationToken ct) {
        if (request.SingleUser && await SingleUserMode.EnabledAccountsAsync(db, ct) > 1)
            return this.Fail(localizer, "error.settings.singleUserNeedsOneAccount");
        await settings.SetAsync(SettingKeys.SingleUserMode, request.SingleUser ? "true" : "false", ct);
        return await GetUserMode(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("loginnames")]
    public async Task<IActionResult> GetLoginNames(CancellationToken ct) =>
        Ok(new LoginNameSettings(await UserNameVisibility.LoginNamesVisibleAsync(settings, ct)));
    [Authorize(Policy = Policies.Admin), HttpPut("loginnames")]
    public async Task<IActionResult> SetLoginNames([FromBody] LoginNameSettings request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.LoginNamesVisible, request.Visible ? "true" : "false", ct);
        return await GetLoginNames(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("readcleanup")]
    public async Task<IActionResult> GetReadFileCleanup([FromServices] ReadFileCleanupService cleanup, CancellationToken ct) {
        var options = await cleanup.OptionsAsync(ct);
        return Ok(new ReadFileCleanupSettings(options.Enabled, options.Days, options.KeepLast));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("readcleanup")]
    public async Task<IActionResult> SetReadFileCleanup([FromBody] ReadFileCleanupSettings request, [FromServices] ReadFileCleanupService cleanup, CancellationToken ct) {
        if (request.Days is < 1 or > ReadFileCleanupService.MaxDays)
            return this.Fail(localizer, "error.settings.readCleanupDaysRange", new { min = 1, max = ReadFileCleanupService.MaxDays });
        await settings.SetAsync(SettingKeys.ReadFileCleanupEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.ReadFileCleanupDays, request.Days.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.ReadFileCleanupKeepLast, request.KeepLast ? "true" : "false", ct);
        return await GetReadFileCleanup(cleanup, ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("upgrades")]
    public async Task<IActionResult> GetUpgrades(CancellationToken ct) {
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var defaultId = options.DefaultProfileId;
        if (defaultId is { } id && !await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct)) defaultId = null;
        return Ok(
            new UpgradeSettings(
            options.Enabled, defaultId, options.ScanHour, options.MaxPerDay, options.MaxProbesPerRun, options.QuietPeriodDays,
            options.TrashRetentionDays, options.ScanIncognito, options.VolumeSearch, options.TorrentAutoGrabMaxBytes,
            options.VolumeMissingTolerance, options.VolumeSearchesPerRun, options.ProposalExpiryDays, options.AutoApprove,
            options.AutoApproveMaxBytes, options.MissingSearch, options.TorrentMinSeeders, options.UnreadOnly));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("upgrades")]
    public async Task<IActionResult> SetUpgrades([FromBody] UpgradeSettings request, CancellationToken ct) {
        if (request.DefaultProfileId is { } id && !await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct))
            return this.Fail(localizer, "error.upgrades.profileNotFound");
        if (request.ScanHour is < 0 or > 23)
            return this.Fail(localizer, "error.settings.upgradesScanHourRange", new { min = 0, max = 23 });
        if (request.MaxPerDay is < 0 or > 1000)
            return this.Fail(localizer, "error.settings.upgradesMaxPerDayRange", new { min = 0, max = 1000 });
        if (request.MaxProbesPerRun is < 1 or > 500)
            return this.Fail(localizer, "error.settings.upgradesMaxProbesPerRunRange", new { min = 1, max = 500 });
        if (request.QuietPeriodDays is < 0 or > 365)
            return this.Fail(localizer, "error.settings.upgradesQuietPeriodDaysRange", new { min = 0, max = 365 });
        if (request.TrashRetentionDays is < 0 or > 365)
            return this.Fail(localizer, "error.settings.upgradesTrashRetentionDaysRange", new { min = 0, max = 365 });
        if (request.TorrentAutoGrabMaxBytes < 0)
            return this.Fail(localizer, "error.settings.upgradesTorrentAutoGrabMaxBytesRange");
        if (request.VolumeMissingTolerance is < 0 or > 50)
            return this.Fail(localizer, "error.settings.upgradesVolumeMissingToleranceRange", new { min = 0, max = 50 });
        if (request.VolumeSearchesPerRun is < 1 or > 200)
            return this.Fail(localizer, "error.settings.upgradesVolumeSearchesPerRunRange", new { min = 1, max = 200 });
        if (request.ProposalExpiryDays is < 1 or > 365)
            return this.Fail(localizer, "error.settings.upgradesProposalExpiryDaysRange", new { min = 1, max = 365 });
        if (request.TorrentMinSeeders is < 1 or > UpgradeOptions.MaxMinSeeders)
            return this.Fail(localizer, "error.settings.upgradesTorrentMinSeedersRange", new { min = 1, max = UpgradeOptions.MaxMinSeeders });
        await SetManyAsync(ct,
            (SettingKeys.UpgradesEnabled, BoolStr(request.Enabled)),
            (SettingKeys.UpgradesDefaultProfileId, request.DefaultProfileId?.ToString(CultureInfo.InvariantCulture)),
            (SettingKeys.UpgradesScanHour, IntStr(request.ScanHour)),
            (SettingKeys.UpgradesMaxPerDay, IntStr(request.MaxPerDay)),
            (SettingKeys.UpgradesMaxProbesPerRun, IntStr(request.MaxProbesPerRun)),
            (SettingKeys.UpgradesQuietPeriodDays, IntStr(request.QuietPeriodDays)),
            (SettingKeys.UpgradesTrashRetentionDays, IntStr(request.TrashRetentionDays)),
            (SettingKeys.UpgradesScanIncognito, BoolStr(request.ScanIncognito)),
            (SettingKeys.UpgradesVolumeSearch, BoolStr(request.VolumeSearch)),
            (SettingKeys.UpgradesTorrentAutoGrabMaxBytes, IntStr(request.TorrentAutoGrabMaxBytes)),
            (SettingKeys.UpgradesVolumeMissingTolerance, IntStr(request.VolumeMissingTolerance)),
            (SettingKeys.UpgradesVolumeSearchesPerRun, IntStr(request.VolumeSearchesPerRun)),
            (SettingKeys.UpgradesProposalExpiryDays, IntStr(request.ProposalExpiryDays)));
        var approveBytes = ProposalAutoApproval.ClampMaxBytes(request.AutoApproveMaxBytes);
        await SetManyAsync(ct,
            (SettingKeys.UpgradesAutoApprove, BoolStr(request.AutoApprove)),
            (SettingKeys.UpgradesAutoApproveMaxBytes, IntStr(approveBytes)),
            (SettingKeys.UpgradesMissingSearch, BoolStr(request.MissingSearch)),
            (SettingKeys.UpgradesTorrentMinSeeders, IntStr(request.TorrentMinSeeders)),
            (SettingKeys.UpgradesUnreadOnly, BoolStr(request.UnreadOnly)));
        return Ok(request with { AutoApproveMaxBytes = approveBytes });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("backup")]
    public async Task<IActionResult> GetBackup(CancellationToken ct) => Ok(
        new BackupSettings(int.TryParse(await settings.GetAsync(SettingKeys.BackupRetention, ct), out var n) ? n : 5, await settings.GetAsync(SettingKeys.BackupScheduled, ct) == "true"));
    [Authorize(Policy = Policies.Admin), HttpPut("backup")]
    public async Task<IActionResult> SetBackup([FromBody] BackupSettings request, CancellationToken ct) {
        if (request.Retention is < 1 or > 50)
            return this.Fail(localizer, "error.settings.backupsToKeepRange", new { min = 1, max = 50 });
        await settings.SetAsync(SettingKeys.BackupRetention, request.Retention.ToString(CultureInfo.InvariantCulture), ct);
        if (request.Scheduled is { } scheduled)
            await settings.SetAsync(SettingKeys.BackupScheduled, scheduled ? "true" : "false", ct);
        return await GetBackup(ct);
    }

    public record SourcePrioritySettings(List<string> Order, List<string> Disabled);
    [Authorize(Policy = Policies.Admin), HttpGet("sources/priority")]
    public async Task<IActionResult> GetSourcePriority(CancellationToken ct) {
        var ordered = SourceMatchService.OrderSources(sourceRegistry.All, await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct));
        return Ok(new SourcePrioritySettings(ordered.Select(s => s.Name).ToList(), await sourceAvailability.DisabledAsync(ct)));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("sources/priority")]
    public async Task<IActionResult> SetSourcePriority([FromBody] SourcePrioritySettings request, CancellationToken ct) {
        var unknown = request.Order.Concat(request.Disabled).Where(name => sourceRegistry.Find(name) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        // Switching a source off writes one setting and nothing else — per-series
        // SourceMapping.Enabled flags are deliberately left alone so that turning it back
        // on restores the layout the user had rather than a blanket "everything on".
        // Names not registered right now (Suwayomi unconfigured, an extension uninstalled) never
        // reach the client, so a blind overwrite would drop their choices and a later re-enable
        // would find them undecided.
        var order = request.Order.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var anchor = -1;
        foreach (var name in SourceAvailability.Parse(await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct))) {
            var at = order.FindIndex(o => o.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
                anchor = at;
            else if (sourceRegistry.Find(name) is null) {
                // Back in the slot it held, after whichever stored name precedes it.
                order.Insert(++anchor, name);
            }
        }
        var disabled = request.Disabled
            .Concat(SourceAvailability.Parse(await settings.GetAsync(SettingKeys.SourcesDisabled, ct))
                .Where(name => sourceRegistry.Find(name) is null))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        await settings.SetAsync(SettingKeys.SourcePriorityOrder, string.Join(',', order), ct);
        await settings.SetAsync(SettingKeys.SourcesDisabled, string.Join(',', disabled), ct);
        return await GetSourcePriority(ct);
    }

    public record SourceLanguageSettings(List<string> Order, List<string> Disabled, List<string> Available);
    [Authorize(Policy = Policies.Admin), HttpGet("sources/languages")]
    public async Task<IActionResult> GetSourceLanguages(CancellationToken ct) {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var stored = SourceLanguagePreference.Parse(
            await settings.GetAsync(SettingKeys.SourceLanguageOrder, ct),
            await settings.GetAsync(SettingKeys.SourceLanguagesDisabled, ct));
        var order = stored.Order.Select(code => offered.FirstOrDefault(o => o.Equals(code, StringComparison.OrdinalIgnoreCase)))
            .Where(code => code is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var undecided = offered.Where(code => !order.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList();
        order.AddRange(undecided);
        var disabled = stored.Disabled.Where(code => order.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList();
        disabled.AddRange(undecided.Where(
            code => !disabled.Contains(code, StringComparer.OrdinalIgnoreCase) && !(stored.Order.Count == 0 && code.Equals(Core.Sources.SourceLanguages.Default, StringComparison.OrdinalIgnoreCase))));
        return Ok(new SourceLanguageSettings(order, disabled, [.. offered]));
    }

    private async Task<List<ISource>> LanguageSourcesAsync(CancellationToken ct) {
        var disabled = await sourceAvailability.DisabledAsync(ct);
        return [.. sourceRegistry.All.Where(s => s is not Maki.Sources.Suwayomi.SuwayomiSource || !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase))];
    }

    [Authorize(Policy = Policies.Admin), HttpPut("sources/languages")]
    public async Task<IActionResult> SetSourceLanguages([FromBody] SourceLanguageSettings request, CancellationToken ct) {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var unknown = request.Order.Concat(request.Disabled)
            .Where(code => !offered.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
            return this.Fail(localizer, "error.settings.unknownSourceLanguage", new { codes = string.Join(", ", unknown) });
        if (!request.Order.Any(code => !request.Disabled.Contains(code, StringComparer.OrdinalIgnoreCase)))
            return this.Fail(localizer, "error.settings.noSourceLanguageEnabled");
        await settings.SetAsync(SettingKeys.SourceLanguageOrder, string.Join(',', request.Order), ct);
        await settings.SetAsync(SettingKeys.SourceLanguagesDisabled, string.Join(',', request.Disabled), ct);
        return await GetSourceLanguages(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("indexer")]
    public async Task<IActionResult> GetIndexer([FromQuery] string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var keys = IndexerSettingsStore.KeysFor(stored.Backend);
        return Ok(new IndexerConnection(stored.Backend.Key(), await settings.GetAsync(keys.Url, ct), await settings.GetAsync(keys.ApiKey, ct)));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("indexer")]
    public async Task<IActionResult> SetIndexer([FromBody] IndexerConnection request, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(request.Backend) || IndexerBackends.Parse(request.Backend) is not { } backend)
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        if (!IsValidServiceUrl(request.Url)) return UrlError(backend.DisplayName());
        var keys = IndexerSettingsStore.KeysFor(backend);
        await settings.SetAsync(SettingKeys.IndexerBackend, backend.Key(), ct);
        await settings.SetAsync(keys.Url, request.Url, ct);
        await settings.SetAsync(keys.ApiKey, request.ApiKey, ct);
        return Ok(request with { Backend = backend.Key() });
    }

    public record IndexerOptions(string? IndexerIds, string? Categories, string? Backend = null);
    private static bool TryChooseBackend(string? backend, out IndexerBackend? chosen) {
        chosen = null;
        if (string.IsNullOrWhiteSpace(backend)) return true;
        if (IndexerBackends.Parse(backend) is not { } parsed) return false;
        chosen = parsed;
        return true;
    }

    [Authorize(Policy = Policies.Admin), HttpGet("indexer/options")]
    public async Task<IActionResult> GetIndexerOptions([FromQuery] string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        return Ok(new IndexerOptions(await settings.GetAsync(keys.IndexerIds, ct), await settings.GetAsync(keys.Categories, ct)));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("indexer/options")]
    public async Task<IActionResult> SetIndexerOptions([FromBody] IndexerOptions request, CancellationToken ct) {
        if (!TryChooseBackend(request.Backend, out var chosen))
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        await settings.SetAsync(keys.IndexerIds, request.IndexerIds, ct);
        await settings.SetAsync(keys.Categories, request.Categories, ct);
        return Ok(request);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("indexer/indexers")]
    public async Task<IActionResult> GetIndexerList([FromQuery] string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var service = stored.Backend.DisplayName();
        if (!stored.IsConfigured) return this.Fail(localizer, "error.settings.indexerNotConfigured", new { service });
        try { return Ok(await indexers.For(stored.Backend).GetIndexersAsync(stored, ct)); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException
                                       or System.Xml.XmlException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogInformation("Listing {Service} indexers failed: {Error}", service, ex.Message);
            return this.BadGateway(localizer, "error.settings.indexerNoResponse", new { service });
        }
    }

    [Authorize(Policy = Policies.Admin), HttpPost("indexer/test")]
    public async Task<IActionResult> TestIndexer([FromBody] IndexerConnection request, CancellationToken ct) {
        if (!TryChooseBackend(request.Backend, out var chosen))
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var candidate = stored with { Url = request.Url ?? stored.Url, ApiKey = request.ApiKey ?? stored.ApiKey, };
        if (!candidate.IsConfigured) return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        const string code = "error.settings.indexerNoResponse";
        var service = new { service = candidate.Backend.DisplayName() };
        var ok = await indexers.For(candidate.Backend).PingAsync(candidate, ct);
        await RecordTestAsync(ConnectionTestStore.IndexerKey(candidate.Backend),
            ConnectionTestStore.IndexerFingerprint(candidate), ok, code, service, ct);
        if (ok) return Ok(new { success = true });
        return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = localizer.Get(code, service) });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("downloadclient")]
    public async Task<IActionResult> GetDownloadClient(CancellationToken ct) {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        return Ok(
        new DownloadClientSettings(
            stored.Kind.Key(), await settings.GetAsync(SettingKeys.DownloadClientUrl, ct),
            await settings.GetAsync(SettingKeys.DownloadClientUsername, ct),
            await settings.GetAsync(SettingKeys.DownloadClientPassword, ct), stored.Label,
            await settings.GetAsync(SettingKeys.DownloadClientPathMapFrom, ct),
            await settings.GetAsync(SettingKeys.DownloadClientPathMapTo, ct)));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("downloadclient")]
    public async Task<IActionResult> SetDownloadClient([FromBody] DownloadClientSettings request, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(request.Kind) || TorrentClientKinds.Parse(request.Kind) is not { } kind)
            return this.Fail(localizer, "error.settings.downloadClientKindInvalid");
        if (!IsValidServiceUrl(request.Url)) return UrlError(kind.DisplayName());
        if (request.Label is { Length: > 0 } label && (label.Length > 64 || label != label.Trim() || label.Any(char.IsControl)))
            return this.Fail(localizer, "error.settings.labelInvalid");
        // Deluge would refuse it, and the driver would then label nothing and list every torrent.
        if (kind == TorrentClientKind.Deluge && !DelugeClient.IsValidLabel(DownloadClientSettingsStore.LabelOrDefault(request.Label)))
            return this.Fail(localizer, "error.settings.labelInvalidDeluge");
        // The next poll would list through the new driver or label, miss these torrents and fail their
        // rows. Every row the poll still covers counts, a parked AwaitingImport one included.
        var current = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (current.Kind != kind || current.Label != DownloadClientSettingsStore.LabelOrDefault(request.Label)) {
            var inFlight = await db.DownloadQueue.CountAsync(
        q => q.Protocol == AcquisitionProtocol.Torrent && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled,
        ct);
            if (inFlight > 0)
                return this.Conflict(localizer, "error.settings.downloadClientTorrentsInFlight", new { count = inFlight });
        }
        var addedClient = current.Kind != kind ||
            !string.Equals(current.Url.Trim().TrimEnd('/'), (request.Url ?? string.Empty).Trim().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);
        await settings.SetAsync(SettingKeys.DownloadClientKind, kind.Key(), ct);
        await settings.SetAsync(SettingKeys.DownloadClientUrl, request.Url, ct);
        await settings.SetAsync(SettingKeys.DownloadClientUsername, request.Username, ct);
        await settings.SetAsync(SettingKeys.DownloadClientPassword, request.Password, ct);
        await settings.SetAsync(SettingKeys.DownloadClientLabel, request.Label, ct);
        await settings.SetAsync(SettingKeys.DownloadClientPathMapFrom, request.PathMapFrom, ct);
        await settings.SetAsync(SettingKeys.DownloadClientPathMapTo, request.PathMapTo, ct);
        // A different client: the old one's seed targets say nothing about it, so its own defaults replace them.
        if (addedClient && !string.IsNullOrWhiteSpace(request.Url)) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SeedLimitImportTimeout);
            var imported = await ReadSeedLimitsAsync(await DownloadClientSettingsStore.LoadAsync(settings, ct), timeout.Token);
            await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(imported?.Ratio, imported?.SeedingMinutes), ct);
        }
        return Ok(request with { Kind = kind.Key() });
    }

    private static readonly TimeSpan SeedLimitImportTimeout = TimeSpan.FromSeconds(10);
    private async Task<TorrentSeedLimits?> ReadSeedLimitsAsync(TorrentClientSettings client, CancellationToken ct) {
        try { return await torrentClients.For(client.Kind).GetSeedLimitsAsync(client, ct); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException) {
            logger.LogInformation("Could not read seed limits from {Client} at {Url}: {Error}", client.Kind.DisplayName(), client.Url, ex.Message);
            return null;
        }
    }

    [Authorize(Policy = Policies.Admin), HttpGet("downloadclient/lifecycle")]
    public async Task<IActionResult> GetTorrentLifecycle(CancellationToken ct) {
        var targets = await TorrentSeedTargets.LoadAsync(settings, ct);
        return Ok(
            new TorrentLifecycleSettings(CompletedDownloadJob.StallHours(await settings.GetAsync(SettingKeys.DownloadClientStallHours, ct)), targets.Ratio, targets.Minutes));
    }

    public const double MaxSeedRatio = 1000;
    public const int MaxSeedMinutes = 525_600;
    [Authorize(Policy = Policies.Admin), HttpPut("downloadclient/lifecycle")]
    public async Task<IActionResult> SetTorrentLifecycle([FromBody] TorrentLifecycleSettings request, CancellationToken ct) {
        if (request.StallHours is < 0 or > CompletedDownloadJob.MaxStallHours)
            return this.Fail(localizer, "error.settings.stallHoursRange", new { max = CompletedDownloadJob.MaxStallHours });
        if (request.SeedRatio is { } ratio && (!double.IsFinite(ratio) || ratio is < 0 or > MaxSeedRatio))
            return this.Fail(localizer, "error.settings.seedRatioRange", new { max = MaxSeedRatio });
        if (request.SeedMinutes is < 0 or > MaxSeedMinutes)
            return this.Fail(localizer, "error.settings.seedMinutesRange", new { max = MaxSeedMinutes });
        await settings.SetAsync(SettingKeys.DownloadClientStallHours, request.StallHours.ToString(CultureInfo.InvariantCulture), ct);
        await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(request.SeedRatio is { } r ? Math.Round(r, 3) : null, request.SeedMinutes), ct);
        return await GetTorrentLifecycle(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpPost("downloadclient/lifecycle/import")]
    public async Task<IActionResult> ImportSeedLimits(CancellationToken ct) {
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (string.IsNullOrWhiteSpace(client.Url)) return this.Fail(localizer, "error.settings.urlRequired");
        if (await ReadSeedLimitsAsync(client, ct) is not { } limits) {
            const string code = "error.settings.downloadClientNoResponse";
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = localizer.Get(code) });
        }
        await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(limits.Ratio, limits.SeedingMinutes), ct);
        return Ok(new SeedLimitImport(limits.Ratio, limits.SeedingMinutes, limits.Ratio is not null || limits.SeedingMinutes is not null));
    }

    [Authorize(Policy = Policies.Admin), HttpPost("downloadclient/test")]
    public async Task<IActionResult> TestDownloadClient([FromBody] DownloadClientSettings request, CancellationToken ct) {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        TorrentClientKind kind;
        if (request.Kind is null) kind = stored.Kind;
        else if (TorrentClientKinds.Parse(request.Kind) is { } chosen) kind = chosen;
        else return this.Fail(localizer, "error.settings.downloadClientKindInvalid");
        var url = request.Url ?? stored.Url;
        if (string.IsNullOrWhiteSpace(url)) return this.Fail(localizer, "error.settings.urlRequired");
        if (!IsValidServiceUrl(url)) return UrlError(kind.DisplayName());
        var client = new TorrentClientSettings(
            kind, url, request.Username ?? stored.Username, request.Password ?? stored.Password,
            request.Label is null ? stored.Label : DownloadClientSettingsStore.LabelOrDefault(request.Label));
        var fingerprint = ConnectionTestStore.DownloadClientFingerprint(client);
        try { await torrentClients.For(kind).PingAsync(client, ct); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogInformation("Download client test against {Client} at {Url} failed: {Error}", kind.DisplayName(), url, ex.Message);
            var code = ex is TorrentClientException { Failure: TorrentClientFailure.LoginFailed }
                ? "error.settings.downloadClientLoginFailed"
                : "error.settings.downloadClientNoResponse";
            await RecordTestAsync(ConnectionTestStore.DownloadClient, fingerprint, false, code, null, ct);
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = localizer.Get(code) });
        }
        await RecordTestAsync(ConnectionTestStore.DownloadClient, fingerprint, true, null, null, ct);
        return Ok(new { success = true });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("downloadclient/kinds")]
    public IActionResult GetDownloadClientKinds() => Ok(torrentClients.All.OrderBy(c => c.Kind)
        .Select(c => new { kind = c.Kind.Key(), name = c.Kind.DisplayName(), usesUsername = c.UsesUsername, defaultUrl = c.DefaultUrl }));
    [Authorize(Policy = Policies.Admin), HttpGet("kavita")]
    public async Task<IActionResult> GetKavita(CancellationToken ct) => Ok(
        new KavitaSettings(
        await settings.GetAsync(SettingKeys.KavitaUrl, ct), await settings.GetAsync(SettingKeys.KavitaApiKey, ct),
        await settings.GetAsync(SettingKeys.KavitaPathMapFrom, ct), await settings.GetAsync(SettingKeys.KavitaPathMapTo, ct),
        int.TryParse(await settings.GetAsync(SettingKeys.KavitaUserId, ct), out var kavitaUserId) ? kavitaUserId : null,
        await kavitaUser.ResolveAsync(ct)));
    [Authorize(Policy = Policies.Admin), HttpPut("kavita")]
    public async Task<IActionResult> SetKavita([FromBody] KavitaSettings request, CancellationToken ct) {
        if (!IsValidServiceUrl(request.Url)) return UrlError("Kavita");
        await settings.SetAsync(SettingKeys.KavitaUrl, request.Url, ct);
        await settings.SetAsync(SettingKeys.KavitaApiKey, request.ApiKey, ct);
        await settings.SetAsync(SettingKeys.KavitaPathMapFrom, request.PathMapFrom, ct);
        await settings.SetAsync(SettingKeys.KavitaPathMapTo, request.PathMapTo, ct);
        // The attributed user is not written here: the connection form never sends it, so a null
        // would read as "clear". PUT kavita/user is its only writer.
        kavitaLive.Nudge();
        return await GetKavita(ct);
    }

    public record KavitaUserSetting(int? UserId);
    [Authorize(Policy = Policies.Admin), HttpPut("kavita/user")]
    public async Task<IActionResult> SetKavitaUser([FromBody] KavitaUserSetting request, CancellationToken ct) {
        if (request.UserId is { } bound && !await db.Users.AnyAsync(u => u.Id == bound && !u.Disabled && !u.PendingSetup, ct))
            return this.Fail(localizer, "error.settings.userCannotSignIn");
        await settings.SetAsync(SettingKeys.KavitaUserId, request.UserId?.ToString(), ct);
        // The resolver caches for a minute; without this the change appears not to have taken.
        kavitaUser.Invalidate();
        kavitaLive.Nudge();
        return Ok(new KavitaUserSetting(await kavitaUser.ResolveAsync(ct)));
    }

    [Authorize(Policy = Policies.Admin), HttpGet("kavita/libraries")]
    public async Task<IActionResult> GetKavitaLibraries(CancellationToken ct) {
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
            return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        try {
            var libraries = await kavita.GetLibrariesAsync(url, apiKey, ct);
            return Ok(libraries.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Select(l => new { l.Id, l.Name }));
        } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                   && !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Could not list Kavita libraries");
            return StatusCode(StatusCodes.Status502BadGateway,
                new { code = "error.settings.kavitaNoResponse", error = localizer.Get("error.settings.kavitaNoResponse") });
        }
    }

    [Authorize(Policy = Policies.Admin), HttpPost("kavita/test")]
    public async Task<IActionResult> TestKavita([FromBody] KavitaSettings request, CancellationToken ct) {
        var url = request.Url ?? await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = request.ApiKey ?? await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
            return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        var reachable = await kavita.PingAsync(url, apiKey, ct);
        await RecordTestAsync(ConnectionTestStore.Kavita, ConnectionTestStore.KavitaFingerprint(url, apiKey),
            reachable, "error.settings.kavitaNoResponse", null, ct);
        return reachable
            ? Ok(new { success = true })
            : StatusCode(StatusCodes.Status502BadGateway,
                new { success = false, code = "error.settings.kavitaNoResponse", error = localizer.Get("error.settings.kavitaNoResponse") });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("flaresolverr")]
    public async Task<IActionResult> GetFlareSolverr(CancellationToken ct) {
        var url = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
        return Ok(new FlareSolverrSettings(url));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("flaresolverr")]
    public async Task<IActionResult> SetFlareSolverr([FromBody] FlareSolverrSettings request, CancellationToken ct) {
        if (!IsValidServiceUrl(request.Url)) return UrlError("FlareSolverr");
        await settings.SetAsync(SettingKeys.FlareSolverrUrl, request.Url, ct);
        return Ok(new FlareSolverrSettings(request.Url));
    }

    [Authorize(Policy = Policies.Admin), HttpPost("flaresolverr/test")]
    public async Task<IActionResult> TestFlareSolverr([FromBody] FlareSolverrSettings request, CancellationToken ct) {
        var url = request.Url ?? await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
        if (string.IsNullOrWhiteSpace(url)) return this.Fail(localizer, "error.settings.flaresolverrNotConfigured");
        var ok = await flareSolverr.PingAsync(url, ct);
        await RecordTestAsync(ConnectionTestStore.FlareSolverr, ConnectionTestStore.FlareSolverrFingerprint(url),
            ok, "error.settings.flaresolverrNoResponse", null, ct);
        return ok
            ? Ok(new { success = true })
            : StatusCode(StatusCodes.Status502BadGateway,
                new { success = false, code = "error.settings.flaresolverrNoResponse", error = localizer.Get("error.settings.flaresolverrNoResponse") });
    }

    public record SourceProxySettings(string? Url, IReadOnlyList<string>? Sources);
    [Authorize(Policy = Policies.Admin), HttpGet("source-proxy")]
    public async Task<IActionResult> GetSourceProxy(CancellationToken ct) =>
        Ok(ToSettings(SourceProxyConfig.Parse(await settings.GetAsync(SettingKeys.SourceProxy, ct))));
    [Authorize(Policy = Policies.Admin), HttpPut("source-proxy")]
    public async Task<IActionResult> SetSourceProxy([FromBody] SourceProxySettings request, CancellationToken ct) {
        Uri? url = null;
        if (!string.IsNullOrWhiteSpace(request.Url) && (url = SourceProxyUrl.Parse(request.Url, out var error)) is null)
            return this.Fail(localizer, error!);
        var requested = (request.Sources ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unknown = requested
            .Where(name => sourceRegistry.Find(name) is null || name.StartsWith(SuwayomiSource.NamePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (unknown.Count > 0)
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        // Clearing the URL also drops assignments of sources not registered now: the card cannot list
        // them, so keeping them would leave a proxy nobody can turn off.
        if (url is null && requested.Count > 0) return this.Fail(localizer, "error.settings.sourceProxyInUse");
        var stored = SourceProxyConfig.Parse(await settings.GetAsync(SettingKeys.SourceProxy, ct));
        var kept = stored.Sources.Keys.Where(name => sourceRegistry.Find(name) is null);
        var names = requested.Concat(kept).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var config = url is null
            ? SourceProxyConfig.Empty
            : new SourceProxyConfig(
                [new SourceProxyConfig.Entry(SourceProxyConfig.DefaultId, SourceProxyUrl.Format(url))],
                names.ToDictionary(name => name, _ => SourceProxyConfig.DefaultId, StringComparer.OrdinalIgnoreCase));
        await settings.SetAsync(SettingKeys.SourceProxy, config.Serialize(), ct);
        return Ok(ToSettings(config));
    }

    public record SourceProxyTestRequest(string? Url, string? Source);
    [Authorize(Policy = Policies.Admin), HttpPost("source-proxy/test")]
    public async Task<IActionResult> TestSourceProxy([FromBody] SourceProxyTestRequest request, [FromServices] SourceProxyTester tester, CancellationToken ct) {
        var raw = string.IsNullOrWhiteSpace(request.Url)
            ? SourceProxyConfig.Parse(await settings.GetAsync(SettingKeys.SourceProxy, ct)).DefaultUrl
            : request.Url;
        if (SourceProxyUrl.Parse(raw, out var error) is not { } url) return this.Fail(localizer, error!);
        if (string.IsNullOrWhiteSpace(request.Source) || sourceRegistry.Find(request.Source) is not { } source ||
            source.Name.StartsWith(SuwayomiSource.NamePrefix, StringComparison.OrdinalIgnoreCase))
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = request.Source ?? "" });
        var result = await tester.TestAsync(url, source, ct);
        var failureKey = result.Failure switch {
            SourceProxyFailure.Unreachable => "error.settings.sourceProxyUnreachable",
            SourceProxyFailure.Rejected or SourceProxyFailure.Misconfigured => "error.settings.sourceProxyRejected",
            null when result.RefusedHere => "error.settings.sourceProxyRefusedHere",
            null when result.TimedOut => "error.settings.sourceProxySiteTimeout",
            null when result.FlareSolverr is { Ok: false } => "error.settings.sourceProxyFlareSolverr",
            _ => null,
        };
        var args = new { source = source.DisplayName };
        await RecordTestAsync(ConnectionTestStore.SourceProxy, ConnectionTestStore.SourceProxyFingerprint(SourceProxyUrl.Format(url)),
            failureKey is null, failureKey, args, ct);
        if (failureKey is not null)
            return StatusCode(StatusCodes.Status502BadGateway, new {
                success = false, code = failureKey, error = localizer.Get(failureKey, args), detail = result.FlareSolverr?.Detail});
        return Ok(new { success = true, status = result.Status, allowsPrivate = result.AllowsPrivate, flareSolverr = result.FlareSolverr?.Ok });
    }

    private static SourceProxySettings ToSettings(SourceProxyConfig config) => new(
        config.DefaultUrl,
        config.Sources.Where(s => s.Value == SourceProxyConfig.DefaultId).Select(s => s.Key).Order(StringComparer.OrdinalIgnoreCase).ToList());
    [Authorize(Policy = Policies.Admin), HttpGet("connection-tests")]
    public async Task<IActionResult> GetConnectionTests(CancellationToken ct) =>
        Ok(connectionTests is null ? [] : await connectionTests.CurrentAsync(ct));
    private async Task RecordTestAsync(string key, string fingerprint, bool ok, string? code, object? args, CancellationToken ct) {
        if (connectionTests is null) return;
        try { await connectionTests.RecordAsync(key, fingerprint, ok, code, args, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not record the {Key} connection test result", key);
        }
    }

    [HttpGet("metadata")]
    public async Task<IActionResult> GetMetadata(CancellationToken ct) {
        var status = await mangaBakaDump.GetStatusAsync(ct);
        var progress = mangaBakaDump.Progress();
        return Ok(new MetadataSettingsResponse(status.Present, status.SizeBytes, status.RefreshedAt,
            !status.Present && !progress.Running && progress.LastError is not null));
    }

    [Authorize(Policy = Policies.Admin), HttpPost("metadata/refresh")]
    public async Task<IActionResult> RefreshMetadataDump(CancellationToken ct) {
        // A trigger landing on a run in flight queues a whole second pass behind it rather than
        // being dropped, so an impatient click would re-download the dump it is already watching.
        if (mangaBakaDump.Progress().Running) return Ok(new { started = false, alreadyRunning = true });
        var scheduler = await schedulerFactory.GetScheduler(ct);
        await scheduler.TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        return Ok(new { started = true, alreadyRunning = false });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("metadata/dump-progress")]
    public IActionResult GetMetadataDumpProgress() => Ok(mangaBakaDump.Progress());
    [Authorize(Policy = Policies.Admin), HttpGet("updates")]
    public async Task<IActionResult> GetUpdates(CancellationToken ct) => Ok(new UpdateSettings(await settings.GetAsync(SettingKeys.UpdatesCheckForUpdates, ct) != "false"));
    [Authorize(Policy = Policies.Admin), HttpPut("updates")]
    public async Task<IActionResult> SetUpdates([FromBody] UpdateSettings request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.UpdatesCheckForUpdates, request.CheckForUpdates ? "true" : "false", ct);
        return Ok(request);
    }

    [Authorize(Policy = Policies.Admin), HttpPost("updates/check")]
    public async Task<IActionResult> CheckForUpdatesNow(CancellationToken ct) =>
        await updateCheck.CheckAsync(ct) is { } status
            ? Ok(status)
            : this.BadGateway(localizer, "error.updates.checkFailed");
    public record RecommendationIndexResponse(
        bool ModelPresent, bool DumpPresent, int VectorCount, int? RecommendableTotal, bool Running, string Phase, int Embedded,
        int Scanned, DateTime? StartedAt, DateTime? FinishedAt, int LastEmbedded, string? LastError,
        int? EstimatedSecondsRemaining, bool PrebuiltEnabled, DateTime? PrebuiltInstalledAt, string EmbeddingModel,
        bool UseFullDump, bool ModelSwitching, string? ModelSwitchError);
    [Authorize(Policy = Policies.Admin), HttpGet("recommendations")]
    public async Task<IActionResult> GetRecommendationIndex(CancellationToken ct) {
        var snap = embeddingStatus.Snapshot();
        var dumpPresent = (await mangaBakaDump.GetStatusAsync(ct)).Present;
        // The recommendable total needs a full-table count over the dump. It fills in on the status
        // object in the background so this response never waits on it.
        var total = snap.RecommendableTotal;
        if (total is null && !snap.Running && dumpPresent) embeddingIndexer.WarmRecommendableTotal();
        var prebuiltEnabled = await prebuiltIndex.IsEnabledAsync(ct);
        var prebuiltInstalledAt =
            DateTime.TryParse(
            await settings.GetAsync(SettingKeys.RecommendationsPrebuiltGeneratedAt, ct), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var installedAt)
                ? installedAt
                : (DateTime?)null;
        return Ok(
        new RecommendationIndexResponse(
            embeddingModel.IsPresent(), dumpPresent, embeddingStore.Count(), total, snap.Running, snap.Phase, snap.Embedded,
            snap.Scanned, snap.StartedAt, snap.FinishedAt, snap.LastEmbedded, InstallReason(snap.LastError),
            snap.EstimatedSecondsRemaining, prebuiltEnabled, prebuiltInstalledAt, modelSwitcher.CurrentModel,
            string.Equals(await settings.GetAsync(SettingKeys.MangaBakaUseFullDump, ct), "true", StringComparison.OrdinalIgnoreCase),
            modelSwitcher.Switching, InstallReason(modelSwitcher.LastError, modelSwitcher.LastErrorArgs)));
    }

    public record PrebuiltIndexRequest(bool Enabled);
    public record TasteWeightingRequest(bool Enabled);
    public record CoGraphRequest(bool Enabled);
    public record CoGraphStatus(bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);
    public record CoReadStatus(bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);
    public record EaseStatus(bool Enabled, bool Installed, int SeedCount, int WeightCount, DateTime? GeneratedAt);
    public record ReaderCohortStatus(bool Enabled, bool Installed, int CohortCount, int ReaderCount, int SeriesCount, int CohortRowCount, DateTime? GeneratedAt);
    public record TasteVectorStatus(bool Enabled, bool Installed, int ItemCount, int Dimensions, DateTime? GeneratedAt);
    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/prebuilt")]
    public Task<IActionResult> SetPrebuiltIndexEnabled([FromBody] PrebuiltIndexRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsPrebuiltEnabled, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/taste-weighting")]
    public async Task<IActionResult> GetTasteWeighting(CancellationToken ct) =>
        Ok(new TasteWeightingRequest(await IsNotFalseAsync(SettingKeys.RecommendationsTasteWeighting, ct)));
    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/taste-weighting")]
    public Task<IActionResult> SetTasteWeighting([FromBody] TasteWeightingRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsTasteWeighting, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/co-graph")]
    public async Task<IActionResult> GetCoGraph(CancellationToken ct) {
        var enabled = await IsNotFalseAsync(SettingKeys.RecommendationsCoGraph, ct);
        var graph = await recoGraphCache.GetAsync(ct);
        return Ok(new CoGraphStatus(enabled, graph is not null, graph?.Count ?? 0, (graph?.EdgeCount ?? 0) / 2, graph?.GeneratedAt));
    }

    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/co-read")]
    public async Task<IActionResult> GetCoRead(CancellationToken ct) {
        var enabled = await IsNotFalseAsync(SettingKeys.RecommendationsCoRead, ct);
        var graph = await coReadCache.GetAsync(ct);
        return Ok(new CoReadStatus(enabled, graph is not null, graph?.Count ?? 0, (graph?.EdgeCount ?? 0) / 2, graph?.GeneratedAt));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/co-read")]
    public Task<IActionResult> SetCoRead([FromBody] CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsCoRead, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/co-read/download")]
    public async Task<IActionResult> DownloadCoRead(CancellationToken ct) {
        var r = await coReadInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), pairCount = r.PairCount });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/ease")]
    public async Task<IActionResult> GetEase(CancellationToken ct) {
        var enabled = await IsNotFalseAsync(SettingKeys.RecommendationsEase, ct);
        var table = enabled ? await easeCache.GetAsync(ct) : null;
        return Ok(new EaseStatus(enabled, table is not null || (!enabled && System.IO.File.Exists(easeCache.DatabasePath)),
            table?.Count ?? 0, table?.WeightCount ?? 0, table?.GeneratedAt));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/ease")]
    public Task<IActionResult> SetEase([FromBody] CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsEase, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/ease/download")]
    public async Task<IActionResult> DownloadEase(CancellationToken ct) {
        var r = await easeInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), weightCount = r.WeightCount });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/reader-cohorts")]
    public async Task<IActionResult> GetReaderCohorts(CancellationToken ct) {
        var enabled = await IsNotFalseAsync(SettingKeys.RecommendationsReaderCohorts, ct);
        var index = await readerCohortCache.GetAsync(ct);
        return Ok(new ReaderCohortStatus(enabled, index is not null, index?.CohortCount ?? 0, index?.TotalReaders ?? 0,
            index?.Count ?? 0, index?.EntryCount ?? 0, index?.GeneratedAt));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/reader-cohorts")]
    public Task<IActionResult> SetReaderCohorts([FromBody] CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsReaderCohorts, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/reader-cohorts/download")]
    public async Task<IActionResult> DownloadReaderCohorts(CancellationToken ct) {
        var r = await readerCohortInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), cohortItemCount = r.CohortItemCount });
    }

    [Authorize(Policy = Policies.Admin), HttpGet("recommendations/taste-vectors")]
    public async Task<IActionResult> GetTasteVectors(CancellationToken ct) {
        var enabled = await IsNotFalseAsync(SettingKeys.RecommendationsTasteVectors, ct);
        // A status line must not build the whole index to render itself; warm in background when cold.
        var layer = vectorIndexCache.TryGetLoaded()?.Taste;
        if (layer is null && modelSwitcher.CurrentModel != EmbeddingModelProfile.OffKind) vectorIndexCache.WarmInBackground();
        var generatedAt = DateTime.TryParse(await settings.GetAsync(SettingKeys.RecommendationsTasteVectorsGeneratedAt, ct),
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed) ? installed : (DateTime?)null;
        return Ok(new TasteVectorStatus(enabled, layer is not null, layer?.Covered ?? 0, layer?.Dimensions ?? 0, generatedAt));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/taste-vectors")]
    public Task<IActionResult> SetTasteVectors([FromBody] CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsTasteVectors, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/taste-vectors/download")]
    public async Task<IActionResult> DownloadTasteVectors(CancellationToken ct) {
        var r = await tasteVectorInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), itemCount = r.ItemCount });
    }

    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/co-graph/download")]
    public async Task<IActionResult> DownloadCoGraph(CancellationToken ct) {
        var r = await recoGraph.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), pairCount = r.PairCount });
    }

    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/co-graph")]
    public Task<IActionResult> SetCoGraph([FromBody] CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(SettingKeys.RecommendationsCoGraph, request.Enabled, ct);
    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/prebuilt/download")]
    public async Task<IActionResult> DownloadPrebuiltIndex(CancellationToken ct) {
        if (embeddingStatus.Running)
            return Ok(new { installed = false, reason = localizer.Get("install.embeddingModel.indexingRunning") });
        var result = await prebuiltIndex.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), rowCount = result.RowCount });
    }

    public record EmbeddingModelRequest(string Model);
    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/model")]
    public IActionResult SetEmbeddingModel([FromBody] EmbeddingModelRequest request) {
        var result = modelSwitcher.Start(request.Model);
        return Ok(new { model = result.Model, switching = result.Started, reason = InstallReason(result.Reason) });
    }

    // Maki.Metadata reports install outcomes as `install.*` keys, but a failure can also carry a raw
    // exception message, which passes through as-is.
    private string? InstallReason(string? reason, object? args = null) =>
        reason is not null && reason.StartsWith("install.", StringComparison.Ordinal)
            ? localizer.Get(reason, args)
            : reason;
    public record FullDumpRequest(bool UseFullDump);
    [Authorize(Policy = Policies.Admin), HttpPut("recommendations/fulldump")]
    public async Task<IActionResult> SetUseFullDump([FromBody] FullDumpRequest request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.MangaBakaUseFullDump, request.UseFullDump ? "true" : "false", ct);
        return Ok(new { request.UseFullDump });
    }

    [Authorize(Policy = Policies.Admin), HttpPost("recommendations/build")]
    public async Task<IActionResult> BuildRecommendationIndex(CancellationToken ct) {
        if (embeddingStatus.Running)
            return Ok(new { started = false, message = localizer.Get("install.embeddingModel.indexingRunning") });
        var scheduler = await schedulerFactory.GetScheduler(ct);
        var data = new JobDataMap { { EmbeddingIndexJob.ManualTriggerKey, true } };
        await scheduler.TriggerJob(EmbeddingIndexJob.Key, data, ct);
        return Ok(new { started = true });
    }

    public record ScrobbleSettings(
        string? AniListClientId, string? AniListClientSecret, string? MalClientId, string? MalClientSecret,
        string? MangaBakaToken, string? KitsuClientId, string? KitsuClientSecret, string? KitsuEmail, string? KitsuPassword,
        int IntervalMinutes, bool PlanToRead, string? LibraryIds, bool IsAdmin = false, bool KitsuPasswordSet = false,
        bool MangaBakaTokenSet = false, string? MangaUpdatesUsername = null, string? MangaUpdatesPassword = null,
        bool MangaUpdatesPasswordSet = false, bool AniListClientSecretSet = false, bool MalClientSecretSet = false,
        IReadOnlyList<string>? ClearSecrets = null);
    private static (bool Write, string? Value) SecretWrite(ScrobbleSettings request, string field, string? sent) =>
        !string.IsNullOrEmpty(sent) ? (true, (string?)sent)
        : request.ClearSecrets?.Contains(field, StringComparer.OrdinalIgnoreCase) == true ? (true, null) : (false, null);
    [Authorize(Policy = Policies.UseTrackers), HttpGet("scrobble")]
    public async Task<IActionResult> GetScrobble(CancellationToken ct) {
        var mine = await userSettings.GetManyAsync(
        [SettingKeys.ScrobbleMangaBakaToken, SettingKeys.ScrobbleKitsuEmail, SettingKeys.ScrobbleKitsuPassword, SettingKeys.ScrobbleMangaUpdatesUsername, SettingKeys.ScrobbleMangaUpdatesPassword, SettingKeys.ScrobblePlanToRead],
        ct);
        var admin = currentUser.Has(MakiPermission.Admin);
        return Ok(
        new ScrobbleSettings(
            admin ? await settings.GetAsync(SettingKeys.ScrobbleAniListClientId, ct) : null, null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleMalClientId, ct) : null, null, null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleKitsuClientId, ct) : null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleKitsuClientSecret, ct) : null,
            mine.GetValueOrDefault(SettingKeys.ScrobbleKitsuEmail), null,
            int.TryParse(await settings.GetAsync(SettingKeys.ScrobbleIntervalMinutes, ct), out var m) && m >= 5 ? m : Services.ScrobbleService.DefaultIntervalMinutes,
            mine.GetValueOrDefault(SettingKeys.ScrobblePlanToRead) == "true",
            admin ? await settings.GetAsync(SettingKeys.ScrobbleLibraryIds, ct) : null, IsAdmin: admin,
            KitsuPasswordSet: !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleKitsuPassword)),
            MangaBakaTokenSet: !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleMangaBakaToken)),
            MangaUpdatesUsername: mine.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesUsername),
            MangaUpdatesPasswordSet: !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesPassword)),
            AniListClientSecretSet: admin && !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.ScrobbleAniListClientSecret, ct)),
            MalClientSecretSet: admin && !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.ScrobbleMalClientSecret, ct))));
    }

    [Authorize(Policy = Policies.UseTrackers), HttpPut("scrobble")]
    public async Task<IActionResult> SetScrobble([FromBody] ScrobbleSettings request, CancellationToken ct) {
        // The caller's own remote accounts, always writable.
        if (SecretWrite(request, "mangaBakaToken", request.MangaBakaToken) is (true, var mangaBakaToken))
            await userSettings.SetAsync(SettingKeys.ScrobbleMangaBakaToken, mangaBakaToken, ct);
        await SaveTrackerCredentialsAsync("kitsu", SettingKeys.ScrobbleKitsuEmail, SettingKeys.ScrobbleKitsuPassword,
            request.KitsuEmail, SecretWrite(request, "kitsuPassword", request.KitsuPassword), trimUser: true,
            () => kitsu?.Forget(currentUser.UserId), ct);
        await SaveTrackerCredentialsAsync("mangaupdates", SettingKeys.ScrobbleMangaUpdatesUsername, SettingKeys.ScrobbleMangaUpdatesPassword,
            request.MangaUpdatesUsername, SecretWrite(request, "mangaUpdatesPassword", request.MangaUpdatesPassword), trimUser: false,
            () => mangaUpdates?.Forget(currentUser.UserId), ct);
        await userSettings.SetAsync(SettingKeys.ScrobblePlanToRead, request.PlanToRead ? "true" : "false", ct);
        // The instance half is silently ignored for a non-admin rather than rejected: the client sends
        // the whole DTO back, and failing the request would stop a reader-only account from saving
        // their own Kitsu password just because nulls came along for the ride.
        if (!currentUser.Has(MakiPermission.Admin)) return await GetScrobble(ct);
        await settings.SetAsync(SettingKeys.ScrobbleAniListClientId, request.AniListClientId, ct);
        await settings.SetAsync(SettingKeys.ScrobbleMalClientId, request.MalClientId, ct);
        // GET never returns the secrets, so an empty one leaves the stored one as it is.
        if (SecretWrite(request, "aniListClientSecret", request.AniListClientSecret) is (true, var aniListSecret))
            await settings.SetAsync(SettingKeys.ScrobbleAniListClientSecret, aniListSecret, ct);
        if (SecretWrite(request, "malClientSecret", request.MalClientSecret) is (true, var malSecret))
            await settings.SetAsync(SettingKeys.ScrobbleMalClientSecret, malSecret, ct);
        // Per Kitsu API documentation, Client ID and Secret is not yet implemented and these temp values should be used.
        await settings.SetAsync(SettingKeys.ScrobbleKitsuClientId, "dd031b32d2f56c990b1425efe6c42ad847e7fe3ab46bf1299f05ecd856bdb7dd", ct);
        await settings.SetAsync(SettingKeys.ScrobbleKitsuClientSecret, "54d7307928f63414defd96399fc31ba847961ceaecef3a5fd93144e960c0e151", ct);
        await settings.SetAsync(SettingKeys.ScrobbleIntervalMinutes, Math.Max(request.IntervalMinutes, 5).ToString(), ct);
        await settings.SetAsync(SettingKeys.ScrobbleLibraryIds, request.LibraryIds, ct);
        return await GetScrobble(ct);
    }

    private async Task SaveTrackerCredentialsAsync(
        string service, string userKey, string passKey, string? sentUser, (bool Write, string? Value) passWrite,
        bool trimUser, Action forget, CancellationToken ct) {
        if (sentUser is null && !passWrite.Write) return;
        var stored = await userSettings.GetManyAsync([userKey, passKey], ct);
        var changed = false;
        if (sentUser is not null) {
            var cur = stored.GetValueOrDefault(userKey, "");
            changed |= trimUser ? sentUser.Trim() != cur.Trim() : sentUser != cur;
            await userSettings.SetAsync(userKey, sentUser, ct);
        }
        if (passWrite is (true, var password)) {
            changed |= (password ?? "") != stored.GetValueOrDefault(passKey, "");
            await userSettings.SetAsync(passKey, password, ct);
        }
        if (changed) {
            if (scrobbleTokens is not null) await scrobbleTokens.DeleteAsync(currentUser.UserId, service, ct);
            forget();
        }
    }

    public record ImportListSettings(bool Enabled, int IntervalMinutes);
    [Authorize(Policy = Policies.Admin), HttpGet("importlists")]
    public async Task<IActionResult> GetImportLists(CancellationToken ct) => Ok(
        new ImportListSettings(await settings.GetAsync(SettingKeys.ImportListEnabled, ct) != "false", int.TryParse(await settings.GetAsync(SettingKeys.ImportListIntervalMinutes, ct), out var m) && m >= ImportListService.MinIntervalMinutes ? m : ImportListService.DefaultIntervalMinutes));
    [Authorize(Policy = Policies.Admin), HttpPut("importlists")]
    public async Task<IActionResult> SetImportLists([FromBody] ImportListSettings request, CancellationToken ct) {
        await settings.SetAsync(SettingKeys.ImportListEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.ImportListIntervalMinutes,
            Math.Max(request.IntervalMinutes, ImportListService.MinIntervalMinutes).ToString(CultureInfo.InvariantCulture), ct);
        return await GetImportLists(ct);
    }

    // Read through the same clamp startup applies, so a stored value from before the bounds existed
    // shows as what is actually in effect rather than failing validation on the next save.
    [Authorize(Policy = Policies.Admin), HttpGet("security")]
    public async Task<IActionResult> GetSecurity(CancellationToken ct) => Ok(
        new SecuritySettings(
        await settings.GetAsync(SettingKeys.AuthRequireHttps, ct) == "true",
        await settings.GetAsync(SettingKeys.AuthTrustedProxies, ct) ?? string.Empty,
        AuthRuntimeOptions.LockoutMaxAttemptsFrom(await settings.GetAsync(SettingKeys.AuthLockoutMaxAttempts, ct)),
        AuthRuntimeOptions.LockoutMinutesFrom(await settings.GetAsync(SettingKeys.AuthLockoutMinutes, ct)),
        AuthRuntimeOptions.SessionDaysFrom(await settings.GetAsync(SettingKeys.AuthSessionDays, ct))));
    // Session cookie only: lockout and the trusted-proxy list outlive revoking a leaked admin key.
    [Authorize(Policy = Policies.Admin), CookieSessionOnly, HttpPut("security")]
    public async Task<IActionResult> SetSecurity([FromBody] SecuritySettings request, CancellationToken ct) {
        foreach (var entry in (request.TrustedProxies ?? string.Empty)
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            // Validated on save rather than silently ignored at startup: a typo here means forwarded
            // headers are quietly dropped, which shows up much later as every audit-log entry and
            // every rate-limit bucket carrying the proxy's address instead of the client's.
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out _, out _))
                return this.Fail(localizer, "error.settings.trustedProxyInvalid", new { entry });
        }
        // Zero is meaningful (lockout off), so that range starts at zero rather than at one.
        if (request.LockoutMaxAttempts is < 0 or > AuthRuntimeOptions.MaxLockoutMaxAttempts)
            return this.Fail(localizer, "error.settings.lockoutMaxAttemptsRange",
                new { min = 0, max = AuthRuntimeOptions.MaxLockoutMaxAttempts });
        if (request.LockoutMinutes is < 1 or > AuthRuntimeOptions.MaxLockoutMinutes)
            return this.Fail(localizer, "error.settings.lockoutMinutesRange", new { min = 1, max = AuthRuntimeOptions.MaxLockoutMinutes });
        if (request.SessionDays is < 1 or > AuthRuntimeOptions.MaxSessionDays)
            return this.Fail(localizer, "error.settings.sessionDaysRange", new { min = 1, max = AuthRuntimeOptions.MaxSessionDays });
        await settings.SetAsync(SettingKeys.AuthRequireHttps, request.RequireHttps ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.AuthTrustedProxies, request.TrustedProxies, ct);
        await settings.SetAsync(SettingKeys.AuthLockoutMaxAttempts, request.LockoutMaxAttempts.ToString(), ct);
        await settings.SetAsync(SettingKeys.AuthLockoutMinutes, request.LockoutMinutes.ToString(), ct);
        await settings.SetAsync(SettingKeys.AuthSessionDays, request.SessionDays.ToString(), ct);
        return await GetSecurity(ct);
    }

    [Authorize(Policy = Policies.Admin), HttpGet("oidc")]
    public async Task<IActionResult> GetOidc(CancellationToken ct) {
        // One query against the shared key list, rather than a local copy of it read a key at a
        // time. Both halves matter: OidcRuntimeOptions.Keys is named once precisely so the readers
        // cannot drift apart when a key is added, and SettingsService opens a fresh scope and
        // DbContext per key — eleven of each for one settings card.
        var values = await db.AppConfig.AsNoTracking().Where(c => OidcRuntimeOptions.Keys.Contains(c.Key))
            .ToDictionaryAsync(c => c.Key, c => (string?)c.Value, ct);
        return Ok(new OidcSettings(
            values.GetValueOrDefault(SettingKeys.AuthOidcEnabled) == "true",
            values.GetValueOrDefault(SettingKeys.AuthOidcAuthority) ?? string.Empty,
            values.GetValueOrDefault(SettingKeys.AuthOidcClientId) ?? string.Empty,
            values.GetValueOrDefault(SettingKeys.AuthOidcClientSecret) ?? string.Empty,
            values.GetValueOrDefault(SettingKeys.AuthOidcScopes) ?? OidcRuntimeOptions.DefaultScopes,
            // Blank rather than the English default when nothing is configured: the "Button label"
            // field's own placeholder already carries a translated copy of it, the same way the
            // runtime's DisplayNameIsCustom/DisplayName split treats an unset value as blank.
            values.GetValueOrDefault(SettingKeys.AuthOidcDisplayName) ?? string.Empty,
            values.GetValueOrDefault(SettingKeys.AuthOidcOnly) == "true",
            values.GetValueOrDefault(SettingKeys.AuthOidcAutoProvision) == "true",
            values.GetValueOrDefault(SettingKeys.AuthOidcUsernameClaim) ?? OidcRuntimeOptions.DefaultUsernameClaim,
            values.GetValueOrDefault(SettingKeys.AuthOidcAdminClaim) ?? string.Empty,
            values.GetValueOrDefault(SettingKeys.AuthOidcPermissionClaim) ?? string.Empty,
            OidcRuntimeOptions.CallbackPath,
            OidcRuntimeOptions.BreakGlassSet));
    }

    // Session cookie only: a leaked admin key repointing the issuer at a provider it controls would
    // be a way back in that survives revoking the key.
    [Authorize(Policy = Policies.Admin), CookieSessionOnly, HttpPut("oidc")]
    public async Task<IActionResult> SetOidc([FromBody] OidcSettings request, CancellationToken ct) {
        var authority = (request.Authority ?? string.Empty).Trim().TrimEnd('/');
        // Validated on save rather than at startup, where a typo means the login button leads to a
        // discovery failure the user cannot read and the admin cannot see.
        if (authority.Length > 0 &&
            !(Uri.TryCreate(authority, UriKind.Absolute, out var issuer) &&
              (issuer.Scheme == Uri.UriSchemeHttp || issuer.Scheme == Uri.UriSchemeHttps)))
            return this.Fail(localizer, "error.settings.issuerUrlInvalid");
        if (request.Enabled && (authority.Length == 0 || string.IsNullOrWhiteSpace(request.ClientId)))
            return this.Fail(localizer, "error.settings.ssoNeedsIssuerAndClientId");
        await SetManyAsync(ct,
            (SettingKeys.AuthOidcEnabled, BoolStr(request.Enabled)),
            (SettingKeys.AuthOidcAuthority, authority),
            (SettingKeys.AuthOidcClientId, (request.ClientId ?? string.Empty).Trim()),
            (SettingKeys.AuthOidcClientSecret, request.ClientSecret),
            (SettingKeys.AuthOidcScopes, request.Scopes),
            (SettingKeys.AuthOidcDisplayName, request.DisplayName),
            (SettingKeys.AuthOidcOnly, BoolStr(request.OidcOnly)),
            (SettingKeys.AuthOidcAutoProvision, BoolStr(request.AutoProvision)),
            (SettingKeys.AuthOidcUsernameClaim, request.UsernameClaim),
            (SettingKeys.AuthOidcAdminClaim, request.AdminClaim),
            (SettingKeys.AuthOidcPermissionClaim, request.PermissionClaim));
        return await GetOidc(ct);
    }
}
