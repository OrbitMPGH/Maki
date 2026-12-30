using Maki.Core.Naming;

namespace Maki.Core.Configuration;

/// <summary>Access to the key/value settings store (implemented over the DB in Maki.Api).</summary>
public interface IAppSettings
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string? value, CancellationToken ct = default);

    /// <summary>
    /// Writes several keys. The database store writes them in one transaction; this fallback writes them in order, so a
    /// caller lists the key that makes the others take effect last.
    /// </summary>
    async Task SetManyAsync(IReadOnlyList<KeyValuePair<string, string?>> values, CancellationToken ct = default)
    {
        foreach (var (key, value) in values)
        {
            await SetAsync(key, value, ct);
        }
    }
}

public static class SettingKeys
{
    public const string FlareSolverrUrl = "flaresolverr.url";

    /// <summary>
    /// JSON <c>{"proxies": [{"id", "url"}], "sources": {name: proxyId}}</c>: the proxy chosen sources
    /// go through (browser, FlareSolverr and Maki's own requests alike). Read through
    /// <c>SourceProxyResolver</c>, never parsed at the call site.
    /// </summary>
    public const string SourceProxy = "sources.proxy";

    /// <summary>
    /// Optional Chromium <c>--host-resolver-rules</c> for the MangaFire headless browser, e.g.
    /// "MAP mangafire.to 188.114.96.1". Only needed where the Maki host can't resolve the site's
    /// DNS itself (some dev machines); unset in normal deployments, which resolve normally.
    /// </summary>
    public const string MangaFireBrowserHostResolverRules = "mangafire.browserhostresolverrules";
    public const string MangaBakaDumpSha1 = "mangabaka.dumpsha1";
    public const string MangaBakaDumpRefreshedAt = "mangabaka.dumprefreshedat";

    /// <summary>
    /// "true" → download the larger "full" MangaBaka dump (~4.6 GB vs ~3.5 GB) that carries each
    /// source's raw response, including the MangaUpdates description the embedding indexer prefers.
    /// Default off: only a machine that *builds* the embedding index locally benefits; users who
    /// download the prebuilt index never need it.
    /// </summary>
    public const string MangaBakaUseFullDump = "mangabaka.usefulldump";
    /// <summary>Which indexer backend searches: an <c>IndexerBackends.Key</c>; unset reads as Prowlarr.</summary>
    public const string IndexerBackend = "indexer.backend";
    public const string ProwlarrUrl = "prowlarr.url";
    public const string ProwlarrApiKey = "prowlarr.apikey";
    /// <summary>CSV of Prowlarr indexer ids to search; empty/unset = all indexers.</summary>
    public const string ProwlarrIndexerIds = "prowlarr.indexerids";
    /// <summary>CSV of Torznab category ids to search; empty/unset = all categories.</summary>
    public const string ProwlarrCategories = "prowlarr.categories";
    public const string JackettUrl = "jackett.url";
    public const string JackettApiKey = "jackett.apikey";
    /// <summary>CSV of Jackett indexer ids (<c>nyaasi</c>); empty/unset = all configured indexers.</summary>
    public const string JackettIndexerIds = "jackett.indexerids";
    /// <summary>CSV of Torznab category ids to search; empty/unset = all categories.</summary>
    public const string JackettCategories = "jackett.categories";
    /// <summary>Which driver talks to the download client: a <c>TorrentClientKinds.Key</c>; unset reads as qBittorrent.</summary>
    public const string DownloadClientKind = "downloadclient.kind";
    public const string DownloadClientUrl = "downloadclient.url";
    public const string DownloadClientUsername = "downloadclient.username";
    public const string DownloadClientPassword = "downloadclient.password";
    /// <summary>The category, label or tag that marks a torrent as Maki's.</summary>
    public const string DownloadClientLabel = "downloadclient.label";
    /// <summary>Client-side download path prefix (e.g. "/downloads" in Docker) rewritten to...</summary>
    public const string DownloadClientPathMapFrom = "downloadclient.pathmapfrom";
    /// <summary>...the path Maki can actually read (e.g. @"Z:\downloads"). Empty = no rewrite.</summary>
    public const string DownloadClientPathMapTo = "downloadclient.pathmapto";
    /// <summary>When Maki removes a torrent from the client: <c>never</c> (unset), <c>afterimport</c> or <c>afterseeding</c>.</summary>
    public const string DownloadClientRemoveCompleted = "downloadclient.removecompleted";
    /// <summary>Seed ratio target for <c>afterseeding</c>, invariant decimal; unset means no ratio target.</summary>
    public const string DownloadClientSeedRatio = "downloadclient.seedratio";
    /// <summary>Seed time target in minutes for <c>afterseeding</c>; unset means no time target.</summary>
    public const string DownloadClientSeedMinutes = "downloadclient.seedminutes";
    /// <summary>
    /// Hours a downloading torrent may go without progress, or without a connected seed or peer, before
    /// its row fails as stalled. Unset is <c>CompletedDownloadJob.DefaultStallHours</c>, 0 turns it off.
    /// </summary>
    public const string DownloadClientStallHours = "downloadclient.stallhours";
    /// <summary>"false" keeps the downloaded files when a torrent is removed; unset or "true" deletes them.</summary>
    public const string DownloadClientRemoveData = "downloadclient.removedata";
    public const string KavitaUrl = "kavita.url";
    public const string KavitaApiKey = "kavita.apikey";
    public const string KavitaPathMapFrom = "kavita.pathmapfrom";
    public const string KavitaPathMapTo = "kavita.pathmapto";

    /// <summary>
    /// Which Maki user Kavita's reading progress belongs to. Kavita is one external server reached
    /// with one API key, so everything it reports is one person's reading — there is no way to tell
    /// two Kavita users apart from here. Naming the owner is what keeps the whole adopt/merge/
    /// zero-delta chain in <c>ReadingProgressService</c> intact: the Kavita pass, the read-status
    /// import, the per-chapter external sync and the push-back all act as that one user.
    /// <para>
    /// Unset means "the lowest-numbered enabled admin", so an upgrade needs no configuration and a
    /// single-user install behaves exactly as before. <c>reader.pushtokavita</c> is honoured only for
    /// this user.
    /// </para>
    /// </summary>
    public const string KavitaUserId = "kavita.userid";

    /// <summary>Suwayomi base URL including any <c>server.webUISubpath</c>. Unset means the integration is off.</summary>
    public const string SuwayomiUrl = "suwayomi.url";
    /// <summary><c>none</c>, <c>basic</c> or <c>uilogin</c>; see <c>SuwayomiAuthMode</c>.</summary>
    public const string SuwayomiAuthMode = "suwayomi.authmode";
    public const string SuwayomiUsername = "suwayomi.username";
    public const string SuwayomiPassword = "suwayomi.password";

    /// <summary>The Madokami login, sent as HTTP Basic auth on every request to the site.</summary>
    public const string MadokamiUsername = "madokami.username";
    public const string MadokamiPassword = "madokami.password";
    /// <summary>
    /// JSON array of every source installed in Suwayomi at the last refresh (<c>SuwayomiStoredSource</c>).
    /// A snapshot, so the source registry is the same at startup whether Suwayomi is reachable or not.
    /// </summary>
    public const string SuwayomiSources = "suwayomi.sources";

    /// <summary>
    /// JSON array of custom source definitions (<c>CustomSourceDefinition</c>), written only through
    /// <c>CustomSourceStore</c>. Entries are kept verbatim, so one this build can't read survives.
    /// </summary>
    public const string CustomSources = "sources.custom";
    public const string CustomRepositories = "sources.customrepositories";

    /// <summary>"true" → new series default to MonitorNewItems.MainOnly (specials unmonitored).</summary>
    public const string MonitoringUnmonitorSpecials = "monitoring.unmonitorspecials";

    /// <summary>"true" → a newly listed chapter 0 is stamped Wanted off, whatever the series' mode.</summary>
    public const string MonitoringSkipChapterZero = "monitoring.skipchapterzero";

    /// <summary>
    /// The <see cref="Entities.NewChapterMonitorMode"/> a series added without an explicit mode starts
    /// with: All (unset), MainOnly or Smart. Read through <c>MonitorDefaults</c>.
    /// </summary>
    public const string MonitoringDefaultMode = "monitoring.defaultmode";

    /// <summary>
    /// "true" shows a blurred mosaic of Safe-rated covers behind the sign-in card, to anyone who can
    /// reach the page. Off unless set. Not under <c>auth.*</c>: it is read per request, no restart.
    /// </summary>
    public const string SignInCoverMosaic = "signin.covermosaic";

    /// <summary>
    /// "false" keeps the multi-user surfaces (Requests, reader pickers, leaderboard) on an instance
    /// with one account. On unless set. Ignored while more than one account is enabled.
    /// </summary>
    public const string SingleUserMode = "instance.singleusermode";

    /// <summary>
    /// "true" shows every account's login name to every user wherever no display name is set (shared
    /// notes, the leaderboard, metadata history). Off unless set: a login name is half of a password login.
    /// </summary>
    public const string LoginNamesVisible = "instance.loginnamesvisible";

