namespace Maki.Core.Entities;

public class Series {
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string SortTitle { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public List<LocalizedTitle> AltTitles { get; set; } = [];
    public SeriesStatus Status { get; set; }
    public string? Type { get; set; }
    public string? Overview { get; set; }
    public int? Year { get; set; }
    public List<string> Genres { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public string? ContentRating { get; set; }
    // Cross-provider IDs (populated from MangaBaka)
    public int? MangaBakaId { get; set; }
    public int? AniListId { get; set; }
    public int? MalId { get; set; }
    public int? KitsuId { get; set; }
    public string? MangaUpdatesId { get; set; }
    public string? MangaDexUuid { get; set; }
    public NewChapterMonitorMode MonitorNewItems { get; set; } = NewChapterMonitorMode.All;
    public int? UpgradeProfileId { get; set; }
    public ReadFileCleanup ReadFileCleanup { get; set; }
    public PageConversionOverride PageConversion { get; set; }
    public int? PrepareChapters { get; set; }
    public UpgradeProfile? UpgradeProfile { get; set; }
    public List<string> PreferredGroups { get; set; } = [];
    public List<string> BlockedGroups { get; set; } = [];
    public SourceOrderMode? SourceOrderMode { get; set; }
    public DateTime? LastUpgradeScanUtc { get; set; }
    public int? LastUpgradeScanProbed { get; set; }
    public int? LastUpgradeScanQueued { get; set; }
    public int? LastUpgradeScanChecked { get; set; }
    public string? LastUpgradeScanSkipsJson { get; set; }
    public DateTime? LastVolumeSearchUtc { get; set; }
    public DateTime? LastCheckAt { get; set; }
    public DateTime? NextCheckAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public int? ArchivedByUserId { get; set; }
    public DateTime? RestoredAt { get; set; }
    public DateTime? VolumeFirstPendingAt { get; set; }
    public int RootFolderId { get; set; }
    public RootFolder? RootFolder { get; set; }
    public string FolderName { get; set; } = string.Empty;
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
    public string? NumberingClash { get; set; }
    // Rating and the per-series reader override used to live here. They are per-reader, not per
    // series, so they moved to UserSeriesState — a shared column meant one person's score was
    // pushed to another person's tracker profile.
    public bool SourceMatchPending { get; set; }
    public PendingImportLink PendingImportLink { get; set; }
    public IncognitoMode Incognito { get; set; } = IncognitoMode.Off;
    public DateTime Added { get; set; }
    public DateTime? LastMetadataRefresh { get; set; }
    public SeriesMetadataField LockedFields { get; set; }
    public bool IsLocked(SeriesMetadataField field) => (LockedFields & field) == field;
    public List<Chapter> Chapters { get; set; } = [];
    public List<SourceMapping> SourceMappings { get; set; } = [];
    public List<Tag> UserTags { get; set; } = [];
}
