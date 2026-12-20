namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/settings")]
public class SettingsController(
    ILocalizer localizer, IUserLocaleResolver userLocales, SettingsService settings, NamingService naming,
    FlareSolverrClient flareSolverr, IndexerRegistry indexers, TorrentClientRegistry torrentClients, KavitaClient kavita,
    SourceRegistry sourceRegistry, SourceAvailability sourceAvailability, MangaBakaDumpService mangaBakaDump,
    EmbeddingModelStore embeddingModel, EmbeddingStore embeddingStore, EmbeddingIndexStatus embeddingStatus,
    SeriesEmbeddingIndexer embeddingIndexer, PrebuiltIndexInstaller prebuiltIndex, RecoGraphInstaller recoGraph,
    RecoGraphCache recoGraphCache, CoReadInstaller coReadInstaller, CoReadCache coReadCache, EaseInstaller easeInstaller,
    EaseCache easeCache, ReaderCohortInstaller readerCohortInstaller, ReaderCohortCache readerCohortCache,
    TasteVectorInstaller tasteVectorInstaller, VectorIndexCache vectorIndexCache, EmbeddingModelSwitcher modelSwitcher,
    MakiDbContext db, UpdateCheckService updateCheck, ICurrentUser currentUser, IUserSettings userSettings,
    KavitaUserResolver kavitaUser, KavitaLiveReadSync kavitaLive, ISchedulerFactory schedulerFactory,
    IServiceScopeFactory scopeFactory, ILogger<SettingsController> logger, AccountSecurityAlerts? alerts = null,
    IScrobbleTokenStore? scrobbleTokens = null, MangaUpdatesTracker? mangaUpdates = null, KitsuTracker? kitsu = null,
    ConnectionTestStore? connectionTests = null) : MakiControllerBase(localizer) {
    public const double MaxSeedRatio = 1000;
    public const int MaxSeedMinutes = 525_600;
    static readonly TimeSpan SeedLimitImportTimeout = Secs(10);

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
    public record NamingTokenDto(string Token, string Category, string Description, string Example, bool AllowInDisplay = false, string? DisplayExample = null);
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
        long AutoApproveMaxBytes = ProposalAutoApproval.DefaultMaxBytes, bool MissingSearch = true,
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
        ReaderPrefsSpec Defaults, bool PushToKavita, int? KavitaUserId = null,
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
    public record RatingPromptsSettings(bool Enabled, bool Volumes = false);
    public record RatingCategoryRequest(string? Key, string? Name, bool Enabled, double Weight);
    public record RatingsSettingsRequest(string? Precision, List<RatingCategoryRequest?>? Categories);
    public record RatingsSettings(string Precision, IReadOnlyList<RatingCategory> Categories);
    public record ReadingStatusSettings(int? AutoHoldDays, int? AutoDropDays);
    public record ShortcutSettingsRequest(Dictionary<string, List<string>?>? Bindings);
    public record ShortcutSettings(IReadOnlyDictionary<string, IReadOnlyList<string>> Bindings);
    public record CreditScanSettings(bool Enabled);
    public record WatermarkSettings(bool Enabled, int Series = 0, int Files = 0, int Searched = 0, int Total = 0, WatermarkWorking? Working = null, bool Idle = false);
    public record WatermarkWorking(string Series, string Phase, int File, int Files, bool Holding);
    public record WatermarkSwitch(bool Enabled);
    public record SourcePrioritySettings(List<string> Order, List<string> Disabled);
    public record SourceLanguageSettings(List<string> Order, List<string> Disabled, List<string> Available);
    public record IndexerOptions(string? IndexerIds, string? Categories, string? Backend = null);
    public record KavitaUserSetting(int? UserId);
    public record SourceProxySettings(string? Url, IReadOnlyList<string>? Sources);
    public record SourceProxyTestRequest(string? Url, string? Source);
    public record RecommendationIndexResponse(
        bool ModelPresent, bool DumpPresent, int VectorCount, int? RecommendableTotal, bool Running, string Phase, int Embedded,
        int Scanned, DateTime? StartedAt, DateTime? FinishedAt, int LastEmbedded, string? LastError,
        int? EstimatedSecondsRemaining, bool PrebuiltEnabled, DateTime? PrebuiltInstalledAt, string EmbeddingModel,
        bool UseFullDump, bool ModelSwitching, string? ModelSwitchError);
    public record PrebuiltIndexRequest(bool Enabled);
    public record TasteWeightingRequest(bool Enabled);
    public record CoGraphRequest(bool Enabled);
    public record CoGraphStatus(bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);
    public record CoReadStatus(bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);
    public record EaseStatus(bool Enabled, bool Installed, int SeedCount, int WeightCount, DateTime? GeneratedAt);
    public record ReaderCohortStatus(bool Enabled, bool Installed, int CohortCount, int ReaderCount, int SeriesCount, int CohortRowCount, DateTime? GeneratedAt);
    public record TasteVectorStatus(bool Enabled, bool Installed, int ItemCount, int Dimensions, DateTime? GeneratedAt);
    public record EmbeddingModelRequest(string Model);
    public record FullDumpRequest(bool UseFullDump);
    public record ScrobbleSettings(
        string? AniListClientId, string? AniListClientSecret, string? MalClientId, string? MalClientSecret,
        string? MangaBakaToken, string? KitsuClientId, string? KitsuClientSecret, string? KitsuEmail, string? KitsuPassword,
        int IntervalMinutes, bool PlanToRead, string? LibraryIds, bool IsAdmin = false, bool KitsuPasswordSet = false,
        bool MangaBakaTokenSet = false, string? MangaUpdatesUsername = null, string? MangaUpdatesPassword = null,
        bool MangaUpdatesPasswordSet = false, bool AniListClientSecretSet = false, bool MalClientSecretSet = false,
        IReadOnlyList<string>? ClearSecrets = null);
    public record ImportListSettings(bool Enabled, int IntervalMinutes);

    static bool IsValidServiceUrl(string? url) =>
        Blank(url) ||
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));

    IActionResult UrlError(string service) => Fail("error.settings.urlInvalid", new { service });
    IActionResult? CheckRange(int value, int min, int max, string key) =>
        value < min || value > max ? Fail(key, new { min, max }) : null;

    static string BoolStr(bool value) => value ? "true" : "false";
    static string IntStr(long value) => value.ToString(Inv);
    static bool IsTrue(IReadOnlyDictionary<string, string> d, string key) => d.GetValueOrDefault(key) == "true";
    static bool IsNotFalse(IReadOnlyDictionary<string, string> d, string key) => d.GetValueOrDefault(key) != "false";

    async Task<IActionResult> SetEnabledAsync(string key, bool enabled, CancellationToken ct) {
        await settings.SetBoolAsync(key, enabled, ct);
        return Ok(new { Enabled = enabled });
    }

    async Task SetManyAsync(CancellationToken ct, params (string Key, string? Value)[] pairs) {
        foreach (var (key, value) in pairs) await settings.SetAsync(key, value, ct);
    }

    async Task SetUserManyAsync(CancellationToken ct, params (string Key, string? Value)[] pairs) {
        foreach (var (key, value) in pairs) await userSettings.SetAsync(key, value, ct);
    }

    IActionResult TestFail502(string code, object? args = null) =>
        StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = Localizer.Get(code, args) });

    async Task<IActionResult> TestOutcomeAsync(string key, string fingerprint, bool ok, string failCode, object? args, CancellationToken ct) {
        await RecordTestAsync(key, fingerprint, ok, failCode, args, ct);
        return ok ? Ok(new { success = true }) : TestFail502(failCode, args);
    }

    [AdminOnly, HttpGet("monitoring")]
    public async Task<IActionResult> GetMonitoring(CancellationToken ct) => Ok(new MonitoringSettings(
        await settings.GetBoolAsync(MonitoringUnmonitorSpecials, false, ct),
        MonitorDefaults.Parse(await settings.GetAsync(MonitoringDefaultMode, ct)).ToString(),
        await settings.GetBoolAsync(MonitoringSkipChapterZero, false, ct)));

    [AdminOnly, HttpPut("monitoring")]
    public async Task<IActionResult> SetMonitoring(MonitoringSettings request, CancellationToken ct) {
        if (request.DefaultMode is { } defaultMode) {
            if (!Enum.TryParse<NewChapterMonitorMode>(defaultMode, true, out var mode) || !MonitorDefaults.Choosable.Contains(mode))
                return Fail("error.settings.invalidMonitorMode");
            await settings.SetAsync(MonitoringDefaultMode, mode.ToString(), ct);
        }
        if (request.UnmonitorSpecials is { } u) await settings.SetBoolAsync(MonitoringUnmonitorSpecials, u, ct);
        if (request.SkipChapterZero is { } s) await settings.SetBoolAsync(MonitoringSkipChapterZero, s, ct);
        return await GetMonitoring(ct);
    }

    [HttpGet("reader")]
    public async Task<IActionResult> GetReader([FromServices] UpscaleModelStore upscaleModels, CancellationToken ct) {
        var stored = await userSettings.GetManyAsync([ReaderPrefs, ReaderPushToKavita, ReaderPullFromKavita], ct);
        var sp = HttpContext?.RequestServices;
        var enhance = (await UpscaleSetup.DefaultModelAsync(settings, upscaleModels,
            sp?.GetService<UpscaleModelCatalog>(), sp?.GetService<UpscaleEngines>(), ct))?.Value;
        return Ok(new ReaderSettings(
            ReaderPrefsSpec.Parse(stored.GetValueOrDefault(ReaderPrefs)).WithAutoWebtoon(true),
            IsTrue(stored, ReaderPushToKavita), await kavitaUser.ResolveAsync(ct),
            IsTrue(stored, ReaderPullFromKavita), kavitaLive.Status, enhance));
    }

    [HttpPut("reader")]
    public async Task<IActionResult> SetReader(ReaderSettings request, [FromServices] UpscaleModelStore upscaleModels, CancellationToken ct) {
        var defaults = (request.Defaults ?? new ReaderPrefsSpec()).KeepingPick(await userSettings.GetAsync(ReaderPrefs, ct)).Sanitized();
        await SetUserManyAsync(ct,
            (ReaderPrefs, ReaderPrefsSpec.Serialize(defaults)),
            (ReaderPushToKavita, BoolStr(request.PushToKavita)));
        if (request.PullFromKavita is { } pull) {
            await userSettings.SetAsync(ReaderPullFromKavita, BoolStr(pull), ct);
            kavitaLive.Nudge();
        }
        return await GetReader(upscaleModels, ct);
    }

    [Authorize(UseOpds), HttpGet("opds")]
    public async Task<IActionResult> GetOpds(CancellationToken ct) {
        var existing = await CurrentOpdsKeyAsync(ct);
        var stored = await userSettings.GetManyAsync([OpdsEnabled, OpdsTrackProgress, KomgaEnabled], ct);
        return Ok(new OpdsSettingsResponse(
            IsTrue(stored, OpdsEnabled), IsNotFalse(stored, OpdsTrackProgress),
            existing is not null, existing?.Prefix, null, IsTrue(stored, KomgaEnabled)));
    }

    [Authorize(UseOpds), CookieSessionOnly, LoginRateLimit, HttpPut("opds")]
    public async Task<IActionResult> SetOpds(
        OpdsSettings request, [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn, [FromServices] OidcRuntimeOptions oidc, CancellationToken ct) {
        var existing = await CurrentOpdsKeyAsync(ct);
        var mints = request.Enabled && existing is null;
        if (mints && await ConfirmOpdsPasswordAsync(users, signIn, oidc, request.Password) is { } refused) return refused;
        await SetUserManyAsync(ct, (OpdsEnabled, BoolStr(request.Enabled)), (OpdsTrackProgress, BoolStr(request.TrackProgress)));
        if (request.Komga is { } komga) await userSettings.SetAsync(KomgaEnabled, BoolStr(komga), ct);
        OpdsAccessService.EvictUser(currentUser.UserId);
        var komgaEnabled = request.Komga ?? await userSettings.GetAsync(KomgaEnabled, ct) == "true";
        if (mints) {
            var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
            return Ok(new OpdsSettingsResponse(true, request.TrackProgress, true, prefix, feedUrl, komgaEnabled));
        }
        return Ok(new OpdsSettingsResponse(request.Enabled, request.TrackProgress, existing is not null, existing?.Prefix, null, komgaEnabled));
    }

    [Authorize(UseOpds), CookieSessionOnly, LoginRateLimit, HttpPost("opds/token")]
    public async Task<IActionResult> RotateOpdsToken(
        ConfirmPasswordRequest? request, [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn, [FromServices] OidcRuntimeOptions oidc, CancellationToken ct) {
        if (await ConfirmOpdsPasswordAsync(users, signIn, oidc, request?.Password) is { } refused) return refused;
        var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
        OpdsAccessService.EvictUser(currentUser.UserId);
        var stored = await userSettings.GetManyAsync([OpdsEnabled, OpdsTrackProgress, KomgaEnabled], ct);
        return Ok(new OpdsSettingsResponse(
            IsTrue(stored, OpdsEnabled), IsNotFalse(stored, OpdsTrackProgress),
            true, prefix, feedUrl, IsTrue(stored, KomgaEnabled)));
    }

    async Task<IActionResult?> ConfirmOpdsPasswordAsync(UserManager<MakiUser> users, SignInManager<MakiUser> signIn, OidcRuntimeOptions oidc, string? password) {
        var user = await users.FindByIdAsync(IntStr(currentUser.UserId));
        if (user is null) return Unauthorized();
        if (await AccountCredentials.ConfirmForMintAsync(users, signIn, oidc, user, password, AccountCredentials.SessionSignedInAt(HttpContext), TimeProvider.System) is { } key)
            return key == AccountCredentials.RecentSignInRequiredKey ? ForbiddenMsg(key) : Fail(key);
        return null;
    }

    Task<UserApiKey?> CurrentOpdsKeyAsync(CancellationToken ct) =>
        db.UserApiKeys.AsNoTracking()
            .Where(k => k.UserId == currentUser.UserId && k.Scope == UserApiKeyScope.Opds && k.RevokedAt == null)
            .OrderByDescending(k => k.Id).FirstOrDefaultAsync(ct);

    async Task<(string Prefix, string FeedUrl)> MintOpdsKeyAsync(CancellationToken ct) {
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var secret = ApiKeyCrypto.Generate();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var replaced = await db.UserApiKeys
            .Where(k => k.UserId == currentUser.UserId && k.Scope == UserApiKeyScope.Opds && k.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RevokedAt, now), ct);
        db.UserApiKeys.Add(new UserApiKey {
            UserId = currentUser.UserId, Name = "OPDS feed", KeyHash = ApiKeyCrypto.Hash(secret),
            Prefix = ApiKeyCrypto.Prefix(secret), Scope = UserApiKeyScope.Opds, CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (alerts is not null)
            await alerts.RaiseAsync(currentUser.UserId,
                replaced > 0 ? AccountSecurityAlerts.OpdsTokenRotated : AccountSecurityAlerts.OpdsTokenCreated, ct: ct);
        return (ApiKeyCrypto.Prefix(secret), $"/api/v1/opds/{secret}");
    }

    [HttpGet("ui")]
    public async Task<IActionResult> GetUi(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([
            UiStartPage, UiHomeSections, UiSeriesSections, UiTitleLanguage,
            UiLanguage, UiDiscoverSections, UiCardProgress
        ], ct);
        var stored = rows.GetValueOrDefault(UiStartPage);
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        return Ok(new UiSettings(
            StartPage.IsValid(stored) ? stored! : StartPage.Default,
            HomeLayoutSpec.Parse(rows.GetValueOrDefault(UiHomeSections), homeRails),
            SeriesSectionsSpec.Parse(rows.GetValueOrDefault(UiSeriesSections)),
            rows.GetValueOrDefault(UiTitleLanguage),
            SupportedLanguages.Match(rows.GetValueOrDefault(UiLanguage)),
            DiscoverLayoutSpec.Parse(rows.GetValueOrDefault(UiDiscoverSections), discoverRails),
            CardProgress.Normalize(rows.GetValueOrDefault(UiCardProgress)),
            await CardProgressAutoAsync(ct)));
    }

    async Task<string> CardProgressAutoAsync(CancellationToken ct) =>
        await CardProgress.ResolveAutoAsync(db, currentUser.UserId,
            Maki.Api.Services.UserTimeZone.FromId(await userSettings.GetAsync(SettingKeys.UserTimeZone, ct)) ?? TimeZoneInfo.Utc,
            UtcNow, ct);

    [HttpPut("ui")]
    public async Task<IActionResult> SetUi(UiSettings request, CancellationToken ct) {
        if (!StartPage.IsValid(request.StartPage))
            return Fail("error.settings.unknownStartPage", new { page = request.StartPage });
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        var layout = (request.HomeLayout ?? HomeLayoutSpec.Default).Merge(homeRails);
        var discoverLayout = request.DiscoverLayout is { } requestedDiscover
            ? requestedDiscover.Merge(discoverRails)
            : DiscoverLayoutSpec.Parse(await userSettings.GetAsync(UiDiscoverSections, ct), discoverRails);
        var startPage = !layout.Enabled && request.StartPage == StartPage.Home ? StartPage.Library : request.StartPage;
        var seriesSections = request.SeriesSections ?? SeriesSectionsSpec.Default;
        var titleLanguage = string.Join(',', LocalizedTitle.ParsePreference(request.TitleLanguage).Select(c => c.ToLowerInvariant()));
        var language = SupportedLanguages.Match(request.Language);
        if (!Blank(request.Language) && language is null)
            return Fail("error.settings.unsupportedLanguage", new { language = request.Language });
        await SetUserManyAsync(ct,
            (UiStartPage, startPage),
            (UiHomeSections, HomeLayoutSpec.Serialize(layout, homeRails)),
            (UiSeriesSections, SeriesSectionsSpec.Serialize(seriesSections)),
            (UiTitleLanguage, titleLanguage),
            (UiLanguage, language));
        if (request.DiscoverLayout is not null)
            await userSettings.SetAsync(UiDiscoverSections, DiscoverLayoutSpec.Serialize(discoverLayout, discoverRails), ct);
        var cardProgress = CardProgress.Normalize(request.CardProgress ?? await userSettings.GetAsync(UiCardProgress, ct));
        if (request.CardProgress is not null)
            await userSettings.SetAsync(UiCardProgress, cardProgress == CardProgress.Auto ? "" : cardProgress, ct);
        userLocales.Forget(currentUser.UserId);
        return Ok(new UiSettings(startPage, layout, seriesSections, titleLanguage, language, discoverLayout, cardProgress, await CardProgressAutoAsync(ct)));
    }

    async Task<(List<int> Home, List<int> Discover)> RailIdsAsync(CancellationToken ct) {
        var rails = await db.SavedFilters
            .Where(f => f.Scope == SavedFilter.HomeRailScope || f.Scope == SavedFilter.DiscoverRailScope)
            .OrderBy(f => f.SortOrder).ThenBy(f => f.Id).Select(f => new { f.Id, f.Scope }).ToListAsync(ct);
        return (
            rails.Where(r => r.Scope == SavedFilter.HomeRailScope).Select(r => r.Id).ToList(),
            rails.Where(r => r.Scope == SavedFilter.DiscoverRailScope).Select(r => r.Id).ToList());
    }

    [HttpGet("announcements")]
    public async Task<IActionResult> GetAnnouncements(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([UiLanguageAnnouncement, UiAppearanceAnnouncement], ct);
        return Ok(new AnnouncementsResponse(
            rows.GetValueOrDefault(UiLanguageAnnouncement) == "pending",
            rows.GetValueOrDefault(UiAppearanceAnnouncement) == "pending"));
    }

    [HttpPost("announcements/language/seen")]
    public async Task<IActionResult> SeenLanguageAnnouncement(CancellationToken ct) {
        await userSettings.SetAsync(UiLanguageAnnouncement, "seen", ct);
        return NoContent();
    }

    [HttpPost("announcements/appearance/seen")]
    public async Task<IActionResult> SeenAppearanceAnnouncement(CancellationToken ct) {
        await userSettings.SetAsync(UiAppearanceAnnouncement, "seen", ct);
        return NoContent();
    }

    [HttpGet("rating-prompts")]
    public async Task<IActionResult> GetRatingPrompts(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([RatingPrompts, RatingPromptsVolumes], ct);
        return Ok(new RatingPromptsSettings(rows.GetValueOrDefault(RatingPrompts) != "off", rows.GetValueOrDefault(RatingPromptsVolumes) == "on"));
    }

    [HttpPut("rating-prompts")]
    public async Task<IActionResult> SetRatingPrompts(RatingPromptsSettings request, CancellationToken ct) {
        await SetUserManyAsync(ct, (RatingPrompts, request.Enabled ? "" : "off"), (RatingPromptsVolumes, request.Volumes ? "on" : ""));
        return Ok(request);
    }

    [HttpGet("ratings")]
    public async Task<IActionResult> GetRatings(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([RatingPrecision, RatingCategories], ct);
        return Ok(new RatingsSettings(
            rows.GetValueOrDefault(RatingPrecision) == "decimal" ? "decimal" : "whole",
            RatingCategoryDefaults.Parse(rows.GetValueOrDefault(RatingCategories))));
    }

    [HttpPut("ratings")]
    public async Task<IActionResult> SetRatings(RatingsSettingsRequest request, CancellationToken ct) {
        if (request.Precision is not ("whole" or "decimal")) return Fail("error.settings.invalidRatingPrecision");
        var categories = request.Categories?.Select(c => c?.Key is null ? null : new RatingCategory(c.Key, c.Name, c.Enabled, c.Weight)).ToList();
        if (RatingCategoryDefaults.Normalize(categories) is not { } normalized) return Fail("error.settings.invalidRatingCategories");
        await SetUserManyAsync(ct,
            (RatingPrecision, request.Precision == "decimal" ? "decimal" : ""),
            (RatingCategories, normalized.SequenceEqual(RatingCategoryDefaults.Defaults) ? "" : RatingCategoryDefaults.Serialize(normalized)));
        return Ok(new RatingsSettings(request.Precision, normalized));
    }

    [HttpGet("reading-status")]
    public async Task<IActionResult> GetReadingStatus(CancellationToken ct) {
        var rows = await userSettings.GetManyAsync([ReadingAutoHoldDays, ReadingAutoDropDays], ct);
        return Ok(new ReadingStatusSettings(
            ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(ReadingAutoHoldDays)),
            ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(ReadingAutoDropDays))));
    }

    [HttpPut("reading-status")]
    public async Task<IActionResult> SetReadingStatus(ReadingStatusSettings request, CancellationToken ct) {
        if (request.AutoHoldDays is < 1 or > ReadingStatusAutoService.MaxDays || request.AutoDropDays is < 1 or > ReadingStatusAutoService.MaxDays)
            return Fail("error.settings.readingStatusDays", new { max = ReadingStatusAutoService.MaxDays });
        await SetUserManyAsync(ct,
            (ReadingAutoHoldDays, request.AutoHoldDays is { } h ? IntStr(h) : ""),
            (ReadingAutoDropDays, request.AutoDropDays is { } d ? IntStr(d) : ""));
        return Ok(request);
    }

    [HttpGet("shortcuts")]
    public async Task<IActionResult> GetShortcuts(CancellationToken ct) =>
        Ok(new ShortcutSettings(ShortcutBindings.Parse(await userSettings.GetAsync(UiShortcuts, ct))));

    [HttpPut("shortcuts")]
    public async Task<IActionResult> SetShortcuts(ShortcutSettingsRequest request, CancellationToken ct) {
        if (ShortcutBindings.Normalize(request.Bindings) is not { } normalized) return Fail("error.settings.invalidShortcuts");
        await userSettings.SetAsync(UiShortcuts, ShortcutBindings.Serialize(normalized), ct);
        return Ok(new ShortcutSettings(normalized));
    }

    [HttpGet("creditscan"), AdminOnly]
    public async Task<IActionResult> GetCreditScan(CancellationToken ct) =>
        Ok(new CreditScanSettings(await settings.GetBoolAsync(CreditScanEnabled, false, ct)));

    [HttpPut("creditscan"), AdminOnly]
    public async Task<IActionResult> SetCreditScan(CreditScanSettings request, [FromServices] CreditScanWorker creditScan, CancellationToken ct) {
        await settings.SetBoolAsync(CreditScanEnabled, request.Enabled, ct);
        creditScan.SetEnabled(request.Enabled);
        return Ok(request);
    }

    [HttpGet("watermarks"), AdminOnly]
    public async Task<IActionResult> GetWatermarks([FromServices] WatermarkScanWorker worker, CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(WatermarkRemoval, false, ct);
        if (!enabled) return Ok(new WatermarkSettings(false));
        var marked = db.WatermarkScans.IgnoreQueryFilters().Where(r => r.Version == WatermarkScanWorker.Version && r.Hits != "");
        var series = await marked.Select(r => r.SeriesId).Distinct().CountAsync(ct);
        var files = await marked.CountAsync(ct);
        var (searched, total) = await worker.ProgressAsync(ct);
        var cur = worker.Current;
        var working = cur.Series is null || cur.Idle ? null
            : new WatermarkWorking(cur.Series, cur.Phase == WatermarkScanWorker.ScanPhase.Searching ? "searching" : "learning", cur.File, cur.Files, cur.Holding);
        return Ok(new WatermarkSettings(enabled, series, files, searched, total, working, cur.Idle));
    }

    [HttpPut("watermarks"), AdminOnly]
    public async Task<IActionResult> SetWatermarks(WatermarkSwitch request, [FromServices] WatermarkScanWorker worker, CancellationToken ct) {
        await worker.SetEnabledAsync(request.Enabled, ct);
        return Ok(request);
    }

    [HttpGet("library")]
    public async Task<IActionResult> GetLibrary(CancellationToken ct) {
        var mode = await settings.GetAsync(LibraryFolderNamingMode, ct);
        var incognito = IncognitoRatingRules.Parse(await settings.GetAsync(LibraryIncognitoByRating, ct));
        return Ok(new LibrarySettings(
            await settings.GetBoolAsync(LibraryWriteComicInfo, true, ct),
            FolderNamingMode.IsValid(mode) ? mode! : FolderNamingMode.Default,
            ContentRating.All.ToDictionary(r => r, r => IncognitoRatingRules.Resolve(incognito, r).ToString()),
            await settings.GetBoolAsync(LibraryWriteCoverToFolder, false, ct),
            await naming.SeriesFolderFormatAsync(ct), await naming.ChapterFormatAsync(ct),
            await settings.GetBoolAsync(LibraryRenameImportedFiles, true, ct),
            (await MonitorDefaults.ForNewSeriesAsync(settings, ct)).ToString(),
            await naming.ChapterTitleFormatAsync(ct) ?? ""));
    }

    [AdminOnly, HttpPut("library")]
    public async Task<IActionResult> SetLibrary(LibrarySettings request, CancellationToken ct) {
        if (!FolderNamingMode.IsValid(request.FolderNamingMode))
            return Fail("error.settings.unknownFolderNamingMode", new { mode = request.FolderNamingMode });
        if (request.IncognitoByRating is { } rules) {
            var parsed = new Dictionary<string, IncognitoMode>(OrdIgnoreCase);
            foreach (var (rating, mode) in rules) {
                if (!ContentRating.IsValid(rating)) return Fail("error.settings.unknownContentRating", new { rating });
                if (!Enum.TryParse<IncognitoMode>(mode, true, out var pm) || !Enum.IsDefined(pm))
                    return Fail("error.settings.unknownIncognitoMode", new { mode });
                parsed[rating] = pm;
            }
            await settings.SetAsync(LibraryIncognitoByRating, IncognitoRatingRules.Serialize(parsed), ct);
        }
        IActionResult? CheckFormat(string? fmt, string fieldKey, bool display = false) {
            if (fmt is null) return null;
            var errs = display ? NamingFormatter.ValidateDisplay(fmt) : NamingFormatter.Validate(fmt);
            return errs.Count == 0 ? null : Fail("error.naming.formatInvalid",
                new { field = Localizer.Get(fieldKey), reason = string.Join("; ", errs.Select(e => Localizer.Get(e.Key, e.Args))) });
        }
        if ((CheckFormat(request.SeriesFolderFormat, "error.naming.fieldSeriesFolder")
            ?? CheckFormat(request.ChapterFormat, "error.naming.fieldChapterFormat")
            ?? CheckFormat(request.ChapterTitleFormat, "error.naming.fieldChapterTitleFormat", display: true)) is { } fmtErr)
            return fmtErr;

        var coverToFolderWasOff = !await settings.GetBoolAsync(LibraryWriteCoverToFolder, false, ct);
        await SetManyAsync(ct,
            (LibraryWriteComicInfo, BoolStr(request.WriteComicInfo)),
            (LibraryFolderNamingMode, request.FolderNamingMode));
        if (request.WriteCoverToFolder is { } wcf) await settings.SetBoolAsync(LibraryWriteCoverToFolder, wcf, ct);
        if (request.RenameImportedFiles is { } rif) await settings.SetBoolAsync(LibraryRenameImportedFiles, rif, ct);
        if (request.SeriesFolderFormat is { } sff) await settings.SetAsync(LibrarySeriesFolderFormat, sff, ct);
        if (request.ChapterFormat is { } cf) await settings.SetAsync(LibraryChapterFormat, cf, ct);
        if (request.ChapterTitleFormat is { } ctf) await settings.SetAsync(LibraryChapterTitleFormat, ctf.Trim(), ct);
        if (request.WriteCoverToFolder == true && coverToFolderWasOff)
            _ = Task.Run(async () => {
                try {
                    using var scope = scopeFactory.CreateScope();
                    var scopedDb = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                    var scopedCovers = scope.ServiceProvider.GetRequiredService<CoverService>();
                    foreach (var series in await scopedDb.Series.IgnoreQueryFilters().Include(s => s.RootFolder).ToListAsync())
                        await scopedCovers.WriteLibraryCoverAsync(series);
                } catch (Exception ex) { logger.LogWarning(ex, "Library cover backfill failed"); }
            });
        return await GetLibrary(ct);
    }

    [AdminOnly, HttpGet("nameparsing")]
    public IActionResult GetNameParsing() => Ok(new NameParsingSettingsDto(
        NameParsingProfile.Current.Languages,
        ReleaseMarkers.Languages.Select(code => new NameParsingLanguageDto(code, ReleaseMarkers.VolumeWords(code), ReleaseMarkers.ChapterWords(code))).ToList()));

    [AdminOnly, HttpPut("nameparsing")]
    public async Task<IActionResult> SetNameParsing(NameParsingSettings request, CancellationToken ct) {
        var languages = request.Languages ?? [];
        if (languages.FirstOrDefault(l => ReleaseMarkers.Language(l) is null) is { } unknown)
            return Fail("error.nameParsing.unknownLanguage", new { language = unknown });
        var profile = new NameParsingProfile(languages);
        await settings.SetAsync(ParsingLanguages, profile.Languages.Count > 0 ? profile.Fingerprint : null, ct);
        NameParsingProfile.Current = profile;
        return GetNameParsing();
    }

    [HttpGet("naming/tokens")]
    public IActionResult GetNamingTokens() {
        var sample = NamingDefaults.SampleContext();
        return Ok(NamingTokens.All.Select(t => new NamingTokenDto(
            t.Display, Localizer.Get(t.Category), Localizer.Get(t.DescriptionKey),
            NamingFormatter.ExampleFor(t, sample), t.AllowInDisplay,
            t.AllowInDisplay ? NamingFormatter.ExampleForDisplay(t, sample) : null)));
    }

    [AdminOnly, HttpPost("naming/preview")]
    public async Task<IActionResult> PreviewNaming(NamingPreviewRequest request, CancellationToken ct) {
        var sample = NamingDefaults.SampleContext();
        var untitled = NamingDefaults.SampleUntitledContext();
        var oneShot = NamingDefaults.SampleOneShotContext();
        var folderFmt = request.SeriesFolderFormat ?? await naming.SeriesFolderFormatAsync(ct);
        var chapterFmt = request.ChapterFormat ?? await naming.ChapterFormatAsync(ct);
        var titleFmt = request.ChapterTitleFormat ?? (await naming.ChapterTitleFormatAsync(ct) ?? "");
        string Render(NamingValidationError e) => Localizer.Get(e.Key, e.Args);
        var folderErrs = NamingFormatter.Validate(folderFmt).Select(Render).ToList();
        var chapterErrs = NamingFormatter.Validate(chapterFmt).Select(Render).ToList();
        var titleErrs = NamingFormatter.ValidateDisplay(titleFmt).Select(Render).ToList();
        var effTitle = titleErrs.Count == 0 && !Blank(titleFmt) ? titleFmt.Trim() : null;
        return Ok(new NamingPreviewResponse(
            NamingFormatter.Format(folderFmt, sample), NamingFormatter.Format(chapterFmt, sample) + NamingDefaults.ChapterExtension,
            folderErrs, chapterErrs,
            ChapterDisplayTitle.ForKomga(effTitle, sample.Series, sample.Chapter!),
            ChapterDisplayTitle.ForKomga(effTitle, untitled.Series, untitled.Chapter!),
            ChapterDisplayTitle.ForKomga(effTitle, oneShot.Series, oneShot.Chapter!),
            titleErrs));
    }

    [HttpGet("setup")]
    public async Task<IActionResult> GetSetup(CancellationToken ct) =>
        Ok(new SetupStatus(await settings.GetAsync(SetupCompleted, ct) is { } s ? s == "true" : await db.RootFolders.AnyAsync(ct)));

    [AdminOnly, HttpPut("setup")]
    public async Task<IActionResult> SetSetup(SetupStatus request, CancellationToken ct) {
        await settings.SetBoolAsync(SetupCompleted, request.Completed, ct);
        if (request.Completed && !mangaBakaDump.Progress().Running && !(await mangaBakaDump.GetStatusAsync(ct)).Present)
            await (await schedulerFactory.GetScheduler(ct)).TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        return Ok(request);
    }

    [HttpGet("discover")]
    public IActionResult GetDiscover() =>
        Ok(new DiscoverSettings(ContentRating.IsValid(currentUser.MaxContentRating) ? currentUser.MaxContentRating : ContentRating.Default));

    [Authorize(ChangeContentRating), HttpPut("discover")]
    public async Task<IActionResult> SetDiscover(
        DiscoverSettings request, [FromServices] IUserSnapshotCache snapshots, [FromServices] AuthEventLogger auditLog, CancellationToken ct) {
        if (!ContentRating.IsValid(request.MaxContentRating))
            return Fail("error.settings.unknownContentRating", new { rating = request.MaxContentRating });
        await db.Users.Where(u => u.Id == currentUser.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.MaxContentRating, request.MaxContentRating), ct);
        snapshots.Evict(currentUser.UserId);
        await auditLog.LogAsync(AuthEventType.UserUpdated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"content rating set to \"{request.MaxContentRating}\"", ct: ct);
        return Ok(new DiscoverSettings(request.MaxContentRating));
    }

    async Task<string> RemoveCompletedAsync(CancellationToken ct) =>
        TorrentRemovalModes.Parse(await settings.GetAsync(DownloadClientRemoveCompleted, ct)) ?? TorrentRemovalModes.Never;
    Task<bool> RemoveDataAsync(CancellationToken ct) => settings.GetBoolAsync(DownloadClientRemoveData, true, ct);
    Task<bool> AdaptiveRefreshAsync(CancellationToken ct) => settings.GetBoolAsync(MonitoringAdaptiveRefresh, true, ct);
    async Task<string> SourceOrderNameAsync(CancellationToken ct) =>
        SourceOrderService.Name(SourceOrderService.Parse(await settings.GetAsync(DownloadSourceOrder, ct)) ?? SourceOrderMode.Manual);

    [AdminOnly, HttpGet("download")]
    public async Task<IActionResult> GetDownload(CancellationToken ct) => Ok(new DownloadSettings(
        await settings.GetIntAsync(DownloadConcurrentChapters, 2, ct),
        await settings.GetBoolAsync(DownloadRetryEnabled, true, ct),
        await settings.GetIntAsync(DownloadRetryMaxAttempts, 5, ct),
        SmartDownloadJob.ClampChaptersLeft(await settings.GetIntAsync(SmartDownloadChaptersLeft, 5, ct)),
        SmartDownloadJob.ClampBatchSize(await settings.GetIntAsync(SmartDownloadChaptersCount, 10, ct)),
        await settings.GetIntAsync(DownloadItemTimeoutMinutes, 120, ct),
        await settings.GetBoolAsync(DownloadUseHardlinks, true, ct),
        await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct), await SourceOrderNameAsync(ct),
        await settings.GetBoolAsync(SourcesScoutOnMatch, false, ct), await AdaptiveRefreshAsync(ct),
        await RemoveCompletedAsync(ct), await RemoveDataAsync(ct),
        await settings.GetBoolAsync(DownloadsVolumeFirst, false, ct)));

    [AdminOnly, HttpPut("download")]
    public async Task<IActionResult> SetDownload(DownloadSettings request, [FromServices] DownloadQueueService queue, CancellationToken ct) {
        if ((CheckRange(request.ConcurrentChapters, 1, 8, "error.settings.concurrentDownloadsRange")
            ?? CheckRange(request.RetryMaxAttempts, 1, 20, "error.settings.retryAttemptsRange")
            ?? (request.ItemTimeoutMinutes != 0 ? CheckRange(request.ItemTimeoutMinutes, 10, 1440, "error.settings.downloadTimeoutRange") : null)
            ?? (request.BulkHoldThreshold is < 0 or > 1000 ? Fail("error.settings.bulkHoldRange", new { max = 1000 }) : null)
            ?? CheckRange(request.SmartDownloadChaptersLeft, SmartDownloadJob.MinChapters, SmartDownloadJob.MaxChaptersLeft, "error.settings.smartChaptersLeftRange")
            ?? CheckRange(request.SmartDownloadChapters, SmartDownloadJob.MinChapters, SmartDownloadJob.MaxChaptersPerBatch, "error.settings.smartChaptersRange")) is { } err)
            return err;
        var sourceOrder = SourceOrderService.Parse(request.SourceOrder);
        if (request.SourceOrder is not null && sourceOrder is null)
            return Fail("error.sourceMapping.unknownOrderMode", new { mode = request.SourceOrder });
        var removeCompleted = TorrentRemovalModes.Parse(request.RemoveCompleted);
        if (request.RemoveCompleted is not null && removeCompleted is null)
            return Fail("error.settings.torrentRemovalModeInvalid", new { mode = request.RemoveCompleted });
        await SetManyAsync(ct,
            (DownloadConcurrentChapters, IntStr(request.ConcurrentChapters)),
            (DownloadRetryEnabled, BoolStr(request.RetryEnabled)),
            (DownloadRetryMaxAttempts, IntStr(request.RetryMaxAttempts)),
            (SmartDownloadChaptersLeft, IntStr(request.SmartDownloadChaptersLeft)),
            (SmartDownloadChaptersCount, IntStr(request.SmartDownloadChapters)),
            (DownloadItemTimeoutMinutes, IntStr(request.ItemTimeoutMinutes)),
            (DownloadUseHardlinks, BoolStr(request.UseHardlinks)));
        queue.WakePoll();
        if (request.BulkHoldThreshold is { } bh) await settings.SetIntAsync(MonitoringBulkHoldThreshold, bh, ct);
        if (sourceOrder is { } order) await settings.SetAsync(DownloadSourceOrder, SourceOrderService.Name(order), ct);
        if (request.ScoutOnMatch is { } som) await settings.SetBoolAsync(SourcesScoutOnMatch, som, ct);
        if (request.RemoveCompleted is not null) await settings.SetAsync(DownloadClientRemoveCompleted, removeCompleted, ct);
        if (request.RemoveData is { } rd) await settings.SetBoolAsync(DownloadClientRemoveData, rd, ct);
        if (request.VolumeFirst is { } vf) await settings.SetBoolAsync(DownloadsVolumeFirst, vf, ct);
        if (request.AdaptiveRefresh is { } adaptive && adaptive != await AdaptiveRefreshAsync(ct)) {
            await settings.SetBoolAsync(MonitoringAdaptiveRefresh, adaptive, ct);
            await db.Series.Where(s => s.NextCheckAt != null).ExecuteUpdateAsync(u => u.SetProperty(s => s.NextCheckAt, (DateTime?)null), ct);
        }
        return Ok(request with {
            BulkHoldThreshold = await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct),
            SourceOrder = await SourceOrderNameAsync(ct),
            ScoutOnMatch = await settings.GetBoolAsync(SourcesScoutOnMatch, false, ct),
            AdaptiveRefresh = await AdaptiveRefreshAsync(ct), RemoveCompleted = await RemoveCompletedAsync(ct),
            RemoveData = await RemoveDataAsync(ct), VolumeFirst = await settings.GetBoolAsync(DownloadsVolumeFirst, false, ct)
        });
    }

    [AdminOnly, HttpGet("signin")]
    public async Task<IActionResult> GetSignInPage(CancellationToken ct) =>
        Ok(new SignInPageSettings(await settings.GetBoolAsync(SignInCoverMosaic, false, ct)));

    [AdminOnly, HttpPut("signin")]
    public async Task<IActionResult> SetSignInPage(SignInPageSettings request, CancellationToken ct) {
        await settings.SetBoolAsync(SignInCoverMosaic, request.CoverMosaic, ct);
        return await GetSignInPage(ct);
    }

    [AdminOnly, HttpGet("usermode")]
    public async Task<IActionResult> GetUserMode(CancellationToken ct) =>
        Ok(new UserModeSettings(await Maki.Api.Auth.SingleUserMode.IsOnAsync(db, settings, ct), await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(db, ct) <= 1));

    [AdminOnly, HttpPut("usermode")]
    public async Task<IActionResult> SetUserMode(SetUserModeRequest request, CancellationToken ct) {
        if (request.SingleUser && await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(db, ct) > 1)
            return Fail("error.settings.singleUserNeedsOneAccount");
        await settings.SetBoolAsync(SettingKeys.SingleUserMode, request.SingleUser, ct);
        return await GetUserMode(ct);
    }

    [AdminOnly, HttpGet("loginnames")]
    public async Task<IActionResult> GetLoginNames(CancellationToken ct) =>
        Ok(new LoginNameSettings(await UserNameVisibility.LoginNamesVisibleAsync(settings, ct)));

    [AdminOnly, HttpPut("loginnames")]
    public async Task<IActionResult> SetLoginNames(LoginNameSettings request, CancellationToken ct) {
        await settings.SetBoolAsync(LoginNamesVisible, request.Visible, ct);
        return await GetLoginNames(ct);
    }

    [AdminOnly, HttpGet("readcleanup")]
    public async Task<IActionResult> GetReadFileCleanup([FromServices] ReadFileCleanupService cleanup, CancellationToken ct) {
        var o = await cleanup.OptionsAsync(ct);
        return Ok(new ReadFileCleanupSettings(o.Enabled, o.Days, o.KeepLast));
    }

    [AdminOnly, HttpPut("readcleanup")]
    public async Task<IActionResult> SetReadFileCleanup(ReadFileCleanupSettings request, [FromServices] ReadFileCleanupService cleanup, CancellationToken ct) {
        if (CheckRange(request.Days, 1, ReadFileCleanupService.MaxDays, "error.settings.readCleanupDaysRange") is { } err) return err;
        await SetManyAsync(ct,
            (ReadFileCleanupEnabled, BoolStr(request.Enabled)),
            (ReadFileCleanupDays, IntStr(request.Days)),
            (ReadFileCleanupKeepLast, BoolStr(request.KeepLast)));
        return await GetReadFileCleanup(cleanup, ct);
    }

    [AdminOnly, HttpGet("upgrades")]
    public async Task<IActionResult> GetUpgrades(CancellationToken ct) {
        var o = await UpgradeOptions.LoadAsync(settings, ct);
        var defaultId = o.DefaultProfileId is { } id && await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct) ? id : (int?)null;
        return Ok(new UpgradeSettings(
            o.Enabled, defaultId, o.ScanHour, o.MaxPerDay, o.MaxProbesPerRun, o.QuietPeriodDays, o.TrashRetentionDays,
            o.ScanIncognito, o.VolumeSearch, o.TorrentAutoGrabMaxBytes, o.VolumeMissingTolerance, o.VolumeSearchesPerRun,
            o.ProposalExpiryDays, o.AutoApprove, o.AutoApproveMaxBytes, o.MissingSearch, o.TorrentMinSeeders, o.UnreadOnly));
    }

    [AdminOnly, HttpPut("upgrades")]
    public async Task<IActionResult> SetUpgrades(UpgradeSettings request, CancellationToken ct) {
        if (request.DefaultProfileId is { } id && !await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct))
            return Fail("error.upgrades.profileNotFound");
        if ((CheckRange(request.ScanHour, 0, 23, "error.settings.upgradesScanHourRange")
            ?? CheckRange(request.MaxPerDay, 0, 1000, "error.settings.upgradesMaxPerDayRange")
            ?? CheckRange(request.MaxProbesPerRun, 1, 500, "error.settings.upgradesMaxProbesPerRunRange")
            ?? CheckRange(request.QuietPeriodDays, 0, 365, "error.settings.upgradesQuietPeriodDaysRange")
            ?? CheckRange(request.TrashRetentionDays, 0, 365, "error.settings.upgradesTrashRetentionDaysRange")
            ?? (request.TorrentAutoGrabMaxBytes < 0 ? Fail("error.settings.upgradesTorrentAutoGrabMaxBytesRange") : null)
            ?? CheckRange(request.VolumeMissingTolerance, 0, 50, "error.settings.upgradesVolumeMissingToleranceRange")
            ?? CheckRange(request.VolumeSearchesPerRun, 1, 200, "error.settings.upgradesVolumeSearchesPerRunRange")
            ?? CheckRange(request.ProposalExpiryDays, 1, 365, "error.settings.upgradesProposalExpiryDaysRange")
            ?? CheckRange(request.TorrentMinSeeders, 1, UpgradeOptions.MaxMinSeeders, "error.settings.upgradesTorrentMinSeedersRange")) is { } err)
            return err;
        var approveBytes = ProposalAutoApproval.ClampMaxBytes(request.AutoApproveMaxBytes);
        await SetManyAsync(ct,
            (UpgradesEnabled, BoolStr(request.Enabled)),
            (UpgradesDefaultProfileId, request.DefaultProfileId is { } pid ? IntStr(pid) : null),
            (UpgradesScanHour, IntStr(request.ScanHour)),
            (UpgradesMaxPerDay, IntStr(request.MaxPerDay)),
            (UpgradesMaxProbesPerRun, IntStr(request.MaxProbesPerRun)),
            (UpgradesQuietPeriodDays, IntStr(request.QuietPeriodDays)),
            (UpgradesTrashRetentionDays, IntStr(request.TrashRetentionDays)),
            (UpgradesScanIncognito, BoolStr(request.ScanIncognito)),
            (UpgradesVolumeSearch, BoolStr(request.VolumeSearch)),
            (UpgradesTorrentAutoGrabMaxBytes, IntStr(request.TorrentAutoGrabMaxBytes)),
            (UpgradesVolumeMissingTolerance, IntStr(request.VolumeMissingTolerance)),
            (UpgradesVolumeSearchesPerRun, IntStr(request.VolumeSearchesPerRun)),
            (UpgradesProposalExpiryDays, IntStr(request.ProposalExpiryDays)),
            (UpgradesAutoApprove, BoolStr(request.AutoApprove)),
            (UpgradesAutoApproveMaxBytes, IntStr(approveBytes)),
            (UpgradesMissingSearch, BoolStr(request.MissingSearch)),
            (UpgradesTorrentMinSeeders, IntStr(request.TorrentMinSeeders)),
            (UpgradesUnreadOnly, BoolStr(request.UnreadOnly)));
        return Ok(request with { AutoApproveMaxBytes = approveBytes });
    }

    [AdminOnly, HttpGet("backup")]
    public async Task<IActionResult> GetBackup(CancellationToken ct) => Ok(new BackupSettings(
        await settings.GetIntAsync(BackupRetention, 5, ct),
        await settings.GetBoolAsync(BackupScheduled, false, ct)));

    [AdminOnly, HttpPut("backup")]
    public async Task<IActionResult> SetBackup(BackupSettings request, CancellationToken ct) {
        if (CheckRange(request.Retention, 1, 50, "error.settings.backupsToKeepRange") is { } err) return err;
        await settings.SetIntAsync(BackupRetention, request.Retention, ct);
        if (request.Scheduled is { } s) await settings.SetBoolAsync(BackupScheduled, s, ct);
        return await GetBackup(ct);
    }

    [AdminOnly, HttpGet("sources/priority")]
    public async Task<IActionResult> GetSourcePriority(CancellationToken ct) {
        var ordered = SourceMatchService.OrderSources(sourceRegistry.All, await settings.GetAsync(SourcePriorityOrder, ct));
        return Ok(new SourcePrioritySettings(ordered.Select(s => s.Name).ToList(), await sourceAvailability.DisabledAsync(ct)));
    }

    [AdminOnly, HttpPut("sources/priority")]
    public async Task<IActionResult> SetSourcePriority(SourcePrioritySettings request, CancellationToken ct) {
        var unknown = request.Order.Concat(request.Disabled).Where(n => sourceRegistry.Find(n) is null).Distinct(OrdIgnoreCase).ToList();
        if (unknown.Count > 0) return Fail("error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        var order = request.Order.Distinct(OrdIgnoreCase).ToList();
        var anchor = -1;
        foreach (var name in SourceAvailability.Parse(await settings.GetAsync(SourcePriorityOrder, ct))) {
            var at = order.FindIndex(o => o.Equals(name, OrdinalIgnoreCase));
            if (at >= 0) anchor = at;
            else if (sourceRegistry.Find(name) is null) order.Insert(++anchor, name);
        }
        var disabled = request.Disabled
            .Concat(SourceAvailability.Parse(await settings.GetAsync(SourcesDisabled, ct)).Where(n => sourceRegistry.Find(n) is null))
            .Distinct(OrdIgnoreCase);
        await SetManyAsync(ct, (SourcePriorityOrder, string.Join(',', order)), (SourcesDisabled, string.Join(',', disabled)));
        return await GetSourcePriority(ct);
    }

    [AdminOnly, HttpGet("sources/languages")]
    public async Task<IActionResult> GetSourceLanguages(CancellationToken ct) {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var stored = SourceLanguagePreference.Parse(
            await settings.GetAsync(SourceLanguageOrder, ct),
            await settings.GetAsync(SourceLanguagesDisabled, ct));
        var order = stored.Order.Select(code => offered.FirstOrDefault(o => o.Equals(code, OrdinalIgnoreCase)))
            .OfType<string>().Distinct(OrdIgnoreCase).ToList();
        var undecided = offered.Where(code => !order.Contains(code, OrdIgnoreCase)).ToList();
        order.AddRange(undecided);
        var disabled = stored.Disabled.Where(code => order.Contains(code, OrdIgnoreCase)).ToList();
        disabled.AddRange(undecided.Where(code =>
            !disabled.Contains(code, OrdIgnoreCase) && !(stored.Order.Count == 0 && code.Equals(SourceLanguages.Default, OrdinalIgnoreCase))));
        return Ok(new SourceLanguageSettings(order, disabled, [.. offered]));
    }

    async Task<List<ISource>> LanguageSourcesAsync(CancellationToken ct) {
        var disabled = await sourceAvailability.DisabledAsync(ct);
        return [.. sourceRegistry.All.Where(s => s is not SuwayomiSource || !disabled.Contains(s.Name, OrdIgnoreCase))];
    }

    [AdminOnly, HttpPut("sources/languages")]
    public async Task<IActionResult> SetSourceLanguages(SourceLanguageSettings request, CancellationToken ct) {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var unknown = request.Order.Concat(request.Disabled).Where(c => !offered.Contains(c, OrdIgnoreCase)).Distinct(OrdIgnoreCase).ToList();
        if (unknown.Count > 0) return Fail("error.settings.unknownSourceLanguage", new { codes = string.Join(", ", unknown) });
        if (!request.Order.Any(c => !request.Disabled.Contains(c, OrdIgnoreCase)))
            return Fail("error.settings.noSourceLanguageEnabled");
        await SetManyAsync(ct, (SourceLanguageOrder, string.Join(',', request.Order)), (SourceLanguagesDisabled, string.Join(',', request.Disabled)));
        return await GetSourceLanguages(ct);
    }

    static bool TryChooseBackend(string? backend, out IndexerBackend? chosen) {
        chosen = null;
        if (Blank(backend)) return true;
        if (IndexerBackends.Parse(backend) is not { } parsed) return false;
        chosen = parsed;
        return true;
    }

    [AdminOnly, HttpGet("indexer")]
    public async Task<IActionResult> GetIndexer(string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return Fail("error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var keys = IndexerSettingsStore.KeysFor(stored.Backend);
        return Ok(new IndexerConnection(stored.Backend.Key(), await settings.GetAsync(keys.Url, ct), await settings.GetAsync(keys.ApiKey, ct)));
    }

    [AdminOnly, HttpPut("indexer")]
    public async Task<IActionResult> SetIndexer(IndexerConnection request, CancellationToken ct) {
        if (Blank(request.Backend) || IndexerBackends.Parse(request.Backend) is not { } backend)
            return Fail("error.settings.indexerBackendInvalid");
        if (!IsValidServiceUrl(request.Url)) return UrlError(backend.DisplayName());
        var keys = IndexerSettingsStore.KeysFor(backend);
        await SetManyAsync(ct, (SettingKeys.IndexerBackend, backend.Key()), (keys.Url, request.Url), (keys.ApiKey, request.ApiKey));
        return Ok(request with { Backend = backend.Key() });
    }

    [AdminOnly, HttpGet("indexer/options")]
    public async Task<IActionResult> GetIndexerOptions(string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return Fail("error.settings.indexerBackendInvalid");
        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        return Ok(new IndexerOptions(await settings.GetAsync(keys.IndexerIds, ct), await settings.GetAsync(keys.Categories, ct)));
    }

    [AdminOnly, HttpPut("indexer/options")]
    public async Task<IActionResult> SetIndexerOptions(IndexerOptions request, CancellationToken ct) {
        if (!TryChooseBackend(request.Backend, out var chosen)) return Fail("error.settings.indexerBackendInvalid");
        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        await SetManyAsync(ct, (keys.IndexerIds, request.IndexerIds), (keys.Categories, request.Categories));
        return Ok(request);
    }

    [AdminOnly, HttpGet("indexer/indexers")]
    public async Task<IActionResult> GetIndexerList(string? backend, CancellationToken ct) {
        if (!TryChooseBackend(backend, out var chosen)) return Fail("error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var service = stored.Backend.DisplayName();
        if (!stored.IsConfigured) return Fail("error.settings.indexerNotConfigured", new { service });
        try { return Ok(await indexers.For(stored.Backend).GetIndexersAsync(stored, ct)); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or System.Xml.XmlException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogInformation("Listing {Service} indexers failed: {Error}", service, ex.Message);
            return BadGatewayMsg("error.settings.indexerNoResponse", new { service });
        }
    }

    [AdminOnly, HttpPost("indexer/test")]
    public async Task<IActionResult> TestIndexer(IndexerConnection request, CancellationToken ct) {
        if (!TryChooseBackend(request.Backend, out var chosen)) return Fail("error.settings.indexerBackendInvalid");
        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var candidate = stored with { Url = request.Url ?? stored.Url, ApiKey = request.ApiKey ?? stored.ApiKey };
        if (!candidate.IsConfigured) return Fail("error.settings.urlAndApiKeyRequired");
        var ok = await indexers.For(candidate.Backend).PingAsync(candidate, ct);
        return await TestOutcomeAsync(ConnectionTestStore.IndexerKey(candidate.Backend),
            ConnectionTestStore.IndexerFingerprint(candidate), ok, "error.settings.indexerNoResponse",
            new { service = candidate.Backend.DisplayName() }, ct);
    }

    [AdminOnly, HttpGet("downloadclient")]
    public async Task<IActionResult> GetDownloadClient(CancellationToken ct) {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        return Ok(new DownloadClientSettings(
            stored.Kind.Key(), await settings.GetAsync(DownloadClientUrl, ct),
            await settings.GetAsync(DownloadClientUsername, ct),
            await settings.GetAsync(DownloadClientPassword, ct), stored.Label,
            await settings.GetAsync(DownloadClientPathMapFrom, ct),
            await settings.GetAsync(DownloadClientPathMapTo, ct)));
    }

    [AdminOnly, HttpPut("downloadclient")]
    public async Task<IActionResult> SetDownloadClient(DownloadClientSettings request, CancellationToken ct) {
        if (Blank(request.Kind) || TorrentClientKinds.Parse(request.Kind) is not { } kind)
            return Fail("error.settings.downloadClientKindInvalid");
        if (!IsValidServiceUrl(request.Url)) return UrlError(kind.DisplayName());
        if (request.Label is { Length: > 0 } label && (label.Length > 64 || label != label.Trim() || label.Any(char.IsControl)))
            return Fail("error.settings.labelInvalid");
        if (kind == TorrentClientKind.Deluge && !DelugeClient.IsValidLabel(DownloadClientSettingsStore.LabelOrDefault(request.Label)))
            return Fail("error.settings.labelInvalidDeluge");
        var current = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (current.Kind != kind || current.Label != DownloadClientSettingsStore.LabelOrDefault(request.Label)) {
            var inFlight = await db.DownloadQueue.CountAsync(
                q => q.Protocol == AcquisitionProtocol.Torrent && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled, ct);
            if (inFlight > 0) return ConflictMsg("error.settings.downloadClientTorrentsInFlight", new { count = inFlight });
        }
        var addedClient = current.Kind != kind ||
            !string.Equals(current.Url.Trim().TrimEnd('/'), (request.Url ?? "").Trim().TrimEnd('/'), OrdinalIgnoreCase);
        await SetManyAsync(ct,
            (DownloadClientKind, kind.Key()), (DownloadClientUrl, request.Url),
            (DownloadClientUsername, request.Username), (DownloadClientPassword, request.Password),
            (DownloadClientLabel, request.Label), (DownloadClientPathMapFrom, request.PathMapFrom),
            (DownloadClientPathMapTo, request.PathMapTo));
        if (addedClient && !Blank(request.Url)) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SeedLimitImportTimeout);
            var imported = await ReadSeedLimitsAsync(await DownloadClientSettingsStore.LoadAsync(settings, ct), timeout.Token);
            await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(imported?.Ratio, imported?.SeedingMinutes), ct);
        }
        return Ok(request with { Kind = kind.Key() });
    }

    async Task<TorrentSeedLimits?> ReadSeedLimitsAsync(TorrentClientSettings client, CancellationToken ct) {
        try { return await torrentClients.For(client.Kind).GetSeedLimitsAsync(client, ct); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException) {
            logger.LogInformation("Could not read seed limits from {Client} at {Url}: {Error}", client.Kind.DisplayName(), client.Url, ex.Message);
            return null;
        }
    }

    [AdminOnly, HttpGet("downloadclient/lifecycle")]
    public async Task<IActionResult> GetTorrentLifecycle(CancellationToken ct) {
        var targets = await TorrentSeedTargets.LoadAsync(settings, ct);
        return Ok(new TorrentLifecycleSettings(
            CompletedDownloadJob.StallHours(await settings.GetAsync(DownloadClientStallHours, ct)),
            targets.Ratio, targets.Minutes));
    }

    [AdminOnly, HttpPut("downloadclient/lifecycle")]
    public async Task<IActionResult> SetTorrentLifecycle(TorrentLifecycleSettings request, CancellationToken ct) {
        if (request.StallHours is < 0 or > CompletedDownloadJob.MaxStallHours)
            return Fail("error.settings.stallHoursRange", new { max = CompletedDownloadJob.MaxStallHours });
        if (request.SeedRatio is { } ratio && (!double.IsFinite(ratio) || ratio is < 0 or > MaxSeedRatio))
            return Fail("error.settings.seedRatioRange", new { max = MaxSeedRatio });
        if (request.SeedMinutes is < 0 or > MaxSeedMinutes)
            return Fail("error.settings.seedMinutesRange", new { max = MaxSeedMinutes });
        await settings.SetIntAsync(DownloadClientStallHours, request.StallHours, ct);
        await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(request.SeedRatio is { } r ? Round(r, 3) : null, request.SeedMinutes), ct);
        return await GetTorrentLifecycle(ct);
    }

    [AdminOnly, HttpPost("downloadclient/lifecycle/import")]
    public async Task<IActionResult> ImportSeedLimits(CancellationToken ct) {
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (Blank(client.Url)) return Fail("error.settings.urlRequired");
        if (await ReadSeedLimitsAsync(client, ct) is not { } limits) return TestFail502("error.settings.downloadClientNoResponse");
        await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(limits.Ratio, limits.SeedingMinutes), ct);
        return Ok(new SeedLimitImport(limits.Ratio, limits.SeedingMinutes, limits.Ratio is not null || limits.SeedingMinutes is not null));
    }

    [AdminOnly, HttpPost("downloadclient/test")]
    public async Task<IActionResult> TestDownloadClient(DownloadClientSettings request, CancellationToken ct) {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        var kind = request.Kind is null ? stored.Kind : TorrentClientKinds.Parse(request.Kind);
        if (kind is null) return Fail("error.settings.downloadClientKindInvalid");
        var url = request.Url ?? stored.Url;
        if (Blank(url)) return Fail("error.settings.urlRequired");
        if (!IsValidServiceUrl(url)) return UrlError(kind.Value.DisplayName());
        var client = new TorrentClientSettings(
            kind.Value, url, request.Username ?? stored.Username, request.Password ?? stored.Password,
            request.Label is null ? stored.Label : DownloadClientSettingsStore.LabelOrDefault(request.Label));
        var fp = ConnectionTestStore.DownloadClientFingerprint(client);
        try { await torrentClients.For(kind.Value).PingAsync(client, ct); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogInformation("Download client test against {Client} at {Url} failed: {Error}", kind.Value.DisplayName(), url, ex.Message);
            var code = ex is TorrentClientException { Failure: TorrentClientFailure.LoginFailed }
                ? "error.settings.downloadClientLoginFailed" : "error.settings.downloadClientNoResponse";
            return await TestOutcomeAsync(ConnectionTestStore.DownloadClient, fp, false, code, null, ct);
        }
        return await TestOutcomeAsync(ConnectionTestStore.DownloadClient, fp, true, "", null, ct);
    }

    [AdminOnly, HttpGet("downloadclient/kinds")]
    public IActionResult GetDownloadClientKinds() => Ok(torrentClients.All.OrderBy(c => c.Kind)
        .Select(c => new { kind = c.Kind.Key(), name = c.Kind.DisplayName(), usesUsername = c.UsesUsername, defaultUrl = c.DefaultUrl }));

    [AdminOnly, HttpGet("kavita")]
    public async Task<IActionResult> GetKavita(CancellationToken ct) => Ok(new KavitaSettings(
        await settings.GetAsync(KavitaUrl, ct), await settings.GetAsync(KavitaApiKey, ct),
        await settings.GetAsync(KavitaPathMapFrom, ct), await settings.GetAsync(KavitaPathMapTo, ct),
        int.TryParse(await settings.GetAsync(KavitaUserId, ct), out var id) ? id : null,
        await kavitaUser.ResolveAsync(ct)));

    [AdminOnly, HttpPut("kavita")]
    public async Task<IActionResult> SetKavita(KavitaSettings request, CancellationToken ct) {
        if (!IsValidServiceUrl(request.Url)) return UrlError("Kavita");
        await SetManyAsync(ct,
            (KavitaUrl, request.Url), (KavitaApiKey, request.ApiKey),
            (KavitaPathMapFrom, request.PathMapFrom), (KavitaPathMapTo, request.PathMapTo));
        kavitaLive.Nudge();
        return await GetKavita(ct);
    }

    [AdminOnly, HttpPut("kavita/user")]
    public async Task<IActionResult> SetKavitaUser(KavitaUserSetting request, CancellationToken ct) {
        if (request.UserId is { } bound && !await db.Users.AnyAsync(u => u.Id == bound && !u.Disabled && !u.PendingSetup, ct))
            return Fail("error.settings.userCannotSignIn");
        await settings.SetAsync(KavitaUserId, request.UserId?.ToString(), ct);
        kavitaUser.Invalidate();
        kavitaLive.Nudge();
        return Ok(new KavitaUserSetting(await kavitaUser.ResolveAsync(ct)));
    }

    [AdminOnly, HttpGet("kavita/libraries")]
    public async Task<IActionResult> GetKavitaLibraries(CancellationToken ct) {
        var url = await settings.GetAsync(KavitaUrl, ct);
        var apiKey = await settings.GetAsync(KavitaApiKey, ct);
        if (Blank(url) || Blank(apiKey)) return Fail("error.settings.urlAndApiKeyRequired");
        try {
            var libraries = await kavita.GetLibrariesAsync(url, apiKey, ct);
            return Ok(libraries.OrderBy(l => l.Name, OrdIgnoreCase).Select(l => new { l.Id, l.Name }));
        } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Could not list Kavita libraries");
            return BadGatewayMsg("error.settings.kavitaNoResponse");
        }
    }

    [AdminOnly, HttpPost("kavita/test")]
    public async Task<IActionResult> TestKavita(KavitaSettings request, CancellationToken ct) {
        var url = request.Url ?? await settings.GetAsync(KavitaUrl, ct);
        var apiKey = request.ApiKey ?? await settings.GetAsync(KavitaApiKey, ct);
        if (Blank(url) || Blank(apiKey)) return Fail("error.settings.urlAndApiKeyRequired");
        return await TestOutcomeAsync(ConnectionTestStore.Kavita, ConnectionTestStore.KavitaFingerprint(url, apiKey),
            await kavita.PingAsync(url, apiKey, ct), "error.settings.kavitaNoResponse", null, ct);
    }

    [AdminOnly, HttpGet("flaresolverr")]
    public async Task<IActionResult> GetFlareSolverr(CancellationToken ct) =>
        Ok(new FlareSolverrSettings(await settings.GetAsync(FlareSolverrUrl, ct)));

    [AdminOnly, HttpPut("flaresolverr")]
    public async Task<IActionResult> SetFlareSolverr(FlareSolverrSettings request, CancellationToken ct) {
        if (!IsValidServiceUrl(request.Url)) return UrlError("FlareSolverr");
        await settings.SetAsync(FlareSolverrUrl, request.Url, ct);
        return Ok(new FlareSolverrSettings(request.Url));
    }

    [AdminOnly, HttpPost("flaresolverr/test")]
    public async Task<IActionResult> TestFlareSolverr(FlareSolverrSettings request, CancellationToken ct) {
        var url = request.Url ?? await settings.GetAsync(FlareSolverrUrl, ct);
        if (Blank(url)) return Fail("error.settings.flaresolverrNotConfigured");
        return await TestOutcomeAsync(ConnectionTestStore.FlareSolverr, ConnectionTestStore.FlareSolverrFingerprint(url),
            await flareSolverr.PingAsync(url, ct), "error.settings.flaresolverrNoResponse", null, ct);
    }

    [AdminOnly, HttpGet("source-proxy")]
    public async Task<IActionResult> GetSourceProxy(CancellationToken ct) =>
        Ok(ToSettings(SourceProxyConfig.Parse(await settings.GetAsync(SourceProxy, ct))));

    [AdminOnly, HttpPut("source-proxy")]
    public async Task<IActionResult> SetSourceProxy(SourceProxySettings request, CancellationToken ct) {
        Uri? url = null;
        if (!Blank(request.Url) && (url = SourceProxyUrl.Parse(request.Url, out var error)) is null)
            return Fail(error!);
        var requested = (request.Sources ?? []).Distinct(OrdIgnoreCase).ToList();
        var unknown = requested.Where(n => sourceRegistry.Find(n) is null || n.StartsWith(SuwayomiSource.NamePrefix, OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0) return Fail("error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        if (url is null && requested.Count > 0) return Fail("error.settings.sourceProxyInUse");
        var stored = SourceProxyConfig.Parse(await settings.GetAsync(SourceProxy, ct));
        var names = requested.Concat(stored.Sources.Keys.Where(n => sourceRegistry.Find(n) is null)).Distinct(OrdIgnoreCase).ToList();
        var config = url is null ? SourceProxyConfig.Empty
            : new SourceProxyConfig([new SourceProxyConfig.Entry(SourceProxyConfig.DefaultId, SourceProxyUrl.Format(url))],
                names.ToDictionary(n => n, _ => SourceProxyConfig.DefaultId, OrdIgnoreCase));
        await settings.SetAsync(SourceProxy, config.Serialize(), ct);
        return Ok(ToSettings(config));
    }

    [AdminOnly, HttpPost("source-proxy/test")]
    public async Task<IActionResult> TestSourceProxy(SourceProxyTestRequest request, [FromServices] SourceProxyTester tester, CancellationToken ct) {
        var raw = Blank(request.Url)
            ? SourceProxyConfig.Parse(await settings.GetAsync(SourceProxy, ct)).DefaultUrl : request.Url;
        if (SourceProxyUrl.Parse(raw, out var error) is not { } url) return Fail(error!);
        if (Blank(request.Source) || sourceRegistry.Find(request.Source) is not { } source ||
            source.Name.StartsWith(SuwayomiSource.NamePrefix, OrdinalIgnoreCase))
            return Fail("error.settings.unknownSources", new { sources = request.Source ?? "" });
        var result = await tester.TestAsync(url, source, ct);
        var failureKey = result.Failure switch {
            SourceProxyFailure.Unreachable => "error.settings.sourceProxyUnreachable",
            SourceProxyFailure.Rejected or SourceProxyFailure.Misconfigured => "error.settings.sourceProxyRejected",
            null when result.RefusedHere => "error.settings.sourceProxyRefusedHere",
            null when result.TimedOut => "error.settings.sourceProxySiteTimeout",
            null when result.FlareSolverr is { Ok: false } => "error.settings.sourceProxyFlareSolverr",
            _ => null
        };
        var args = new { source = source.DisplayName };
        await RecordTestAsync(ConnectionTestStore.SourceProxy, ConnectionTestStore.SourceProxyFingerprint(SourceProxyUrl.Format(url)),
            failureKey is null, failureKey, args, ct);
        return failureKey is not null
            ? StatusCode(StatusCodes.Status502BadGateway, new { success = false, code = failureKey, error = Localizer.Get(failureKey, args), detail = result.FlareSolverr?.Detail })
            : Ok(new { success = true, status = result.Status, allowsPrivate = result.AllowsPrivate, flareSolverr = result.FlareSolverr?.Ok });
    }

    static SourceProxySettings ToSettings(SourceProxyConfig config) => new(
        config.DefaultUrl,
        config.Sources.Where(s => s.Value == SourceProxyConfig.DefaultId).Select(s => s.Key).Order(OrdIgnoreCase).ToList());

    [AdminOnly, HttpGet("connection-tests")]
    public async Task<IActionResult> GetConnectionTests(CancellationToken ct) =>
        Ok(connectionTests is null ? [] : await connectionTests.CurrentAsync(ct));

    async Task RecordTestAsync(string key, string fingerprint, bool ok, string? code, object? args, CancellationToken ct) {
        if (connectionTests is null) return;
        try { await connectionTests.RecordAsync(key, fingerprint, ok, ok ? null : code, args, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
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

    [AdminOnly, HttpPost("metadata/refresh")]
    public async Task<IActionResult> RefreshMetadataDump(CancellationToken ct) {
        if (mangaBakaDump.Progress().Running) return Ok(new { started = false, alreadyRunning = true });
        await (await schedulerFactory.GetScheduler(ct)).TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        return Ok(new { started = true, alreadyRunning = false });
    }

    [AdminOnly, HttpGet("metadata/dump-progress")]
    public IActionResult GetMetadataDumpProgress() => Ok(mangaBakaDump.Progress());

    [AdminOnly, HttpGet("updates")]
    public async Task<IActionResult> GetUpdates(CancellationToken ct) =>
        Ok(new UpdateSettings(await settings.GetBoolAsync(UpdatesCheckForUpdates, true, ct)));

    [AdminOnly, HttpPut("updates")]
    public async Task<IActionResult> SetUpdates(UpdateSettings request, CancellationToken ct) {
        await settings.SetBoolAsync(UpdatesCheckForUpdates, request.CheckForUpdates, ct);
        return Ok(request);
    }

    [AdminOnly, HttpPost("updates/check")]
    public async Task<IActionResult> CheckForUpdatesNow(CancellationToken ct) =>
        await updateCheck.CheckAsync(ct) is { } status ? Ok(status) : BadGatewayMsg("error.updates.checkFailed");

    [AdminOnly, HttpGet("recommendations")]
    public async Task<IActionResult> GetRecommendationIndex(CancellationToken ct) {
        var snap = embeddingStatus.Snapshot();
        var dumpPresent = (await mangaBakaDump.GetStatusAsync(ct)).Present;
        var total = snap.RecommendableTotal;
        if (total is null && !snap.Running && dumpPresent) embeddingIndexer.WarmRecommendableTotal();
        var prebuiltInstalledAt = DateTime.TryParse(
            await settings.GetAsync(RecommendationsPrebuiltGeneratedAt, ct), Inv,
            RoundtripKind, out var at) ? at : (DateTime?)null;
        return Ok(new RecommendationIndexResponse(
            embeddingModel.IsPresent(), dumpPresent, embeddingStore.Count(), total, snap.Running, snap.Phase, snap.Embedded,
            snap.Scanned, snap.StartedAt, snap.FinishedAt, snap.LastEmbedded, InstallReason(snap.LastError),
            snap.EstimatedSecondsRemaining, await prebuiltIndex.IsEnabledAsync(ct), prebuiltInstalledAt, modelSwitcher.CurrentModel,
            await settings.GetBoolAsync(MangaBakaUseFullDump, false, ct),
            modelSwitcher.Switching, InstallReason(modelSwitcher.LastError, modelSwitcher.LastErrorArgs)));
    }

    [AdminOnly, HttpPut("recommendations/prebuilt")]
    public Task<IActionResult> SetPrebuiltIndexEnabled(PrebuiltIndexRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsPrebuiltEnabled, request.Enabled, ct);

    [AdminOnly, HttpGet("recommendations/taste-weighting")]
    public async Task<IActionResult> GetTasteWeighting(CancellationToken ct) =>
        Ok(new TasteWeightingRequest(await settings.GetBoolAsync(RecommendationsTasteWeighting, true, ct)));

    [AdminOnly, HttpPut("recommendations/taste-weighting")]
    public Task<IActionResult> SetTasteWeighting(TasteWeightingRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsTasteWeighting, request.Enabled, ct);

    [AdminOnly, HttpGet("recommendations/co-graph")]
    public async Task<IActionResult> GetCoGraph(CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(RecommendationsCoGraph, true, ct);
        var g = await recoGraphCache.GetAsync(ct);
        return Ok(new CoGraphStatus(enabled, g is not null, g?.Count ?? 0, (g?.EdgeCount ?? 0) / 2, g?.GeneratedAt));
    }

    [AdminOnly, HttpPut("recommendations/co-graph")]
    public Task<IActionResult> SetCoGraph(CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsCoGraph, request.Enabled, ct);

    [AdminOnly, HttpPost("recommendations/co-graph/download")]
    public async Task<IActionResult> DownloadCoGraph(CancellationToken ct) {
        var r = await recoGraph.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), pairCount = r.PairCount });
    }

    [AdminOnly, HttpGet("recommendations/co-read")]
    public async Task<IActionResult> GetCoRead(CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(RecommendationsCoRead, true, ct);
        var g = await coReadCache.GetAsync(ct);
        return Ok(new CoReadStatus(enabled, g is not null, g?.Count ?? 0, (g?.EdgeCount ?? 0) / 2, g?.GeneratedAt));
    }

    [AdminOnly, HttpPut("recommendations/co-read")]
    public Task<IActionResult> SetCoRead(CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsCoRead, request.Enabled, ct);

    [AdminOnly, HttpPost("recommendations/co-read/download")]
    public async Task<IActionResult> DownloadCoRead(CancellationToken ct) {
        var r = await coReadInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), pairCount = r.PairCount });
    }

    [AdminOnly, HttpGet("recommendations/ease")]
    public async Task<IActionResult> GetEase(CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(RecommendationsEase, true, ct);
        var table = enabled ? await easeCache.GetAsync(ct) : null;
        return Ok(new EaseStatus(enabled, table is not null || (!enabled && System.IO.File.Exists(easeCache.DatabasePath)),
            table?.Count ?? 0, table?.WeightCount ?? 0, table?.GeneratedAt));
    }

    [AdminOnly, HttpPut("recommendations/ease")]
    public Task<IActionResult> SetEase(CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsEase, request.Enabled, ct);

    [AdminOnly, HttpPost("recommendations/ease/download")]
    public async Task<IActionResult> DownloadEase(CancellationToken ct) {
        var r = await easeInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), weightCount = r.WeightCount });
    }

    [AdminOnly, HttpGet("recommendations/reader-cohorts")]
    public async Task<IActionResult> GetReaderCohorts(CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(RecommendationsReaderCohorts, true, ct);
        var idx = await readerCohortCache.GetAsync(ct);
        return Ok(new ReaderCohortStatus(enabled, idx is not null, idx?.CohortCount ?? 0, idx?.TotalReaders ?? 0,
            idx?.Count ?? 0, idx?.EntryCount ?? 0, idx?.GeneratedAt));
    }

    [AdminOnly, HttpPut("recommendations/reader-cohorts")]
    public Task<IActionResult> SetReaderCohorts(CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsReaderCohorts, request.Enabled, ct);

    [AdminOnly, HttpPost("recommendations/reader-cohorts/download")]
    public async Task<IActionResult> DownloadReaderCohorts(CancellationToken ct) {
        var r = await readerCohortInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), cohortItemCount = r.CohortItemCount });
    }

    [AdminOnly, HttpGet("recommendations/taste-vectors")]
    public async Task<IActionResult> GetTasteVectors(CancellationToken ct) {
        var enabled = await settings.GetBoolAsync(RecommendationsTasteVectors, true, ct);
        var layer = vectorIndexCache.TryGetLoaded()?.Taste;
        if (layer is null && modelSwitcher.CurrentModel != EmbeddingModelProfile.OffKind) vectorIndexCache.WarmInBackground();
        var generatedAt = DateTime.TryParse(await settings.GetAsync(RecommendationsTasteVectorsGeneratedAt, ct),
            Inv, RoundtripKind, out var installed) ? installed : (DateTime?)null;
        return Ok(new TasteVectorStatus(enabled, layer is not null, layer?.Covered ?? 0, layer?.Dimensions ?? 0, generatedAt));
    }

    [AdminOnly, HttpPut("recommendations/taste-vectors")]
    public Task<IActionResult> SetTasteVectors(CoGraphRequest request, CancellationToken ct) =>
        SetEnabledAsync(RecommendationsTasteVectors, request.Enabled, ct);

    [AdminOnly, HttpPost("recommendations/taste-vectors/download")]
    public async Task<IActionResult> DownloadTasteVectors(CancellationToken ct) {
        var r = await tasteVectorInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), itemCount = r.ItemCount });
    }

    [AdminOnly, HttpPost("recommendations/prebuilt/download")]
    public async Task<IActionResult> DownloadPrebuiltIndex(CancellationToken ct) {
        if (embeddingStatus.Running)
            return Ok(new { installed = false, reason = Localizer.Get("install.embeddingModel.indexingRunning") });
        var r = await prebuiltIndex.InstallAsync(force: true, ct);
        return Ok(new { installed = r.Installed, reason = InstallReason(r.Reason, r.ReasonArgs), rowCount = r.RowCount });
    }

    [AdminOnly, HttpPut("recommendations/model")]
    public IActionResult SetEmbeddingModel(EmbeddingModelRequest request) {
        var r = modelSwitcher.Start(request.Model);
        return Ok(new { model = r.Model, switching = r.Started, reason = InstallReason(r.Reason) });
    }

    string? InstallReason(string? reason, object? args = null) =>
        reason is not null && reason.StartsWith("install.", Ordinal) ? Localizer.Get(reason, args) : reason;

    [AdminOnly, HttpPut("recommendations/fulldump")]
    public async Task<IActionResult> SetUseFullDump(FullDumpRequest request, CancellationToken ct) {
        await settings.SetBoolAsync(MangaBakaUseFullDump, request.UseFullDump, ct);
        return Ok(new { request.UseFullDump });
    }

    [AdminOnly, HttpPost("recommendations/build")]
    public async Task<IActionResult> BuildRecommendationIndex(CancellationToken ct) {
        if (embeddingStatus.Running)
            return Ok(new { started = false, message = Localizer.Get("install.embeddingModel.indexingRunning") });
        await (await schedulerFactory.GetScheduler(ct))
            .TriggerJob(EmbeddingIndexJob.Key, new JobDataMap { { EmbeddingIndexJob.ManualTriggerKey, true } }, ct);
        return Ok(new { started = true });
    }

    static (bool Write, string? Value) SecretWrite(ScrobbleSettings request, string field, string? sent) =>
        !Empty(sent) ? (true, (string?)sent)
        : request.ClearSecrets?.Contains(field, OrdIgnoreCase) == true ? (true, null) : (false, null);

    [Authorize(UseTrackers), HttpGet("scrobble")]
    public async Task<IActionResult> GetScrobble(CancellationToken ct) {
        var mine = await userSettings.GetManyAsync([
            ScrobbleMangaBakaToken, ScrobbleKitsuEmail, ScrobbleKitsuPassword,
            ScrobbleMangaUpdatesUsername, ScrobbleMangaUpdatesPassword, ScrobblePlanToRead
        ], ct);
        var admin = currentUser.Has(MakiPermission.Admin);
        var interval = await settings.GetIntAsync(ScrobbleIntervalMinutes, ScrobbleService.DefaultIntervalMinutes, ct);
        return Ok(new ScrobbleSettings(
            admin ? await settings.GetAsync(ScrobbleAniListClientId, ct) : null, null,
            admin ? await settings.GetAsync(ScrobbleMalClientId, ct) : null, null, null,
            admin ? await settings.GetAsync(ScrobbleKitsuClientId, ct) : null,
            admin ? await settings.GetAsync(ScrobbleKitsuClientSecret, ct) : null,
            mine.GetValueOrDefault(ScrobbleKitsuEmail), null,
            interval >= 5 ? interval : ScrobbleService.DefaultIntervalMinutes,
            IsTrue(mine, ScrobblePlanToRead),
            admin ? await settings.GetAsync(ScrobbleLibraryIds, ct) : null, admin,
            !Empty(mine.GetValueOrDefault(ScrobbleKitsuPassword)),
            !Empty(mine.GetValueOrDefault(ScrobbleMangaBakaToken)),
            mine.GetValueOrDefault(ScrobbleMangaUpdatesUsername),
            MangaUpdatesPasswordSet: !Empty(mine.GetValueOrDefault(ScrobbleMangaUpdatesPassword)),
            AniListClientSecretSet: admin && !Empty(await settings.GetAsync(ScrobbleAniListClientSecret, ct)),
            MalClientSecretSet: admin && !Empty(await settings.GetAsync(ScrobbleMalClientSecret, ct))));
    }

    [Authorize(UseTrackers), HttpPut("scrobble")]
    public async Task<IActionResult> SetScrobble(ScrobbleSettings request, CancellationToken ct) {
        if (SecretWrite(request, "mangaBakaToken", request.MangaBakaToken) is (true, var mbToken))
            await userSettings.SetAsync(ScrobbleMangaBakaToken, mbToken, ct);
        await SaveTrackerCredentialsAsync("kitsu", ScrobbleKitsuEmail, ScrobbleKitsuPassword,
            request.KitsuEmail, SecretWrite(request, "kitsuPassword", request.KitsuPassword), true, () => kitsu?.Forget(currentUser.UserId), ct);
        await SaveTrackerCredentialsAsync("mangaupdates", ScrobbleMangaUpdatesUsername, ScrobbleMangaUpdatesPassword,
            request.MangaUpdatesUsername, SecretWrite(request, "mangaUpdatesPassword", request.MangaUpdatesPassword), false, () => mangaUpdates?.Forget(currentUser.UserId), ct);
        await userSettings.SetAsync(ScrobblePlanToRead, BoolStr(request.PlanToRead), ct);
        if (!currentUser.Has(MakiPermission.Admin)) return await GetScrobble(ct);
        await SetManyAsync(ct,
            (ScrobbleAniListClientId, request.AniListClientId),
            (ScrobbleMalClientId, request.MalClientId),
            (ScrobbleKitsuClientId, "dd031b32d2f56c990b1425efe6c42ad847e7fe3ab46bf1299f05ecd856bdb7dd"),
            (ScrobbleKitsuClientSecret, "54d7307928f63414defd96399fc31ba847961ceaecef3a5fd93144e960c0e151"),
            (ScrobbleIntervalMinutes, Max(request.IntervalMinutes, 5).ToString()),
            (ScrobbleLibraryIds, request.LibraryIds));
        if (SecretWrite(request, "aniListClientSecret", request.AniListClientSecret) is (true, var alSecret))
            await settings.SetAsync(ScrobbleAniListClientSecret, alSecret, ct);
        if (SecretWrite(request, "malClientSecret", request.MalClientSecret) is (true, var malSecret))
            await settings.SetAsync(ScrobbleMalClientSecret, malSecret, ct);
        return await GetScrobble(ct);
    }

    async Task SaveTrackerCredentialsAsync(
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

    [AdminOnly, HttpGet("importlists")]
    public async Task<IActionResult> GetImportLists(CancellationToken ct) {
        var m = await settings.GetIntAsync(ImportListIntervalMinutes, ImportListService.DefaultIntervalMinutes, ct);
        return Ok(new ImportListSettings(
            await settings.GetBoolAsync(ImportListEnabled, true, ct),
            m >= ImportListService.MinIntervalMinutes ? m : ImportListService.DefaultIntervalMinutes));
    }

    [AdminOnly, HttpPut("importlists")]
    public async Task<IActionResult> SetImportLists(ImportListSettings request, CancellationToken ct) {
        await SetManyAsync(ct,
            (ImportListEnabled, BoolStr(request.Enabled)),
            (ImportListIntervalMinutes, IntStr(Max(request.IntervalMinutes, ImportListService.MinIntervalMinutes))));
        return await GetImportLists(ct);
    }

    [AdminOnly, HttpGet("security")]
    public async Task<IActionResult> GetSecurity(CancellationToken ct) => Ok(new SecuritySettings(
        await settings.GetBoolAsync(AuthRequireHttps, false, ct),
        await settings.GetAsync(AuthTrustedProxies, ct) ?? "",
        AuthRuntimeOptions.LockoutMaxAttemptsFrom(await settings.GetAsync(AuthLockoutMaxAttempts, ct)),
        AuthRuntimeOptions.LockoutMinutesFrom(await settings.GetAsync(AuthLockoutMinutes, ct)),
        AuthRuntimeOptions.SessionDaysFrom(await settings.GetAsync(AuthSessionDays, ct))));

    [AdminOnly, CookieSessionOnly, HttpPut("security")]
    public async Task<IActionResult> SetSecurity(SecuritySettings request, CancellationToken ct) {
        foreach (var entry in (request.TrustedProxies ?? "").Split(',', RemoveEmptyEntries | TrimEntries))
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out _, out _))
                return Fail("error.settings.trustedProxyInvalid", new { entry });
        if ((CheckRange(request.LockoutMaxAttempts, 0, AuthRuntimeOptions.MaxLockoutMaxAttempts, "error.settings.lockoutMaxAttemptsRange")
            ?? CheckRange(request.LockoutMinutes, 1, AuthRuntimeOptions.MaxLockoutMinutes, "error.settings.lockoutMinutesRange")
            ?? CheckRange(request.SessionDays, 1, AuthRuntimeOptions.MaxSessionDays, "error.settings.sessionDaysRange")) is { } err)
            return err;
        await SetManyAsync(ct,
            (AuthRequireHttps, BoolStr(request.RequireHttps)),
            (AuthTrustedProxies, request.TrustedProxies),
            (AuthLockoutMaxAttempts, request.LockoutMaxAttempts.ToString()),
            (AuthLockoutMinutes, request.LockoutMinutes.ToString()),
            (AuthSessionDays, request.SessionDays.ToString()));
        return await GetSecurity(ct);
    }

    [AdminOnly, HttpGet("oidc")]
    public async Task<IActionResult> GetOidc(CancellationToken ct) {
        var v = await db.AppConfig.AsNoTracking().Where(c => OidcRuntimeOptions.Keys.Contains(c.Key))
            .ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        return Ok(new OidcSettings(
            IsTrue(v, AuthOidcEnabled), v.GetValueOrDefault(AuthOidcAuthority) ?? "",
            v.GetValueOrDefault(AuthOidcClientId) ?? "", v.GetValueOrDefault(AuthOidcClientSecret) ?? "",
            v.GetValueOrDefault(AuthOidcScopes) ?? OidcRuntimeOptions.DefaultScopes,
            v.GetValueOrDefault(AuthOidcDisplayName) ?? "", IsTrue(v, AuthOidcOnly),
            IsTrue(v, AuthOidcAutoProvision),
            v.GetValueOrDefault(AuthOidcUsernameClaim) ?? OidcRuntimeOptions.DefaultUsernameClaim,
            v.GetValueOrDefault(AuthOidcAdminClaim) ?? "", v.GetValueOrDefault(AuthOidcPermissionClaim) ?? "",
            OidcRuntimeOptions.CallbackPath, OidcRuntimeOptions.BreakGlassSet));
    }

    [AdminOnly, CookieSessionOnly, HttpPut("oidc")]
    public async Task<IActionResult> SetOidc(OidcSettings request, CancellationToken ct) {
        var authority = (request.Authority ?? "").Trim().TrimEnd('/');
        if (authority.Length > 0 && !(Uri.TryCreate(authority, UriKind.Absolute, out var issuer) &&
            (issuer.Scheme == Uri.UriSchemeHttp || issuer.Scheme == Uri.UriSchemeHttps)))
            return Fail("error.settings.issuerUrlInvalid");
        if (request.Enabled && (authority.Length == 0 || Blank(request.ClientId)))
            return Fail("error.settings.ssoNeedsIssuerAndClientId");
        await SetManyAsync(ct,
            (AuthOidcEnabled, BoolStr(request.Enabled)), (AuthOidcAuthority, authority),
            (AuthOidcClientId, (request.ClientId ?? "").Trim()), (AuthOidcClientSecret, request.ClientSecret),
            (AuthOidcScopes, request.Scopes), (AuthOidcDisplayName, request.DisplayName),
            (AuthOidcOnly, BoolStr(request.OidcOnly)), (AuthOidcAutoProvision, BoolStr(request.AutoProvision)),
            (AuthOidcUsernameClaim, request.UsernameClaim), (AuthOidcAdminClaim, request.AdminClaim),
            (AuthOidcPermissionClaim, request.PermissionClaim));
        return await GetOidc(ct);
    }
}