    /// <summary>"true" deletes read chapter files for every series left on Default. Off unless set.</summary>
    public const string ReadFileCleanupEnabled = "cleanup.readfiles.enabled";

    /// <summary>Days after the last reader finished a chapter before its file goes. Default 7.</summary>
    public const string ReadFileCleanupDays = "cleanup.readfiles.days";

    /// <summary>"false" lets each reader's most recently finished chapter go too. Kept unless set.</summary>
    public const string ReadFileCleanupKeepLast = "cleanup.readfiles.keeplast";

    /// <summary>
    /// More new wanted chapters than this in one monitored refresh of a series are held back instead
    /// of queued. Default 5; 0 turns the hold off. A real release rarely drops that many at once, but
    /// a source that renumbers or backfills its list does, and every "new" row of that shape would
    /// otherwise download the whole series. Held chapters stay wanted, so "Search missing" gets them.
    /// </summary>
    public const string MonitoringBulkHoldThreshold = "monitoring.bulkholdthreshold";

    /// <summary>
    /// How far past a series' total chapters, or past the chapter before it, a source's chapter number may
    /// jump before the sync leaves it out (<c>StrayChapters</c>). Default 20; 0 keeps every chapter.
    /// </summary>
    public const string MonitoringStrayChapterLimit = "monitoring.straychapterlimit";

    /// <summary>
    /// "false" → refresh every series every 30 minutes, as before. On unless set: each series is
    /// checked on a tier picked from how recently it last had a new chapter (<c>RefreshSchedule</c>).
    /// </summary>
    public const string MonitoringAdaptiveRefresh = "monitoring.adaptiverefresh";

    /// <summary>
    /// "false" → don't rewrite ComicInfo.xml inside files Maki adopts from disk (torrent grabs,
    /// manual imports). Chapters Maki downloads itself from a source always get a fresh ComicInfo —
    /// that CBZ is built by Maki, not an existing file being modified. Default on.
    /// </summary>
    public const string LibraryWriteComicInfo = "library.writecomicinfo";

    /// <summary>
    /// One of <see cref="Naming.FolderNamingMode"/>'s values. Controls whether an imported
    /// series' on-disk folder is renamed to Maki's sanitized-title standard, and which folder
    /// name future chapter downloads for that series use. Unset = <see cref="Naming.FolderNamingMode.Default"/>.
    /// </summary>
    public const string LibraryFolderNamingMode = "library.foldernamingmode";

    /// <summary>
    /// Naming format for a series' on-disk folder — see <see cref="Naming.NamingFormatter"/>.
    /// Unset = <see cref="Naming.NamingDefaults.SeriesFolderFormat"/>. Only read where a folder
    /// name is being computed (add, import standardization, an explicit rename); the folder an
    /// existing series lives in is <c>Series.FolderName</c> and changing this never moves it.
    /// </summary>
    public const string LibrarySeriesFolderFormat = "library.seriesfolderformat";

    /// <summary>
    /// Naming format for a downloaded chapter's CBZ, without the extension — see
    /// <see cref="Naming.NamingFormatter"/>. Unset = <see cref="Naming.NamingDefaults.ChapterFormat"/>,
    /// which reproduces the names Maki hardcoded before this setting existed. Applies to files
    /// Maki downloads from a source; adopted files keep the name they arrived with.
    /// </summary>
    public const string LibraryChapterFormat = "library.chapterformat";

    /// <summary>
    /// Display title format for chapters in Komga, OPDS, and ComicInfo.xml, see
    /// <see cref="Naming.NamingFormatter.TryFormatDisplay"/>. Blank or unset means Automatic: each
    /// surface keeps its default behavior (with release-group junk filtered out). Never renames
    /// files or mutates <c>Chapter.Title</c>.
    /// </summary>
    public const string LibraryChapterTitleFormat = "library.chaptertitleformat";

    /// <summary>
    /// "false" → files Maki adopts from disk (a finished torrent, a manual queue import) keep the
    /// name they arrived with instead of being renamed to
    /// <see cref="LibraryChapterFormat"/>. Default on.
    /// <para>
    /// The mirror of <see cref="LibraryFolderNamingMode"/> one level down: that one decides whether
    /// an imported series' folder is renamed, this one whether the files inside it are. Neither
    /// touches an explicit rename (<c>POST /series/{id}/rename</c>), where the plan is shown first,
    /// and neither applies to chapters Maki downloads itself — those files have no original name to
    /// keep.
    /// </para>
    /// </summary>
    public const string LibraryRenameImportedFiles = "library.renameimportedfiles";

    /// <summary>
    /// JSON object mapping a provider content rating to the <see cref="Entities.IncognitoMode"/> a
    /// newly added series of that rating starts at — see <see cref="IncognitoRatingRules"/>. Unset
    /// falls back to <see cref="IncognitoRatingRules.Default"/>; only the add path reads it.
    /// </summary>
    public const string LibraryIncognitoByRating = "library.incognitobyrating";

    /// <summary>
    /// "true" → after a poster is downloaded, also copy it into the series' library folder as
    /// <c>cover.jpg</c>. Default off: it's a courtesy write for other tools that read a folder
    /// directly (Komga, Kavita) rather than anything Maki itself consumes — <c>Series.CoverPath</c>
    /// and the reader always serve from the <c>MediaCoverDir</c> cache regardless of this setting.
    /// </summary>
    public const string LibraryWriteCoverToFolder = "library.writecovertofolder";

    /// <summary>"true" turns on the drop folder: <see cref="ImportDropFolderPath"/> is polled and comics that match one library series are imported into it.</summary>
    public const string ImportDropFolderEnabled = "import.dropfolder.enabled";

    /// <summary>The folder polled for comics to import. Admin-set, so it may be anywhere on the host.</summary>
    public const string ImportDropFolderPath = "import.dropfolder.path";

    /// <summary>Minutes between polls, 1 to 1440; unset is 5. A file is touched only once its size held across two polls.</summary>
    public const string ImportDropFolderIntervalMinutes = "import.dropfolder.intervalminutes";

    /// <summary>"move" moves matched comics into the series folder; anything else hardlinks or copies them per <see cref="DownloadUseHardlinks"/>.</summary>
    public const string ImportDropFolderPlacement = "import.dropfolder.placement";

    /// <summary>
    /// Comma-separated languages whose volume and chapter words the file name and release parsers
    /// read besides English ("fr,de"), see <see cref="Parsing.NameParsingProfile"/>. Unset reads
    /// English only, which is what every install parsed before the setting existed.
    /// </summary>
    public const string ParsingLanguages = "parsing.languages";

    /// <summary>
    /// The user's built-in-reader display defaults, as a <see cref="Reading.ReaderPrefsSpec"/> JSON
    /// blob. A series may override the whole spec through <c>UserSeriesState.ReaderPrefsJson</c>.
    /// </summary>
    public const string ReaderPrefs = "reader.prefs";

    /// <summary>
    /// "true" → after finishing a chapter in the built-in reader, also mark it read in Kavita.
    /// Default off. Only ever pushed for a series Kavita has actually reported (an adopted
    /// ReadingState row) — see ReadingProgressService for why an unmatched push double-counts.
    /// </summary>
    public const string ReaderPushToKavita = "reader.pushtokavita";

    /// <summary>
    /// "true" → listen to Kavita's realtime channel and mark chapters read here the moment they are
    /// finished in Kavita, instead of waiting for the next scrobble tick. Default off. Only acts for
    /// the Kavita-bound user, and Kavita only sends these events to admin accounts.
    /// </summary>
    public const string ReaderPullFromKavita = "reader.pullfromkavita";

    /// <summary>
    /// "true" turns on the background credit page scan (Settings > Library > Credit pages, admin only):
    /// every chapter's credit pages are found ahead of time, and the series page and Home start the
    /// search early. Anything else is off: readers who hide credit pages get them found when a chapter
    /// opens. The key name is from when the first reader request turned it on by itself.
    /// </summary>
    public const string CreditScanEnabled = "reader.creditscan.wanted";

    /// <summary>
    /// "true" turns on aggregator watermark removal (Settings > Library > Watermarks, admin only): a
    /// background scan learns each series' stamps and finds them on its pages, and pages are cleaned as
    /// they are served and before they are upscaled. Files on disk are never changed. Anything else is off.
    /// </summary>
    public const string WatermarkRemoval = "library.watermarks.remove";

    /// <summary>
    /// Which page "/" lands on: one of <see cref="StartPage"/>'s values. Applied client-side as a
    /// <em>replacing</em> redirect, so "/" stays a valid bookmark and the nav highlight and page
    /// title work off the real path with no special cases. Unset = <see cref="StartPage.Default"/>.
    /// <para>
    /// "discover" silently falls back to Home when the local MangaBaka database isn't installed.
    /// That fallback is load-bearing, not politeness: the app already redirects /discover → / when
    /// the database is missing, so a "/" that redirected to /discover unconditionally would bounce
    /// between the two forever.
    /// </para>
    /// </summary>
    public const string UiStartPage = "ui.startpage";

