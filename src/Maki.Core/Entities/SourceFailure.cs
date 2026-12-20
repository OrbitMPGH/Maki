namespace Maki.Core.Entities;

public class SourceFailure {
    public int Id { get; set; }
    public int SourceMappingId { get; set; }
    public SourceMapping? SourceMapping { get; set; }
    public int SeriesId { get; set; }
    public string ErrorKey { get; set; } = string.Empty;
    public DateTime OccurredAtUtc { get; set; }
}
