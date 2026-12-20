namespace Maki.Core.Entities;

public class SourceNearMiss {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string SourceSeriesId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? CoverUrl { get; set; }
    public string? Author { get; set; }
    public string? Language { get; set; }
    public string? Description { get; set; }
    public double Score { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? DismissedAt { get; set; }
}