    /// <summary>
    /// Which Home sections are shown and in what order, as a <see cref="HomeLayoutSpec"/> JSON
    /// blob. Also carries whether Home exists at all — people who don't read in Maki can turn the
    /// page off and get the old Library-first app back. Unset = every section, shipping order, on.
    /// <para>
    /// Interacts with <see cref="UiStartPage"/>: "home" falls back to the library when Home is
    /// disabled, the same way "discover" falls back without the local MangaBaka database.
    /// </para>
    /// </summary>
    public const string UiHomeSections = "ui.homesections";

    /// <summary>
    /// How Discover's Browse tab is arranged, as a <see cref="DiscoverLayoutSpec"/> JSON blob: the
    /// built-in sections and the user's Discover rails, in their order. Unset = shipping order, all
    /// on, rails before Trending.
    /// </summary>
    public const string UiDiscoverSections = "ui.discoversections";

    /// <summary>
    /// What the progress bar on a library cover leads with: "downloads" (coloured download bar, read
    /// ring on the status disc), "reading" (reading drawn over the downloaded share of the bar), or
    /// "auto" (unset), which picks reading for someone who reads in Maki's own reader. See
    /// <c>CardProgress</c>.
    /// </summary>
    public const string UiCardProgress = "ui.cardprogress";

    /// <summary>
    /// How far a reader got with the Rewind Home offers around New Year, as JSON: the year, the page
    /// they closed it on, whether they reached the end and whether they put the card away. One row for
    /// the latest year. Not a setting anybody edits. See <c>RewindService</c>.
    /// </summary>
    public const string UiRewind = "ui.rewind";

    /// <summary>The years and months whose Rewind a reader played, as "2026,2026-11", so the shelf in Stats stops calling them new.</summary>
    public const string UiRewindPlayed = "ui.rewindplayed";

    /// <summary>
    /// The last month and year the inbox was told about, as JSON. Its own row, because the job writes it while
    /// the reader may be saving <see cref="UiRewindPlayed"/>. See <c>RewindReadyJob</c>.
    /// </summary>
    public const string UiRewindTold = "ui.rewindtold";

    /// <summary>
    /// Which supplementary rails the series page shows, as a <see cref="SeriesSectionsSpec"/> JSON
    /// blob. Unset = both on.
    /// <para>
    /// One key rather than a boolean per rail so a rail added later costs a property, not another
    /// settings row and another entry in <see cref="UserSettingKeys.Fixed"/>.
    /// </para>
    /// </summary>
    public const string UiSeriesSections = "ui.seriessections";

    /// <summary>
    /// How this person likes the chapter list drawn, as a <see cref="ChapterViewSpec"/> JSON blob.
    /// Unset = a plain list with every volume open and every chapter in it.
    /// </summary>
    public const string UiChapterView = "ui.chapterview";

    /// <summary>
    /// Which language the UI prefers series titles in: an ordered comma-separated list of codes
    /// ("ja,en"), matched against <see cref="Maki.Core.Entities.Series.AltTitles"/>. The pseudo-code
    /// <c>native</c> selects <see cref="Maki.Core.Entities.Series.OriginalTitle"/>, which has no
    /// language tag of its own. Unset = the provider's English title, which is the old behaviour.
    /// <para>
    /// Applied when building <c>SeriesDto</c> only. <see cref="Maki.Core.Entities.Series.Title"/>
    /// and <c>SortTitle</c> stay canonical, because the folder on disk and every file in it are
    /// named from them — one person's display preference must not rename another's library. The
    /// visible consequence is that a reader preferring Japanese sees Japanese titles sorted by the
    /// English sort key.
    /// </para>
    /// </summary>
    public const string UiTitleLanguage = "ui.titlelanguage";

    /// <summary>
    /// Per user: which language the interface itself is drawn in, as one BCP 47 code ("sv",
    /// "pt-BR"). Unset = follow the browser, which is what a fresh account gets.
    /// <para>
    /// The exact opposite of <see cref="UiTitleLanguage"/> sitting directly above, and the two are
    /// confused easily enough that it is worth saying here. That one is normalized but never
    /// validated, because any code a metadata provider might tag a title with is legal and an
    /// unknown one simply matches nothing. This one is validated against
    /// <see cref="Maki.Core.Localization.SupportedLanguages.All"/>, because a code with no message
    /// catalogue behind it renders every string in the app as an internal hash.
    /// </para>
    /// <para>
    /// They are also independent settings, not one preference: reading Japanese-titled manga in a
    /// Swedish interface is the ordinary case, not an edge one.
    /// </para>
    /// </summary>
    public const string UiLanguage = "ui.language";

    /// <summary>
    /// Instance-wide: the language to use when there is no user to ask. Three cases need it, and
    /// none of them has a reader attached — outbound Discord/webhook messages, whose recipient is a
    /// chat channel; requests from a caller who is not signed in; and an OPDS client that sends no
    /// <c>Accept-Language</c>. Unset = "en".
    /// <para>
    /// Not a default for <see cref="UiLanguage"/>. A user who has never chosen follows their own
    /// browser, which is a better guess about a person than an admin's choice about a deployment.
    /// </para>
    /// </summary>
    public const string UiDefaultLanguage = "ui.defaultlanguage";

    /// <summary>
    /// Per user: the state of the one-off notice telling someone Maki now ships translations.
    /// "pending" → show it, anything else (or unset) → don't.
    /// <para>
    /// Written as "pending" by the <c>LanguageAnnouncement</c> migration for every account that
    /// already existed when translations shipped, and never written again. A row is what makes the
    /// notice appear, so an account created afterwards has none and never sees it — which is the
    /// point, since somebody whose first Maki already spoke their language has nothing to be told.
    /// </para>
    /// </summary>
    public const string UiLanguageAnnouncement = "ui.languageannouncement";

    /// <summary>
    /// Per user: the one-off notice about separate background and accent choices, and the default
    /// moving from Night to Tinted black. Same lifecycle as <see cref="UiLanguageAnnouncement"/>,
    /// written as "pending" by the <c>AppearanceAnnouncement</c> migration.
    /// </summary>
    public const string UiAppearanceAnnouncement = "ui.appearanceannouncement";

    /// <summary>
    /// Per user: the one-off notice that Maki now looks for sources for series already in the library
    /// (<see cref="SourcesDiscovery"/>). Same lifecycle as <see cref="UiLanguageAnnouncement"/>,
    /// written as "pending" for admins only by the <c>SourceDiscoveryAnnouncement</c> migration.
    /// </summary>
    public const string UiSourceDiscoveryAnnouncement = "ui.sourcediscoveryannouncement";

    /// <summary>Per user: keyboard shortcut overrides as a JSON object (<c>ShortcutBindings</c>). Unset = defaults.</summary>
    public const string UiShortcuts = "ui.shortcuts";

    /// <summary>"true" → the first-time setup guide has been finished or skipped; don't show it again.</summary>
    public const string SetupCompleted = "setup.completed";

    /// <summary>
    /// Per user: the IANA time zone id their reading days are bucketed into ("Europe/Lisbon"), seeded
    /// from the browser on first load. Unset resolves to UTC.
    /// <para>
    /// Its own key rather than a field on <see cref="UserGamification"/>, because it is not a
    /// progress preference: it is the answer to "when does this person's day end", which anything
    /// day-shaped needs. Rewind currently takes a <c>utcOffsetMinutes</c> per request instead, which
    /// is fine for a year window and wrong for streaks — an offset captured at request time cannot
    /// produce a stable set of local dates for somebody who travels, or across a DST boundary.
    /// </para>
    /// </summary>
    public const string UserTimeZone = "user.timezone";

    /// <summary>
    /// Per user: whether the achievement, level and streak surfaces are shown, as a
    /// <see cref="ProgressSpec"/> JSON blob. Unset = on, streaks shown, not on the leaderboard.
    /// <para>
    /// Purely display. Progress is derived from <c>StatsEvents</c> every time it is asked for and is
    /// never materialized, so switching this off stores nothing and switching it back on recovers
    /// everything.
    /// </para>
    /// <para>
    /// The key string still reads "gamification" while the code around it says progress: the value is
    /// persisted in <c>UserSettings</c> rows, so renaming it would drop every user's stored preference
    /// back to the default. It stays until there is a data migration to move it.
    /// </para>
    /// </summary>
    public const string UserGamification = "user.gamification";

    /// <summary>Per user: "off" stops the "how is it so far?" prompts. Unset = on.</summary>
    public const string RatingPrompts = "ratings.prompts";

    /// <summary>Per user: "on" also asks at the end of each volume. Unset = off.</summary>
    public const string RatingPromptsVolumes = "ratings.prompts.volumes";

    /// <summary>Per user: "decimal" allows ratings like 7.8. Unset = whole numbers.</summary>
    public const string RatingPrecision = "ratings.precision";

    /// <summary>Per user: the rating breakdown categories as a JSON array (<c>RatingCategoryDefaults</c>). Unset = defaults.</summary>
    public const string RatingCategories = "ratings.categories";

    /// <summary>
    /// Per user: days without reading before a Reading series with unread chapters downloaded is
    /// put on hold. Unset = off.
    /// </summary>
    public const string ReadingAutoHoldDays = "reading.autohold.days";

