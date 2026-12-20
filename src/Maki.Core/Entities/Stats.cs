namespace Maki.Core.Entities;

public enum StatsEventType {
    SeriesAdded = 0, SeriesRemoved = 1, ChapterDownloaded = 2, ChaptersRead = 3, VolumesRead = 4, SeriesFinished = 5,
    ReadingTime = 6}
public class StatsEvent {
    public long Id { get; set; }
    public StatsEventType Type { get; set; }
    public DateTime Timestamp { get; set; }
    public int? UserId { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public bool HiddenAfterRemoval { get; set; }
    public int? KavitaSeriesId { get; set; }
    public string? SeriesKey { get; set; }
    public string SeriesTitle { get; set; } = string.Empty;
    public int Value { get; set; } = 1;
    public string? PayloadJson { get; set; }
}

public class ReadingState : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int? KavitaSeriesId { get; set; }
    public int? SeriesId { get; set; }
    public string Title { get; set; } = string.Empty;
    public double MaxChapter { get; set; }
    public double MaxVolume { get; set; }
    public bool Finished { get; set; }
    public DateTime LastProgressAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
