using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Paths;
using System.Text.Json.Serialization;

namespace Maki.Api.Dtos;

public record ReadingTimeEstimateDto(
    int Seconds,
    int RemainingChapters,
    string Style,
    int SampleChapters,
    bool SeriesSpecific);

/// <summary>One of <see cref="Series.AltTitles"/>, flattened for the wire.</summary>
public record LocalizedTitleDto(string Title, string? Language);

/// <summary>One row of <c>GET series/lookup</c>.</summary>
public record SeriesLookupDto(int Id, int? MangaBakaId, string? CoverUrl, bool Archived, string? DisplayTitle = null);

/// <summary>
/// A series' "Prepare chapters ahead" setting. <paramref name="Chapters"/> null follows the instance
/// setting (<paramref name="DefaultChapters"/> chapters for readers who read it within
/// <paramref name="Days"/> days), 0 never prepares the series, a number keeps that many ready.
/// </summary>
public record SeriesPrepareAheadDto(int? Chapters, int DefaultChapters, int Days);

public record SeriesDto(
    int Id,
    /// <summary>
    /// The canonical title — what the folder on disk, the file names and <see cref="SortTitle"/> are
    /// built from. Always the provider's English title when there is one, regardless of who is
    /// asking; <see cref="DisplayTitle"/> is the one to render.
    /// </summary>
    string Title,
    /// <summary>
    /// <see cref="Title"/> resolved against the caller's <c>ui.titlelanguage</c> preference, falling
    /// back to <see cref="Title"/> when they have none or nothing matches. Never null, so a client
    /// can render it unconditionally; equal to <see cref="Title"/> in the default configuration.
    /// </summary>
    string DisplayTitle,
    string SortTitle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? OriginalTitle,
    /// <summary>
    /// Other primary titles from the provider with the language each is written in, for the
    /// "show more" expander next to <see cref="OriginalTitle"/> and as the pool
    /// <see cref="DisplayTitle"/> is chosen from. Left out of library list rows, which send
    /// <see cref="AltTitleNames"/> instead.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<LocalizedTitleDto>? AltTitles,
    string Status,
    /// <summary>
    /// One of <see cref="SeriesTypes"/>, or null when the series predates the column and has not
    /// been refreshed since. What auto-selects a reading profile.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Overview,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Year,
    List<string> Genres,
    /// <summary>
    /// Provider-owned tags (<see cref="Series.Tags"/>) — finer-grained than genres and replaced on
    /// every metadata refresh. Distinct from <see cref="TagIds"/>, which the user assigns.
    /// </summary>
    List<string> MetadataTags,
    /// <summary>
    /// One of the "safe"/"suggestive"/"erotica"/"pornographic" vocabulary, or null when the series
    /// has never been refreshed since the column was added.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ContentRating,
    /// <summary>
    /// Ids of the user-assigned tags on this series (labels/colours come from <c>/api/v1/tags</c>,
    /// so a rename doesn't have to invalidate the whole library list). Empty on endpoints that
    /// don't load the tag navigation.
    /// </summary>
    List<int> TagIds,
    /// <summary>
    /// Whether anything is monitored — derived from <see cref="MonitorNewItems"/>, not a stored
    /// flag. Kept on the DTO so the UI has one thing to render, but it can never drift from the
    /// setting the way the old stored column did.
    /// </summary>
    bool Monitored,
    string MonitorNewItems,
    int RootFolderId,
    string FolderName,
    /// <summary>
    /// Full on-disk path to the series folder (root folder path + <see cref="FolderName"/>), admin-only.
    /// Null for non-admins and for endpoints that don't load <see cref="Series.RootFolder"/> — never
    /// derived client-side, since a non-admin has no business knowing the root folder's real path.
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RootFolderPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CoverUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? TotalChapters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? TotalVolumes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AuthorStory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AuthorArt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Publisher,
    /// <summary>The user's own rating on a 1–10 scale with up to one decimal, or null if unrated.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Rating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MangaBakaId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? AniListId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MalId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? KitsuId,
    /// <summary>Left out of library list rows: only the series page and the catalogue modal show them.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<MetadataLink>? Links,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? NumberingClash,
    DateTime Added,
    /// <summary>
    /// Chapters the user asked for, plus any already downloaded. The denominator every progress
    /// surface reports. Named for <see cref="Chapter.Wanted"/> rather than called "ChapterCount"
    /// because <c>LibraryCompositionTotalsDto.ChapterCount</c> is every chapter and the two used to
    /// share a name.
    /// </summary>
    int WantedChapterCount,
    int ChapterFileCount,
    /// <summary>
    /// Every chapter known to exist, wanted or not. Only differs from
    /// <see cref="WantedChapterCount"/> when unwanted chapters have no file — the UI falls back to
    /// this so a series with nothing wanted reads "0 / 207" rather than a meaningless "0 / 0".
    /// </summary>
    int KnownChapterCount,
    /// <summary>Chapters queued but not yet actively downloading (Queued / RateLimited).</summary>
    int QueuedCount,
    /// <summary>Chapters actively in the download pipeline (fetching → importing).</summary>
    int DownloadingCount,
    bool HasAnime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AnimeName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AnimeStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AnimeEnd,
    /// <summary>
    /// Downloaded chapters the caller has finished, counted from their completed progress rows
    /// (built-in reader and Kavita sync alike). Null when no progress exists for this series yet,
    /// distinct from 0 (tracked, but nothing read).
    /// </summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ReadChapterCount = null,
    /// <summary>
    /// Auto source matching is still queued or running (<see cref="Series.SourceMatchPending"/>).
    /// Adding a series returns before matching finishes, so the Sources card renders a spinner off
    /// this instead of "No sources linked", which would otherwise be what a freshly added series
    /// says for the half-minute the search takes.
    /// </summary>
    bool SourceMatchPending = false,
    /// <summary>
    /// A library import's files are registered but not linked yet (<see cref="Series.PendingImportLink"/>).
    /// The detail page keeps polling while this is set and refreshes the Files tab when it clears.
    /// </summary>
    bool ImportLinkPending = false,
    /// <summary>
    /// <see cref="IncognitoMode"/> as a string: "Off", "ScrobbleOnly" (excluded from tracker
    /// pushes only), or "Full" (also excluded from Rewind/reading-history stats).
    /// </summary>
    string Incognito = "Off",
    /// <summary>
    /// <em>This user's</em> <see cref="SeriesNotificationMode"/> for the series as a string:
    /// "Default" (follow their global setting), "All", "Reading" or "Muted". Per-user like
    /// <see cref="Rating"/>, so it is passed in rather than read off the shared entity.
    /// </summary>
    string NotificationMode = "Default")
{
    /// <summary>
    /// Non-fatal problems from <c>Add</c> — the series exists, but something best-effort around it
    /// didn't (folder creation, source matching). Null everywhere else; the series still gets
    /// created, so these can't be errors, but silently returning 201 hid them entirely.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SeriesOperationDto? Operation { get; init; }

    /// <summary>
    /// <see cref="AltTitles"/> as bare names, which is all the title search reads. Library list rows
    /// only, where they replace the titles with their languages.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AltTitleNames { get; init; }

    /// <summary>
    /// Source keys with a <see cref="SourceMapping"/> on this series, enabled or not. Empty means
    /// nothing is linked, which is the state the Library's source filter mainly exists to surface.
    /// <para>
    /// Init-only rather than positional because only the Library list fills these in — every other
    /// endpoint returning a <see cref="SeriesDto"/> would pay two extra queries for something no
    /// caller reads. An empty list on those responses therefore means "not loaded", not "none
    /// linked"; the Library grid is the only consumer and it always has the list endpoint's copy.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>
    /// The subset of <see cref="Sources"/> that would actually run: mapping enabled <em>and</em> the
    /// source not globally switched off (<c>sources.disabled</c>). Both switches are independent, so
    /// the UI can't derive this from <see cref="Sources"/> alone.
    /// </summary>
    public IReadOnlyList<string> EnabledSources { get; init; } = [];

    /// <summary>
    /// Distinct <see cref="ChapterFile.SourceName"/> values among the series' downloaded files. Not
    /// the same question as <see cref="Sources"/>: files stay on disk after their mapping is removed
    /// or the source is switched off, and imported files carry whatever name the importer wrote.
    /// </summary>
    public IReadOnlyList<string> FileSources { get; init; } = [];

    /// <summary>
    /// When the caller last touched a chapter of this series in the reader, or null if never. Filled
    /// only by the Library list, for its "Recently read" sort.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastReadAt { get; init; }

    /// <summary>When the newest chapter file landed in this series, or null with no files. Library list only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastDownloadedAt { get; init; }

    /// <summary>
    /// The caller's unread files in the series' latest batch (<see cref="Services.NewChapterBatch"/>),
    /// the "N new" pill Home's Recently added rail shows too. Filled by the list and detail endpoints.
    /// </summary>
    public int NewChapterCount { get; init; }

    /// <summary>
    /// The colour the cover lends to the card's foot (<see cref="CoverAccentCache"/>), as <c>#rrggbb</c>,
    /// or null when the art has no hue. Library list only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverAccent { get; init; }

    /// <summary>The newest release date among this series' known chapters, or null when none has one. Library list only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LatestChapterAt { get; init; }

    /// <summary>
    /// MangaBaka's aggregate score on a 0–10 scale, read from the local dump. Library list only; null
    /// without a MangaBaka link, without the dump, or when MangaBaka has no score for the series.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CommunityRating { get; init; }

    /// <summary>Bytes of every chapter file the series has on disk. Library list only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SizeOnDisk { get; init; }

    /// <summary>
    /// When the monitored refresh next syncs this series, or null when it never will (archived, no
    /// enabled source, finished, or still waiting on an import link). A series that is due carries
    /// a time already past: its last check, else when it was added. Library list only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? NextCheckAt { get; init; }

    /// <summary>
    /// Personal time left, based on timed chapters from the built-in reader. Filled only by the
    /// detail endpoint; null when fewer than three comparable chapters have timing data.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadingTimeEstimateDto? ReadTimeEstimate { get; init; }

    /// <summary>The series' own upgrade profile pin. Null means it follows the instance default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UpgradeProfileId { get; init; }

    /// <summary>When the series was archived, or null while it is active.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ArchivedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ArchivedByUserId { get; init; }

    /// <summary>
    /// The series page should offer "finished, archive it?" to this caller. Detail endpoint only, and
    /// already false for a caller without ArchiveSeries.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArchiveHintEligible { get; init; }

    /// <summary>
    /// Set when the series page should ask the caller whether they are done with a finished series
    /// (<see cref="Services.SeriesCompletion.AskAsync"/>): how many chapters they switched off, 0 when
    /// none. Null means no ask. Detail endpoint only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompleteHintLeftOut { get; init; }

    /// <summary>
    /// The series page should ask this caller to rate it: they finished it, have not rated it and
    /// have not dismissed the ask. Detail endpoint only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RateHintEligible { get; init; }

    /// <summary>The caller's "so far" score (1–10), or null. Never set alongside <see cref="Rating"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ProvisionalRating { get; init; }

    /// <summary>The caller's category scores (key to a whole 1-10), or null. Detail endpoint only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? RatingBreakdown { get; init; }

    /// <summary>The highest chapter number read when <see cref="ProvisionalRating"/> was set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ProvisionalAtChapter { get; init; }

    /// <summary>
    /// The caller finished the series (<c>ReadingState.Finished</c>). The stars set a final rating
    /// once this is true and a "so far" one while the series is part-read. Filled by the list and
    /// detail endpoints.
    /// </summary>
    public bool Finished { get; init; }

    /// <summary>The caller's own <see cref="Maki.Core.Entities.ReadingStatus"/> name. Filled by the list and detail endpoints.</summary>
    public string ReadingStatus { get; init; } = nameof(Maki.Core.Entities.ReadingStatus.PlanToRead);

    /// <summary><see cref="ReadingStatus"/> was set by an auto rule rather than by the caller.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadingStatusAuto { get; init; }

    /// <summary>The series' prepare-ahead setting; null while the instance has it off. Detail endpoint only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SeriesPrepareAheadDto? PrepareAhead { get; init; }

    /// <summary>
    /// The "how is it so far?" prompt waiting for this caller: "hooked", "caughtUp", or null. Detail
    /// endpoint only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RatingCheckpoint { get; init; }

    /// <summary>"Default" | "On" | "Off": this series' choice about deleting read chapter files.</summary>
    public string ReadFileCleanup { get; init; } = nameof(Core.Entities.ReadFileCleanup.Default);

    /// <summary>Whether read files are actually being deleted, the series' choice and the instance switch combined. Detail endpoint only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadFileCleanupActive { get; init; }

    /// <summary>"Default" (follow the rules), "Never", or a stop every file of the series is converted at.</summary>
    public string PageConversion { get; init; } = nameof(PageConversionOverride.Default);

    /// <summary>The last upgrade scan pass over this series, or null when it has never been scanned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LastUpgradeScanDto? LastUpgradeScan { get; init; }

    /// <summary>
    /// Chapters whose file Maki deleted on purpose (<see cref="Chapter.FileRemovedAt"/>). Part of
    /// <see cref="WantedChapterCount"/> and not missing, so the UI adds it to
    /// <see cref="ChapterFileCount"/> wherever it means "chapters the user has had".
    /// </summary>
    public int RemovedChapterCount { get; init; }

    /// <summary>
    /// The total Reading and Downloads count against (<see cref="SeriesProgressScope.Wanted"/>): the
    /// chapters the reader wants, plus any they have, had or read. 0 when nothing is wanted.
    /// </summary>
    public int ProgressTotal { get; init; }

    /// <summary>Chapters had (on disk or removed on purpose) within <see cref="ProgressTotal"/>'s scope.</summary>
    public int ProgressHave { get; init; }

    /// <summary>
    /// What Read counts against: <see cref="ProgressHave"/> less downloaded chapters with Wanted off
    /// that are not read. Null on rows built without it; the client then uses <see cref="ProgressHave"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProgressReadable { get; init; }

    /// <summary><see cref="ReadChapterCount"/> clamped to <see cref="ProgressTotal"/>. Null when nothing has been read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProgressRead { get; init; }

    /// <summary>Listed chapters with a decimal number (<see cref="Chapter.IsSpecial"/>).</summary>
    public int ListedSpecials { get; init; }

    /// <summary>Listed chapters <see cref="ProgressTotal"/> leaves out because the user switched Wanted off.</summary>
    public int ProgressSkipped { get; init; }

    /// <summary>The series' pending torrent volume proposal, filled only by the detail endpoint.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PendingProposalId { get; init; }

    /// <summary>
    /// What volume first holds back from automatic source downloads, filled only by the detail
    /// endpoint and only while something is held (<see cref="Services.VolumeFirstGate"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VolumeHoldDto? VolumeHold { get; init; }

    /// <summary>
    /// Metadata fields a user set by hand (<see cref="Series.LockedFields"/>), camelCased:
    /// "title", "overview", "status", "totalChapters", "totalVolumes", "genres", "cover".
    /// </summary>
    public IReadOnlyList<string> LockedFields { get; init; } = [];

    public static IReadOnlyList<string> LockedFieldNames(SeriesMetadataField locked) =>
        Enum.GetValues<SeriesMetadataField>()
            .Where(f => f != SeriesMetadataField.None && (locked & f) == f)
            .Select(MetadataFieldName)
            .ToList();

    public static string MetadataFieldName(SeriesMetadataField field)
    {
        var name = field.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Where the UI fetches a series' poster. That route is one of the two API-key middleware
    /// carve-outs, so a plain <c>&lt;img src&gt;</c> loads it without a header.
    /// <para>
    /// Takes the two columns rather than the entity so the Home dashboard's rails — which project
    /// series into their own narrow shapes instead of materializing entities — can share it.
    /// </para>
    /// </summary>
    /// <param name="version">
    /// Stamped onto the URL as a cache-buster. The route itself never changes, so without this a
    /// browser that already rendered the cover keeps showing those bytes after a refresh overwrites
    /// the file in place. The cover file's write time is used when the file is there (read once per series, then cached by
    /// <see cref="CoverVersionCache"/>): it moves
    /// only when the bytes are rewritten, whereas <see cref="Series.LastMetadataRefresh"/> moves on
    /// every daily metadata refresh and would make browsers refetch every unchanged poster.
    /// <paramref name="version"/> is the fallback for a path that cannot be read.
    /// </param>
    public static string? CoverUrlFor(int seriesId, string? coverPath, DateTime? version = null) =>
        coverPath != null
            ? $"/api/v1/mediacover/{seriesId}/cover.jpg?v={CoverVersionCache.Get(coverPath) ?? (version ?? DateTime.UtcNow).Ticks}"
            : null;

    /// <param name="rating">
    /// The <em>viewing user's</em> score, from their <c>UserSeriesState</c> row. Passed in rather than
    /// read off the entity because it is no longer on it: a shared column meant one person's score was
    /// what every other person saw, and what got pushed to their tracker profiles.
    /// </param>
    /// <param name="titleLanguage">
    /// The caller's <c>ui.titlelanguage</c> setting ("ja,en"), or null for none. Resolved here rather
    /// than on the entity so <see cref="Series.Title"/> stays the one name the file system and
    /// sorting agree on — a preference that rewrote it would rename folders.
    /// </param>
    public static SeriesDto FromEntity(
        Series s, int wantedChapterCount = 0, int chapterFileCount = 0, int knownChapterCount = 0,
        int queuedCount = 0, int downloadingCount = 0, int? readChapterCount = null,
        List<int>? tagIds = null, double? rating = null, bool isAdmin = false,
        SeriesNotificationMode notificationMode = SeriesNotificationMode.Default,
        string? titleLanguage = null) => new(
        s.Id,
        s.Title,
        DisplayTitleFor(s, titleLanguage),
        s.SortTitle,
        s.OriginalTitle,
        [.. s.AltTitles.Select(t => new LocalizedTitleDto(t.Title, t.Language))],
        s.Status.ToString(),
        s.Type,
        s.Overview,
        s.Year,
        s.Genres,
        s.Tags,
        s.ContentRating,
        tagIds ?? [.. s.UserTags.Select(t => t.Id)],
        s.MonitorNewItems != NewChapterMonitorMode.None,
        s.MonitorNewItems.ToString(),
        s.RootFolderId,
        s.FolderName,
        // LibraryPaths.Resolve, not Path.Combine, so a root path saved with mixed separators still displays with one throughout.
        isAdmin && s.RootFolder is not null ? LibraryPaths.Resolve(s.RootFolder.Path, s.FolderName) : null,
        CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh),
        s.TotalChapters,
        s.TotalVolumes,
        s.AuthorStory,
        s.AuthorArt,
        s.Publisher,
        rating,
        s.MangaBakaId,
        s.AniListId,
        s.MalId,
        s.KitsuId,
        SeriesWebLinks.Labeled(s),
        s.NumberingClash,
        s.Added,
        wantedChapterCount,
        chapterFileCount,
        knownChapterCount,
        queuedCount,
        downloadingCount,
        s.HasAnime,
        string.IsNullOrWhiteSpace(s.AnimeName) ? null : s.AnimeName,
        s.AnimeStart,
        s.AnimeEnd,
        readChapterCount,
        s.SourceMatchPending,
        s.PendingImportLink != PendingImportLink.None,
        s.Incognito.ToString(),
        notificationMode.ToString())
    {
        UpgradeProfileId = s.UpgradeProfileId,
        ArchivedAt = s.ArchivedAt,
        ArchivedByUserId = s.ArchivedByUserId,
        ReadFileCleanup = s.ReadFileCleanup.ToString(),
        PageConversion = s.PageConversion.ToString(),
        LockedFields = LockedFieldNames(s.LockedFields),
        LastUpgradeScan = s.LastUpgradeScanUtc is { } at
            ? new LastUpgradeScanDto(at, s.LastUpgradeScanProbed ?? 0, s.LastUpgradeScanQueued ?? 0,
                s.LastUpgradeScanChecked, LastUpgradeScanDto.ParseSkips(s.LastUpgradeScanSkipsJson))
            : null
    };

    /// <summary>
    /// The title to render for a caller preferring <paramref name="titleLanguage"/>. Considers the
    /// alt titles first and <see cref="Series.OriginalTitle"/> last — the original title has no
    /// language tag of its own, so it can only answer a preference no tagged title matched.
    /// </summary>
    public static string DisplayTitleFor(Series s, string? titleLanguage) =>
        DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage);

    public static string DisplayTitleFor(
        string title, string? originalTitle, IReadOnlyList<LocalizedTitle> altTitles, string? titleLanguage)
    {
        var preferred = LocalizedTitle.ParsePreference(titleLanguage);
        if (preferred.Count == 0)
        {
            return title;
        }

        return LocalizedTitle.Pick(altTitles, preferred)
            ?? (preferred.Contains("native", StringComparer.OrdinalIgnoreCase) ? originalTitle : null)
            ?? title;
    }
}