    /// <summary>
    /// Per user: days without reading before a Reading series, or one the hold rule paused, is
    /// dropped. Unset = off.
    /// </summary>
    public const string ReadingAutoDropDays = "reading.autodrop.days";

    /// <summary>
    /// Per user: which in-app notifications they want, as an <see cref="Inbox.InboxPrefsSpec"/> JSON
    /// blob. Unset = every event type on except the ones that default off, toasts on.
    /// <para>
    /// Governs the in-app inbox only. The Discord/webhook connections have their own per-connection
    /// toggles on the <c>Notifications</c> rows and are instance-wide, so nothing here can affect them.
    /// </para>
    /// </summary>
    public const string NotificationsInbox = "notifications.inbox";

    /// <summary>
    /// Per user: which inbox event types also go out as Web Push, a JSON array of event type keys
    /// (see <see cref="Inbox.PushPrefs"/>). Unset = new chapters available and chapters downloaded.
    /// Only rows the inbox prefs already let through are pushed.
    /// </summary>
    public const string NotificationsPush = "notifications.push";

    /// <summary>
    /// The instance's VAPID key pair for Web Push, base64url, generated on first use. Instance-wide and
    /// in backups, so a restore keeps every browser's subscription working. The private key is
    /// credential material like the other plaintext secrets here.
    /// </summary>
    public const string PushVapidPublicKey = "push.vapid.publickey";

    /// <inheritdoc cref="PushVapidPublicKey"/>
    public const string PushVapidPrivateKey = "push.vapid.privatekey";

    /// <summary>
    /// Per user: the level they were last told they reached. Levels are derived arithmetic and are
    /// never stored (see <c>LevelMath</c>), so without somewhere to remember the last announcement
    /// there is nothing to diff a level-up against.
    /// <para>
    /// Seeded silently the first time a user's progress is evaluated. Raising a notification on that
    /// first pass would hand every existing account a level-up the moment the feature shipped.
    /// </para>
    /// </summary>
    public const string ProgressLastNotifiedLevel = "progress.lastnotifiedlevel";

    /// <summary>
    /// How many scraper chapter downloads run at once. The worker re-reads it every few seconds, so a
    /// change applies without a restart; lowering it retires workers after their current item.
    /// </summary>
    public const string DownloadConcurrentChapters = "download.concurrentchapters";

    /// <summary>
    /// Wall-clock cap on one scraper chapter download before the worker abandons it and marks it
    /// Failed (so the normal retry backoff picks it up). Default 120; 0 disables the cap. Re-read
    /// alongside <see cref="DownloadConcurrentChapters"/>, and applied to each item as it starts.
    /// <para>
    /// Exists because a worker held by an item that never finishes is indistinguishable from a dead
    /// queue: the row keeps an in-flight status so the orphan sweep sees it as owned and skips it,
    /// and with the pool sized at two, two such items stop the queue dispatching entirely — every
    /// other item sits on "Queued" with nothing wrong with it.
    /// </para>
    /// </summary>
    public const string DownloadItemTimeoutMinutes = "download.itemtimeoutminutes";

    /// <summary>
    /// JSON for the scraper download pause: an optional global pause and a set of paused source names,
    /// each with an optional resume time. Absent means nothing is paused. Owned by
    /// <c>DownloadPauseService</c>.
    /// </summary>
    public const string DownloadPause = "download.pause";

    /// <summary>
    /// "false" → import completed torrents by copying the CBZ files into the library. Default on:
    /// hardlink first, copy when the link can't be made (download folder and library on different
    /// volumes, or a filesystem without hardlink support), so the library and the still-seeding
    /// torrent share one copy of the bytes.
    /// <para>
    /// A hardlinked file is never rewritten afterwards — <see cref="LibraryWriteComicInfo"/> is
    /// ignored for it. The rewrite itself wouldn't corrupt the torrent (a new archive is built and
    /// swapped over the library's name, so the seeded data is untouched), but it would replace the
    /// shared file with a full second copy, which is the whole thing hardlinking avoids. Renames
    /// are fine: they move the directory entry, not the data.
    /// </para>
    /// </summary>
    public const string DownloadUseHardlinks = "download.usehardlinks";

    /// <summary>
    /// "quality" → series without their own <c>SourceOrderMode</c> try the best-scoring source first
    /// (<c>SourceOrderService</c>); anything else, including unset, keeps the manual priority order.
    /// </summary>
    public const string DownloadSourceOrder = "download.sourceorder";

    /// <summary>
    /// "true" → once auto-matching has linked a new series' sources, sample a few chapters from each
    /// of them (<c>SourceScoutService</c>) so the series starts with a measured source order. Off by
    /// default: it downloads pages from every linked source of every series added.
    /// </summary>
    public const string SourcesScoutOnMatch = "sources.scoutonmatch";

    /// <summary>
    /// Anything but "false" → <c>SourceDiscoveryJob</c> searches a few library series per source every
    /// half hour for sources they are not linked to yet. On by default. Off stops only the job; adding
    /// a series and Auto-match still search every source.
    /// </summary>
    public const string SourcesDiscovery = "sources.discovery";

    /// <summary>
    /// "true" → a new series looks for a volume release before anything is downloaded from its sources:
    /// the volume search runs once its sources are matched, a series with no files is eligible for it,
    /// and automatic source downloads wait while a release is pending or downloading
    /// (<c>VolumeFirstGate</c>). Off by default.
    /// </summary>
    public const string DownloadsVolumeFirst = "downloads.volumefirst";

    /// <summary>
    /// "true" → downloading the next chapters of a series, by hand, in bulk or by Smart Download, takes a volume
    /// a linked source hosts where it beats the chapters' own source (<c>VolumeSubstitution</c>). Off by default.
    /// </summary>
    public const string DownloadsVolumeSubstitution = "downloads.volumesubstitution";

    /// <summary>"true" turns on the daily automatic upgrade scan. A per-series manual scan ignores it.</summary>
    public const string UpgradesEnabled = "upgrades.enabled";

    /// <summary>Local hour (0..23) from which the daily upgrade scan may run. Default 4.</summary>
    public const string UpgradesScanHour = "upgrades.scanHour";

    /// <summary>Upgrades queued per UTC day across the library. Default 25; 0 means no cap.</summary>
    public const string UpgradesMaxPerDay = "upgrades.maxPerDay";

    /// <summary>Candidate probes one scan may spend. Default 50.</summary>
    public const string UpgradesMaxProbesPerRun = "upgrades.maxProbesPerRun";

    /// <summary>Days a file is left alone after it was added or last upgraded. Default 7.</summary>
    public const string UpgradesQuietPeriodDays = "upgrades.quietPeriodDays";

    /// <summary>Days a replaced file stays in <c>.maki-trash</c>. Default 14; 0 purges on the next housekeeping run.</summary>
    public const string UpgradesTrashRetentionDays = "upgrades.trashRetentionDays";

    /// <summary>Days a file the user deleted stays in the recycle bin (<c>.maki-trash/bin</c>). Default 14; 0 purges on the next housekeeping run.</summary>
    public const string RecycleBinRetentionDays = "library.recyclebindays";

    /// <summary>"webp" or "avif" converts the pages of new downloads and lets the library pass run. Unset is off.</summary>
    public const string PageConversionFormat = "library.pageconversion.format";

    /// <summary>"smallest", "compact", "balanced", "high" or "lossless". Unset is <c>PageConversionSettings.DefaultStop</c>.</summary>
    public const string PageConversionStop = "library.pageconversion.stop";

    /// <summary>"true" keeps PNG pages lossless at every stop. Unset is off.</summary>
    public const string PageConversionPngLossless = "library.pageconversion.pnglossless";

    /// <summary>
    /// The colour pages' target as a <c>PageTarget</c> name ("avif:balanced", "lossless"). Unset converts
    /// them like black-and-white pages, in <see cref="PageConversionFormat"/> at <see cref="PageConversionStop"/>.
    /// </summary>
    public const string PageConversionColour = "library.pageconversion.colour";

    /// <summary>
    /// A height in pixels: strips taller than it are cut into several pages while conversion is on
    /// (<c>TallPageSplitter</c>, <c>MinHeight</c> to <c>MaxHeight</c>). Unset leaves them whole.
    /// </summary>
    public const string PageConversionSplitHeight = "library.pageconversion.splitheight";

    /// <summary>
    /// Pages converted at once, 1 to the core count, across the library pass and downloads
    /// (<c>ImageWorkGate.ConversionLimit</c>). Unset is <c>ImageWorkGate.Parallelism</c>.
    /// </summary>
    public const string PageConversionParallel = "library.pageconversion.parallel";

    /// <summary>"running" or "paused" while the library pass has work left; unset when idle.</summary>
    public const string PageConversionPass = "library.pageconversion.pass";

    /// <summary>JSON totals of the last library pass, for the settings card.</summary>
    public const string PageConversionLastPass = "library.pageconversion.lastpass";

    /// <summary>
    /// <c>&lt;fileId&gt;:&lt;attempts&gt;</c> while a file's pages are being encoded, unset otherwise. Left set only
    /// when the process ended mid-encode, so a file that keeps killing it is skipped (<c>PageConversionService</c>).
    /// </summary>
    public const string PageConversionEncoding = "library.pageconversion.encoding";

