namespace Maki.Core.Entities;

public class SourceNearMiss {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string SourceName { get; set; } = "";
    public string SourceSeriesId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string? CoverUrl { get; set; }
    public string? Author { get; set; }
    public string? Language { get; set; }
    public string? Description { get; set; }
    public double Score { get; set; }
    public DateTime CreatedAt { get; set; } = UtcNow;
    public DateTime? DismissedAt { get; set; }
}
