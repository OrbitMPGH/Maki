namespace Maki.Core.Entities;

public class UpgradeAttempt {
    public int Id { get; set; }
    public int ChapterId { get; set; }
    public int SeriesId { get; set; }
    public int SourceMappingId { get; set; }
    public string SourceChapterId { get; set; } = string.Empty;
    public int ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public string Reason { get; set; } = string.Empty;
    public bool Probed { get; set; }
    public int? CandidatePageCount { get; set; }
    public int? CandidateWidth { get; set; }
    public int? CandidateScore { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