    /// <summary>"true" turns on server-side page enhancement (ONNX upscaling). Unset is off.</summary>
    public const string UpscalingEnabled = "library.upscaling.enabled";

    /// <summary>CSV of the model ids readers may pick. Unset or empty means none.</summary>
    public const string UpscalingModels = "library.upscaling.models";

    /// <summary>ONNX Runtime intra-op threads per run. Unset is half the cores, between 1 and 4.</summary>
    public const string UpscalingThreads = "library.upscaling.threads";

    /// <summary>Where pages are upscaled: "auto", "cpu", "gpu:discrete" or "gpu:integrated". Unset or unknown is "auto".</summary>
    public const string UpscalingDevice = "library.upscaling.device";

    /// <summary>
    /// The CPU engine for Maki 2x: "auto" (measured on this machine), "onnxruntime" or "openvino".
    /// Unset or unknown is "auto". <c>MAKI_UPSCALE_ENGINE</c> wins over it.
    /// </summary>
    public const string UpscalingCpuEngine = "library.upscaling.cpuengine";

    /// <summary>
    /// JSON of what the upscaling setup chose when it last finished (<c>UpscaleSetupRecord</c>). Unset means setup never
    /// ran: with the tier on, an install from before the setup existed.
    /// </summary>
    public const string UpscalingSetup = "library.upscaling.setup";

    /// <summary>
    /// The model readers get while they have not picked a method themselves, as setup recommended it. Unset is Maki 2x.
    /// </summary>
    public const string UpscalingDefaultModel = "library.upscaling.defaultmodel";

    /// <summary>Cap of the upscaled page cache in MB. Unset is 1024.</summary>
    public const string UpscalingCacheMb = "library.upscaling.cachemb";

    /// <summary>"false" keeps upscaled colour pages in WebP. Unset is on, which takes effect only where libjxl is installed.</summary>
    public const string UpscalingJpegXl = "library.upscaling.jpegxl";

    /// <summary>Where to read the model manifest instead of the GitHub release: an http(s) or file URL, or a path.</summary>
    public const string UpscalingManifestUrl = "library.upscaling.manifesturl";

    /// <summary>"true" upscales the next chapters of series being read while nobody is reading. Unset is off.</summary>
    public const string UpscalingPrepare = "library.upscaling.prepare";

    /// <summary>How recently a series must have been read to be prepared, in days. Unset is 14.</summary>
    public const string UpscalingPrepareDays = "library.upscaling.preparedays";

    /// <summary>At most this many series per reader are prepared. Unset is 8.</summary>
    public const string UpscalingPrepareSeries = "library.upscaling.prepareseries";

    /// <summary>Chapters prepared ahead in each series. Unset is 1.</summary>
    public const string UpscalingPrepareChapters = "library.upscaling.preparechapters";

    /// <summary>Space prepared pages may hold in the upscale cache, in MB, apart from its cap. Unset is 4096.</summary>
    public const string UpscalingPrepareMb = "library.upscaling.preparemb";

    /// <summary>"false" leaves incognito series out of the upgrade scan. Default on.</summary>
    public const string UpgradesScanIncognito = "upgrades.scanIncognito";

    /// <summary>
    /// "true" leaves chapters everyone reading the series has finished out of the upgrade scan and the
    /// volume search. Off by default. "Upgrade now" on one chapter ignores it.
    /// </summary>
    public const string UpgradesUnreadOnly = "upgrades.unreadOnly";

    /// <summary>Local date (yyyy-MM-dd) the daily upgrade scan last ran, written by <c>UpgradeScanJob</c>.</summary>
    public const string UpgradesLastScanDate = "upgrades.lastScanDate";

    /// <summary>"false" turns off the weekly torrent search for volume releases. Default on.</summary>
    public const string UpgradesVolumeSearch = "upgrades.volumeSearch";

    /// <summary>Largest torrent (bytes) the volume search grabs without asking. Default 500 MiB.</summary>
    public const string UpgradesTorrentAutoGrabMaxBytes = "upgrades.torrentAutoGrabMaxBytes";

    /// <summary>Chapters a volume may add that the library lacks and still be grabbed without asking (0..50, default 3).</summary>
    public const string UpgradesVolumeMissingTolerance = "upgrades.volumeMissingTolerance";

    /// <summary>Series one volume search run queries (1..200, default 10).</summary>
    public const string UpgradesVolumeSearchesPerRun = "upgrades.volumeSearchesPerRun";

    /// <summary>Days a pending torrent proposal waits before it expires (1..365, default 30).</summary>
    public const string UpgradesProposalExpiryDays = "upgrades.proposalExpiryDays";

    /// <summary>"true" → a volume release proposal that <c>ProposalAutoApproval</c> allows is grabbed without waiting for a click. Off by default.</summary>
    public const string UpgradesAutoApprove = "upgrades.autoApprove";

    /// <summary>Largest release, in bytes, that may be approved automatically.</summary>
    public const string UpgradesAutoApproveMaxBytes = "upgrades.autoApproveMaxBytes";

    /// <summary>Local date (yyyy-MM-dd) the volume search last ran, written by <c>UpgradeVolumeSearchJob</c>.</summary>
    public const string UpgradesLastVolumeSearchDate = "upgrades.lastVolumeSearchDate";

    /// <summary>
    /// "false" turns off the torrent search for wanted chapters no source lists (licensed titles a
    /// scraper delisted, series with no source at all). Default on; independent of the upgrade switches.
    /// </summary>
    public const string UpgradesMissingSearch = "upgrades.missingSearch";

    /// <summary>
    /// Fewest seeders a release needs before Maki grabs or approves it on its own (1..10000, default 1).
    /// A release whose indexer reports no count passes. Grabs from the release search are never held back.
    /// </summary>
    public const string UpgradesTorrentMinSeeders = "upgrades.torrentMinSeeders";

    /// <summary>
    /// Id of the <see cref="Entities.UpgradeProfile"/> a series without its own pin resolves to.
    /// Absent means no default, and such a series has no profile at all.
    /// </summary>
    public const string UpgradesDefaultProfileId = "upgrades.defaultProfileId";

    /// <summary>
    /// "false" → never download the prebuilt embedding index, always build it locally. Default on:
    /// the vectors are derived entirely from the public MangaBaka dump, so downloading them saves
    /// every install ~an hour of CPU for a byte-identical result.
    /// </summary>
    public const string RecommendationsPrebuiltEnabled = "recommendations.prebuiltenabled";

    /// <summary>
    /// Manifest URL for the prebuilt index. Overridable for forks and air-gapped mirrors — it
    /// points at a SQLite database this instance will install, so only trusted sources belong here.
    /// </summary>
    public const string RecommendationsPrebuiltUrl = "recommendations.prebuilturl";

    /// <summary>`generatedAt` of the installed prebuilt index; how freshness is judged.</summary>
    public const string RecommendationsPrebuiltGeneratedAt = "recommendations.prebuiltgeneratedat";

    /// <summary>
    /// Companion key for an artifact installer's <c>*GeneratedAt</c> setting: records when the
    /// manifest was last checked, the manifest URL checked, and its ETag so restarts within the
    /// freshness window skip redundant outbound manifest requests.
    /// </summary>
    public static string ArtifactManifestCheckKey(string generatedAtKey) => $"{generatedAtKey}.check";

    /// <summary>
    /// Which embedding model to use: "base" (the only selectable tier) or "off". "large" was
    /// retired as a selectable option; any account still holding it is migrated to "base" on
    /// startup (see Program.cs).
    /// </summary>
    public const string RecommendationsEmbeddingModel = "recommendations.embeddingmodel";

    /// <summary>
    /// "false" → weight every unrated recommendation seed equally, as before behavioural seeding
    /// existed. Default on: seeds the user never rated get a weight derived from how much of the
    /// series they finished, how long they spent and how recently, so a library is not seeded as if
    /// every title in it were read the same amount. An explicit rating replaces that weight, but on a
    /// whole-shelf page a rated series still fades with the age of its last read.
    /// <para>
    /// Instance-wide, like every <c>recommendations.*</c> key but
    /// <see cref="RecommendationsDefaults"/>: it is a kill-switch for a derivation, not a taste
    /// preference, and the tuning behind it (<c>TasteTuning</c>) is a deployment-level constant.
    /// </para>
    /// </summary>
    public const string RecommendationsTasteWeighting = "recommendations.tasteweighting";

    public const string RecommendationsPersonalAddWeighting = "recommendations.personaladdweighting";
    public const string RecommendationsFeedbackLab = "recommendations.feedbacklab";

    /// <summary>
    /// Instance kill switch for anime-derived taste signals: whether a connected AniList or
    /// MyAnimeList <em>anime</em> list may be matched to manga and fed to the recommender at all.
    /// Off here means the sync never runs and the seeds never load, whatever any user opted into.
    /// </summary>
    public const string RecommendationsAnimeSignals = "recommendations.animesignals";

    /// <summary>How often the anime-list sync walks every opted-in user. Default 24, minimum 1.</summary>
    public const string RecommendationsAnimeSignalsIntervalHours = "recommendations.animesignals.intervalhours";

