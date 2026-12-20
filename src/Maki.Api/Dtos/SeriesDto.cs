namespace Maki.Api.Dtos;

public record ReadingTimeEstimateDto(int Seconds, int RemainingChapters, string Style, int SampleChapters, bool SeriesSpecific);
public record LocalizedTitleDto(string Title, string? Language);
public record SeriesLookupDto(int Id, int? MangaBakaId, string? CoverUrl, bool Archived, string? DisplayTitle = null);
public record SeriesPrepareAheadDto(int? Chapters, int DefaultChapters, int Days);

public record SeriesDto(
    int Id, string Title, string DisplayTitle, string SortTitle, string? OriginalTitle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<LocalizedTitleDto>? AltTitles, string Status,
    string? Type, string? Overview, int? Year, List<string> Genres, List<string> MetadataTags, string? ContentRating,
    List<int> TagIds, bool Monitored, string MonitorNewItems, int RootFolderId, string FolderName, string? RootFolderPath,
    string? CoverUrl, int? TotalChapters, int? TotalVolumes, string? AuthorStory, string? AuthorArt, string? Publisher,
    double? Rating, int? MangaBakaId, int? AniListId, int? MalId, int? KitsuId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<MetadataLink>? Links, string? NumberingClash,
    DateTime Added, int WantedChapterCount, int ChapterFileCount, int KnownChapterCount, int QueuedCount, int DownloadingCount,
    bool HasAnime, string? AnimeName, string? AnimeStart, string? AnimeEnd, int? ReadChapterCount = null,
    bool SourceMatchPending = false, bool ImportLinkPending = false, string Incognito = "Off", string NotificationMode = "Default") {
    public IReadOnlyList<string>? Warnings { get; init; }
    public SeriesOperationDto? Operation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AltTitleNames { get; init; }
    public IReadOnlyList<string> Sources { get; init; } = [];
    public IReadOnlyList<string> EnabledSources { get; init; } = [];
    public IReadOnlyList<string> FileSources { get; init; } = [];
    public DateTime? LastReadAt { get; init; }
    public DateTime? LastDownloadedAt { get; init; }
    public int NewChapterCount { get; init; }
    public string? CoverAccent { get; init; }
    public DateTime? LatestChapterAt { get; init; }
    public double? CommunityRating { get; init; }
    public long? SizeOnDisk { get; init; }
    public DateTime? NextCheckAt { get; init; }
    public ReadingTimeEstimateDto? ReadTimeEstimate { get; init; }
    public int? UpgradeProfileId { get; init; }
    public DateTime? ArchivedAt { get; init; }
    public int? ArchivedByUserId { get; init; }
    public bool ArchiveHintEligible { get; init; }
    public int? CompleteHintLeftOut { get; init; }
    public bool RateHintEligible { get; init; }
    public double? ProvisionalRating { get; init; }
    public IReadOnlyDictionary<string, int>? RatingBreakdown { get; init; }
    public double? ProvisionalAtChapter { get; init; }
    public bool Finished { get; init; }
    public string ReadingStatus { get; init; } = nameof(Maki.Core.Entities.ReadingStatus.PlanToRead);
    public bool ReadingStatusAuto { get; init; }
    public SeriesPrepareAheadDto? PrepareAhead { get; init; }
    public string? RatingCheckpoint { get; init; }
    public string ReadFileCleanup { get; init; } = nameof(Core.Entities.ReadFileCleanup.Default);
    public bool ReadFileCleanupActive { get; init; }
    public string PageConversion { get; init; } = nameof(PageConversionOverride.Default);
    public LastUpgradeScanDto? LastUpgradeScan { get; init; }
    public int RemovedChapterCount { get; init; }
    public int ProgressTotal { get; init; }
    public int ProgressHave { get; init; }
    public int? ProgressReadable { get; init; }
    public int? ProgressRead { get; init; }
    public int ListedSpecials { get; init; }
    public int ProgressSkipped { get; init; }
    public int? PendingProposalId { get; init; }
    public VolumeHoldDto? VolumeHold { get; init; }
    public IReadOnlyList<string> LockedFields { get; init; } = [];
    public static IReadOnlyList<string> LockedFieldNames(SeriesMetadataField locked) =>
        locked == SeriesMetadataField.None
            ? []
            : Enum.GetValues<SeriesMetadataField>().Where(f => f != SeriesMetadataField.None && (locked & f) == f)
                .Select(MetadataFieldName)
                .ToList();
    public static string MetadataFieldName(SeriesMetadataField field) {
        var name = field.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static string? CoverUrlFor(int seriesId, string? coverPath, DateTime? version = null) =>
        coverPath != null
            ? $"/api/v1/mediacover/{seriesId}/cover.jpg?v={CoverVersionCache.Get(coverPath) ?? (version ?? DateTime.UtcNow).Ticks}"
            : null;
    public static SeriesDto FromEntity(
        Series s, int wantedChapterCount = 0, int chapterFileCount = 0, int knownChapterCount = 0, int queuedCount = 0,
        int downloadingCount = 0, int? readChapterCount = null, List<int>? tagIds = null, double? rating = null,
        bool isAdmin = false, SeriesNotificationMode notificationMode = SeriesNotificationMode.Default,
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
        notificationMode.ToString()) {
        UpgradeProfileId = s.UpgradeProfileId, ArchivedAt = s.ArchivedAt, ArchivedByUserId = s.ArchivedByUserId,
        ReadFileCleanup = s.ReadFileCleanup.ToString(), PageConversion = s.PageConversion.ToString(),
        LockedFields = LockedFieldNames(s.LockedFields),
        LastUpgradeScan = s.LastUpgradeScanUtc is { } at ? new LastUpgradeScanDto(at, s.LastUpgradeScanProbed ?? 0, s.LastUpgradeScanQueued ?? 0, s.LastUpgradeScanChecked, LastUpgradeScanDto.ParseSkips(s.LastUpgradeScanSkipsJson)) : null};
    public static string DisplayTitleFor(Series s, string? titleLanguage) =>
        DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage);
    public static string DisplayTitleFor(string title, string? originalTitle, IReadOnlyList<LocalizedTitle> altTitles, string? titleLanguage) {
        var preferred = LocalizedTitle.ParsePreference(titleLanguage);
        if (preferred.Count == 0) return title;
        return LocalizedTitle.Pick(altTitles, preferred)
            ?? (preferred.Contains("native", StringComparer.OrdinalIgnoreCase) ? originalTitle : null) ?? title;
    }
}

public record SeriesOperationDto(Guid Id, string State, int SeriesId, long SignalRevision);

public record LastUpgradeScanDto(DateTime At, int Probed, int Queued, int? Checked, IReadOnlyDictionary<string, int> Skipped) {
    public static IReadOnlyDictionary<string, int> ParseSkips(string? json) {
        if (string.IsNullOrEmpty(json)) return new Dictionary<string, int>();
        try {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new Dictionary<string, int>();
        } catch (System.Text.Json.JsonException) { return new Dictionary<string, int>(); }
    }
}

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

public sealed record VolumeHoldDto(string Reason, decimal? Through, int? ProposalId, DateTime? Until);
