using Microsoft.AspNetCore.Authorization;
using Maki.Api.Auth;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Services.Watermarks;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Indexers;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Core.Ratings;
using Maki.Core.Scrobbling;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Sources.Suwayomi;
using Maki.Api.Localization;
using Maki.Core.Localization;
using Maki.Core.Sources;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Taste;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Quartz;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/settings")]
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
    ILocalizer localizer,
    IUserLocaleResolver userLocales,
    SettingsService settings,
    NamingService naming,
    FlareSolverrClient flareSolverr,
    Maki.Core.Indexers.IndexerRegistry indexers,
    Maki.Core.Download.TorrentClientRegistry torrentClients,
    Maki.Core.Kavita.KavitaClient kavita,
    SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability,
    MangaBakaDumpService mangaBakaDump,
    EmbeddingModelStore embeddingModel,
    EmbeddingStore embeddingStore,
    EmbeddingIndexStatus embeddingStatus,
    SeriesEmbeddingIndexer embeddingIndexer,
    PrebuiltIndexInstaller prebuiltIndex,
    RecoGraphInstaller recoGraph,
    RecoGraphCache recoGraphCache,
    CoReadInstaller coReadInstaller,
    CoReadCache coReadCache,
    EaseInstaller easeInstaller,
    EaseCache easeCache,
    ReaderCohortInstaller readerCohortInstaller,
    ReaderCohortCache readerCohortCache,
    TasteVectorInstaller tasteVectorInstaller,
    VectorIndexCache vectorIndexCache,
    EmbeddingModelSwitcher modelSwitcher,
    Maki.Data.MakiDbContext db,
    UpdateCheckService updateCheck,
    ICurrentUser currentUser,
    IUserSettings userSettings,
    KavitaUserResolver kavitaUser,
    KavitaLiveReadSync kavitaLive,
    ISchedulerFactory schedulerFactory,
    IServiceScopeFactory scopeFactory,
    ILogger<SettingsController> logger,
    AccountSecurityAlerts? alerts = null,
    IScrobbleTokenStore? scrobbleTokens = null,
    MangaUpdatesTracker? mangaUpdates = null,
    KitsuTracker? kitsu = null,
    MangaBakaTracker? mangaBaka = null,
    ConnectionTestStore? connectionTests = null,
    Maki.Sources.Madokami.MadokamiSource? madokami = null) : ControllerBase
{
    public record FlareSolverrSettings(string? Url);
    public record MadokamiSettings(string? Username, string? Password);
    public record IndexerConnection(string? Backend, string? Url, string? ApiKey);
    public record DownloadClientSettings(
        string? Kind, string? Url, string? Username, string? Password, string? Label, string? PathMapFrom, string? PathMapTo);
    /// <param name="StallHours">See <see cref="SettingKeys.DownloadClientStallHours"/>; 0 is off.</param>
    /// <param name="SeedRatio">Seed ratio target for after-seeding removal; null is none.</param>
    /// <param name="SeedMinutes">Seed time target in minutes for after-seeding removal; null is none.</param>
    public record TorrentLifecycleSettings(int StallHours, double? SeedRatio, int? SeedMinutes);
    /// <param name="Found">Whether the client had any seed limit switched on.</param>
    public record SeedLimitImport(double? SeedRatio, int? SeedMinutes, bool Found);
    /// <param name="DumpDownloadFailed">
    /// No dump is installed and the last download failed, for the gate's waiting screen. Only a bit:
    /// the error text stays on the admin-only progress endpoint.
    /// </param>
    public record MetadataSettingsResponse(
        bool DumpPresent, long? DumpSizeBytes, DateTime? DumpRefreshedAt, bool DumpDownloadFailed);
    /// <summary>Both fields optional on PUT: a null leaves that setting as it is.</summary>
    public record MonitoringSettings(bool? UnmonitorSpecials, string? DefaultMode = null, bool? SkipChapterZero = null);
    /// <param name="IncognitoByRating">
    /// Content rating → <see cref="IncognitoMode"/> name, the default a newly added series of that
    /// rating starts at. Null on a write leaves the stored rules alone, so a caller that predates
    /// the field (the setup wizard's own two switches) can't blank them out.
    /// </param>
    /// <param name="SeriesFolderFormat">
    /// Naming format for a series' folder. Null on a write leaves the stored format alone — same
    /// reason as IncognitoByRating: the setup wizard PUTs this section with only two of its fields
    /// filled in, and a non-null default here would blank the format every time it did.
    /// </param>
    /// <param name="ChapterFormat">Naming format for a downloaded chapter's file, extension excluded.</param>
    /// <param name="NewSeriesMonitorMode">
    /// Read-only: the mode an add with monitoring left at its default starts with, so the add form can
    /// show it to someone who cannot read the admin-only monitoring settings. Ignored on a write.
    /// </param>
    /// <param name="WriteCoverToFolder">
    /// Null on a write leaves the stored switch alone. It used to default to false, so every setup
    /// wizard save (which sends only its two fields) silently switched cover.jpg off again.
    /// </param>
    public record LibrarySettings(
        bool WriteComicInfo,
        string FolderNamingMode,
        Dictionary<string, string>? IncognitoByRating = null,
        bool? WriteCoverToFolder = null,
        string? SeriesFolderFormat = null,
        string? ChapterFormat = null,
        bool? RenameImportedFiles = null,
        string? NewSeriesMonitorMode = null,
        string? ChapterTitleFormat = null);

    /// <param name="Example">The token rendered against the sample series and chapter for filenames.</param>
    /// <param name="AllowInDisplay">Whether this token can be used in the chapter display title format.</param>
    /// <param name="DisplayExample">The token rendered without filename sanitization for the display title picker.</param>
    public record NamingTokenDto(
        string Token, string Category, string Description, string Example,
        bool AllowInDisplay = false, string? DisplayExample = null);

    public record NamingPreviewRequest(
        string? SeriesFolderFormat, string? ChapterFormat, string? ChapterTitleFormat = null);

    /// <param name="SeriesFolderErrors">Localized reasons the series folder format would be refused.</param>
    /// <param name="ChapterErrors">Same, for the chapter file format. Both empty when the formats are saveable.</param>
    public record NamingPreviewResponse(
        string SeriesFolder, string ChapterFile,
        IReadOnlyList<string> SeriesFolderErrors, IReadOnlyList<string> ChapterErrors,
        string ChapterTitleTitled = "", string ChapterTitleUntitled = "", string ChapterTitleOneShot = "",
        IReadOnlyList<string>? ChapterTitleErrors = null);
    /// <param name="Languages">The marker languages to read besides English. Codes without marker words are refused.</param>
    public record NameParsingSettings(IReadOnlyList<string> Languages);

    /// <param name="VolumeWords">The words this language adds, as the settings card shows them.</param>
    public record NameParsingLanguageDto(string Code, IReadOnlyList<string> VolumeWords, IReadOnlyList<string> ChapterWords);

    /// <param name="Available">Every language that can be switched on, in picker order.</param>
    public record NameParsingSettingsDto(IReadOnlyList<string> Languages, IReadOnlyList<NameParsingLanguageDto> Available);

    public record SetupStatus(bool Completed);
    /// <param name="ItemTimeoutMinutes">
    /// Wall-clock cap on one chapter download before the worker abandons it. 0 means no cap.
    /// See <see cref="SettingKeys.DownloadItemTimeoutMinutes"/>.
    /// </param>
    /// <param name="BulkHoldThreshold">
    /// See <see cref="SettingKeys.MonitoringBulkHoldThreshold"/>. Null on a write leaves it alone.
    /// </param>
    /// <param name="UseHardlinks">
    /// Hardlink completed torrents into the library instead of copying them, where the
    /// filesystem allows it. See <see cref="SettingKeys.DownloadUseHardlinks"/>.
    /// </param>
    /// <param name="SourceOrder">
    /// "manual" or "quality"; see <see cref="SettingKeys.DownloadSourceOrder"/>. Null on a write leaves it alone.
    /// </param>
    /// <param name="ScoutOnMatch">See <see cref="SettingKeys.SourcesScoutOnMatch"/>. Null on a write leaves it alone.</param>
    /// <param name="AdaptiveRefresh">See <see cref="SettingKeys.MonitoringAdaptiveRefresh"/>. Null on a write leaves it alone.</param>
    /// <param name="RemoveCompleted">
    /// See <see cref="SettingKeys.DownloadClientRemoveCompleted"/>: <c>never</c> or <c>afterimport</c>. Null on a write leaves it alone.
    /// </param>
    /// <param name="RemoveData">See <see cref="SettingKeys.DownloadClientRemoveData"/>. Null on a write leaves it alone.</param>
    /// <param name="VolumeFirst">See <see cref="SettingKeys.DownloadsVolumeFirst"/>. Null on a write leaves it alone.</param>
    /// <param name="SourceDiscovery">See <see cref="SettingKeys.SourcesDiscovery"/>. Null on a write leaves it alone.</param>
    /// <param name="VolumeSubstitution">See <see cref="SettingKeys.DownloadsVolumeSubstitution"/>. Null on a write leaves it alone.</param>
    /// <param name="StrayChapterLimit">See <see cref="SettingKeys.MonitoringStrayChapterLimit"/>. Null on a write leaves it alone.</param>
    public record DownloadSettings(
        int ConcurrentChapters, bool RetryEnabled, int RetryMaxAttempts,
        int SmartDownloadChaptersLeft, int SmartDownloadChapters, int ItemTimeoutMinutes,
        bool UseHardlinks = true, int? BulkHoldThreshold = null, string? SourceOrder = null, bool? ScoutOnMatch = null,
        bool? AdaptiveRefresh = null, string? RemoveCompleted = null, bool? RemoveData = null,
        bool? VolumeFirst = null, bool? SourceDiscovery = null, bool? VolumeSubstitution = null,
        int? StrayChapterLimit = null);
    /// <param name="Enabled">Turns the daily upgrade scan on.</param>
    /// <param name="DefaultProfileId">The upgrade profile a series without its own pin uses, or null for none.</param>
    /// <param name="MaxPerDay">0 means no cap.</param>
    /// <param name="TrashRetentionDays">0 purges replaced files on the next housekeeping run.</param>
    /// <param name="MissingSearch">See <see cref="SettingKeys.UpgradesMissingSearch"/>.</param>
    /// <param name="TorrentMinSeeders">See <see cref="SettingKeys.UpgradesTorrentMinSeeders"/>.</param>
    public record UpgradeSettings(
        bool Enabled,
        int? DefaultProfileId,
        int ScanHour = 4,
        int MaxPerDay = 25,
        int MaxProbesPerRun = 50,
        int QuietPeriodDays = 7,
        int TrashRetentionDays = 14,
        bool ScanIncognito = true,
        bool VolumeSearch = true,
        long TorrentAutoGrabMaxBytes = UpgradeOptions.DefaultAutoGrabMaxBytes,
        int VolumeMissingTolerance = 3,
        int VolumeSearchesPerRun = 10,
        int ProposalExpiryDays = 30,
        bool AutoApprove = false,
        long AutoApproveMaxBytes = Maki.Core.Quality.ProposalAutoApproval.DefaultMaxBytes,
        bool MissingSearch = true,
        int TorrentMinSeeders = UpgradeOptions.DefaultMinSeeders,
        bool UnreadOnly = false);
    public record ReadFileCleanupSettings(bool Enabled, int Days, bool KeepLast);
    public record SignInPageSettings(bool CoverMosaic);

    /// <summary><c>SingleUser</c> is the effective mode, <c>Available</c> whether it can be on right now.</summary>
    public record UserModeSettings(bool SingleUser, bool Available);

    public record SetUserModeRequest(bool SingleUser);

    public record LoginNameSettings(bool Visible);
    public record BackupSettings(int Retention, bool? Scheduled = null);
    public record UpdateSettings(bool CheckForUpdates);
    public record DiscoverSettings(string MaxContentRating);
    /// <param name="UserId">
    /// Which Maki user Kavita's reading belongs to. Null means "the lowest-numbered admin", which is
    /// what a single-user install wants and needs no configuration. See
    /// <see cref="SettingKeys.KavitaUserId"/> for why this has to be exactly one user. Read-only on
    /// <c>PUT settings/kavita</c>; <c>PUT settings/kavita/user</c> writes it.
    /// </param>
    /// <param name="ResolvedUserId">
    /// Read-only: who the null default actually resolved to, so the UI can say whose reading is being
    /// tracked instead of showing an empty select.
    /// </param>
    public record KavitaSettings(
        string? Url, string? ApiKey, string? PathMapFrom, string? PathMapTo,
        int? UserId = null, int? ResolvedUserId = null);
    /// <param name="PullFromKavita">
    /// Nullable so the reader's own prefs write, which predates it and never sends it, leaves the
    /// stored value alone instead of switching it off.
    /// </param>
    /// <param name="KavitaLive">Read-only: the live connection's state, see <see cref="KavitaLiveStatus"/>.</param>
    /// <param name="EnhanceDefault">
    /// Read-only: the server model a reader who has not picked a method gets, or null when server upscaling offers none.
    /// </param>
    public record ReaderSettings(
        Maki.Core.Reading.ReaderPrefsSpec Defaults, bool PushToKavita, int? KavitaUserId = null,
        bool? PullFromKavita = null, KavitaLiveStatus? KavitaLive = null, string? EnhanceDefault = null);
    /// <param name="SeriesSections">
    /// Nullable, and coalesced to the default on write: a client built before this field existed PUTs
    /// a two-field body, and turning that into "both rails on" is the safe failure — the same
    /// direction <see cref="HomeLayoutSpec"/> already takes when its field is absent.
    /// </param>
    /// <param name="TitleLanguage">
    /// Ordered comma-separated language codes for series titles ("ja,en"), or null/empty for the
    /// provider's English title. <c>native</c> selects the original-script title. Nullable for the
    /// same reason <paramref name="SeriesSections"/> is: an older client PUTs a body without it, and
    /// treating that as "no preference" is the safe reading.
    /// </param>
    /// <param name="Language">
    /// Which language the interface is drawn in, as one supported BCP 47 code, or null/empty to
    /// follow the browser. Note that this is <em>not</em> <paramref name="TitleLanguage"/>: that one
    /// is about the language of the metadata, this one is about the language of the app, and reading
    /// Japanese-titled manga in a Swedish interface is the ordinary case. Nullable for the same
    /// reason the two above it are.
    /// </param>
    /// <param name="DiscoverLayout">
    /// How Discover's Browse tab is arranged. Unlike <paramref name="SeriesSections"/>, null on write
    /// means "leave what is stored": this field is saved from Discover's edit mode, and every other
    /// caller that PUTs this record (Settings, an older cached bundle) would otherwise reset it.
    /// </param>
    /// <param name="CardProgress">
    /// <see cref="SettingKeys.UiCardProgress"/>: "auto", "downloads" or "reading". Null on write leaves
    /// the stored value, like <paramref name="DiscoverLayout"/>, so an older cached bundle cannot reset it.
    /// </param>
    /// <param name="CardProgressAuto">
    /// Read-only. What "auto" resolves to for this user right now, so the cards draw the right bar
    /// on first load. Ignored on write.
    /// </param>
    /// <param name="ChapterView">
    /// How the chapter list is drawn. Null on write leaves the stored value, like
    /// <paramref name="DiscoverLayout"/>.
    /// </param>
    public record UiSettings(
        string StartPage, HomeLayoutSpec HomeLayout, SeriesSectionsSpec? SeriesSections = null,
        string? TitleLanguage = null, string? Language = null, DiscoverLayoutSpec? DiscoverLayout = null,
        string? CardProgress = null, string? CardProgressAuto = null, ChapterViewSpec? ChapterView = null);

    /// <param name="Language">
    /// Whether this user still has the one-off "Maki speaks your language now" notice waiting.
    /// </param>
    /// <param name="Appearance">Same, for the notice about the new background and accent choices.</param>
    /// <param name="SourceDiscovery">Same, for the notice that library series are matched to sources automatically. Admins only.</param>
    public record AnnouncementsResponse(bool Language, bool Appearance, bool SourceDiscovery);

    /// <param name="Password">
    /// The account password, required only when this request mints the first token (enabling with
    /// none yet), the same as minting an API key.
    /// </param>
    /// <summary><c>Komga</c> null leaves the Komga API switch as it is.</summary>
    public record OpdsSettings(bool Enabled, bool TrackProgress, string? Password = null, bool? Komga = null);

    public record SecuritySettings(
        bool RequireHttps,
        string TrustedProxies,
        int LockoutMaxAttempts,
        int LockoutMinutes,
        int SessionDays);

    /// <param name="ClientSecret">
    /// Returned in plaintext, like every other secret this controller serves — which is why the
    /// whole endpoint is admin-only. See the settings-secrets note in AGENTS.md.
    /// </param>
    /// <param name="RedirectPath">
    /// Read-only. The path to register with the provider as this client's redirect URI, shown so an
    /// admin does not have to find it in the documentation.
    /// </param>
    /// <param name="BreakGlassActive">
    /// Read-only. <c>MAKI_ALLOW_LOCAL_LOGIN</c> is set in the environment, so <see cref="OidcOnly"/>
    /// is being ignored. Surfaced because otherwise the setting reads as on while doing nothing.
    /// </param>
    public record OidcSettings(
        bool Enabled,
        string Authority,
        string ClientId,
        string ClientSecret,
        string Scopes,
        string DisplayName,
        bool OidcOnly,
        bool AutoProvision,
        string UsernameClaim,
        string AdminClaim,
        string PermissionClaim,
        string? RedirectPath = null,
        bool BreakGlassActive = false);

    /// <param name="HasToken">Whether a live OPDS token exists for this user.</param>
    /// <param name="TokenPrefix">First few characters of the token, for identifying it. Not usable as a credential.</param>
    /// <param name="FeedUrl">The path to paste into a reading app, relative so it works whatever host
    /// or reverse proxy the instance is reached through. Non-null <b>only</b> on the response that
    /// generated the token — nothing stores the token itself, so it cannot be shown again.</param>
    public record OpdsSettingsResponse(
        bool Enabled, bool TrackProgress, bool HasToken, string? TokenPrefix, string? FeedUrl, bool Komga = false);

    /// <summary>
    /// Blank clears the setting; anything else must be an absolute http(s) URL. Rejecting garbage
    /// on save means the error names the field the user just typed in, instead of surfacing later
    /// as a confusing connection failure when they click Test.
    /// </summary>
    private static bool IsValidServiceUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));

    /// <summary>
    /// A URL, key or token without the spaces and line breaks a copy often brings along. Never for a
    /// password, where they may be meant.
    /// </summary>
    private static string? Pasted(string? value) => value?.Trim();

    /// <summary>
    /// The same complaint for every service whose URL is a plain setting. <paramref name="service"/>
    /// is a product name and is never translated, which is why it is a placeholder rather than part
    /// of the sentence: German and Japanese put it somewhere else in the line.
    /// </summary>
    private IActionResult UrlError(string service) =>
        this.Fail(localizer, "error.settings.urlInvalid", new { service });

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("monitoring")]
    public async Task<IActionResult> GetMonitoring(CancellationToken ct) => Ok(new MonitoringSettings(
        await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true",
        MonitorDefaults.Parse(await settings.GetAsync(SettingKeys.MonitoringDefaultMode, ct)).ToString(),
        await settings.GetAsync(SettingKeys.MonitoringSkipChapterZero, ct) == "true"));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("monitoring")]
    public async Task<IActionResult> SetMonitoring([FromBody] MonitoringSettings request, CancellationToken ct)
    {
        if (request.DefaultMode is { } defaultMode)
        {
            if (!Enum.TryParse<NewChapterMonitorMode>(defaultMode, true, out var mode) ||
                !MonitorDefaults.Choosable.Contains(mode))
            {
                return this.Fail(localizer, "error.settings.invalidMonitorMode");
            }

            await settings.SetAsync(SettingKeys.MonitoringDefaultMode, mode.ToString(), ct);
        }

        if (request.UnmonitorSpecials is { } unmonitorSpecials)
        {
            await settings.SetAsync(SettingKeys.MonitoringUnmonitorSpecials, unmonitorSpecials ? "true" : "false", ct);
        }

        if (request.SkipChapterZero is { } skipChapterZero)
        {
            await settings.SetAsync(SettingKeys.MonitoringSkipChapterZero, skipChapterZero ? "true" : "false", ct);
        }

        return await GetMonitoring(ct);
    }

    /// <summary>
    /// Built-in reader defaults. A series can override the whole spec — see
    /// <c>PUT /series/{id}/readerprefs</c>; the reader's manifest serves the merged result.
    /// </summary>
    [HttpGet("reader")]
    public async Task<IActionResult> GetReader([FromServices] Maki.Api.Services.Upscaling.UpscaleModelStore upscaleModels, CancellationToken ct)
    {
        var stored = await userSettings.GetManyAsync(
            [SettingKeys.ReaderPrefs, SettingKeys.ReaderPushToKavita, SettingKeys.ReaderPullFromKavita], ct);
        return Ok(new ReaderSettings(
            Maki.Core.Reading.ReaderPrefsSpec.Parse(stored.GetValueOrDefault(SettingKeys.ReaderPrefs)).WithAutoWebtoon(true),
            stored.GetValueOrDefault(SettingKeys.ReaderPushToKavita) == "true",
            KavitaUserId: await kavitaUser.ResolveAsync(ct),
            PullFromKavita: stored.GetValueOrDefault(SettingKeys.ReaderPullFromKavita) == "true",
            KavitaLive: kavitaLive.Status,
            EnhanceDefault: (await Maki.Api.Services.Upscaling.UpscaleSetup.DefaultModelAsync(settings, upscaleModels,
                HttpContext?.RequestServices.GetService<Maki.Api.Services.Upscaling.UpscaleModelCatalog>(),
                HttpContext?.RequestServices.GetService<Maki.Api.Services.Upscaling.UpscaleEngines>(), ct))?.Value));
    }

    /// <summary>
    /// The caller's own reader defaults. No admin policy: these land in their <c>UserSettings</c> rows.
    /// <para>
    /// <c>KavitaUserId</c> on the response is read-only here — it is an instance setting (Kavita is one
    /// external account) and is set through <c>PUT settings/kavita/user</c>. It rides along because the
    /// reader card is where "push my reads to Kavita" lives, and that toggle only does anything for the
    /// bound user.
    /// </para>
    /// </summary>
    [HttpPut("reader")]
    public async Task<IActionResult> SetReader(
        [FromBody] ReaderSettings request, [FromServices] Maki.Api.Services.Upscaling.UpscaleModelStore upscaleModels, CancellationToken ct)
    {
        var defaults = (request.Defaults ?? new Maki.Core.Reading.ReaderPrefsSpec())
            .KeepingPick(await userSettings.GetAsync(SettingKeys.ReaderPrefs, ct)).Sanitized();
        await userSettings.SetAsync(SettingKeys.ReaderPrefs,
            Maki.Core.Reading.ReaderPrefsSpec.Serialize(defaults), ct);
        await userSettings.SetAsync(SettingKeys.ReaderPushToKavita, request.PushToKavita ? "true" : "false", ct);
        if (request.PullFromKavita is { } pull)
        {
            await userSettings.SetAsync(SettingKeys.ReaderPullFromKavita, pull ? "true" : "false", ct);
            kavitaLive.Nudge();
        }

        return await GetReader(upscaleModels, ct);
    }

    /// <summary>
    /// The OPDS catalogue. Off by default — see <see cref="SettingKeys.OpdsEnabled"/>.
    /// <para>
    /// The feed URL is no longer readable after the fact. The token is a
    /// <c>UserApiKey</c> row and only its SHA-256 digest is stored, so this reports whether one exists
    /// and its display prefix; the full URL is shown exactly once, when it is generated. That is the
    /// price of not keeping a URL-borne credential in the database in plaintext, and it is the same
    /// deal every API key in the app now gets.
    /// </para>
    /// </summary>
    // Needs UseOpds, not admin: the catalogue, its switches and its token are all this user's own, and
    // a reader-only account being able to point a reading app at its own library is the point.
    [Authorize(Policy = Policies.UseOpds)]
    [HttpGet("opds")]
    public async Task<IActionResult> GetOpds(CancellationToken ct)
    {
        var existing = await CurrentOpdsKeyAsync(ct);
        var stored = await userSettings.GetManyAsync(
            [SettingKeys.OpdsEnabled, SettingKeys.OpdsTrackProgress, SettingKeys.KomgaEnabled], ct);
        return Ok(new OpdsSettingsResponse(
            stored.GetValueOrDefault(SettingKeys.OpdsEnabled) == "true",
            stored.GetValueOrDefault(SettingKeys.OpdsTrackProgress) != "false",
            existing is not null,
            existing?.Prefix,
            FeedUrl: null,
            stored.GetValueOrDefault(SettingKeys.KomgaEnabled) == "true"));
    }

    /// <summary>
    /// Enabling mints a token if this user has none. Disabling deliberately keeps the existing one, so
    /// switching OPDS off and on again doesn't silently break every reader already configured with it
    /// — throwing readers off is what <c>opds/token</c> is for.
    /// <para>
    /// Session cookie only, and minting asks for the password, for the reason
    /// <c>POST account/apikeys</c> does: the token outlives the session that minted it.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.UseOpds)]
    [CookieSessionOnly]
    [LoginRateLimit]
    [HttpPut("opds")]
    public async Task<IActionResult> SetOpds(
        [FromBody] OpdsSettings request,
        [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn,
        [FromServices] OidcRuntimeOptions oidc,
        CancellationToken ct)
    {
        var existing = await CurrentOpdsKeyAsync(ct);
        var mints = request.Enabled && existing is null;
        if (mints && await ConfirmOpdsPasswordAsync(users, signIn, oidc, request.Password) is { } refused)
        {
            return refused;
        }

        await userSettings.SetAsync(SettingKeys.OpdsEnabled, request.Enabled ? "true" : "false", ct);
        await userSettings.SetAsync(
            SettingKeys.OpdsTrackProgress, request.TrackProgress ? "true" : "false", ct);
        if (request.Komga is { } komga)
        {
            await userSettings.SetAsync(SettingKeys.KomgaEnabled, komga ? "true" : "false", ct);
        }

        OpdsAccessService.EvictUser(currentUser.UserId);
        var komgaEnabled = request.Komga ?? await userSettings.GetAsync(SettingKeys.KomgaEnabled, ct) == "true";

        if (mints)
        {
            var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
            return Ok(new OpdsSettingsResponse(true, request.TrackProgress, true, prefix, feedUrl, komgaEnabled));
        }

        return Ok(new OpdsSettingsResponse(
            request.Enabled, request.TrackProgress, existing is not null, existing?.Prefix, FeedUrl: null,
            komgaEnabled));
    }

    /// <summary>
    /// Mints a fresh token and revokes the previous one, invalidating every feed URL already handed
    /// out. Asks for the password, as <see cref="SetOpds"/> does when it mints.
    /// </summary>
    [Authorize(Policy = Policies.UseOpds)]
    [CookieSessionOnly]
    [LoginRateLimit]
    [HttpPost("opds/token")]
    public async Task<IActionResult> RotateOpdsToken(
        [FromBody] Maki.Api.Dtos.ConfirmPasswordRequest? request,
        [FromServices] UserManager<MakiUser> users,
        [FromServices] SignInManager<MakiUser> signIn,
        [FromServices] OidcRuntimeOptions oidc,
        CancellationToken ct)
    {
        if (await ConfirmOpdsPasswordAsync(users, signIn, oidc, request?.Password) is { } refused)
        {
            return refused;
        }

        var (prefix, feedUrl) = await MintOpdsKeyAsync(ct);
        OpdsAccessService.EvictUser(currentUser.UserId);
        var stored = await userSettings.GetManyAsync(
            [SettingKeys.OpdsEnabled, SettingKeys.OpdsTrackProgress, SettingKeys.KomgaEnabled], ct);
        return Ok(new OpdsSettingsResponse(
            stored.GetValueOrDefault(SettingKeys.OpdsEnabled) == "true",
            stored.GetValueOrDefault(SettingKeys.OpdsTrackProgress) != "false",
            true,
            prefix,
            feedUrl,
            stored.GetValueOrDefault(SettingKeys.KomgaEnabled) == "true"));
    }

    private async Task<IActionResult?> ConfirmOpdsPasswordAsync(
        UserManager<MakiUser> users, SignInManager<MakiUser> signIn, OidcRuntimeOptions oidc, string? password)
    {
        var user = await users.FindByIdAsync(currentUser.UserId.ToString(CultureInfo.InvariantCulture));
        if (user is null)
        {
            return Unauthorized();
        }

        if (await AccountCredentials.ConfirmForMintAsync(
                users, signIn, oidc, user, password, AccountCredentials.SessionSignedInAt(HttpContext), TimeProvider.System) is { } key)
        {
            return key == AccountCredentials.RecentSignInRequiredKey
                ? this.Forbidden(localizer, key)
                : this.Fail(localizer, key);
        }

        return null;
    }

    private Task<UserApiKey?> CurrentOpdsKeyAsync(CancellationToken ct) =>
        db.UserApiKeys
            .AsNoTracking()
            .Where(k => k.UserId == currentUser.UserId
                        && k.Scope == UserApiKeyScope.Opds
                        && k.RevokedAt == null)
            .OrderByDescending(k => k.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Revokes any live OPDS token for this user and issues one new one. Revoking rather than deleting
    /// keeps the rotation visible in the account UI and in the audit trail.
    /// <para>
    /// Revoke and insert run in one transaction: two rotations racing each other used to both read
    /// "no live key yet" between the other's revoke and insert, and both would then insert a live row.
    /// The <c>OpdsKeyOneLivePerScope</c> migration's filtered unique index is the backstop for
    /// whatever this transaction doesn't already prevent on its own: if a second live row for this
    /// user's OPDS scope reaches an insert, the index refuses it at the database rather than letting
    /// it commit.
    /// </para>
    /// </summary>
    private async Task<(string Prefix, string FeedUrl)> MintOpdsKeyAsync(CancellationToken ct)
    {
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var secret = ApiKeyCrypto.Generate();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var replaced = await db.UserApiKeys
            .Where(k => k.UserId == currentUser.UserId
                        && k.Scope == UserApiKeyScope.Opds
                        && k.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RevokedAt, now), ct);

        db.UserApiKeys.Add(new UserApiKey
        {
            UserId = currentUser.UserId,
            Name = "OPDS feed",
            KeyHash = ApiKeyCrypto.Hash(secret),
            Prefix = ApiKeyCrypto.Prefix(secret),
            Scope = UserApiKeyScope.Opds,
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        if (alerts is not null)
        {
            await alerts.RaiseAsync(currentUser.UserId,
                replaced > 0 ? AccountSecurityAlerts.OpdsTokenRotated : AccountSecurityAlerts.OpdsTokenCreated, ct: ct);
        }

        // Root-relative on purpose. Building an absolute URL from Request.Scheme/Host hands out an
        // http:// link through any TLS-terminating proxy that doesn't rewrite it.
        return (ApiKeyCrypto.Prefix(secret), $"/api/v1/opds/{secret}");
    }

    /// <summary>
    /// Which page "/" resolves to, and how Home is laid out. An unrecognised stored start page
    /// reads as the default rather than erroring — a setting written by a newer build shouldn't
    /// leave the UI unable to load a page — and the layout blob is merged against this build's
    /// section list on the way out (see <see cref="HomeLayoutSpec.Merge"/>).
    /// </summary>
    [HttpGet("ui")]
    public async Task<IActionResult> GetUi(CancellationToken ct)
    {
        var rows = await userSettings.GetManyAsync(
            [
                SettingKeys.UiStartPage, SettingKeys.UiHomeSections, SettingKeys.UiSeriesSections,
                SettingKeys.UiTitleLanguage, SettingKeys.UiLanguage, SettingKeys.UiDiscoverSections,
                SettingKeys.UiCardProgress, SettingKeys.UiChapterView
            ], ct);
        var stored = rows.GetValueOrDefault(SettingKeys.UiStartPage);
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        var layout = HomeLayoutSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiHomeSections), homeRails);
        var discoverLayout = DiscoverLayoutSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiDiscoverSections), discoverRails);
        var seriesSections = SeriesSectionsSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiSeriesSections));
        // An unsupported stored language reads as "no preference" rather than erroring, the same way
        // an unrecognised start page does: a row written by a build that shipped a catalogue this one
        // does not must not leave the settings page unable to load.
        return Ok(new UiSettings(
            StartPage.IsValid(stored) ? stored! : StartPage.Default, layout, seriesSections,
            rows.GetValueOrDefault(SettingKeys.UiTitleLanguage),
            SupportedLanguages.Match(rows.GetValueOrDefault(SettingKeys.UiLanguage)),
            discoverLayout,
            Maki.Api.Services.CardProgress.Normalize(rows.GetValueOrDefault(SettingKeys.UiCardProgress)),
            await CardProgressAutoAsync(ct),
            ChapterViewSpec.Parse(rows.GetValueOrDefault(SettingKeys.UiChapterView))));
    }

    /// <summary>What "auto" picks for the series cards right now, counted in the user's own days.</summary>
    private async Task<string> CardProgressAutoAsync(CancellationToken ct) =>
        await Maki.Api.Services.CardProgress.ResolveAutoAsync(
            db, currentUser.UserId,
            Maki.Api.Services.UserTimeZone.FromId(await userSettings.GetAsync(SettingKeys.UserTimeZone, ct)) ?? TimeZoneInfo.Utc,
            DateTime.UtcNow, ct);

    /// <summary>Which page this user lands on, and how their Home is laid out. Theirs alone.</summary>
    [HttpPut("ui")]
    public async Task<IActionResult> SetUi([FromBody] UiSettings request, CancellationToken ct)
    {
        if (!StartPage.IsValid(request.StartPage))
        {
            return this.Fail(localizer, "error.settings.unknownStartPage", new { page = request.StartPage });
        }

        // Turning Home off while it is the start page would leave "/" pointing at a page the client
        // then bounces away from. The client already falls back for exactly this, but storing the
        // contradiction means the setting silently disagrees with what the user sees; resolve it here.
        var (homeRails, discoverRails) = await RailIdsAsync(ct);
        var layout = (request.HomeLayout ?? HomeLayoutSpec.Default).Merge(homeRails);
        var discoverLayout = request.DiscoverLayout is { } requestedDiscover
            ? requestedDiscover.Merge(discoverRails)
            : DiscoverLayoutSpec.Parse(await userSettings.GetAsync(SettingKeys.UiDiscoverSections, ct), discoverRails);
        var startPage = !layout.Enabled && request.StartPage == StartPage.Home
            ? StartPage.Library
            : request.StartPage;

        var seriesSections = request.SeriesSections ?? SeriesSectionsSpec.Default;

        // Normalized rather than validated: any code the metadata provider might tag a title with is
        // legal, so there is no list to check against, and an unknown one simply matches nothing.
        // A blank value deletes the row (IUserSettings.SetAsync), which is what "no preference" is.
        var titleLanguage = string.Join(',', LocalizedTitle.ParsePreference(request.TitleLanguage)
            .Select(c => c.ToLowerInvariant()));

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
        {
            return this.Fail(localizer, "error.settings.unsupportedLanguage", new { language = request.Language });
        }

        await userSettings.SetAsync(SettingKeys.UiStartPage, startPage, ct);
        await userSettings.SetAsync(SettingKeys.UiHomeSections, HomeLayoutSpec.Serialize(layout, homeRails), ct);
        await userSettings.SetAsync(
            SettingKeys.UiSeriesSections, SeriesSectionsSpec.Serialize(seriesSections), ct);
        await userSettings.SetAsync(SettingKeys.UiTitleLanguage, titleLanguage, ct);
        await userSettings.SetAsync(SettingKeys.UiLanguage, language, ct);
        if (request.DiscoverLayout is not null)
        {
            await userSettings.SetAsync(
                SettingKeys.UiDiscoverSections, DiscoverLayoutSpec.Serialize(discoverLayout, discoverRails), ct);
        }

        var cardProgress = request.CardProgress is null
            ? Maki.Api.Services.CardProgress.Normalize(await userSettings.GetAsync(SettingKeys.UiCardProgress, ct))
            : Maki.Api.Services.CardProgress.Normalize(request.CardProgress);
        if (request.CardProgress is not null)
        {
            // "auto" is the default, so it is stored as no row at all.
            await userSettings.SetAsync(
                SettingKeys.UiCardProgress, cardProgress == Maki.Api.Services.CardProgress.Auto ? "" : cardProgress, ct);
        }

        var chapterView = request.ChapterView is null
            ? ChapterViewSpec.Parse(await userSettings.GetAsync(SettingKeys.UiChapterView, ct))
            : request.ChapterView.Normalize();
        if (request.ChapterView is not null)
        {
            await userSettings.SetAsync(
                SettingKeys.UiChapterView,
                chapterView == ChapterViewSpec.Default ? "" : ChapterViewSpec.Serialize(chapterView), ct);
        }

        // Anything rendered outside a request (a webhook, a pushed notification) reads this through a
        // short cache, so without this a language change would not reach it for up to five minutes.
        userLocales.Forget(currentUser.UserId);
        return Ok(new UiSettings(
            startPage, layout, seriesSections, titleLanguage, language, discoverLayout, cardProgress,
            await CardProgressAutoAsync(ct), chapterView));
    }

    /// <summary>
    /// The caller's custom rails per page, in creation order: what a <c>rail:{id}</c> key in each
    /// layout may name, and the order new ones are placed in. The only place the layouts are merged
    /// against rails, so every read and write passes these.
    /// </summary>
    private async Task<(List<int> Home, List<int> Discover)> RailIdsAsync(CancellationToken ct)
    {
        var rails = await db.SavedFilters
            .Where(f => f.Scope == SavedFilter.HomeRailScope || f.Scope == SavedFilter.DiscoverRailScope)
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Id)
            .Select(f => new { f.Id, f.Scope })
            .ToListAsync(ct);
        return (
            rails.Where(r => r.Scope == SavedFilter.HomeRailScope).Select(r => r.Id).ToList(),
            rails.Where(r => r.Scope == SavedFilter.DiscoverRailScope).Select(r => r.Id).ToList());
    }

    /// <summary>
    /// The one-off notices this user has not been shown yet. Read on every app load, so it is one
    /// bulk key read and nothing more.
    /// </summary>
    [HttpGet("announcements")]
    public async Task<IActionResult> GetAnnouncements(CancellationToken ct)
    {
        var rows = await userSettings.GetManyAsync(
            [
                SettingKeys.UiLanguageAnnouncement, SettingKeys.UiAppearanceAnnouncement,
                SettingKeys.UiSourceDiscoveryAnnouncement
            ], ct);
        return Ok(new AnnouncementsResponse(
            rows.GetValueOrDefault(SettingKeys.UiLanguageAnnouncement) == "pending",
            rows.GetValueOrDefault(SettingKeys.UiAppearanceAnnouncement) == "pending",
            rows.GetValueOrDefault(SettingKeys.UiSourceDiscoveryAnnouncement) == "pending"));
    }

    /// <summary>Marks the language notice as shown. Idempotent, and only ever for the caller.</summary>
    [HttpPost("announcements/language/seen")]
    public async Task<IActionResult> SeenLanguageAnnouncement(CancellationToken ct)
    {
        await userSettings.SetAsync(SettingKeys.UiLanguageAnnouncement, "seen", ct);
        return NoContent();
    }

    /// <param name="Volumes">Also ask at the end of each volume. Off unless set.</param>
    public record RatingPromptsSettings(bool Enabled, bool Volumes = false);

    /// <summary>Whether the caller is asked "how is it so far?" while reading. Theirs alone; unset = on.</summary>
    [HttpGet("rating-prompts")]
    public async Task<IActionResult> GetRatingPrompts(CancellationToken ct)
    {
        var rows = await userSettings.GetManyAsync([SettingKeys.RatingPrompts, SettingKeys.RatingPromptsVolumes], ct);
        return Ok(new RatingPromptsSettings(
            rows.GetValueOrDefault(SettingKeys.RatingPrompts) != "off",
            rows.GetValueOrDefault(SettingKeys.RatingPromptsVolumes) == "on"));
    }

    [HttpPut("rating-prompts")]
    public async Task<IActionResult> SetRatingPrompts([FromBody] RatingPromptsSettings request, CancellationToken ct)
    {
        // Each default is the absence of a row, so going back to it deletes the row.
        await userSettings.SetAsync(SettingKeys.RatingPrompts, request.Enabled ? "" : "off", ct);
        await userSettings.SetAsync(SettingKeys.RatingPromptsVolumes, request.Volumes ? "on" : "", ct);
        return Ok(request);
    }

    public record RatingCategoryRequest(string? Key, string? Name, bool Enabled, double Weight);

    /// <param name="Precision">"whole" or "decimal".</param>
    /// <param name="Categories">The breakdown categories in display order.</param>
    public record RatingsSettingsRequest(string? Precision, List<RatingCategoryRequest?>? Categories);

    public record RatingsSettings(string Precision, IReadOnlyList<RatingCategory> Categories);

    /// <summary>How the caller rates: whole or one-decimal scores, and their breakdown categories.</summary>
    [HttpGet("ratings")]
    public async Task<IActionResult> GetRatings(CancellationToken ct)
    {
        var rows = await userSettings.GetManyAsync([SettingKeys.RatingPrecision, SettingKeys.RatingCategories], ct);
        return Ok(new RatingsSettings(
            rows.GetValueOrDefault(SettingKeys.RatingPrecision) == "decimal" ? "decimal" : "whole",
            RatingCategoryDefaults.Parse(rows.GetValueOrDefault(SettingKeys.RatingCategories))));
    }

    [HttpPut("ratings")]
    public async Task<IActionResult> SetRatings([FromBody] RatingsSettingsRequest request, CancellationToken ct)
    {
        if (request.Precision is not ("whole" or "decimal"))
        {
            return this.Fail(localizer, "error.settings.invalidRatingPrecision");
        }

        var categories = request.Categories?
            .Select(c => c?.Key is null ? null : new RatingCategory(c.Key, c.Name, c.Enabled, c.Weight))
            .ToList();
        if (RatingCategoryDefaults.Normalize(categories) is not { } normalized)
        {
            return this.Fail(localizer, "error.settings.invalidRatingCategories");
        }

        // Each default is the absence of a row, so going back to it deletes the row.
        await userSettings.SetAsync(SettingKeys.RatingPrecision, request.Precision == "decimal" ? "decimal" : "", ct);
        await userSettings.SetAsync(SettingKeys.RatingCategories,
            normalized.SequenceEqual(RatingCategoryDefaults.Defaults) ? "" : RatingCategoryDefaults.Serialize(normalized), ct);
        SeriesPageSharedCache.InvalidateRatings();
        return Ok(new RatingsSettings(request.Precision, normalized));
    }

    /// <summary>Days without reading before each auto rule moves a series; null = that rule is off.</summary>
    public record ReadingStatusSettings(int? AutoHoldDays, int? AutoDropDays);

    /// <summary>The caller's reading status auto rules. Theirs alone; unset = both off.</summary>
    [HttpGet("reading-status")]
    public async Task<IActionResult> GetReadingStatus(CancellationToken ct)
    {
        var rows = await userSettings.GetManyAsync(
            [SettingKeys.ReadingAutoHoldDays, SettingKeys.ReadingAutoDropDays], ct);
        return Ok(new ReadingStatusSettings(
            ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(SettingKeys.ReadingAutoHoldDays)),
            ReadingStatusAutoService.ParseDays(rows.GetValueOrDefault(SettingKeys.ReadingAutoDropDays))));
    }

    [HttpPut("reading-status")]
    public async Task<IActionResult> SetReadingStatus([FromBody] ReadingStatusSettings request, CancellationToken ct)
    {
        if (request.AutoHoldDays is < 1 or > ReadingStatusAutoService.MaxDays ||
            request.AutoDropDays is < 1 or > ReadingStatusAutoService.MaxDays)
        {
            return this.Fail(localizer, "error.settings.readingStatusDays",
                new { max = ReadingStatusAutoService.MaxDays });
        }

        await userSettings.SetAsync(SettingKeys.ReadingAutoHoldDays,
            request.AutoHoldDays?.ToString(CultureInfo.InvariantCulture) ?? "", ct);
        await userSettings.SetAsync(SettingKeys.ReadingAutoDropDays,
            request.AutoDropDays?.ToString(CultureInfo.InvariantCulture) ?? "", ct);
        return Ok(request);
    }

    /// <param name="Bindings">Action id to its keys, for the actions changed from their defaults.</param>
    public record ShortcutSettingsRequest(Dictionary<string, List<string>?>? Bindings);

    public record ShortcutSettings(IReadOnlyDictionary<string, IReadOnlyList<string>> Bindings);

    /// <summary>The caller's keyboard shortcut overrides. Theirs alone; unset = every default.</summary>
    [HttpGet("shortcuts")]
    public async Task<IActionResult> GetShortcuts(CancellationToken ct) =>
        Ok(new ShortcutSettings(ShortcutBindings.Parse(await userSettings.GetAsync(SettingKeys.UiShortcuts, ct))));

    [HttpPut("shortcuts")]
    public async Task<IActionResult> SetShortcuts([FromBody] ShortcutSettingsRequest request, CancellationToken ct)
    {
        if (ShortcutBindings.Normalize(request.Bindings) is not { } normalized)
        {
            return this.Fail(localizer, "error.settings.invalidShortcuts");
        }

        await userSettings.SetAsync(SettingKeys.UiShortcuts, ShortcutBindings.Serialize(normalized), ct);
        return Ok(new ShortcutSettings(normalized));
    }

    /// <summary>Marks the appearance notice as shown. Idempotent, and only ever for the caller.</summary>
    [HttpPost("announcements/appearance/seen")]
    public async Task<IActionResult> SeenAppearanceAnnouncement(CancellationToken ct)
    {
        await userSettings.SetAsync(SettingKeys.UiAppearanceAnnouncement, "seen", ct);
        return NoContent();
    }

    /// <summary>Marks the source discovery notice as shown. Idempotent, and only ever for the caller.</summary>
    [HttpPost("announcements/sourceDiscovery/seen")]
    public async Task<IActionResult> SeenSourceDiscoveryAnnouncement(CancellationToken ct)
    {
        await userSettings.SetAsync(SettingKeys.UiSourceDiscoveryAnnouncement, "seen", ct);
        return NoContent();
    }

    /// <summary>The background credit page scan: off unless an admin turns it on.</summary>
    public record CreditScanSettings(bool Enabled);

    [HttpGet("creditscan")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> GetCreditScan(CancellationToken ct) =>
        Ok(new CreditScanSettings(await settings.GetAsync(SettingKeys.CreditScanEnabled, ct) == "true"));

    [HttpPut("creditscan")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> SetCreditScan([FromBody] CreditScanSettings request,
        [FromServices] CreditScanWorker creditScan, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.CreditScanEnabled, request.Enabled ? "true" : "false", ct);
        creditScan.SetEnabled(request.Enabled);
        return Ok(request);
    }

    /// <summary>
    /// Aggregator watermark removal: off unless an admin turns it on. With it, how many series and
    /// chapter files a mark was found in, how far the scan has got (<c>Searched</c> of <c>Total</c>
    /// chapter files) and what it is doing now (<c>Working</c>, null when it has no series in hand).
    /// <c>Idle</c>: nothing can be picked now, so files left wait for a later try.
    /// </summary>
    public record WatermarkSettings(
        bool Enabled, int Series = 0, int Files = 0, int Searched = 0, int Total = 0, WatermarkWorking? Working = null, bool Idle = false);

    /// <summary>The series being searched, at <c>File</c> of <c>Files</c> (both 0 while it opens them).</summary>
    public record WatermarkWorking(string Series, int File, int Files, bool Holding);

    public record WatermarkSwitch(bool Enabled);

    [HttpGet("watermarks")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> GetWatermarks([FromServices] WatermarkScanWorker worker, CancellationToken ct)
    {
        var enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, ct) == "true";
        if (!enabled)
        {
            return Ok(new WatermarkSettings(false));
        }

        var (series, files) = await worker.MarkedAsync(ct);
        var (searched, total) = await worker.ProgressAsync(ct);
        var current = worker.Current;
        var working = current.Series is null || current.Idle
            ? null
            : new WatermarkWorking(current.Series, current.File, current.Files, current.Holding);
        return Ok(new WatermarkSettings(enabled, series, files, searched, total, working, current.Idle));
    }

    [HttpPut("watermarks")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> SetWatermarks([FromBody] WatermarkSwitch request,
        [FromServices] WatermarkScanWorker worker, CancellationToken ct)
    {
        await worker.SetEnabledAsync(request.Enabled, ct);
        return Ok(request);
    }

    [HttpGet("library")]
    public async Task<IActionResult> GetLibrary(CancellationToken ct)
    {
        var mode = await settings.GetAsync(SettingKeys.LibraryFolderNamingMode, ct);
        var incognito = IncognitoRatingRules.Parse(
            await settings.GetAsync(SettingKeys.LibraryIncognitoByRating, ct));

        // Every rating is spelled out, including the ones set to Off: the client renders one control
        // per rating either way, and a response that only carried the non-Off entries would make the
        // stored-but-off and never-configured cases indistinguishable on the way back in.
        return Ok(new LibrarySettings(
            await settings.GetAsync(SettingKeys.LibraryWriteComicInfo, ct) != "false",
            Maki.Core.Naming.FolderNamingMode.IsValid(mode) ? mode! : Maki.Core.Naming.FolderNamingMode.Default,
            ContentRating.All.ToDictionary(
                r => r,
                r => IncognitoRatingRules.Resolve(incognito, r).ToString()),
            await settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) == "true",
            await naming.SeriesFolderFormatAsync(ct),
            await naming.ChapterFormatAsync(ct),
            await settings.GetAsync(SettingKeys.LibraryRenameImportedFiles, ct) != "false",
            (await MonitorDefaults.ForNewSeriesAsync(settings, ct)).ToString(),
            await naming.ChapterTitleFormatAsync(ct) ?? string.Empty));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("library")]
    public async Task<IActionResult> SetLibrary([FromBody] LibrarySettings request, CancellationToken ct)
    {
        if (!Maki.Core.Naming.FolderNamingMode.IsValid(request.FolderNamingMode))
        {
            return this.Fail(localizer, "error.settings.unknownFolderNamingMode", new { mode = request.FolderNamingMode });
        }

        if (request.IncognitoByRating is { } rules)
        {
            var parsed = new Dictionary<string, IncognitoMode>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rating, mode) in rules)
            {
                if (!ContentRating.IsValid(rating))
                {
                    return this.Fail(localizer, "error.settings.unknownContentRating", new { rating });
                }

                if (!Enum.TryParse<IncognitoMode>(mode, true, out var parsedMode) || !Enum.IsDefined(parsedMode))
                {
                    return this.Fail(localizer, "error.settings.unknownIncognitoMode", new { mode });
                }

                parsed[rating] = parsedMode;
            }

            await settings.SetAsync(
                SettingKeys.LibraryIncognitoByRating, IncognitoRatingRules.Serialize(parsed), ct);
        }

        // Both formats validate before anything is written: a format that only fails at download
        // time fails inside a worker, hours later, with a half-named file already on disk.
        foreach (var (format, fieldKey) in new[]
                 {
                     (request.SeriesFolderFormat, "error.naming.fieldSeriesFolder"),
                     (request.ChapterFormat, "error.naming.fieldChapterFormat")
                 })
        {
            if (format is null)
            {
                continue;
            }

            if (Maki.Core.Naming.NamingFormatter.Validate(format) is { Count: > 0 } errors)
            {
                var reason = string.Join("; ", errors.Select(e => localizer.Get(e.Key, e.Args)));
                return this.Fail(localizer, "error.naming.formatInvalid",
                    new { field = localizer.Get(fieldKey), reason });
            }
        }

        if (request.ChapterTitleFormat is { } requestedTitleFormat &&
            Maki.Core.Naming.NamingFormatter.ValidateDisplay(requestedTitleFormat) is { Count: > 0 } titleErrors)
        {
            var reason = string.Join("; ", titleErrors.Select(e => localizer.Get(e.Key, e.Args)));
            return this.Fail(localizer, "error.naming.formatInvalid",
                new { field = localizer.Get("error.naming.fieldChapterTitleFormat"), reason });
        }

        var coverToFolderWasOff = await settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) != "true";

        await settings.SetAsync(SettingKeys.LibraryWriteComicInfo, request.WriteComicInfo ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.LibraryFolderNamingMode, request.FolderNamingMode, ct);
        if (request.WriteCoverToFolder is { } writeCoverToFolder)
        {
            await settings.SetAsync(
                SettingKeys.LibraryWriteCoverToFolder, writeCoverToFolder ? "true" : "false", ct);
        }
        if (request.RenameImportedFiles is { } renameImportedFiles)
        {
            await settings.SetAsync(
                SettingKeys.LibraryRenameImportedFiles, renameImportedFiles ? "true" : "false", ct);
        }

        if (request.SeriesFolderFormat is { } seriesFolderFormat)
        {
            await settings.SetAsync(SettingKeys.LibrarySeriesFolderFormat, seriesFolderFormat, ct);
        }

        if (request.ChapterFormat is { } chapterFormat)
        {
            await settings.SetAsync(SettingKeys.LibraryChapterFormat, chapterFormat, ct);
        }

        if (request.ChapterTitleFormat is { } chapterTitleFormat)
        {
            await settings.SetAsync(SettingKeys.LibraryChapterTitleFormat, chapterTitleFormat.Trim(), ct);
        }

        // Backfill immediately on the off→on transition so series already in the library don't
        // have to wait for their next cover refresh. Detached rather than a Quartz job: it's pure
        // local file copies off the already-downloaded MediaCover cache, no network involved, so it
        // needs no durability or status tracking, just its own DI scope past the request lifetime.
        if (request.WriteCoverToFolder == true && coverToFolderWasOff)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var scopedDb = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
                    var scopedCovers = scope.ServiceProvider.GetRequiredService<CoverService>();
                    var all = await scopedDb.Series.IgnoreQueryFilters().Include(s => s.RootFolder).ToListAsync();
                    foreach (var series in all)
                    {
                        await scopedCovers.WriteLibraryCoverAsync(series);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Library cover backfill failed");
                }
            });
        }

        // Re-read rather than echoing the request: a caller that omitted a field (the setup wizard
        // does) would otherwise be told those settings are now null.
        return await GetLibrary(ct);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("nameparsing")]
    public IActionResult GetNameParsing() => Ok(new NameParsingSettingsDto(
        NameParsingProfile.Current.Languages,
        ReleaseMarkers.Languages
            .Select(code => new NameParsingLanguageDto(code, ReleaseMarkers.VolumeWords(code), ReleaseMarkers.ChapterWords(code)))
            .ToList()));

    /// <summary>
    /// Saves the marker languages and swaps the parsers over at once. Nothing already linked moves:
    /// the new words apply to the next search, import or rescan.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("nameparsing")]
    public async Task<IActionResult> SetNameParsing([FromBody] NameParsingSettings request, CancellationToken ct)
    {
        var languages = request.Languages ?? [];
        if (languages.FirstOrDefault(l => ReleaseMarkers.Language(l) is null) is { } unknown)
        {
            return this.Fail(localizer, "error.nameParsing.unknownLanguage", new { language = unknown });
        }

        var profile = new NameParsingProfile(languages);
        await settings.SetAsync(SettingKeys.ParsingLanguages, profile.Languages.Count > 0 ? profile.Fingerprint : null, ct);
        NameParsingProfile.Current = profile;
        return GetNameParsing();
    }

    /// <summary>
    /// Every naming token, with an example rendered from the same sample the preview uses. Not
    /// admin-only: it is a read-only reference card, and the modal that shows it opens from a
    /// settings page an admin-less user can already reach.
    /// </summary>
    [HttpGet("naming/tokens")]
    public IActionResult GetNamingTokens()
    {
        var sample = Maki.Core.Naming.NamingDefaults.SampleContext();
        return Ok(Maki.Core.Naming.NamingTokens.All.Select(t => new NamingTokenDto(
            t.Display,
            localizer.Get(t.Category),
            localizer.Get(t.DescriptionKey),
            Maki.Core.Naming.NamingFormatter.ExampleFor(t, sample),
            t.AllowInDisplay,
            t.AllowInDisplay ? Maki.Core.Naming.NamingFormatter.ExampleForDisplay(t, sample) : null)));
    }

    /// <summary>
    /// Renders all naming formats against the sample series and chapters. Server-side so the
    /// preview an admin approves and the names that land on disk or in catalogues come out of one
    /// implementation.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("naming/preview")]
    public async Task<IActionResult> PreviewNaming(
        [FromBody] NamingPreviewRequest request, CancellationToken ct)
    {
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
        var effectiveTitleFormat = titleErrors.Count == 0 && !string.IsNullOrWhiteSpace(titleFormat)
            ? titleFormat.Trim()
            : null;

        return Ok(new NamingPreviewResponse(
            Maki.Core.Naming.NamingFormatter.Format(folderFormat, sample),
            Maki.Core.Naming.NamingFormatter.Format(chapterFormat, sample)
                + Maki.Core.Naming.NamingDefaults.ChapterExtension,
            folderErrors,
            chapterErrors,
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, sample.Series, sample.Chapter!),
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, untitledSample.Series, untitledSample.Chapter!),
            Maki.Core.Naming.ChapterDisplayTitle.ForKomga(effectiveTitleFormat, oneShotSample.Series, oneShotSample.Chapter!),
            titleErrors));
    }

    /// <summary>
    /// The first-run guide shows only when this reports not-completed. The flag is tri-state:
    /// "true"/"false" are explicit (finishing/skipping vs. the "Run setup guide" button re-opening
    /// it), and unset falls back to "has a root folder" — an existing user upgrading into this
    /// feature already has one and shouldn't be nagged, a fresh install doesn't and gets the guide.
    /// </summary>
    [HttpGet("setup")]
    public async Task<IActionResult> GetSetup(CancellationToken ct)
    {
        var stored = await settings.GetAsync(SettingKeys.SetupCompleted, ct);
        if (stored is not null)
        {
            return Ok(new SetupStatus(stored == "true"));
        }

        var hasRootFolder = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .AnyAsync(db.RootFolders, ct);
        return Ok(new SetupStatus(hasRootFolder));
    }

    /// <summary>
    /// Marks the guide finished (or re-opens it). A missing dump already starts downloading at boot;
    /// finishing kicks it again in case that run failed, since the SPA stays gated without it and
    /// the schedule only retries every six hours. The job disallows concurrent execution, but a
    /// trigger while one is already running still queues a second pass, hence the guard.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("setup")]
    public async Task<IActionResult> SetSetup([FromBody] SetupStatus request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.SetupCompleted, request.Completed ? "true" : "false", ct);

        if (request.Completed && !mangaBakaDump.Progress().Running &&
            !(await mangaBakaDump.GetStatusAsync(ct)).Present)
        {
            var scheduler = await schedulerFactory.GetScheduler(ct);
            await scheduler.TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        }

        return Ok(request);
    }

    /// <summary>
    /// The caller's own content-rating ceiling. It is a column on their account rather than a setting,
    /// so this reads back what <c>ICurrentUser</c> already loaded for the request — no query.
    /// </summary>
    [HttpGet("discover")]
    public IActionResult GetDiscover() =>
        Ok(new DiscoverSettings(
            ContentRating.IsValid(currentUser.MaxContentRating)
                ? currentUser.MaxContentRating
                : ContentRating.Default));

    /// <summary>
    /// Raises or lowers the caller's own ceiling, gated on <c>ChangeContentRating</c> — the point of
    /// that permission is that an admin can hand out an account which cannot lift its own filter.
    /// An admin edits anybody's through <c>PUT users/{id}</c>.
    /// </summary>
    [Authorize(Policy = Policies.ChangeContentRating)]
    [HttpPut("discover")]
    public async Task<IActionResult> SetDiscover(
        [FromBody] DiscoverSettings request,
        [FromServices] IUserSnapshotCache snapshots,
        [FromServices] AuthEventLogger auditLog,
        CancellationToken ct)
    {
        if (!ContentRating.IsValid(request.MaxContentRating))
        {
            return this.Fail(localizer, "error.settings.unknownContentRating", new { rating = request.MaxContentRating });
        }

        await db.Users
            .Where(u => u.Id == currentUser.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.MaxContentRating, request.MaxContentRating), ct);
        snapshots.Evict(currentUser.UserId);

        await auditLog.LogAsync(AuthEventType.UserUpdated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"content rating set to \"{request.MaxContentRating}\"", ct: ct);
        return Ok(new DiscoverSettings(request.MaxContentRating));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("download")]
    public async Task<IActionResult> GetDownload(CancellationToken ct) => Ok(new DownloadSettings(
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadConcurrentChapters, ct), out var n) ? n : 2,
        await settings.GetAsync(SettingKeys.DownloadRetryEnabled, ct) != "false",
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var r) ? r : 5,
        SmartDownloadJob.ClampChaptersLeft(
            int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersLeft, ct), out var l) ? l : 5),
        SmartDownloadJob.ClampBatchSize(
            int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var c) ? c : 10),
        int.TryParse(await settings.GetAsync(SettingKeys.DownloadItemTimeoutMinutes, ct), out var t) ? t : 120,
        await settings.GetAsync(SettingKeys.DownloadUseHardlinks, ct) != "false",
        await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct),
        await SourceOrderNameAsync(ct),
        await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true",
        await AdaptiveRefreshAsync(ct),
        await RemoveCompletedAsync(ct),
        await RemoveDataAsync(ct),
        await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true",
        await settings.GetAsync(SettingKeys.SourcesDiscovery, ct) != "false",
        await settings.GetAsync(SettingKeys.DownloadsVolumeSubstitution, ct) == "true",
        await ChapterSyncService.StrayChapterLimitAsync(settings, ct)));

    private async Task<string> RemoveCompletedAsync(CancellationToken ct) =>
        TorrentRemovalModes.Parse(await settings.GetAsync(SettingKeys.DownloadClientRemoveCompleted, ct)) ?? TorrentRemovalModes.Never;

    private async Task<bool> RemoveDataAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.DownloadClientRemoveData, ct) != "false";

    private async Task<bool> AdaptiveRefreshAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";

    private async Task<string> SourceOrderNameAsync(CancellationToken ct) => SourceOrderService.Name(
        SourceOrderService.Parse(await settings.GetAsync(SettingKeys.DownloadSourceOrder, ct)) ?? SourceOrderMode.Manual);

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("download")]
    public async Task<IActionResult> SetDownload(
        [FromBody] DownloadSettings request, [FromServices] DownloadQueueService queue, CancellationToken ct)
    {
        if (request.ConcurrentChapters is < 1 or > 8)
        {
            return this.Fail(localizer, "error.settings.concurrentDownloadsRange", new { min = 1, max = 8 });
        }

        if (request.RetryMaxAttempts is < 1 or > 20)
        {
            return this.Fail(localizer, "error.settings.retryAttemptsRange", new { min = 1, max = 20 });
        }

        // 0 is "no cap", the escape hatch for a source slower than any number worth defaulting to.
        // The lower bound is not 1: a cap under about ten minutes would abandon perfectly healthy
        // downloads on a rate-limited source, which looks exactly like the stall it exists to end.
        if (request.ItemTimeoutMinutes != 0 && request.ItemTimeoutMinutes is < 10 or > 1440)
        {
            return this.Fail(localizer, "error.settings.downloadTimeoutRange", new { min = 10, max = 1440 });
        }

        if (request.BulkHoldThreshold is < 0 or > 1000)
        {
            return this.Fail(localizer, "error.settings.bulkHoldRange", new { max = 1000 });
        }

        if (request.StrayChapterLimit is < 0 or > 1000)
        {
            return this.Fail(localizer, "error.settings.strayChapterRange", new { max = 1000 });
        }

        if (request.SmartDownloadChaptersLeft is < SmartDownloadJob.MinChapters or > SmartDownloadJob.MaxChaptersLeft)
        {
            return this.Fail(localizer, "error.settings.smartChaptersLeftRange", new { min = SmartDownloadJob.MinChapters, max = SmartDownloadJob.MaxChaptersLeft });
        }

        if (request.SmartDownloadChapters is < SmartDownloadJob.MinChapters or > SmartDownloadJob.MaxChaptersPerBatch)
        {
            return this.Fail(localizer, "error.settings.smartChaptersRange", new { min = SmartDownloadJob.MinChapters, max = SmartDownloadJob.MaxChaptersPerBatch });
        }

        var sourceOrder = SourceOrderService.Parse(request.SourceOrder);
        if (request.SourceOrder is not null && sourceOrder is null)
        {
            return this.Fail(localizer, "error.sourceMapping.unknownOrderMode", new { mode = request.SourceOrder });
        }

        var removeCompleted = TorrentRemovalModes.Parse(request.RemoveCompleted);
        if (request.RemoveCompleted is not null && removeCompleted is null)
        {
            return this.Fail(localizer, "error.settings.torrentRemovalModeInvalid", new { mode = request.RemoveCompleted });
        }

        await settings.SetAsync(
            SettingKeys.DownloadConcurrentChapters,
            request.ConcurrentChapters.ToString(CultureInfo.InvariantCulture),
            ct);
        await settings.SetAsync(SettingKeys.DownloadRetryEnabled, request.RetryEnabled ? "true" : "false", ct);
        await settings.SetAsync(
            SettingKeys.DownloadRetryMaxAttempts,
            request.RetryMaxAttempts.ToString(CultureInfo.InvariantCulture),
            ct);
        await settings.SetAsync(SettingKeys.SmartDownloadChaptersLeft,
            request.SmartDownloadChaptersLeft.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.SmartDownloadChaptersCount,
            request.SmartDownloadChapters.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.DownloadItemTimeoutMinutes,
            request.ItemTimeoutMinutes.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.DownloadUseHardlinks, request.UseHardlinks ? "true" : "false", ct);
        queue.WakePoll();
        if (request.BulkHoldThreshold is { } bulkHold)
        {
            await settings.SetAsync(SettingKeys.MonitoringBulkHoldThreshold,
                bulkHold.ToString(CultureInfo.InvariantCulture), ct);
        }

        if (request.StrayChapterLimit is { } strayLimit)
        {
            await settings.SetAsync(SettingKeys.MonitoringStrayChapterLimit,
                strayLimit.ToString(CultureInfo.InvariantCulture), ct);
        }

        if (sourceOrder is { } order)
        {
            await settings.SetAsync(SettingKeys.DownloadSourceOrder, SourceOrderService.Name(order), ct);
        }

        if (request.ScoutOnMatch is { } scoutOnMatch)
        {
            await settings.SetAsync(SettingKeys.SourcesScoutOnMatch, scoutOnMatch ? "true" : "false", ct);
        }

        if (request.RemoveCompleted is not null)
        {
            await settings.SetAsync(SettingKeys.DownloadClientRemoveCompleted, removeCompleted, ct);
        }

        if (request.RemoveData is { } removeData)
        {
            await settings.SetAsync(SettingKeys.DownloadClientRemoveData, removeData ? "true" : "false", ct);
        }

        if (request.VolumeFirst is { } volumeFirst)
        {
            await settings.SetAsync(SettingKeys.DownloadsVolumeFirst, volumeFirst ? "true" : "false", ct);
        }

        if (request.VolumeSubstitution is { } substitution)
        {
            await settings.SetAsync(SettingKeys.DownloadsVolumeSubstitution, substitution ? "true" : "false", ct);
        }

        if (request.SourceDiscovery is { } discovery)
        {
            await settings.SetAsync(SettingKeys.SourcesDiscovery, discovery ? "true" : "false", ct);
        }

        if (request.AdaptiveRefresh is { } adaptive && adaptive != await AdaptiveRefreshAsync(ct))
        {
            await settings.SetAsync(SettingKeys.MonitoringAdaptiveRefresh, adaptive ? "true" : "false", ct);
            // Plans made under the old mode could be a day out; the next tick replans every series.
            await db.Series.Where(s => s.NextCheckAt != null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.NextCheckAt, (DateTime?)null), ct);
            ReleaseOutlookService.Invalidate();
        }

        return Ok(request with
        {
            BulkHoldThreshold = await RefreshMonitoredSeriesJob.BulkHoldThresholdAsync(settings, ct),
            SourceOrder = await SourceOrderNameAsync(ct),
            ScoutOnMatch = await settings.GetAsync(SettingKeys.SourcesScoutOnMatch, ct) == "true",
            AdaptiveRefresh = await AdaptiveRefreshAsync(ct),
            RemoveCompleted = await RemoveCompletedAsync(ct),
            RemoveData = await RemoveDataAsync(ct),
            VolumeFirst = await settings.GetAsync(SettingKeys.DownloadsVolumeFirst, ct) == "true",
            SourceDiscovery = await settings.GetAsync(SettingKeys.SourcesDiscovery, ct) != "false",
            VolumeSubstitution = await settings.GetAsync(SettingKeys.DownloadsVolumeSubstitution, ct) == "true",
            StrayChapterLimit = await ChapterSyncService.StrayChapterLimitAsync(settings, ct)
        });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("signin")]
    public async Task<IActionResult> GetSignInPage(CancellationToken ct) =>
        Ok(new SignInPageSettings(await settings.GetAsync(SettingKeys.SignInCoverMosaic, ct) == "true"));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("signin")]
    public async Task<IActionResult> SetSignInPage([FromBody] SignInPageSettings request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.SignInCoverMosaic, request.CoverMosaic ? "true" : "false", ct);
        return await GetSignInPage(ct);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("usermode")]
    public async Task<IActionResult> GetUserMode(CancellationToken ct) => Ok(new UserModeSettings(
        await SingleUserMode.IsOnAsync(db, settings, ct),
        await SingleUserMode.EnabledAccountsAsync(db, ct) <= 1));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("usermode")]
    public async Task<IActionResult> SetUserMode([FromBody] SetUserModeRequest request, CancellationToken ct)
    {
        if (request.SingleUser && await SingleUserMode.EnabledAccountsAsync(db, ct) > 1)
        {
            return this.Fail(localizer, "error.settings.singleUserNeedsOneAccount");
        }
        await settings.SetAsync(SettingKeys.SingleUserMode, request.SingleUser ? "true" : "false", ct);
        return await GetUserMode(ct);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("loginnames")]
    public async Task<IActionResult> GetLoginNames(CancellationToken ct) =>
        Ok(new LoginNameSettings(await UserNameVisibility.LoginNamesVisibleAsync(settings, ct)));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("loginnames")]
    public async Task<IActionResult> SetLoginNames([FromBody] LoginNameSettings request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.LoginNamesVisible, request.Visible ? "true" : "false", ct);
        return await GetLoginNames(ct);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("readcleanup")]
    public async Task<IActionResult> GetReadFileCleanup(
        [FromServices] ReadFileCleanupService cleanup, CancellationToken ct)
    {
        var options = await cleanup.OptionsAsync(ct);
        return Ok(new ReadFileCleanupSettings(options.Enabled, options.Days, options.KeepLast));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("readcleanup")]
    public async Task<IActionResult> SetReadFileCleanup(
        [FromBody] ReadFileCleanupSettings request, [FromServices] ReadFileCleanupService cleanup, CancellationToken ct)
    {
        if (request.Days is < 1 or > ReadFileCleanupService.MaxDays)
        {
            return this.Fail(localizer, "error.settings.readCleanupDaysRange",
                new { min = 1, max = ReadFileCleanupService.MaxDays });
        }

        await settings.SetAsync(SettingKeys.ReadFileCleanupEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.ReadFileCleanupDays, request.Days.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.ReadFileCleanupKeepLast, request.KeepLast ? "true" : "false", ct);
        return await GetReadFileCleanup(cleanup, ct);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("upgrades")]
    public async Task<IActionResult> GetUpgrades(CancellationToken ct)
    {
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var defaultId = options.DefaultProfileId;
        if (defaultId is { } id && !await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct))
        {
            defaultId = null;
        }

        return Ok(new UpgradeSettings(options.Enabled, defaultId, options.ScanHour, options.MaxPerDay,
            options.MaxProbesPerRun, options.QuietPeriodDays, options.TrashRetentionDays, options.ScanIncognito,
            options.VolumeSearch, options.TorrentAutoGrabMaxBytes, options.VolumeMissingTolerance,
            options.VolumeSearchesPerRun, options.ProposalExpiryDays, options.AutoApprove, options.AutoApproveMaxBytes,
            options.MissingSearch, options.TorrentMinSeeders, options.UnreadOnly));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("upgrades")]
    public async Task<IActionResult> SetUpgrades([FromBody] UpgradeSettings request, CancellationToken ct)
    {
        if (request.DefaultProfileId is { } id && !await db.UpgradeProfiles.AnyAsync(p => p.Id == id, ct))
        {
            return this.Fail(localizer, "error.upgrades.profileNotFound");
        }

        if (request.ScanHour is < 0 or > 23)
        {
            return this.Fail(localizer, "error.settings.upgradesScanHourRange", new { min = 0, max = 23 });
        }

        if (request.MaxPerDay is < 0 or > 1000)
        {
            return this.Fail(localizer, "error.settings.upgradesMaxPerDayRange", new { min = 0, max = 1000 });
        }

        if (request.MaxProbesPerRun is < 1 or > 500)
        {
            return this.Fail(localizer, "error.settings.upgradesMaxProbesPerRunRange", new { min = 1, max = 500 });
        }

        if (request.QuietPeriodDays is < 0 or > 365)
        {
            return this.Fail(localizer, "error.settings.upgradesQuietPeriodDaysRange", new { min = 0, max = 365 });
        }

        if (request.TrashRetentionDays is < 0 or > 365)
        {
            return this.Fail(localizer, "error.settings.upgradesTrashRetentionDaysRange", new { min = 0, max = 365 });
        }

        if (request.TorrentAutoGrabMaxBytes < 0)
        {
            return this.Fail(localizer, "error.settings.upgradesTorrentAutoGrabMaxBytesRange");
        }

        if (request.VolumeMissingTolerance is < 0 or > 50)
        {
            return this.Fail(localizer, "error.settings.upgradesVolumeMissingToleranceRange", new { min = 0, max = 50 });
        }

        if (request.VolumeSearchesPerRun is < 1 or > 200)
        {
            return this.Fail(localizer, "error.settings.upgradesVolumeSearchesPerRunRange", new { min = 1, max = 200 });
        }

        if (request.ProposalExpiryDays is < 1 or > 365)
        {
            return this.Fail(localizer, "error.settings.upgradesProposalExpiryDaysRange", new { min = 1, max = 365 });
        }

        if (request.TorrentMinSeeders is < 1 or > UpgradeOptions.MaxMinSeeders)
        {
            return this.Fail(localizer, "error.settings.upgradesTorrentMinSeedersRange",
                new { min = 1, max = UpgradeOptions.MaxMinSeeders });
        }

        await settings.SetAsync(SettingKeys.UpgradesEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.UpgradesDefaultProfileId,
            request.DefaultProfileId?.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesScanHour, request.ScanHour.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesMaxPerDay, request.MaxPerDay.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesMaxProbesPerRun,
            request.MaxProbesPerRun.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesQuietPeriodDays,
            request.QuietPeriodDays.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesTrashRetentionDays,
            request.TrashRetentionDays.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesScanIncognito, request.ScanIncognito ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.UpgradesVolumeSearch, request.VolumeSearch ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.UpgradesTorrentAutoGrabMaxBytes,
            request.TorrentAutoGrabMaxBytes.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesVolumeMissingTolerance,
            request.VolumeMissingTolerance.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesVolumeSearchesPerRun,
            request.VolumeSearchesPerRun.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesProposalExpiryDays,
            request.ProposalExpiryDays.ToString(CultureInfo.InvariantCulture), ct);
        var approveBytes = Maki.Core.Quality.ProposalAutoApproval.ClampMaxBytes(request.AutoApproveMaxBytes);
        await settings.SetAsync(SettingKeys.UpgradesAutoApprove, request.AutoApprove ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.UpgradesAutoApproveMaxBytes,
            approveBytes.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesMissingSearch, request.MissingSearch ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.UpgradesTorrentMinSeeders,
            request.TorrentMinSeeders.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.UpgradesUnreadOnly, request.UnreadOnly ? "true" : "false", ct);
        return Ok(request with { AutoApproveMaxBytes = approveBytes });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("backup")]
    public async Task<IActionResult> GetBackup(CancellationToken ct) => Ok(new BackupSettings(
        int.TryParse(await settings.GetAsync(SettingKeys.BackupRetention, ct), out var n) ? n : 5,
        await settings.GetAsync(SettingKeys.BackupScheduled, ct) == "true"));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("backup")]
    public async Task<IActionResult> SetBackup([FromBody] BackupSettings request, CancellationToken ct)
    {
        if (request.Retention is < 1 or > 50)
        {
            return this.Fail(localizer, "error.settings.backupsToKeepRange", new { min = 1, max = 50 });
        }

        await settings.SetAsync(
            SettingKeys.BackupRetention,
            request.Retention.ToString(CultureInfo.InvariantCulture),
            ct);
        if (request.Scheduled is { } scheduled)
        {
            await settings.SetAsync(SettingKeys.BackupScheduled, scheduled ? "true" : "false", ct);
        }

        return await GetBackup(ct);
    }

    /// <summary>
    /// <paramref name="Order"/> is every registered source, most preferred first.
    /// <paramref name="Disabled"/> is the subset switched off globally — it stays *inside* the
    /// order rather than being removed from it, so a source keeps its rank across an off/on cycle.
    /// </summary>
    public record SourcePrioritySettings(List<string> Order, List<string> Disabled);

    /// <summary>
    /// Full list of registered source names, ordered by preference: sources named in the stored
    /// priority setting come first (in that order), then any remaining registered sources.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("sources/priority")]
    public async Task<IActionResult> GetSourcePriority(CancellationToken ct)
    {
        var ordered = SourceMatchService.OrderSources(
            sourceRegistry.All, await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct));
        return Ok(new SourcePrioritySettings(
            ordered.Select(s => s.Name).ToList(),
            await sourceAvailability.DisabledAsync(ct)));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("sources/priority")]
    public async Task<IActionResult> SetSourcePriority([FromBody] SourcePrioritySettings request, CancellationToken ct)
    {
        var unknown = request.Order.Concat(request.Disabled)
            .Where(name => sourceRegistry.Find(name) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
        {
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        }

        // Switching a source off writes one setting and nothing else — per-series
        // SourceMapping.Enabled flags are deliberately left alone so that turning it back
        // on restores the layout the user had rather than a blanket "everything on".
        // Names not registered right now (Suwayomi unconfigured, an extension uninstalled) never
        // reach the client, so a blind overwrite would drop their choices and a later re-enable
        // would find them undecided.
        var order = request.Order.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var anchor = -1;
        foreach (var name in SourceAvailability.Parse(await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct)))
        {
            var at = order.FindIndex(o => o.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
            {
                anchor = at;
            }
            else if (sourceRegistry.Find(name) is null)
            {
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
        SeriesPageSharedCache.InvalidateSourcePriority();
        SeriesPageSharedCache.InvalidateSources();
        return await GetSourcePriority(ct);
    }

    /// <summary>
    /// <paramref name="Order"/> is every language any registered source publishes, most preferred
    /// first. <paramref name="Disabled"/> is the subset switched off, kept *inside* the order so a
    /// language holds its rank across an off/on cycle. <paramref name="Available"/> is the same set
    /// unordered, so the client never has to guess which codes exist.
    /// </summary>
    public record SourceLanguageSettings(List<string> Order, List<string> Disabled, List<string> Available);

    /// <summary>
    /// The language ranking auto-matching applies on top of the source priority list. A language a
    /// source added since the last save appears at the bottom, switched off, so a new source never
    /// silently starts downloading a language nobody chose.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("sources/languages")]
    public async Task<IActionResult> GetSourceLanguages(CancellationToken ct)
    {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var stored = SourceLanguagePreference.Parse(
            await settings.GetAsync(SettingKeys.SourceLanguageOrder, ct),
            await settings.GetAsync(SettingKeys.SourceLanguagesDisabled, ct));

        var order = stored.Order
            .Select(code => offered.FirstOrDefault(o => o.Equals(code, StringComparison.OrdinalIgnoreCase)))
            .Where(code => code is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var undecided = offered.Where(code => !order.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList();
        order.AddRange(undecided);

        var disabled = stored.Disabled
            .Where(code => order.Contains(code, StringComparer.OrdinalIgnoreCase))
            .ToList();
        disabled.AddRange(undecided.Where(code =>
            !disabled.Contains(code, StringComparer.OrdinalIgnoreCase) &&
            !(stored.Order.Count == 0 && code.Equals(Core.Sources.SourceLanguages.Default, StringComparison.OrdinalIgnoreCase))));

        return Ok(new SourceLanguageSettings(order, disabled, [.. offered]));
    }

    /// <summary>
    /// The sources whose languages the ranking offers: every built-in one, but only the Suwayomi
    /// sources switched on, or one Suwayomi install would bring every language it has an extension for.
    /// </summary>
    private async Task<List<ISource>> LanguageSourcesAsync(CancellationToken ct)
    {
        var disabled = await sourceAvailability.DisabledAsync(ct);
        return [.. sourceRegistry.All.Where(s =>
            s is not Maki.Sources.Suwayomi.SuwayomiSource || !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase))];
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("sources/languages")]
    public async Task<IActionResult> SetSourceLanguages(
        [FromBody] SourceLanguageSettings request, CancellationToken ct)
    {
        var offered = SourceLanguagePreference.Offered(await LanguageSourcesAsync(ct));
        var unknown = request.Order.Concat(request.Disabled)
            .Where(code => !offered.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
        {
            return this.Fail(localizer, "error.settings.unknownSourceLanguage",
                new { codes = string.Join(", ", unknown) });
        }

        if (!request.Order.Any(code => !request.Disabled.Contains(code, StringComparer.OrdinalIgnoreCase)))
        {
            return this.Fail(localizer, "error.settings.noSourceLanguageEnabled");
        }

        await settings.SetAsync(SettingKeys.SourceLanguageOrder, string.Join(',', request.Order), ct);
        await settings.SetAsync(SettingKeys.SourceLanguagesDisabled, string.Join(',', request.Disabled), ct);
        return await GetSourceLanguages(ct);
    }

    /// <summary>
    /// A backend's connection. Without <paramref name="backend"/> it is the active one; naming another
    /// reads that backend's stored values without switching, so the card can fill its fields.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("indexer")]
    public async Task<IActionResult> GetIndexer([FromQuery] string? backend, CancellationToken ct)
    {
        if (!TryChooseBackend(backend, out var chosen))
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var keys = IndexerSettingsStore.KeysFor(stored.Backend);
        return Ok(new IndexerConnection(
            stored.Backend.Key(), await settings.GetAsync(keys.Url, ct), await settings.GetAsync(keys.ApiKey, ct)));
    }

    /// <summary>Makes <c>backend</c> the active one and stores its connection; the other backend's values stay.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("indexer")]
    public async Task<IActionResult> SetIndexer([FromBody] IndexerConnection request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Backend) || IndexerBackends.Parse(request.Backend) is not { } backend)
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        request = request with { Url = Pasted(request.Url), ApiKey = Pasted(request.ApiKey) };
        if (!IsValidServiceUrl(request.Url))
        {
            return UrlError(backend.DisplayName());
        }

        var keys = IndexerSettingsStore.KeysFor(backend);
        await settings.SetAsync(SettingKeys.IndexerBackend, backend.Key(), ct);
        await settings.SetAsync(keys.Url, request.Url, ct);
        await settings.SetAsync(keys.ApiKey, request.ApiKey, ct);
        return Ok(request with { Backend = backend.Key() });
    }

    /// <param name="Backend">The backend the options belong to; null is the active one.</param>
    public record IndexerOptions(string? IndexerIds, string? Categories, string? Backend = null);

    /// <summary>An empty name is no choice (the active backend); a name that is not a backend fails.</summary>
    private static bool TryChooseBackend(string? backend, out IndexerBackend? chosen)
    {
        chosen = null;
        if (string.IsNullOrWhiteSpace(backend))
        {
            return true;
        }

        if (IndexerBackends.Parse(backend) is not { } parsed)
        {
            return false;
        }

        chosen = parsed;
        return true;
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("indexer/options")]
    public async Task<IActionResult> GetIndexerOptions([FromQuery] string? backend, CancellationToken ct)
    {
        if (!TryChooseBackend(backend, out var chosen))
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        return Ok(new IndexerOptions(
            await settings.GetAsync(keys.IndexerIds, ct),
            await settings.GetAsync(keys.Categories, ct)));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("indexer/options")]
    public async Task<IActionResult> SetIndexerOptions([FromBody] IndexerOptions request, CancellationToken ct)
    {
        if (!TryChooseBackend(request.Backend, out var chosen))
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        var keys = IndexerSettingsStore.KeysFor(chosen ?? await IndexerSettingsStore.ActiveBackendAsync(settings, ct));
        await settings.SetAsync(keys.IndexerIds, request.IndexerIds, ct);
        await settings.SetAsync(keys.Categories, request.Categories, ct);
        return Ok(request);
    }

    /// <summary>
    /// A backend's indexer list, with each one's categories, for the settings UI. Without
    /// <paramref name="backend"/> it is the active one.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("indexer/indexers")]
    public async Task<IActionResult> GetIndexerList([FromQuery] string? backend, CancellationToken ct)
    {
        if (!TryChooseBackend(backend, out var chosen))
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var service = stored.Backend.DisplayName();
        if (!stored.IsConfigured)
        {
            return this.Fail(localizer, "error.settings.indexerNotConfigured", new { service });
        }

        try
        {
            return Ok(await indexers.For(stored.Backend).GetIndexersAsync(stored, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException
                                       or System.Xml.XmlException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogInformation("Listing {Service} indexers failed: {Error}", service, ex.Message);
            return this.BadGateway(localizer, "error.settings.indexerNoResponse", new { service });
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("indexer/test")]
    public async Task<IActionResult> TestIndexer([FromBody] IndexerConnection request, CancellationToken ct)
    {
        if (!TryChooseBackend(request.Backend, out var chosen))
        {
            return this.Fail(localizer, "error.settings.indexerBackendInvalid");
        }

        var stored = await IndexerSettingsStore.LoadAsync(settings, ct, chosen);
        var candidate = stored with
        {
            Url = Pasted(request.Url) ?? stored.Url,
            ApiKey = Pasted(request.ApiKey) ?? stored.ApiKey,
        };
        if (!candidate.IsConfigured)
        {
            return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        }

        const string code = "error.settings.indexerNoResponse";
        var service = new { service = candidate.Backend.DisplayName() };
        var ok = await indexers.For(candidate.Backend).PingAsync(candidate, ct);
        await RecordTestAsync(ConnectionTestStore.IndexerKey(candidate.Backend),
            ConnectionTestStore.IndexerFingerprint(candidate), ok, code, service, ct);
        if (ok)
        {
            return Ok(new { success = true });
        }

        return StatusCode(StatusCodes.Status502BadGateway,
            new { success = false, code, error = localizer.Get(code, service) });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("downloadclient")]
    public async Task<IActionResult> GetDownloadClient(CancellationToken ct)
    {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        return Ok(new DownloadClientSettings(
            stored.Kind.Key(),
            await settings.GetAsync(SettingKeys.DownloadClientUrl, ct),
            await settings.GetAsync(SettingKeys.DownloadClientUsername, ct),
            await settings.GetAsync(SettingKeys.DownloadClientPassword, ct),
            stored.Label,
            await settings.GetAsync(SettingKeys.DownloadClientPathMapFrom, ct),
            await settings.GetAsync(SettingKeys.DownloadClientPathMapTo, ct)));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("downloadclient")]
    public async Task<IActionResult> SetDownloadClient([FromBody] DownloadClientSettings request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Kind) || TorrentClientKinds.Parse(request.Kind) is not { } kind)
        {
            return this.Fail(localizer, "error.settings.downloadClientKindInvalid");
        }

        request = request with { Url = Pasted(request.Url) };
        if (!IsValidServiceUrl(request.Url))
        {
            return UrlError(kind.DisplayName());
        }

        if (request.Label is { Length: > 0 } label &&
            (label.Length > 64 || label != label.Trim() || label.Any(char.IsControl)))
        {
            return this.Fail(localizer, "error.settings.labelInvalid");
        }

        // Deluge would refuse it, and the driver would then label nothing and list every torrent.
        if (kind == TorrentClientKind.Deluge && !DelugeClient.IsValidLabel(DownloadClientSettingsStore.LabelOrDefault(request.Label)))
        {
            return this.Fail(localizer, "error.settings.labelInvalidDeluge");
        }

        // The next poll would list through the new driver or label, miss these torrents and fail their
        // rows. Every row the poll still covers counts, a parked AwaitingImport one included.
        var current = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (current.Kind != kind || current.Label != DownloadClientSettingsStore.LabelOrDefault(request.Label))
        {
            var inFlight = await db.DownloadQueue.CountAsync(
                q => q.Protocol == AcquisitionProtocol.Torrent &&
                     q.Status != QueueStatus.Completed &&
                     q.Status != QueueStatus.Failed &&
                     q.Status != QueueStatus.Cancelled, ct);
            if (inFlight > 0)
            {
                return this.Conflict(localizer, "error.settings.downloadClientTorrentsInFlight", new { count = inFlight });
            }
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
        if (addedClient && !string.IsNullOrWhiteSpace(request.Url))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SeedLimitImportTimeout);
            var imported = await ReadSeedLimitsAsync(await DownloadClientSettingsStore.LoadAsync(settings, ct), timeout.Token);
            await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(imported?.Ratio, imported?.SeedingMinutes), ct);
        }

        return Ok(request with { Kind = kind.Key() });
    }

    private static readonly TimeSpan SeedLimitImportTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The client's own seed limits, or null when it could not be asked.</summary>
    private async Task<TorrentSeedLimits?> ReadSeedLimitsAsync(TorrentClientSettings client, CancellationToken ct)
    {
        try
        {
            return await torrentClients.For(client.Kind).GetSeedLimitsAsync(client, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogInformation("Could not read seed limits from {Client} at {Url}: {Error}",
                client.Kind.DisplayName(), client.Url, ex.Message);
            return null;
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("downloadclient/lifecycle")]
    public async Task<IActionResult> GetTorrentLifecycle(CancellationToken ct)
    {
        var targets = await TorrentSeedTargets.LoadAsync(settings, ct);
        return Ok(new TorrentLifecycleSettings(
            CompletedDownloadJob.StallHours(await settings.GetAsync(SettingKeys.DownloadClientStallHours, ct)),
            targets.Ratio, targets.Minutes));
    }

    public const double MaxSeedRatio = 1000;
    public const int MaxSeedMinutes = 525_600;

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("downloadclient/lifecycle")]
    public async Task<IActionResult> SetTorrentLifecycle([FromBody] TorrentLifecycleSettings request, CancellationToken ct)
    {
        if (request.StallHours is < 0 or > CompletedDownloadJob.MaxStallHours)
        {
            return this.Fail(localizer, "error.settings.stallHoursRange", new { max = CompletedDownloadJob.MaxStallHours });
        }

        if (request.SeedRatio is { } ratio && (!double.IsFinite(ratio) || ratio is < 0 or > MaxSeedRatio))
        {
            return this.Fail(localizer, "error.settings.seedRatioRange", new { max = MaxSeedRatio });
        }

        if (request.SeedMinutes is < 0 or > MaxSeedMinutes)
        {
            return this.Fail(localizer, "error.settings.seedMinutesRange", new { max = MaxSeedMinutes });
        }

        await settings.SetAsync(SettingKeys.DownloadClientStallHours,
            request.StallHours.ToString(CultureInfo.InvariantCulture), ct);
        await TorrentSeedTargets.SaveAsync(settings,
            new TorrentSeedTargets(request.SeedRatio is { } r ? Math.Round(r, 3) : null, request.SeedMinutes), ct);
        return await GetTorrentLifecycle(ct);
    }

    /// <summary>Replaces the seed targets with the configured client's own default limits, empty where it has none.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("downloadclient/lifecycle/import")]
    public async Task<IActionResult> ImportSeedLimits(CancellationToken ct)
    {
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (string.IsNullOrWhiteSpace(client.Url))
        {
            return this.Fail(localizer, "error.settings.urlRequired");
        }

        if (await ReadSeedLimitsAsync(client, ct) is not { } limits)
        {
            const string code = "error.settings.downloadClientNoResponse";
            return StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = localizer.Get(code) });
        }

        await TorrentSeedTargets.SaveAsync(settings, new TorrentSeedTargets(limits.Ratio, limits.SeedingMinutes), ct);
        return Ok(new SeedLimitImport(limits.Ratio, limits.SeedingMinutes, limits.Ratio is not null || limits.SeedingMinutes is not null));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("downloadclient/test")]
    public async Task<IActionResult> TestDownloadClient([FromBody] DownloadClientSettings request, CancellationToken ct)
    {
        var stored = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        TorrentClientKind kind;
        if (request.Kind is null)
        {
            kind = stored.Kind;
        }
        else if (TorrentClientKinds.Parse(request.Kind) is { } chosen)
        {
            kind = chosen;
        }
        else
        {
            return this.Fail(localizer, "error.settings.downloadClientKindInvalid");
        }

        var url = Pasted(request.Url) ?? stored.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return this.Fail(localizer, "error.settings.urlRequired");
        }

        if (!IsValidServiceUrl(url))
        {
            return UrlError(kind.DisplayName());
        }

        var client = new TorrentClientSettings(
            kind,
            url,
            request.Username ?? stored.Username,
            request.Password ?? stored.Password,
            request.Label is null ? stored.Label : DownloadClientSettingsStore.LabelOrDefault(request.Label));

        var fingerprint = ConnectionTestStore.DownloadClientFingerprint(client);
        try
        {
            await torrentClients.For(kind).PingAsync(client, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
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

    /// <summary>The drivers this build has, for the kind select: what each is called and whether it takes a username.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("downloadclient/kinds")]
    public IActionResult GetDownloadClientKinds() => Ok(torrentClients.All
        .OrderBy(c => c.Kind)
        .Select(c => new { kind = c.Kind.Key(), name = c.Kind.DisplayName(), usesUsername = c.UsesUsername, defaultUrl = c.DefaultUrl }));

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("kavita")]
    public async Task<IActionResult> GetKavita(CancellationToken ct) => Ok(new KavitaSettings(
        await settings.GetAsync(SettingKeys.KavitaUrl, ct),
        await settings.GetAsync(SettingKeys.KavitaApiKey, ct),
        await settings.GetAsync(SettingKeys.KavitaPathMapFrom, ct),
        await settings.GetAsync(SettingKeys.KavitaPathMapTo, ct),
        int.TryParse(await settings.GetAsync(SettingKeys.KavitaUserId, ct), out var kavitaUserId)
            ? kavitaUserId
            : null,
        await kavitaUser.ResolveAsync(ct)));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("kavita")]
    public async Task<IActionResult> SetKavita([FromBody] KavitaSettings request, CancellationToken ct)
    {
        request = request with { Url = Pasted(request.Url), ApiKey = Pasted(request.ApiKey) };
        if (!IsValidServiceUrl(request.Url))
        {
            return UrlError("Kavita");
        }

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

    /// <summary>
    /// Binds Kavita's reading to one Maki user. Its own endpoint rather than a field on
    /// <c>PUT settings/kavita</c> so the client can change it without round-tripping the URL and API
    /// key — and so a mistyped id can't take the connection down with it.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("kavita/user")]
    public async Task<IActionResult> SetKavitaUser([FromBody] KavitaUserSetting request, CancellationToken ct)
    {
        if (request.UserId is { } bound &&
            !await db.Users.AnyAsync(u => u.Id == bound && !u.Disabled && !u.PendingSetup, ct))
        {
            return this.Fail(localizer, "error.settings.userCannotSignIn");
        }

        await settings.SetAsync(SettingKeys.KavitaUserId, request.UserId?.ToString(), ct);

        // The resolver caches for a minute; without this the change appears not to have taken.
        kavitaUser.Invalidate();
        kavitaLive.Nudge();
        return Ok(new KavitaUserSetting(await kavitaUser.ResolveAsync(ct)));
    }

    /// <summary>
    /// Proxies Kavita's library list so the scrobble library filter can be picked by name instead of
    /// typed as raw ids.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("kavita/libraries")]
    public async Task<IActionResult> GetKavitaLibraries(CancellationToken ct)
    {
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
        {
            return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        }

        try
        {
            var libraries = await kavita.GetLibrariesAsync(url, apiKey, ct);
            await RememberKavitaLibrariesAsync(libraries, ct);
            return Ok(libraries.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Select(l => new { l.Id, l.Name }));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not list Kavita libraries");
            return StatusCode(StatusCodes.Status502BadGateway,
                new { code = "error.settings.kavitaNoResponse", error = localizer.Get("error.settings.kavitaNoResponse") });
        }
    }

    /// <summary>
    /// Keeps the names for the scrobble filter to show while Kavita is away. A library Kavita no longer lists
    /// keeps its name for as long as the filter still holds it.
    /// </summary>
    private async Task RememberKavitaLibrariesAsync(IEnumerable<KavitaClient.KavitaLibrary> libraries, CancellationToken ct)
    {
        var known = await KavitaLibraryNamesAsync(ct);
        var picked = (await settings.GetAsync(SettingKeys.ScrobbleLibraryIds, ct) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in picked)
        {
            if (known.TryGetValue(id, out var name))
            {
                names[id] = name;
            }
        }

        foreach (var library in libraries)
        {
            if (!string.IsNullOrWhiteSpace(library.Name))
            {
                names[library.Id.ToString(CultureInfo.InvariantCulture)] = library.Name;
            }
        }

        if (names.Count != known.Count || names.Any(n => known.GetValueOrDefault(n.Key) != n.Value))
        {
            await settings.SetAsync(SettingKeys.KavitaLibraryNames, JsonSerializer.Serialize(names), ct);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> KavitaLibraryNamesAsync(CancellationToken ct)
    {
        try
        {
            return await settings.GetAsync(SettingKeys.KavitaLibraryNames, ct) is { Length: > 0 } json
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []
                : new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("kavita/test")]
    public async Task<IActionResult> TestKavita([FromBody] KavitaSettings request, CancellationToken ct)
    {
        var url = Pasted(request.Url) ?? await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = Pasted(request.ApiKey) ?? await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
        {
            return this.Fail(localizer, "error.settings.urlAndApiKeyRequired");
        }

        var problem = !await kavita.PingAsync(url, apiKey, ct) ? "error.settings.kavitaNoResponse"
            : !await kavita.IsAdminAsync(url, apiKey, ct) ? "error.settings.kavitaNotAdmin"
            : null;
        await RecordTestAsync(ConnectionTestStore.Kavita, ConnectionTestStore.KavitaFingerprint(url, apiKey),
            problem is null, problem, null, ct);
        return problem is null
            ? Ok(new { success = true })
            : StatusCode(StatusCodes.Status502BadGateway,
                new { success = false, code = problem, error = localizer.Get(problem) });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("flaresolverr")]
    public async Task<IActionResult> GetFlareSolverr(CancellationToken ct)
    {
        var url = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
        return Ok(new FlareSolverrSettings(url));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("flaresolverr")]
    public async Task<IActionResult> SetFlareSolverr([FromBody] FlareSolverrSettings request, CancellationToken ct)
    {
        request = request with { Url = Pasted(request.Url) };
        if (!IsValidServiceUrl(request.Url))
        {
            return UrlError("FlareSolverr");
        }

        await settings.SetAsync(SettingKeys.FlareSolverrUrl, request.Url, ct);
        return Ok(new FlareSolverrSettings(request.Url));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("flaresolverr/test")]
    public async Task<IActionResult> TestFlareSolverr([FromBody] FlareSolverrSettings request, CancellationToken ct)
    {
        var url = Pasted(request.Url) ?? await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
        if (string.IsNullOrWhiteSpace(url))
        {
            return this.Fail(localizer, "error.settings.flaresolverrNotConfigured");
        }

        var ok = await flareSolverr.PingAsync(url, ct);
        await RecordTestAsync(ConnectionTestStore.FlareSolverr, ConnectionTestStore.FlareSolverrFingerprint(url),
            ok, "error.settings.flaresolverrNoResponse", null, ct);
        return ok
            ? Ok(new { success = true })
            : StatusCode(StatusCodes.Status502BadGateway,
                new { success = false, code = "error.settings.flaresolverrNoResponse", error = localizer.Get("error.settings.flaresolverrNoResponse") });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("madokami")]
    public async Task<IActionResult> GetMadokami(CancellationToken ct) =>
        Ok(new MadokamiSettings(
            await settings.GetAsync(SettingKeys.MadokamiUsername, ct),
            await settings.GetAsync(SettingKeys.MadokamiPassword, ct)));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("madokami")]
    public async Task<IActionResult> SetMadokami([FromBody] MadokamiSettings request, CancellationToken ct)
    {
        var username = string.IsNullOrWhiteSpace(request.Username) ? null : request.Username.Trim();
        var password = string.IsNullOrEmpty(request.Password) ? null : request.Password;
        var hadLogin = !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.MadokamiUsername, ct)) &&
                       !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.MadokamiPassword, ct));
        var values = new List<KeyValuePair<string, string?>>
        {
            new(SettingKeys.MadokamiUsername, username),
            new(SettingKeys.MadokamiPassword, password)
        };

        // The first login is the admin's sign they want the source. A source-order save before it
        // recorded it as off (it was off without a login), which would otherwise keep it off.
        if (!hadLogin && username is not null && password is not null)
        {
            var disabled = SourceAvailability.Parse(await settings.GetAsync(SettingKeys.SourcesDisabled, ct));
            if (disabled.RemoveAll(n => n.Equals(Maki.Sources.Madokami.MadokamiSource.SourceName, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                values.Add(new(SettingKeys.SourcesDisabled, string.Join(',', disabled)));
            }

            // What it was searched for without a login says nothing about what it has.
            await db.SourceSearchStates.IgnoreQueryFilters()
                .Where(s => s.SourceName == Maki.Sources.Madokami.MadokamiSource.SourceName).ExecuteDeleteAsync(ct);
        }

        await settings.SetManyAsync(values, ct);
        SeriesPageSharedCache.InvalidateSources();
        SeriesPageSharedCache.InvalidateSourcePriority();
        return Ok(new MadokamiSettings(username, password));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("madokami/test")]
    public async Task<IActionResult> TestMadokami([FromBody] MadokamiSettings request, CancellationToken ct)
    {
        var username = request.Username ?? await settings.GetAsync(SettingKeys.MadokamiUsername, ct);
        var password = request.Password ?? await settings.GetAsync(SettingKeys.MadokamiPassword, ct);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) || madokami is null)
        {
            return this.Fail(localizer, "error.settings.madokamiNotConfigured");
        }

        username = username.Trim();
        string? code;
        try
        {
            var status = await madokami.TestLoginAsync(username, password, ct);
            code = status switch
            {
                System.Net.HttpStatusCode.OK => null,
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => "error.settings.madokamiLoginRefused",
                _ => "error.settings.madokamiNoResponse"
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A proxy failure, a timeout or a rate-limit answer (RateLimitException) alike.
            logger.LogWarning(ex, "Could not reach Madokami");
            code = "error.settings.madokamiNoResponse";
        }

        await RecordTestAsync(ConnectionTestStore.Madokami, ConnectionTestStore.MadokamiFingerprint(username, password),
            code is null, code, null, ct);
        return code is null
            ? Ok(new { success = true })
            : StatusCode(StatusCodes.Status502BadGateway, new { success = false, code, error = localizer.Get(code) });
    }

    /// <param name="Url">The proxy, <c>http://host:port</c>; blank when none is set.</param>
    /// <param name="Sources">Names of the sources that go through it.</param>
    public record SourceProxySettings(string? Url, IReadOnlyList<string>? Sources);

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("source-proxy")]
    public async Task<IActionResult> GetSourceProxy(CancellationToken ct) =>
        Ok(ToSettings(SourceProxyConfig.Parse(await settings.GetAsync(SettingKeys.SourceProxy, ct))));

    /// <summary>
    /// Assignments for sources not registered right now (Suwayomi off, a custom source removed) are
    /// kept, the way <see cref="SetSourcePriority"/> keeps them, so turning the source back on finds
    /// its proxy where it left it.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("source-proxy")]
    public async Task<IActionResult> SetSourceProxy([FromBody] SourceProxySettings request, CancellationToken ct)
    {
        Uri? url = null;
        if (!string.IsNullOrWhiteSpace(request.Url) && (url = SourceProxyUrl.Parse(request.Url, out var error)) is null)
        {
            return this.Fail(localizer, error!);
        }

        var requested = (request.Sources ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unknown = requested
            .Where(name => sourceRegistry.Find(name) is null || name.StartsWith(SuwayomiSource.NamePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (unknown.Count > 0)
        {
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = string.Join(", ", unknown) });
        }

        // Clearing the URL also drops assignments of sources not registered now: the card cannot list
        // them, so keeping them would leave a proxy nobody can turn off.
        if (url is null && requested.Count > 0)
        {
            return this.Fail(localizer, "error.settings.sourceProxyInUse");
        }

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

    /// <param name="Source">The source whose site the proxy is tried against.</param>
    public record SourceProxyTestRequest(string? Url, string? Source);

    /// <summary>
    /// Tries the proxy against one source's site, asks whether it refuses private destinations, and
    /// for a source that needs FlareSolverr, has FlareSolverr try it too. A proxy that cannot be
    /// reached or refuses the site fails the test; the other two only add to a passing one.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("source-proxy/test")]
    public async Task<IActionResult> TestSourceProxy(
        [FromBody] SourceProxyTestRequest request, [FromServices] SourceProxyTester tester, CancellationToken ct)
    {
        var raw = string.IsNullOrWhiteSpace(request.Url)
            ? SourceProxyConfig.Parse(await settings.GetAsync(SettingKeys.SourceProxy, ct)).DefaultUrl
            : request.Url;
        if (SourceProxyUrl.Parse(raw, out var error) is not { } url)
        {
            return this.Fail(localizer, error!);
        }

        if (string.IsNullOrWhiteSpace(request.Source) || sourceRegistry.Find(request.Source) is not { } source ||
            source.Name.StartsWith(SuwayomiSource.NamePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return this.Fail(localizer, "error.settings.unknownSources", new { sources = request.Source ?? "" });
        }

        var result = await tester.TestAsync(url, source, ct);
        var failureKey = result.Failure switch
        {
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
        {
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                success = false,
                code = failureKey,
                error = localizer.Get(failureKey, args),
                detail = result.FlareSolverr?.Detail,
            });
        }

        return Ok(new { success = true, status = result.Status, allowsPrivate = result.AllowsPrivate, flareSolverr = result.FlareSolverr?.Ok });
    }

    private static SourceProxySettings ToSettings(SourceProxyConfig config) => new(
        config.DefaultUrl,
        config.Sources.Where(s => s.Value == SourceProxyConfig.DefaultId).Select(s => s.Key).Order(StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>The last Test result of each connection, only where the stored settings are still the ones tested.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("connection-tests")]
    public async Task<IActionResult> GetConnectionTests(CancellationToken ct) =>
        Ok(connectionTests is null ? [] : await connectionTests.CurrentAsync(ct));

    private async Task RecordTestAsync(string key, string fingerprint, bool ok, string? code, object? args, CancellationToken ct)
    {
        if (connectionTests is null)
        {
            return;
        }

        try
        {
            await connectionTests.RecordAsync(key, fingerprint, ok, code, args, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record the {Key} connection test result", key);
        }
    }

    [HttpGet("metadata")]
    public async Task<IActionResult> GetMetadata(CancellationToken ct)
    {
        var status = await mangaBakaDump.GetStatusAsync(ct);
        var progress = mangaBakaDump.Progress();
        return Ok(new MetadataSettingsResponse(status.Present, status.SizeBytes, status.RefreshedAt,
            !status.Present && !progress.Running && progress.LastError is not null));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("metadata/refresh")]
    public async Task<IActionResult> RefreshMetadataDump(CancellationToken ct)
    {
        // A trigger landing on a run in flight queues a whole second pass behind it rather than
        // being dropped, so an impatient click would re-download the dump it is already watching.
        if (mangaBakaDump.Progress().Running)
        {
            return Ok(new { started = false, alreadyRunning = true });
        }

        var scheduler = await schedulerFactory.GetScheduler(ct);
        await scheduler.TriggerJob(MangaBakaDumpRefreshJob.Key, ct);
        return Ok(new { started = true, alreadyRunning = false });
    }

    /// <summary>
    /// Live progress of the dump refresh. The UI otherwise learns about it from the hub's
    /// <c>dumpProgress</c> push; this is what a page opened mid-download reads to catch up, and
    /// the fallback for a client whose hub connection dropped during one.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("metadata/dump-progress")]
    public IActionResult GetMetadataDumpProgress() => Ok(mangaBakaDump.Progress());

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("updates")]
    public async Task<IActionResult> GetUpdates(CancellationToken ct) => Ok(new UpdateSettings(
        await settings.GetAsync(SettingKeys.UpdatesCheckForUpdates, ct) != "false"));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("updates")]
    public async Task<IActionResult> SetUpdates([FromBody] UpdateSettings request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.UpdatesCheckForUpdates, request.CheckForUpdates ? "true" : "false", ct);
        return Ok(request);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("updates/check")]
    public async Task<IActionResult> CheckForUpdatesNow(CancellationToken ct) =>
        await updateCheck.CheckAsync(ct) is { } status
            ? Ok(status)
            : this.BadGateway(localizer, "error.updates.checkFailed");

    public record RecommendationIndexResponse(
        bool ModelPresent, bool DumpPresent, int VectorCount, int? RecommendableTotal,
        bool Running, string Phase, int Embedded, int Scanned,
        DateTime? StartedAt, DateTime? FinishedAt, int LastEmbedded, string? LastError,
        int? EstimatedSecondsRemaining, bool PrebuiltEnabled, 
        DateTime? PrebuiltInstalledAt, string EmbeddingModel, 
        bool UseFullDump, bool ModelSwitching, string? ModelSwitchError);

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations")]
    public async Task<IActionResult> GetRecommendationIndex(CancellationToken ct)
    {
        var snap = embeddingStatus.Snapshot();
        var dumpPresent = (await mangaBakaDump.GetStatusAsync(ct)).Present;

        // The recommendable total needs a full-table count over the dump. It fills in on the status
        // object in the background so this response never waits on it.
        var total = snap.RecommendableTotal;
        if (total is null && !snap.Running && dumpPresent)
        {
            embeddingIndexer.WarmRecommendableTotal();
        }

        var prebuiltEnabled = await prebuiltIndex.IsEnabledAsync(ct);
        var prebuiltInstalledAt =
            DateTime.TryParse(
                await settings.GetAsync(SettingKeys.RecommendationsPrebuiltGeneratedAt, ct),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var installedAt)
                ? installedAt
                : (DateTime?)null;

        return Ok(new RecommendationIndexResponse(
            embeddingModel.IsPresent(), dumpPresent, embeddingStore.Count(), total,
            snap.Running, snap.Phase, snap.Embedded, snap.Scanned,
            snap.StartedAt, snap.FinishedAt, snap.LastEmbedded, InstallReason(snap.LastError),
            snap.EstimatedSecondsRemaining, prebuiltEnabled, prebuiltInstalledAt,
            modelSwitcher.CurrentModel,
            string.Equals(await settings.GetAsync(SettingKeys.MangaBakaUseFullDump, ct), "true", StringComparison.OrdinalIgnoreCase),
            modelSwitcher.Switching, InstallReason(modelSwitcher.LastError, modelSwitcher.LastErrorArgs)));
    }

    public record PrebuiltIndexRequest(bool Enabled);

    /// <summary>
    /// Toggles automatic installation of the published prebuilt index. On by default: the vectors
    /// are derived from the public MangaBaka dump, so downloading them is byte-for-byte equivalent
    /// to spending ~an hour of local CPU.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/prebuilt")]
    public async Task<IActionResult> SetPrebuiltIndexEnabled(
        [FromBody] PrebuiltIndexRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsPrebuiltEnabled, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    public record TasteWeightingRequest(bool Enabled);

    /// <summary>
    /// Whether recommendation seeds a user never rated are weighted by how much of the series they
    /// actually read. On by default. Read per request, so this takes effect on the next uncached
    /// pool rather than needing a restart.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/taste-weighting")]
    public async Task<IActionResult> GetTasteWeighting(CancellationToken ct) =>
        Ok(new TasteWeightingRequest(
            !string.Equals(
                await settings.GetAsync(SettingKeys.RecommendationsTasteWeighting, ct),
                "false",
                StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Turns behavioural seed weighting off, restoring the rating-only weighting that predates it.
    /// Exists as an endpoint rather than a hand-edited row because a kill-switch nobody can reach is
    /// not a kill-switch; there is no UI for it, since it is a deployment-level escape hatch and not
    /// a taste preference.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/taste-weighting")]
    public async Task<IActionResult> SetTasteWeighting(
        [FromBody] TasteWeightingRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsTasteWeighting, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    public record CoGraphRequest(bool Enabled);

    public record CoGraphStatus(
        bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);

    /// <summary>
    /// Whether recommendations may use the co-recommendation graph — the AniList/MyAnimeList
    /// "readers of X also read Y" pairs — on top of the semantic score, and whether the artifact
    /// it needs is actually here. On by default, and moot unless <c>reco-edges.db</c> is installed.
    /// <para>
    /// The pair count is halved out of <see cref="PairGraphIndex.EdgeCount"/>: the index
    /// materializes both directions, so its edge array is twice the row count of the file.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/co-graph")]
    public async Task<IActionResult> GetCoGraph(CancellationToken ct)
    {
        var enabled = !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsCoGraph, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

        var graph = await recoGraphCache.GetAsync(ct);
        return Ok(new CoGraphStatus(
            enabled,
            graph is not null,
            graph?.Count ?? 0,
            (graph?.EdgeCount ?? 0) / 2,
            graph?.GeneratedAt));
    }

    public record CoReadStatus(
        bool Enabled, bool Installed, int SeriesCount, int PairCount, DateTime? GeneratedAt);

    /// <summary>
    /// Whether recommendations may use the co-read graph — what AniList readers actually finished
    /// alongside each other — and whether the artifact it needs is here. On by default. Its own
    /// endpoint rather than a field on the co-recommendation one, because the two artifacts install
    /// independently and an instance can easily have one and not the other.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/co-read")]
    public async Task<IActionResult> GetCoRead(CancellationToken ct)
    {
        var enabled = !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsCoRead, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

        var graph = await coReadCache.GetAsync(ct);
        return Ok(new CoReadStatus(
            enabled,
            graph is not null,
            graph?.Count ?? 0,
            (graph?.EdgeCount ?? 0) / 2,
            graph?.GeneratedAt));
    }

    /// <summary>
    /// Turns the co-read channel off, leaving the co-recommendation one alone. Takes effect on the
    /// next uncached pool, since the flag is part of the cache key.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/co-read")]
    public async Task<IActionResult> SetCoRead(
        [FromBody] CoGraphRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsCoRead, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>
    /// Downloads the co-read graph now, ignoring the "is it newer" check but not the compatibility
    /// or safety ones. Runs inline so the UI can report exactly why an install was skipped.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/co-read/download")]
    public async Task<IActionResult> DownloadCoRead(CancellationToken ct)
    {
        var result = await coReadInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), pairCount = result.PairCount });
    }

    public record EaseStatus(bool Enabled, bool Installed, int SeedCount, int WeightCount, DateTime? GeneratedAt);

    /// <summary>
    /// Whether personal recommendations may use the EASE table (what readers who finished one series
    /// also finished, fitted on AniList reading lists) and whether the artifact is here. On by
    /// default, own endpoint like co-read's, and no UI, same as the other crowd switches.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/ease")]
    public async Task<IActionResult> GetEase(CancellationToken ct)
    {
        var enabled = !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsEase, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

        var table = enabled ? await easeCache.GetAsync(ct) : null;
        return Ok(new EaseStatus(
            enabled,
            table is not null || (!enabled && easeCache.HasArtifact),
            table?.Count ?? 0,
            table?.WeightCount ?? 0,
            table?.GeneratedAt));
    }

    /// <summary>
    /// Turns the EASE channel off, leaving every other channel alone. Takes effect on the next
    /// uncached pool, since the flag is part of the cache key; off also stops the download and,
    /// once the idle unload runs, frees the table.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/ease")]
    public async Task<IActionResult> SetEase(
        [FromBody] CoGraphRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsEase, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>
    /// Downloads the EASE table now, ignoring the freshness check but not the compatibility or
    /// safety ones. Runs inline so the caller sees exactly why an install was skipped.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/ease/download")]
    public async Task<IActionResult> DownloadEase(CancellationToken ct)
    {
        var result = await easeInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), weightCount = result.WeightCount });
    }

    public record ReaderCohortStatus(
        bool Enabled, bool Installed, int CohortCount, int ReaderCount, int SeriesCount,
        int CohortRowCount, DateTime? GeneratedAt);

    /// <summary>
    /// Whether the "readers like you" surfaces may use the reader cohorts, and whether the artifact
    /// they need is here. On by default. Its own endpoint for the same reason the other artifacts
    /// have one: they install independently and an instance can easily have some and not others.
    /// <para>
    /// Counts come off the loaded index rather than the file, because what decides anything is what
    /// survived loading — a cohort row naming a group the <c>cohort</c> table does not list is
    /// dropped, and reporting the file's own totals would overstate what the surfaces can see.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/reader-cohorts")]
    public async Task<IActionResult> GetReaderCohorts(CancellationToken ct)
    {
        var enabled = !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsReaderCohorts, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

        var index = await readerCohortCache.GetAsync(ct);
        return Ok(new ReaderCohortStatus(
            enabled,
            index is not null,
            index?.CohortCount ?? 0,
            index?.TotalReaders ?? 0,
            index?.Count ?? 0,
            index?.EntryCount ?? 0,
            index?.GeneratedAt));
    }

    /// <summary>
    /// Turns the reader-cohort surfaces off, leaving every other channel alone. An endpoint and no
    /// UI, same as the crowd switches: it switches a derivation off at the deployment level rather
    /// than expressing a taste.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/reader-cohorts")]
    public async Task<IActionResult> SetReaderCohorts(
        [FromBody] CoGraphRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsReaderCohorts, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>
    /// Downloads the reader cohorts now, ignoring the "is it newer" check but not the compatibility
    /// or safety ones. Runs inline so the UI can report exactly why an install was skipped.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/reader-cohorts/download")]
    public async Task<IActionResult> DownloadReaderCohorts(CancellationToken ct)
    {
        var result = await readerCohortInstaller.InstallAsync(force: true, ct);
        return Ok(new
        {
            installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), cohortItemCount = result.CohortItemCount,
        });
    }

    public record TasteVectorStatus(
        bool Enabled, bool Installed, int ItemCount, int Dimensions, DateTime? GeneratedAt);

    /// <summary>
    /// Whether recommendations may use the behavioural vectors - the item embeddings factorized out
    /// of real reading lists - and whether the artifact is here. On by default, own endpoint for the
    /// same reason co-read has one: the four artifacts install independently.
    ///
    /// <para>
    /// Coverage comes from the vector index rather than from the file, because that is the number
    /// that decides anything: the artifact carries a vector per AniList item, and what matters is
    /// how many of them survived the mapping onto rows this install actually indexes.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/taste-vectors")]
    public async Task<IActionResult> GetTasteVectors(CancellationToken ct)
    {
        var enabled = !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsTasteVectors, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

        // A status line must not build the whole index to render itself. When it is cold, start a
        // background build (unless embeddings are off) and report what is loaded now.
        var layer = vectorIndexCache.TryGetLoaded()?.Taste;
        if (layer is null && modelSwitcher.CurrentModel != EmbeddingModelProfile.OffKind)
        {
            vectorIndexCache.WarmInBackground();
        }

        var generatedAt =
            DateTime.TryParse(
                await settings.GetAsync(SettingKeys.RecommendationsTasteVectorsGeneratedAt, ct),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var installed)
                ? installed
                : (DateTime?)null;

        return Ok(new TasteVectorStatus(
            enabled, layer is not null, layer?.Covered ?? 0, layer?.Dimensions ?? 0, generatedAt));
    }

    /// <summary>
    /// Turns the behavioural channel off, leaving the two crowd graphs alone. Takes effect on the
    /// next uncached pool, since the flag is part of the cache key on both surfaces that use it.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/taste-vectors")]
    public async Task<IActionResult> SetTasteVectors(
        [FromBody] CoGraphRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsTasteVectors, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>
    /// Downloads the behavioural vectors now, ignoring the freshness check but not the compatibility
    /// or safety ones. Runs inline so the UI can report exactly why an install was skipped - which
    /// for this artifact includes the two refusals only it has: a build trained on a limited fold,
    /// and a file still carrying the per-user tables it was derived from.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/taste-vectors/download")]
    public async Task<IActionResult> DownloadTasteVectors(CancellationToken ct)
    {
        var result = await tasteVectorInstaller.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), itemCount = result.ItemCount });
    }

    /// <summary>
    /// Downloads the co-recommendation graph now, ignoring the "is it newer" check but not the
    /// compatibility ones. Runs inline rather than through the scheduler so the UI can report
    /// exactly why an install was skipped — and "no artifact has been published" is by far the
    /// most likely answer, which a silent no-op would leave looking like a broken button.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/co-graph/download")]
    public async Task<IActionResult> DownloadCoGraph(CancellationToken ct)
    {
        var result = await recoGraph.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), pairCount = result.PairCount });
    }

    /// <summary>
    /// Turns the co-recommendation channel off, restoring the purely content-based ranking that
    /// predates it. An endpoint and no UI, for the same reason
    /// <see cref="SetTasteWeighting"/> has none: it switches a derivation off at the deployment
    /// level rather than expressing a taste, and a kill-switch nobody can reach is not a
    /// kill-switch. Takes effect on the next uncached pool, since the flag is part of the cache key.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/co-graph")]
    public async Task<IActionResult> SetCoGraph(
        [FromBody] CoGraphRequest request, CancellationToken ct)
    {
        await settings.SetAsync(
            SettingKeys.RecommendationsCoGraph, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>
    /// Downloads the prebuilt index now, ignoring the "is it newer" check but not the
    /// compatibility ones. Runs inline rather than through the scheduler so the UI can report
    /// exactly why an install was skipped.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/prebuilt/download")]
    public async Task<IActionResult> DownloadPrebuiltIndex(CancellationToken ct)
    {
        if (embeddingStatus.Running)
        {
            return Ok(new { installed = false, reason = localizer.Get("install.embeddingModel.indexingRunning") });
        }

        var result = await prebuiltIndex.InstallAsync(force: true, ct);
        return Ok(new { installed = result.Installed, reason = InstallReason(result.Reason, result.ReasonArgs), rowCount = result.RowCount });
    }

    public record EmbeddingModelRequest(string Model);

    /// <summary>
    /// Switches the embedding model: "base" (the only selectable tier) or "off". Applies live — no
    /// restart, no local re-index: the switch runs in the background, downloading the model's files
    /// and its prebuilt index, and the setting is persisted by the switcher when the switch actually
    /// starts. Poll the recommendations status (<c>modelSwitching</c>) for progress. A no-op when
    /// already on that model.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/model")]
    public IActionResult SetEmbeddingModel([FromBody] EmbeddingModelRequest request)
    {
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

    /// <summary>
    /// Toggles downloading the larger "full" MangaBaka dump, which carries the MangaUpdates
    /// description the indexer prefers. Only useful on a machine that builds the index locally.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/fulldump")]
    public async Task<IActionResult> SetUseFullDump([FromBody] FullDumpRequest request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.MangaBakaUseFullDump, request.UseFullDump ? "true" : "false", ct);
        return Ok(new { request.UseFullDump });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/build")]
    public async Task<IActionResult> BuildRecommendationIndex(CancellationToken ct)
    {
        if (embeddingStatus.Running)
        {
            return Ok(new { started = false, message = localizer.Get("install.embeddingModel.indexingRunning") });
        }

        var scheduler = await schedulerFactory.GetScheduler(ct);
        var data = new JobDataMap { { EmbeddingIndexJob.ManualTriggerKey, true } };
        await scheduler.TriggerJob(EmbeddingIndexJob.Key, data, ct);
        return Ok(new { started = true });
    }

    public record ScrobbleSettings(
        string? AniListClientId, string? AniListClientSecret,
        string? MalClientId, string? MalClientSecret,
        string? MangaBakaToken,
        string? KitsuClientId, string? KitsuClientSecret, string? KitsuEmail, string? KitsuPassword,
        int IntervalMinutes, bool PlanToRead, string? LibraryIds,
        /// <summary>
        /// Whether the caller may edit the instance half. The client uses it to disable those fields
        /// rather than showing a non-admin inputs whose writes will be dropped.
        /// </summary>
        bool IsAdmin = false,
        /// <summary>
        /// Stands in for <c>KitsuPassword</c>, which is never sent back: a third-party password that
        /// is often reused would otherwise be readable by any of the caller's API keys.
        /// </summary>
        bool KitsuPasswordSet = false,
        /// <summary>Stands in for <c>MangaBakaToken</c>, which is never sent back, for the same reason.</summary>
        bool MangaBakaTokenSet = false,
        string? MangaUpdatesUsername = null,
        /// <summary>Never sent back, like <c>KitsuPassword</c>; <c>MangaUpdatesPasswordSet</c> stands in for it.</summary>
        string? MangaUpdatesPassword = null,
        bool MangaUpdatesPasswordSet = false,
        /// <summary>
        /// Stand in for the AniList and MAL client secrets, which are never sent back either. Always
        /// false for a non-admin, who gets none of the instance half.
        /// </summary>
        bool AniListClientSecretSet = false,
        bool MalClientSecretSet = false,
        /// <summary>
        /// Write only. The secrets to remove: any of <c>mangaBakaToken</c>, <c>kitsuPassword</c>,
        /// <c>mangaUpdatesPassword</c>, <c>aniListClientSecret</c>, <c>malClientSecret</c>. A secret sent as null or
        /// empty keeps the stored one, so a field typed in and erased again cannot wipe it; this is the only way
        /// to remove one.
        /// </summary>
        IReadOnlyList<string>? ClearSecrets = null,
        /// <summary>
        /// Read only: Kavita's library names by id, as of its last answer. Null for a non-admin, like the filter.
        /// </summary>
        IReadOnlyDictionary<string, string>? LibraryNames = null);

    /// <summary>
    /// What a save does with one secret: writes a new value, removes it when <see cref="ScrobbleSettings.ClearSecrets"/>
    /// names it, or leaves it alone.
    /// </summary>
    private static (bool Write, string? Value) SecretWrite(ScrobbleSettings request, string field, string? sent) =>
        !string.IsNullOrEmpty(sent) ? (true, (string?)sent)
        : request.ClearSecrets?.Contains(field, StringComparer.OrdinalIgnoreCase) == true ? (true, null)
        : (false, null);

    /// <summary>
    /// Both halves of the scrobble configuration in one response, because one card in the UI shows
    /// them together — but they are stored in different places and guarded differently.
    /// <para>
    /// The app registrations (AniList/MAL/Kitsu client id and secret), the tick interval and the Kavita
    /// library filter are per-instance and <b>admin-only</b>: they are returned as null to everybody
    /// else rather than masked, since a non-admin has no use for them and a masked secret is still a
    /// length disclosure. The MangaBaka token, the Kitsu account credentials and "add unread as
    /// plan-to-read" name a <em>person's</em> account on the remote site, so they come from the
    /// caller's own <c>UserSettings</c> and need only <c>UseTrackers</c>.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.UseTrackers)]
    [HttpGet("scrobble")]
    public async Task<IActionResult> GetScrobble(CancellationToken ct)
    {
        var mine = await userSettings.GetManyAsync(
            [
                SettingKeys.ScrobbleMangaBakaToken,
                SettingKeys.ScrobbleKitsuEmail,
                SettingKeys.ScrobbleKitsuPassword,
                SettingKeys.ScrobbleMangaUpdatesUsername,
                SettingKeys.ScrobbleMangaUpdatesPassword,
                SettingKeys.ScrobblePlanToRead,
            ],
            ct);

        var admin = currentUser.Has(MakiPermission.Admin);
        return Ok(new ScrobbleSettings(
            admin ? await settings.GetAsync(SettingKeys.ScrobbleAniListClientId, ct) : null,
            null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleMalClientId, ct) : null,
            null,
            null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleKitsuClientId, ct) : null,
            admin ? await settings.GetAsync(SettingKeys.ScrobbleKitsuClientSecret, ct) : null,
            mine.GetValueOrDefault(SettingKeys.ScrobbleKitsuEmail),
            null,
            int.TryParse(await settings.GetAsync(SettingKeys.ScrobbleIntervalMinutes, ct), out var m) && m >= 5
                ? m
                : Services.ScrobbleService.DefaultIntervalMinutes,
            mine.GetValueOrDefault(SettingKeys.ScrobblePlanToRead) == "true",
            admin ? await settings.GetAsync(SettingKeys.ScrobbleLibraryIds, ct) : null,
            IsAdmin: admin,
            KitsuPasswordSet: !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleKitsuPassword)),
            MangaBakaTokenSet: !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleMangaBakaToken)),
            MangaUpdatesUsername: mine.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesUsername),
            MangaUpdatesPasswordSet:
                !string.IsNullOrEmpty(mine.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesPassword)),
            AniListClientSecretSet:
                admin && !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.ScrobbleAniListClientSecret, ct)),
            MalClientSecretSet:
                admin && !string.IsNullOrEmpty(await settings.GetAsync(SettingKeys.ScrobbleMalClientSecret, ct)),
            LibraryNames: admin ? await KavitaLibraryNamesAsync(ct) : null));
    }

    [Authorize(Policy = Policies.UseTrackers)]
    [HttpPut("scrobble")]
    public async Task<IActionResult> SetScrobble([FromBody] ScrobbleSettings request, CancellationToken ct)
    {
        // The caller's own remote accounts, always writable.
        if (SecretWrite(request, "mangaBakaToken", Pasted(request.MangaBakaToken)) is (true, var mangaBakaToken))
        {
            var before = await userSettings.GetAsync(SettingKeys.ScrobbleMangaBakaToken, ct);
            await userSettings.SetAsync(SettingKeys.ScrobbleMangaBakaToken, mangaBakaToken, ct);
            if ((mangaBakaToken ?? "") != (before ?? ""))
            {
                // Another token is usually the same account's.
                if (string.IsNullOrWhiteSpace(mangaBakaToken))
                {
                    await TrackerProgressImportService.ForgetPushesAsync(db, currentUser.UserId, "mangabaka", ct);
                }

                mangaBaka?.Forget(currentUser.UserId);
                await ForgetMangaListAsync("mangabaka", ct, mangaBakaToken);
            }
        }

        await SaveKitsuCredentialsAsync(request, ct);
        await SaveMangaUpdatesCredentialsAsync(request, ct);

        await userSettings.SetAsync(
            SettingKeys.ScrobblePlanToRead, request.PlanToRead ? "true" : "false", ct);

        // The instance half is silently ignored for a non-admin rather than rejected: the client sends
        // the whole DTO back, and failing the request would stop a reader-only account from saving
        // their own Kitsu password just because nulls came along for the ride.
        if (!currentUser.Has(MakiPermission.Admin))
        {
            return await GetScrobble(ct);
        }

        await settings.SetAsync(SettingKeys.ScrobbleAniListClientId, Pasted(request.AniListClientId), ct);
        await settings.SetAsync(SettingKeys.ScrobbleMalClientId, Pasted(request.MalClientId), ct);
        // GET never returns the secrets, so an empty one leaves the stored one as it is.
        if (SecretWrite(request, "aniListClientSecret", Pasted(request.AniListClientSecret)) is (true, var aniListSecret))
        {
            await settings.SetAsync(SettingKeys.ScrobbleAniListClientSecret, aniListSecret, ct);
        }

        if (SecretWrite(request, "malClientSecret", Pasted(request.MalClientSecret)) is (true, var malSecret))
        {
            await settings.SetAsync(SettingKeys.ScrobbleMalClientSecret, malSecret, ct);
        }

        // Per Kitsu API documentation, Client ID and Secret is not yet implemented and these temp values should be used.
        await settings.SetAsync(SettingKeys.ScrobbleKitsuClientId, "dd031b32d2f56c990b1425efe6c42ad847e7fe3ab46bf1299f05ecd856bdb7dd", ct);
        await settings.SetAsync(SettingKeys.ScrobbleKitsuClientSecret, "54d7307928f63414defd96399fc31ba847961ceaecef3a5fd93144e960c0e151", ct);
        await settings.SetAsync(SettingKeys.ScrobbleIntervalMinutes,
            Math.Max(request.IntervalMinutes, 5).ToString(), ct);

        await settings.SetAsync(SettingKeys.ScrobbleLibraryIds, request.LibraryIds, ct);
        return await GetScrobble(ct);
    }

    /// <summary>
    /// Null leaves the email as it is and an empty one clears it. The password follows <see cref="SecretWrite"/>:
    /// GET never returns it, so a client that did not touch the field sends nothing back. A real change of either
    /// drops the stored token and the tracker's in-memory state for this user, since both belong to the old account.
    /// </summary>
    private async Task SaveKitsuCredentialsAsync(ScrobbleSettings request, CancellationToken ct)
    {
        var stored = await userSettings.GetManyAsync(
            [SettingKeys.ScrobbleKitsuEmail, SettingKeys.ScrobbleKitsuPassword], ct);
        var changed = false;
        if (request.KitsuEmail is not null)
        {
            changed = request.KitsuEmail.Trim() != stored.GetValueOrDefault(SettingKeys.ScrobbleKitsuEmail, "").Trim();
            await userSettings.SetAsync(SettingKeys.ScrobbleKitsuEmail, request.KitsuEmail, ct);
            if (changed)
            {
                await TrackerProgressImportService.ForgetPushesAsync(db, currentUser.UserId, "kitsu", ct);
            }
        }

        if (SecretWrite(request, "kitsuPassword", request.KitsuPassword) is (true, var password))
        {
            changed |= (password ?? "") != stored.GetValueOrDefault(SettingKeys.ScrobbleKitsuPassword, "");
            await userSettings.SetAsync(SettingKeys.ScrobbleKitsuPassword, password, ct);
        }

        if (changed)
        {
            if (scrobbleTokens is not null)
            {
                await scrobbleTokens.DeleteAsync(currentUser.UserId, "kitsu", ct);
            }

            kitsu?.Forget(currentUser.UserId);
            await ForgetMangaListAsync("kitsu", ct,
                await userSettings.GetAsync(SettingKeys.ScrobbleKitsuEmail, ct),
                await userSettings.GetAsync(SettingKeys.ScrobbleKitsuPassword, ct));
        }
    }

    /// <summary>
    /// Null leaves the username as it is, an empty string clears it; the password follows <see cref="SecretWrite"/>.
    /// A real change also drops the stored session token and the tracker's in-memory state for this user, since
    /// both belong to the old account.
    /// </summary>
    private async Task SaveMangaUpdatesCredentialsAsync(ScrobbleSettings request, CancellationToken ct)
    {
        var passwordWrite = SecretWrite(request, "mangaUpdatesPassword", request.MangaUpdatesPassword);
        if (request.MangaUpdatesUsername is null && !passwordWrite.Write)
        {
            return;
        }

        var stored = await userSettings.GetManyAsync(
            [SettingKeys.ScrobbleMangaUpdatesUsername, SettingKeys.ScrobbleMangaUpdatesPassword], ct);
        var changed = false;

        if (request.MangaUpdatesUsername is not null)
        {
            changed = request.MangaUpdatesUsername !=
                stored.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesUsername, "");
            await userSettings.SetAsync(SettingKeys.ScrobbleMangaUpdatesUsername, request.MangaUpdatesUsername, ct);
            if (changed)
            {
                await TrackerProgressImportService.ForgetPushesAsync(db, currentUser.UserId, "mangaupdates", ct);
            }
        }

        if (passwordWrite is (true, var password))
        {
            changed |= (password ?? "") != stored.GetValueOrDefault(SettingKeys.ScrobbleMangaUpdatesPassword, "");
            await userSettings.SetAsync(SettingKeys.ScrobbleMangaUpdatesPassword, password, ct);
        }

        if (changed)
        {
            if (scrobbleTokens is not null)
            {
                await scrobbleTokens.DeleteAsync(currentUser.UserId, "mangaupdates", ct);
            }

            mangaUpdates?.Forget(currentUser.UserId);
            await ForgetMangaListAsync("mangaupdates", ct,
                await userSettings.GetAsync(SettingKeys.ScrobbleMangaUpdatesUsername, ct),
                await userSettings.GetAsync(SettingKeys.ScrobbleMangaUpdatesPassword, ct));
        }
    }

    /// <summary>
    /// The stored manga list belongs to the account these details used to open. Clearing a detail is how
    /// a reader unlinks these trackers, so that also switches the list off. New ones are read on the next tick.
    /// </summary>
    private Task ForgetMangaListAsync(string service, CancellationToken ct, params string?[] details) =>
        MangaListSignalService.ForgetAsync(
            db, currentUser.UserId, service, optOut: details.Any(string.IsNullOrWhiteSpace), ct);

    public record ImportListSettings(bool Enabled, int IntervalMinutes);

    /// <summary>
    /// The instance half of import lists: the scheduled pass's switch and interval. Each user's own
    /// list settings live under <c>api/v1/importlists</c>.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("importlists")]
    public async Task<IActionResult> GetImportLists(CancellationToken ct) => Ok(new ImportListSettings(
        await settings.GetAsync(SettingKeys.ImportListEnabled, ct) != "false",
        int.TryParse(await settings.GetAsync(SettingKeys.ImportListIntervalMinutes, ct), out var m)
            && m >= ImportListService.MinIntervalMinutes
            ? m
            : ImportListService.DefaultIntervalMinutes));

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("importlists")]
    public async Task<IActionResult> SetImportLists([FromBody] ImportListSettings request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.ImportListEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.ImportListIntervalMinutes,
            Math.Max(request.IntervalMinutes, ImportListService.MinIntervalMinutes)
                .ToString(CultureInfo.InvariantCulture), ct);
        return await GetImportLists(ct);
    }

    /// <summary>
    /// The <c>auth.*</c> settings. Applied at startup — the session cookie's Secure flag, HSTS, the
    /// trusted-proxy list and the lockout thresholds all configure objects the host builds once — so
    /// a change here takes effect on restart, and the UI says so.
    /// </summary>
    // Read through the same clamp startup applies, so a stored value from before the bounds existed
    // shows as what is actually in effect rather than failing validation on the next save.
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("security")]
    public async Task<IActionResult> GetSecurity(CancellationToken ct) => Ok(new SecuritySettings(
        await settings.GetAsync(SettingKeys.AuthRequireHttps, ct) == "true",
        await settings.GetAsync(SettingKeys.AuthTrustedProxies, ct) ?? string.Empty,
        AuthRuntimeOptions.LockoutMaxAttemptsFrom(await settings.GetAsync(SettingKeys.AuthLockoutMaxAttempts, ct)),
        AuthRuntimeOptions.LockoutMinutesFrom(await settings.GetAsync(SettingKeys.AuthLockoutMinutes, ct)),
        AuthRuntimeOptions.SessionDaysFrom(await settings.GetAsync(SettingKeys.AuthSessionDays, ct))));

    // Session cookie only: lockout and the trusted-proxy list outlive revoking a leaked admin key.
    [Authorize(Policy = Policies.Admin)]
    [CookieSessionOnly]
    [HttpPut("security")]
    public async Task<IActionResult> SetSecurity([FromBody] SecuritySettings request, CancellationToken ct)
    {
        foreach (var entry in (request.TrustedProxies ?? string.Empty)
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Validated on save rather than silently ignored at startup: a typo here means forwarded
            // headers are quietly dropped, which shows up much later as every audit-log entry and
            // every rate-limit bucket carrying the proxy's address instead of the client's.
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out _, out _))
            {
                return this.Fail(localizer, "error.settings.trustedProxyInvalid", new { entry });
            }
        }

        // Zero is meaningful (lockout off), so that range starts at zero rather than at one.
        if (request.LockoutMaxAttempts is < 0 or > AuthRuntimeOptions.MaxLockoutMaxAttempts)
        {
            return this.Fail(localizer, "error.settings.lockoutMaxAttemptsRange",
                new { min = 0, max = AuthRuntimeOptions.MaxLockoutMaxAttempts });
        }

        if (request.LockoutMinutes is < 1 or > AuthRuntimeOptions.MaxLockoutMinutes)
        {
            return this.Fail(localizer, "error.settings.lockoutMinutesRange",
                new { min = 1, max = AuthRuntimeOptions.MaxLockoutMinutes });
        }

        if (request.SessionDays is < 1 or > AuthRuntimeOptions.MaxSessionDays)
        {
            return this.Fail(localizer, "error.settings.sessionDaysRange",
                new { min = 1, max = AuthRuntimeOptions.MaxSessionDays });
        }

        await settings.SetAsync(SettingKeys.AuthRequireHttps, request.RequireHttps ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.AuthTrustedProxies, request.TrustedProxies, ct);
        await settings.SetAsync(SettingKeys.AuthLockoutMaxAttempts, request.LockoutMaxAttempts.ToString(), ct);
        await settings.SetAsync(SettingKeys.AuthLockoutMinutes, request.LockoutMinutes.ToString(), ct);
        await settings.SetAsync(SettingKeys.AuthSessionDays, request.SessionDays.ToString(), ct);

        return await GetSecurity(ct);
    }

    /// <summary>
    /// The <c>auth.oidc*</c> settings. Applied at startup for the same reason the rest of
    /// <c>auth.*</c> is: the OpenID Connect handler is built once and fetches the provider's
    /// discovery document on first use.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("oidc")]
    public async Task<IActionResult> GetOidc(CancellationToken ct)
    {
        // One query against the shared key list, rather than a local copy of it read a key at a
        // time. Both halves matter: OidcRuntimeOptions.Keys is named once precisely so the readers
        // cannot drift apart when a key is added, and SettingsService opens a fresh scope and
        // DbContext per key — eleven of each for one settings card.
        var values = await db.AppConfig
            .AsNoTracking()
            .Where(c => OidcRuntimeOptions.Keys.Contains(c.Key))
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
    [Authorize(Policy = Policies.Admin)]
    [CookieSessionOnly]
    [HttpPut("oidc")]
    public async Task<IActionResult> SetOidc([FromBody] OidcSettings request, CancellationToken ct)
    {
        var authority = (request.Authority ?? string.Empty).Trim().TrimEnd('/');

        // Validated on save rather than at startup, where a typo means the login button leads to a
        // discovery failure the user cannot read and the admin cannot see.
        if (authority.Length > 0 &&
            !(Uri.TryCreate(authority, UriKind.Absolute, out var issuer) &&
              (issuer.Scheme == Uri.UriSchemeHttp || issuer.Scheme == Uri.UriSchemeHttps)))
        {
            return this.Fail(localizer, "error.settings.issuerUrlInvalid");
        }

        if (request.Enabled && (authority.Length == 0 || string.IsNullOrWhiteSpace(request.ClientId)))
        {
            return this.Fail(localizer, "error.settings.ssoNeedsIssuerAndClientId");
        }

        await settings.SetAsync(SettingKeys.AuthOidcEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.AuthOidcAuthority, authority, ct);
        await settings.SetAsync(SettingKeys.AuthOidcClientId, (request.ClientId ?? string.Empty).Trim(), ct);
        await settings.SetAsync(SettingKeys.AuthOidcClientSecret, Pasted(request.ClientSecret), ct);
        // A blank row is deleted and reads back as the default scopes, so a cleared field is kept as the one
        // scope every sign-in asks for anyway.
        await settings.SetAsync(SettingKeys.AuthOidcScopes, request.Scopes?.Trim() is "" ? "openid" : request.Scopes, ct);
        await settings.SetAsync(SettingKeys.AuthOidcDisplayName, request.DisplayName, ct);
        await settings.SetAsync(SettingKeys.AuthOidcOnly, request.OidcOnly ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.AuthOidcAutoProvision, request.AutoProvision ? "true" : "false", ct);
        await settings.SetAsync(SettingKeys.AuthOidcUsernameClaim, request.UsernameClaim, ct);
        await settings.SetAsync(SettingKeys.AuthOidcAdminClaim, request.AdminClaim, ct);
        await settings.SetAsync(SettingKeys.AuthOidcPermissionClaim, request.PermissionClaim, ct);

        return await GetOidc(ct);
    }
}