    /// <summary>When the last instance-wide anime-signal pass finished, for the tick's own gate.</summary>
    public const string RecommendationsAnimeSignalsLastSyncAt = "recommendations.animesignals.lastsyncat";

    /// <summary>
    /// Per user: opt in to anime signals. Unset means off, unlike most switches here, because this
    /// one reads a second medium's list and puts it in somebody's recommendations without asking.
    /// </summary>
    public const string RecommendationsAnimeSignalsEnabled = "recommendations.animesignals.enabled";

    /// <summary>Per user: when that user's list was last synced, for the panel and the manual button.</summary>
    public const string RecommendationsAnimeSignalsLastSync = "recommendations.animesignals.lastsync";

    /// <summary>
    /// Per user: how much authority watched anime carry, as an <c>AnimeSignalStrength</c> name
    /// ("subtle", "balanced", "full"). Unset means balanced, which is half a manga rating.
    /// <para>
    /// Per user rather than instance-wide, unlike most of the recommender's dials: how far an
    /// adaptation's score tracks its source is a fact about one person's watching, not about the
    /// deployment. Somebody who only watches shows they already trust wants Full; somebody who
    /// rates adaptations on whether the studio did the book justice wants Subtle.
    /// </para>
    /// </summary>
    public const string RecommendationsAnimeSignalsStrength = "recommendations.animesignals.strength";

    /// <summary>
    /// Per user, per tracker: may this service's anime list feed the reader's taste? Unset = on, so
    /// the account-level opt-in stays the only decision somebody has to make, and this is the
    /// escape hatch for a reader whose two trackers hold the same list twice or disagree.
    /// <para>
    /// Under the anime-signals prefix rather than <c>scrobble.{service}.*</c>, even though the
    /// switch sits beside those in Settings: those three push manga <em>to</em> a tracker, and this
    /// reads a different medium's list <em>from</em> one. A reader can reasonably want AniList
    /// scrobbled and its anime list ignored.
    /// </para>
    /// </summary>
    public static string RecommendationsAnimeSignalsSourceKey(string service) =>
        $"recommendations.animesignals.source.{service}";

    /// <summary>
    /// Per user, per tracker: may the titles on this service's manga list count as reading when Maki
    /// recommends. Unset means off. Switching it off deletes the stored list.
    /// </summary>
    public static string RecommendationsMangaListsSourceKey(string service) =>
        RecommendationsMangaListsSourcePrefix + service;

    public const string RecommendationsMangaListsSourcePrefix = "recommendations.mangalists.source.";

    /// <summary>Per user, per tracker: when that manga list was last read in full or up to its page cap, or a
    /// <c>reset:</c> value once the stored list was dropped.</summary>
    public static string RecommendationsMangaListsLastSyncKey(string service) =>
        $"recommendations.mangalists.lastsync.{service}";

    /// <summary>
    /// Kill-switch for the co-recommendation channel: whether recommendations may use the
    /// AniList/MAL "readers of X also read Y" graph on top of the semantic score.
    /// <para>
    /// Default <b>on</b> (absent, or anything but <c>"false"</c>), so an install that has the
    /// artifact gets the benefit without opting in. Instance-wide for the same reason
    /// <see cref="RecommendationsTasteWeighting"/> is: it switches a derivation off, and the tuning
    /// behind it (<c>RecoGraphTuning</c>) is a deployment-level constant rather than a taste
    /// preference.
    /// </para>
    /// <para>
    /// It is read on every uncached recommendation request and folded into the pool cache key.
    /// Both halves matter: a channel that changes results without changing the key is invisible
    /// behind a 12-hour hit, and a key that moves without the read being wired is a switch that
    /// only pretends to work. <see cref="RecommendationsPrebuiltEnabled"/> sat in the second state
    /// for a release, stored by an admin endpoint that nothing consulted.
    /// </para>
    /// </summary>
    public const string RecommendationsCoGraph = "recommendations.cograph";

    /// <summary>
    /// Manifest URL for the published co-recommendation graph. Overridable for forks and
    /// air-gapped mirrors - it points at a SQLite database this instance will install, so only
    /// trusted sources belong here.
    /// </summary>
    /// <summary>
    /// Kill-switch for the co-read channel: whether recommendations may use the AniList
    /// "readers who finished X also finished Y" graph on top of the semantic score.
    /// <para>
    /// Its own key rather than sharing <see cref="RecommendationsCoGraph"/>, because the two are
    /// different artifacts with different failure modes, published and installed independently. An
    /// install can easily have one and not the other, and one switch would make "turn off the noisy
    /// one" impossible to express.
    /// </para>
    /// <para>
    /// Default <b>on</b>, read per uncached request and folded into the pool cache key, exactly as
    /// <see cref="RecommendationsCoGraph"/> is. Both halves matter for the same reason.
    /// </para>
    /// </summary>
    public const string RecommendationsCoRead = "recommendations.coread";

    /// <summary>
    /// Kill switch for the behavioural channel, the same shape as the two crowd switches: it turns a
    /// derivation off at deployment level rather than expressing a taste, so it has an endpoint and
    /// deliberately no UI. Must be folded into every recommendation cache key that exists, or the
    /// change sits invisible behind a 12-hour hit.
    /// </summary>
    public const string RecommendationsTasteVectors = "recommendations.tastevectors";

    /// <summary>Manifest the behavioural vectors are downloaded from; blank means the default tag.</summary>
    public const string RecommendationsTasteVectorsUrl = "recommendations.tastevectorsurl";

    /// <summary>
    /// The installer's own record of what it put on disk, never read back out of the file. "Absent"
    /// therefore means "nothing we installed", so a hand-placed artifact is replaced by the first
    /// download rather than being mistaken for a current one.
    /// </summary>
    public const string RecommendationsTasteVectorsGeneratedAt = "recommendations.tastevectorsgeneratedat";

    /// <summary>
    /// Kill switch for the recommendation-only feel vectors (<c>feel-vectors.db</c>), default on.
    /// Gates both the download and the series-page rail; folded into <c>SimilarSeriesService</c>'s
    /// cache key.
    /// </summary>
    public const string RecommendationsFeelVectors = "recommendations.feelvectors";

    /// <summary>Manifest the feel vectors are downloaded from; blank means the default tag.</summary>
    public const string RecommendationsFeelVectorsUrl = "recommendations.feelvectorsurl";

    /// <summary>The installer's own record of when the installed feel vectors were generated.</summary>
    public const string RecommendationsFeelVectorsGeneratedAt = "recommendations.feelvectorsgeneratedat";

    /// <summary>
    /// Kill-switch for the descriptive search profiles (<c>search-profiles.db</c>). On by default;
    /// setting it to <c>false</c> skips downloading the published artifact.
    /// </summary>
    public const string RecommendationsSearchProfiles = "recommendations.searchprofiles";

    /// <summary>Manifest the search profiles are downloaded from; blank means the default tag.</summary>
    public const string RecommendationsSearchProfilesUrl = "recommendations.searchprofilesurl";

    /// <summary>The installer's own record of when the installed search profiles were generated.</summary>
    public const string RecommendationsSearchProfilesGeneratedAt = "recommendations.searchprofilesgeneratedat";

    /// <summary>
    /// Kill switch for the reader-cohort artifact, the same shape as the three crowd switches: it
    /// turns a derivation off at deployment level rather than expressing a taste, so it has an
    /// endpoint and deliberately no UI. Gates the download as well as the reads, since there is no
    /// point fetching a file nothing may look at.
    /// </summary>
    public const string RecommendationsReaderCohorts = "recommendations.readercohorts";

    /// <summary>Manifest the reader cohorts are downloaded from; blank means the default tag.</summary>
    public const string RecommendationsReaderCohortsUrl = "recommendations.readercohortsurl";

    /// <summary>
    /// The installer's own record of what it put on disk, never read back out of the file, so a
    /// hand-placed artifact is replaced by the first download rather than mistaken for a current
    /// one.
    /// </summary>
    public const string RecommendationsReaderCohortsGeneratedAt = "recommendations.readercohortsgeneratedat";

    /// <summary>
    /// Kill switch for the EASE channel (the "readers who finished X also finished Y" weight table,
    /// <c>ease-table.db</c>), the same shape as <see cref="RecommendationsCoRead"/>: default on, no
    /// UI, read per uncached request and folded into the pool cache key. Off means no download, no
    /// load and no scoring.
    /// </summary>
    public const string RecommendationsEase = "recommendations.ease";

    /// <summary>Manifest the EASE table is downloaded from; blank means the default tag.</summary>
    public const string RecommendationsEaseUrl = "recommendations.easeurl";

    /// <summary>
    /// The installer's own record of what it put on disk, never read back out of the file, so a
    /// hand-placed table is replaced by the first download rather than mistaken for a current one.
    /// </summary>
    public const string RecommendationsEaseGeneratedAt = "recommendations.easegeneratedat";

    /// <summary>
    /// Kill switch for the page-share penalty (<c>page-share.db</c>, how often each series lands on
    /// a reader's Recommended page), the same shape as <see cref="RecommendationsEase"/>: default on,
    /// no UI, read per uncached request and folded into the pool cache key. Off means no download,
    /// no load and no penalty.
    /// </summary>
    public const string RecommendationsPageShare = "recommendations.pageshare";

