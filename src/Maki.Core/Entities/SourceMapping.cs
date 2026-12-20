namespace Maki.Core.Entities;

public class SourceMapping {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string SourceSeriesId { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? LanguageFilter { get; set; }
    public int Priority { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public DateTime? LastRefresh { get; set; }
    public string? LastError { get; set; }
    public DateTime? ChapterSnapshotAt { get; set; }
    public DateTime? AnnouncedNextReleaseAt { get; set; }
    public string? PublisherNumbers { get; set; }
    [JsonIgnore]
    public List<ChapterSourceLink> ChapterLinks { get; set; } = [];
    public SourceMappingOrigin Origin { get; set; } = SourceMappingOrigin.Unknown;
}