public record SeriesOperationDto(Guid Id, string State, int SeriesId, long SignalRevision);

/// <param name="Checked">Null for scans recorded before it was kept.</param>
/// <param name="Skipped">Reason code to count, see <c>UpgradeScanResult.Skipped</c>.</param>
public record LastUpgradeScanDto(DateTime At, int Probed, int Queued, int? Checked, IReadOnlyDictionary<string, int> Skipped)
{
    public static IReadOnlyDictionary<string, int> ParseSkips(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new Dictionary<string, int>();
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new Dictionary<string, int>();
        }
        catch (System.Text.Json.JsonException)
        {
            return new Dictionary<string, int>();
        }
    }
}

/// <param name="Incognito">
/// "Off" | "ScrobbleOnly" | "Full", or null to let the per-content-rating rules
/// (<see cref="IncognitoRatingRules"/>) pick. Null is what an older client sends, so the rules have
/// to be the fallback rather than a hardcoded Off.
/// </param>
/// <param name="RootFolderId">Null lets the root folder rules pick.</param>
public record AddSeriesRequest(
    string MetadataProviderId,
    int? RootFolderId,
    bool Monitored = true,
    // Null follows the "Default monitoring for new series" setting.
    string? MonitorNewItems = null,
    string? Incognito = null,
    string? AddedFrom = null,
    Guid? ClientMutationId = null,
    int? UpgradeProfileId = null);

/// <param name="Reason">searching, proposal or downloading.</param>
/// <param name="Through">The highest chapter number held; null holds every chapter.</param>
/// <param name="Until">When the hold lapses on its own; null while the search runs.</param>
public sealed record VolumeHoldDto(string Reason, decimal? Through, int? ProposalId, DateTime? Until);