    /// <summary>Manifest the page-share table is downloaded from; blank means the default tag.</summary>
    public const string RecommendationsPageShareUrl = "recommendations.pageshareurl";

    /// <summary>The installer's record of what it put on disk, as for the EASE table.</summary>
    public const string RecommendationsPageShareGeneratedAt = "recommendations.pagesharegeneratedat";

    /// <summary>Manifest the feel engine's page-share table is downloaded from; blank means the default tag.</summary>
    public const string RecommendationsPageShareFeelUrl = "recommendations.pagesharefeelurl";

    /// <summary>The installer's record of when the installed feel-engine page-share table was generated.</summary>
    public const string RecommendationsPageShareFeelGeneratedAt = "recommendations.pagesharefeelgeneratedat";

    /// <summary>
    /// Kill switch for the personal-shelf ranker (<c>ranker.db</c>), the same shape as
    /// <see cref="RecommendationsPageShare"/>: default on, no UI, folded into the pool cache key.
    /// Off means no download and the hand-set blend.
    /// </summary>
    public const string RecommendationsRanker = "recommendations.ranker";

    /// <summary>Manifest the ranker is downloaded from; blank means the default tag.</summary>
    public const string RecommendationsRankerUrl = "recommendations.rankerurl";

    /// <summary>The installer's record of what it put on disk, as for the EASE table.</summary>
    public const string RecommendationsRankerGeneratedAt = "recommendations.rankergeneratedat";

    /// <summary>Manifest URL for the published co-read graph. Same trust caveat as
    /// <see cref="RecommendationsCoGraphUrl"/>.</summary>
    public const string RecommendationsCoReadUrl = "recommendations.coreadurl";

    /// <summary><c>generatedAt</c> of the installed co-read graph; how freshness is judged.</summary>
    public const string RecommendationsCoReadGeneratedAt = "recommendations.coreadgeneratedat";

    public const string RecommendationsCoGraphUrl = "recommendations.cographurl";

    /// <summary>
    /// <c>generatedAt</c> of the installed graph artifact; how freshness is judged.
    /// <para>
    /// Kept as its own key rather than read back out of the file's <c>meta</c> table, because the
    /// question the installer asks is "did we install this one", and a user who dropped a file in
    /// by hand should not have a download undo it silently. Absent means "nothing installed by us",
    /// which is also true of a hand-placed file, so the first download replaces it.
    /// </para>
    /// </summary>
    public const string RecommendationsCoGraphGeneratedAt = "recommendations.cographgeneratedat";

    /// <summary>
    /// Per user, unlike every other <c>recommendations.*</c> key here: the Discover → Recommended
    /// panel as that person last saved it, as a <see cref="RecommendationDefaultsSpec"/> JSON blob.
    /// Unset = no default, which is the same state as a spec with nothing set — so the write path
    /// deletes the row rather than storing an empty one.
    /// </summary>
    public const string RecommendationsDefaults = "recommendations.defaults";

    /// <summary>
    /// Per user: the Discover search tab's filter panel as that person last saved it, as a
    /// <see cref="SearchDefaultsSpec"/> JSON blob. Separate from
    /// <see cref="RecommendationsDefaults"/> because the two panels are not the same panel — see
    /// that record's remarks. Unset = no default, same state as a spec with nothing set, so the
    /// write path deletes the row rather than storing an empty one.
    /// </summary>
    public const string DiscoverSearchDefaults = "discover.searchdefaults";

    /// <summary>
    /// Per user: genres and tags never shown on Discover, as a <see cref="HiddenContentSpec"/> JSON
    /// blob. Applied by the server to every Discover and recommendation request, never read from one.
    /// </summary>
    public const string DiscoverHidden = "discover.hidden";

    /// <summary>Per user: followed creators and studios, as a <see cref="FollowedCreatorsSpec"/> JSON blob.</summary>
    public const string DiscoverFollowing = "discover.following";

    /// <summary>
    /// Instance: the highest MangaBaka id the follow check has already looked at. Series above it are
    /// new to the catalogue. Unset means the check has never run, and its first pass only records this.
    /// </summary>
    public const string DiscoverFollowingWatermark = "discover.following.watermark";

    /// <summary>
    /// Instance: JSON map from a library series' MangaBaka id to every direct relation id already
    /// seen for it (<c>RelatedWorkWatchService</c>). Unset means the check has never run.
    /// </summary>
    public const string DiscoverRelatedSeen = "discover.related.seen";

    /// <summary>
    /// Instance: write time and length of the dump, vector database and taste file the search
    /// indexes were last warmed from. A restart with these unchanged skips the warm.
    /// </summary>
    public const string DiscoverWarmedStamp = "discover.warmedstamp";

    // Scrobbling (Kavita reading progress → AniList / MyAnimeList / MangaBaka)
    public const string ScrobbleAniListClientId = "scrobble.anilistclientid";
    public const string ScrobbleAniListClientSecret = "scrobble.anilistclientsecret";
    public const string ScrobbleMalClientId = "scrobble.malclientid";
    public const string ScrobbleMalClientSecret = "scrobble.malclientsecret";
    /// <summary>MangaBaka Personal Access Token ("mb-...").</summary>
    public const string ScrobbleMangaBakaToken = "scrobble.mangabakatoken";
    /// <summary>Kitsu OAuth app credentials for the password grant.</summary>
    public const string ScrobbleKitsuClientId = "scrobble.kitsuclientid";
    public const string ScrobbleKitsuClientSecret = "scrobble.kitsuclientsecret";
    /// <summary>Kitsu account email/password — exchanged for a token via the password grant (no redirect flow).</summary>
    public const string ScrobbleKitsuEmail = "scrobble.kitsuemail";
    public const string ScrobbleKitsuPassword = "scrobble.kitsupassword";
    /// <summary>MangaUpdates account username/password, exchanged lazily for a session token.</summary>
    public const string ScrobbleMangaUpdatesUsername = "scrobble.mangaupdates.username";
    public const string ScrobbleMangaUpdatesPassword = "scrobble.mangaupdates.password";
    public const string ScrobbleIntervalMinutes = "scrobble.intervalminutes";
    /// <summary>"true" → unread Kavita series are added to the sites as plan-to-read.</summary>
    public const string ScrobblePlanToRead = "scrobble.plantoread";
    /// <summary>CSV of Kavita library ids to restrict scrobbling to; empty = all.</summary>
    public const string ScrobbleLibraryIds = "scrobble.libraryids";
    /// <summary>JSON of Kavita library id to name from its last answer, so the filter can name them while Kavita is away.</summary>
    public const string KavitaLibraryNames = "kavita.librarynames";
    public const string ScrobbleLastSyncAt = "scrobble.lastsyncat";

    /// <summary>Per-tracker "push reading progress to this service" toggle. Unset = on.</summary>
    public static string ScrobbleReadingKey(string service) => $"scrobble.{service}.reading";

    /// <summary>Per-tracker "push ratings to this service" toggle. Unset = on.</summary>
    public static string ScrobbleRatingsKey(string service) => $"scrobble.{service}.ratings";

    /// <summary>
    /// Per user, per tracker: also push "so far" scores. "true" or "false" once the reader answered;
    /// unset = off and not asked yet, which is what the one-time question looks for.
    /// </summary>
    public static string ScrobbleSoFarKey(string service) => $"scrobble.{service}.sofar";

    /// <summary>Per user, per tracker: mark chapters read up to the number the tracker has. Unset = off.</summary>
    public static string ScrobbleImportProgressKey(string service) => $"scrobble.{service}.importprogress";

    /// <summary>Instance switch for the scheduled import list pass. Unset = on.</summary>
    public const string ImportListEnabled = "importlist.enabled";
    /// <summary>Minutes between scheduled import list passes. Default 360.</summary>
    public const string ImportListIntervalMinutes = "importlist.interval";
    public const string ImportListLastRunAt = "importlist.lastrunat";
    /// <summary>Per-user <c>ImportListPrefs</c> JSON blob, keyed by tracker name.</summary>
    public const string ImportListPrefs = "importlist.prefs";
    public const string ImportListLastRunPrefix = "importlist.lastrun.";

    /// <summary>Per-user JSON of the last import list run for one tracker.</summary>
    public static string ImportListLastRunKey(string service) => $"{ImportListLastRunPrefix}{service}";

    /// <summary>How many backups to keep per kind (auto/manual). Oldest beyond this are pruned. Default 5.</summary>
    public const string BackupRetention = "backup.retention";

    /// <summary>"true" when Maki takes its own backup whenever the newest one is older than the health freshness window. Off by default.</summary>
    public const string BackupScheduled = "backup.scheduled";

    /// <summary>The health page's scan options, as a serialized <c>HealthOptions</c>.</summary>
    public const string HealthOptions = "health.options";

    /// <summary>Watermark for the incremental file scan: everything modified after it is unscanned.</summary>
    public const string HealthIncrementalSince = "health.incrementalSince";

    /// <summary>The last date the nightly scan ran, so a restart does not run it twice.</summary>
    public const string HealthLastScheduled = "health.lastscheduled";

