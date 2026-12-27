namespace Maki.Core.Entities;

public class Series
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string SortTitle { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    /// <summary>
    /// Other primary titles from the provider besides <see cref="Title"/> and <see cref="OriginalTitle"/>,
    /// each tagged with the language it is written in. The tag is what makes a non-English title
    /// selectable as a display title (see <c>SettingKeys.UiTitleLanguage</c>) and what fills
    /// ComicInfo's <c>LocalizedSeries</c>; before it existed these were bare strings and a Spanish
    /// title in here was indistinguishable from a romanization.
    /// </summary>
    public List<LocalizedTitle> AltTitles { get; set; } = [];
    public SeriesStatus Status { get; set; }

    /// <summary>
    /// One of <see cref="SeriesTypes"/>, as the metadata provider spelled it, or null when the
    /// series has never been refreshed since the column was added (it is filled by the daily
    /// metadata job and by the Library's bulk "Metadata" action, not by the upgrade itself).
    /// <para>
    /// Read by reading-profile resolution: a manhwa opens as a continuous left-to-right strip
    /// without anyone configuring it. Null matches no profile, so an un-refreshed series falls
    /// back to the reader's global defaults, which is the pre-profiles behaviour.
    /// </para>
    /// </summary>
    public string? Type { get; set; }

    public string? Overview { get; set; }
    public int? Year { get; set; }
    public List<string> Genres { get; set; } = [];
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// One of the "safe"/"suggestive"/"erotica"/"pornographic" vocabulary, or null when the series
    /// predates the column and has not been refreshed since (it is filled by metadata refresh, not
    /// backfilled on upgrade — same pattern as <see cref="Type"/>). Powers the Library/Discover
    /// content-rating filter.
    /// </summary>
    public string? ContentRating { get; set; }

    // Cross-provider IDs (populated from MangaBaka)
    public int? MangaBakaId { get; set; }
    public int? AniListId { get; set; }
    public int? MalId { get; set; }
    public int? KitsuId { get; set; }
    public string? MangaUpdatesId { get; set; }
    public string? MangaDexUuid { get; set; }

    /// <summary>
    /// Which chapters are monitored, now and as new ones appear. There is deliberately no
    /// series-level monitored flag: it was write-once at Add and nothing updated it, so setting
    /// "Monitor: none" left the library card still claiming the series was monitored. Monitoring
    /// state is whatever this says.
    /// </summary>
    public NewChapterMonitorMode MonitorNewItems { get; set; } = NewChapterMonitorMode.All;

    /// <summary>Null means the instance default from <c>SettingKeys.UpgradesDefaultProfileId</c>, which may itself be unset.</summary>
    public int? UpgradeProfileId { get; set; }

    /// <summary>Opts this series in or out of deleting read chapter files; see <c>ReadFileCleanupService</c>.</summary>
    public ReadFileCleanup ReadFileCleanup { get; set; }

    /// <summary>Overrides the page conversion rules for this series' files; see <c>PageConversionPlan</c>.</summary>
    public PageConversionOverride PageConversion { get; set; }

    /// <summary>
    /// How many chapters "Prepare chapters ahead" keeps upscaled in this series for each reader who has
    /// it set to Reading. Null follows the instance setting, 0 never prepares it, and a number keeps that
    /// many ready however long ago it was read. Set by an editor, not per reader.
    /// </summary>
    public int? PrepareChapters { get; set; }
    public UpgradeProfile? UpgradeProfile { get; set; }

    /// <summary>
    /// Scanlation groups this series prefers, in order, on a source that lists several uploads of a
    /// chapter. Empty takes the global list from <c>SettingKeys.ScanlationGroups</c>.
    /// </summary>
    public List<string> PreferredGroups { get; set; } = [];

    /// <summary>Scanlation groups never taken for this series, on top of the globally blocked ones.</summary>
    public List<string> BlockedGroups { get; set; } = [];

    /// <summary>Which source a download tries first. Null means the instance default from <c>SettingKeys.DownloadSourceOrder</c>.</summary>
    public SourceOrderMode? SourceOrderMode { get; set; }

    /// <summary>When the upgrade scanner last went over this series, from any entry point.</summary>
    public DateTime? LastUpgradeScanUtc { get; set; }
    public int? LastUpgradeScanProbed { get; set; }
    public int? LastUpgradeScanQueued { get; set; }
    public int? LastUpgradeScanChecked { get; set; }

    /// <summary>Reason code to count, for why chapters or candidates were passed over in that scan.</summary>
    public string? LastUpgradeScanSkipsJson { get; set; }

    /// <summary>When the torrent volume search last queried the indexer for this series.</summary>
    public DateTime? LastVolumeSearchUtc { get; set; }

    /// <summary>When a full chapter sync last ran, from any entry point. See <c>RefreshSchedule</c>.</summary>
    public DateTime? LastCheckAt { get; set; }

    /// <summary>When the monitored refresh next syncs this series. Null means due now.</summary>
    public DateTime? NextCheckAt { get; set; }

    /// <summary>When the series was archived, or null while it is active. See <c>SeriesQueries.Active</c>.</summary>
    public DateTime? ArchivedAt { get; set; }

    /// <summary>Who archived it. Set to null if that user is later deleted.</summary>
    public int? ArchivedByUserId { get; set; }

    /// <summary>
    /// Set by restore and cleared by the first full chapter sync after it. That sync stamps no
    /// <see cref="ChapterSourceLink.FirstSeenAt"/>: what it finds was released while nobody looked.
    /// </summary>
    public DateTime? RestoredAt { get; set; }

    /// <summary>
    /// A series an import list or another bulk add brought in with nothing on disk, waiting for the
    /// volume search job to look for a volume release first. Source downloads wait for it for at most
    /// <c>VolumeFirstGate.SearchDueHold</c>; the job clears it once it has searched.
    /// </summary>
    public DateTime? VolumeFirstPendingAt { get; set; }

    public int RootFolderId { get; set; }
    public RootFolder? RootFolder { get; set; }
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// The status, year and links the last metadata push set in Kavita, so the next one can tell them from what
    /// somebody set there. Written by <c>KavitaScanService</c> only.
    /// </summary>
    public string? KavitaSentJson { get; set; }

    public string? CoverPath { get; set; }
    public int? TotalChapters { get; set; }
    public int? TotalVolumes { get; set; }
    public string? AuthorStory { get; set; }
    public string? AuthorArt { get; set; }
    public string? Publisher { get; set; }
    public bool HasAnime { get; set; }
    public string? AnimeName { get; set; }
    public string? AnimeStart { get; set; }
    public string? AnimeEnd { get; set; }

    /// <summary>
    /// Set when chapter sync detects a cross-source numbering clash (one source
    /// lists x.1/x.2 sub-chapters, another whole chapters). Format:
    /// "subChapterSource|wholeChapterSource", several pairs joined by ';'. Cleared when the clash goes away.
    /// </summary>
    public string? NumberingClash { get; set; }

    // Rating and the per-series reader override used to live here. They are per-reader, not per
    // series, so they moved to UserSeriesState — a shared column meant one person's score was
    // pushed to another person's tracker profile.

    /// <summary>
    /// Auto source matching is queued or running for this series. Adding a series no longer waits
    /// for it — searching every source takes tens of seconds — so the row lands first and the flag
    /// is what the series page renders a spinner from.
    /// <para>
    /// A column rather than an in-memory set because the work outlives no restart: a process that
    /// dies mid-match would otherwise leave a series with no sources and nothing left anywhere
    /// saying it was ever supposed to get any. <c>SourceMatchWorker</c> re-queues everything still
    /// flagged at startup, so the failure mode is a delay, not a series stuck sourceless.
    /// </para>
    /// </summary>
    public bool SourceMatchPending { get; set; }

    /// <summary>
    /// A library import registered this series' files but could not link them yet: chapter rows
    /// only exist once a source is matched and synced. The source match worker links them, and
    /// rewrites ComicInfo.xml if the import asked for it, after the match. Persisted for the same
    /// reason as <see cref="SourceMatchPending"/>: the work must survive a restart.
    /// </summary>
    public PendingImportLink PendingImportLink { get; set; }

    /// <summary>
    /// Both incognito modes skip scrobbling. <see cref="IncognitoMode.Full"/> also hides
    /// saved activity from Rewind and reading history while the mode is active.
    /// </summary>
    public IncognitoMode Incognito { get; set; } = IncognitoMode.Off;

    public DateTime Added { get; set; }
    public DateTime? LastMetadataRefresh { get; set; }

    /// <summary>
    /// Fields a user set by hand. A metadata refresh, the poster download and the image-cache
    /// rebuild all skip a locked field, so the user's value holds until someone resets it.
    /// </summary>
    public SeriesMetadataField LockedFields { get; set; }

    public bool IsLocked(SeriesMetadataField field) => (LockedFields & field) == field;

    public List<Chapter> Chapters { get; set; } = [];
    public List<SourceMapping> SourceMappings { get; set; } = [];

    /// <summary>
    /// User-assigned <see cref="Tag"/>s. Separate from <see cref="Tags"/>, which is metadata the
    /// provider owns and overwrites on refresh.
    /// </summary>
    public List<Tag> UserTags { get; set; } = [];
}