    /// <summary>
    /// CSV of source names in preferred order (e.g. "mangadex,mangafire,mangapill"), applied when
    /// auto-matching sets each mapping's Priority. Sources not listed rank after listed ones, in
    /// SourceRegistry.All order. Empty/unset = SourceRegistry.All order (registration order).
    /// </summary>
    public const string SourcePriorityOrder = "sources.priorityorder";

    /// <summary>
    /// CSV of source names switched off globally. A listed source is skipped by auto-matching and
    /// behaves as though every series' mapping for it were disabled — without touching the per-series
    /// <c>SourceMapping.Enabled</c> flags, so re-enabling restores exactly what the user had.
    /// Read through <c>SourceAvailability</c>, never parsed at the call site.
    /// </summary>
    public const string SourcesDisabled = "sources.disabled";

    /// <summary>
    /// CSV of language codes in preferred order (e.g. "ja,en"), applied when auto-matching ranks the
    /// sources: each source is bucketed by the highest-ranked enabled language it publishes, and the
    /// buckets are concatenated with <see cref="SourcePriorityOrder"/> preserved inside each.
    /// Empty/unset = English alone, which is the behaviour this setting replaced.
    /// Read through <c>SourceLanguagePreference</c>, never parsed at the call site.
    /// </summary>
    public const string SourceLanguageOrder = "sources.languageorder";

    /// <summary>
    /// CSV of language codes named in <see cref="SourceLanguageOrder"/> that are switched off. Same
    /// shape as <see cref="SourcesDisabled"/> is to <see cref="SourcePriorityOrder"/>: a language
    /// stays inside the order while off, so it keeps its rank across an off/on cycle.
    /// </summary>
    public const string SourceLanguagesDisabled = "sources.languagesdisabled";

    /// <summary>
    /// JSON <c>{"preferred": [...], "blocked": [...]}</c>: the scanlation groups every series prefers, in
    /// order, and never takes, on a source that lists several uploads of a chapter (MangaDex). A series'
    /// own lists combine with these (<c>ScanlationGroupPreference.Combine</c>). Unset means none.
    /// </summary>
    public const string ScanlationGroups = "sources.scanlationgroups";

    /// <summary>"false" → the automatic sweep that re-queues Failed scraper downloads is disabled. Default on.</summary>
    public const string DownloadRetryEnabled = "download.retryenabled";

    /// <summary>How many times a Failed scraper download is auto-retried before being left alone. Default 5.</summary>
    public const string DownloadRetryMaxAttempts = "download.retrymaxattempts";
    
    /// <summary>How many unread chapters before triggering smart download. Default 5.</summary>
    public const string SmartDownloadChaptersLeft = "smartdownload.chaptersleft";
    
    /// <summary>How many chapters to download once SmartDownload triggers. Default 10.</summary>
    public const string SmartDownloadChaptersCount =  "smartdownload.chapterscount";

    /// <summary>"false" → the daily GitHub-releases update check is disabled. Default on.</summary>
    public const string UpdatesCheckForUpdates = "updates.checkforupdates";

    /// <summary>Latest version already notified about, so the update-available signal fires once per version.</summary>
    public const string UpdatesLastNotifiedVersion = "updates.lastnotifiedversion";

    /// <summary>The version this instance last started as. Written by <c>VersionHistory</c>.</summary>
    public const string VersionRunning = "version.running";

    /// <summary>
    /// The version the instance ran before its latest upgrade; the Settings "New" tab lists what
    /// came after it. Unset on a fresh install, "0.0.0" on an install older than this key.
    /// </summary>
    public const string VersionUpgradedFrom = "version.upgradedfrom";

    /// <summary>
    /// "true" → serve the library over OPDS. Default off: the catalogue is the whole library
    /// behind a URL-embedded token, so it is opt-in rather than something an upgrade turns on.
    /// While off every OPDS route answers 404 (not 401 — a disabled server should not confirm
    /// it exists).
    /// </summary>
    public const string OpdsEnabled = "opds.enabled";

    /// <summary>
    /// "false" → don't record reading progress from OPDS page-streaming requests. Default on.
    /// The escape hatch for a client that fetches pages out of order (some fetch the last page up
    /// front to size the view), which would otherwise report progress the user never made.
    /// </summary>
    public const string OpdsTrackProgress = "opds.trackprogress";

    /// <summary>
    /// "true" → serve the Komga-compatible API under <c>/komga</c> for this user's OPDS token. Default
    /// off, and only answers while <see cref="OpdsEnabled"/> is on too: it is a second protocol over
    /// the same credential, not a separate one.
    /// </summary>
    public const string KomgaEnabled = "komga.enabled";

    /// <summary>
    /// "true" → redirect HTTP to HTTPS, send HSTS, and mark the session cookie <c>Secure</c>
    /// unconditionally. Default off, because the common deployment is plain HTTP on a LAN and a
    /// <c>Secure</c> cookie there simply never comes back — the user would be unable to log in with
    /// no visible reason. Turn it on when the instance is reachable from the internet.
    /// </summary>
    public const string AuthRequireHttps = "auth.requirehttps";

    /// <summary>
    /// CSV of proxy addresses or CIDR networks whose <c>X-Forwarded-For</c>/<c>-Proto</c> headers
    /// are trusted. Empty (default) means forwarded headers are <em>ignored entirely</em>: trusting
    /// them unconditionally lets any client forge its own address, which both poisons the audit log
    /// and defeats per-IP rate limiting and lockout.
    /// </summary>
    public const string AuthTrustedProxies = "auth.trustedproxies";

    /// <summary>Failed sign-in attempts before the account locks. Default 5. "0" disables lockout.</summary>
    public const string AuthLockoutMaxAttempts = "auth.lockoutmaxattempts";

    /// <summary>How long an account stays locked, in minutes. Default 15.</summary>
    public const string AuthLockoutMinutes = "auth.lockoutminutes";

    /// <summary>Sliding session lifetime in days. Default 30.</summary>
    public const string AuthSessionDays = "auth.sessiondays";

    /// <summary>
    /// "true" → offer single sign-on. Only actually usable once
    /// <see cref="AuthOidcAuthority"/> and <see cref="AuthOidcClientId"/> are both set, which is
    /// what the enabled check tests — a half-configured provider must not put a button on the login
    /// page that can only ever fail.
    /// </summary>
    public const string AuthOidcEnabled = "auth.oidcenabled";

    /// <summary>
    /// The issuer URL, e.g. <c>https://auth.example.com/realms/maki</c>. The handler appends
    /// <c>/.well-known/openid-configuration</c> itself, so this is the issuer and not the discovery
    /// document.
    /// </summary>
    public const string AuthOidcAuthority = "auth.oidcauthority";

    public const string AuthOidcClientId = "auth.oidcclientid";

    /// <summary>
    /// Stored in plaintext like every other secret in <c>AppConfig</c>. Blank is legitimate for a
    /// public client, where PKCE is the whole proof.
    /// </summary>
    public const string AuthOidcClientSecret = "auth.oidcclientsecret";

    /// <summary>Space- or comma-separated. <c>openid</c> is always requested. Default "profile email".</summary>
    public const string AuthOidcScopes = "auth.oidcscopes";

    /// <summary>Label on the login button, e.g. "Authelia". Default "Single sign-on".</summary>
    public const string AuthOidcDisplayName = "auth.oidcdisplayname";

    /// <summary>
    /// "true" → local password login is refused for everyone except admins. Admins keep it
    /// unconditionally, and <c>MAKI_ALLOW_LOCAL_LOGIN=1</c> restores it for everyone: a broken
    /// identity provider must never be able to lock the instance's owner out of their own library.
    /// </summary>
    public const string AuthOidcOnly = "auth.oidconly";

    /// <summary>
    /// "true" → an unrecognised subject creates an account. Default <b>off</b>: with it on, anyone
    /// the identity provider will authenticate gets a Maki account, which is right for a household
    /// realm and wrong for a shared company one.
    /// </summary>
    public const string AuthOidcAutoProvision = "auth.oidcautoprovision";

    /// <summary>
    /// Claim carrying the account name, default <c>preferred_username</c>. Only used when creating
    /// an account or matching one by name; the durable link is always the subject.
    /// </summary>
    public const string AuthOidcUsernameClaim = "auth.oidcusernameclaim";

    /// <summary>
    /// <c>claim=value</c> — holding it makes the user an admin, e.g. <c>groups=maki-admins</c>. The
    /// claim name alone (no <c>=</c>) means "any value counts".
    /// </summary>
    public const string AuthOidcAdminClaim = "auth.oidcadminclaim";

    /// <summary>
    /// Claim whose values name <c>MakiPermission</c> members, e.g. a <c>groups</c> claim carrying
    /// <c>DownloadChapters</c>. Values that match nothing grant nothing.
    /// <para>
    /// Setting either this or <see cref="AuthOidcAdminClaim"/> makes the provider the authority on
    /// permissions: they are reapplied on every sign-in, so an edit made in Maki is overwritten the
    /// next time that user signs in. Leave both blank to keep permissions Maki's own.
    /// </para>
    /// </summary>
    public const string AuthOidcPermissionClaim = "auth.oidcpermissionclaim";
}
