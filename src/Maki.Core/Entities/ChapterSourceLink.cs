namespace Maki.Core.Entities;

public class ChapterSourceLink {
    public int ChapterId { get; set; }
    public Chapter? Chapter { get; set; }
    public int SourceMappingId { get; set; }
    public SourceMapping? SourceMapping { get; set; }
    public string SourceChapterId { get; set; } = string.Empty;
    public string? NumberRaw { get; set; }
    public int? Volume { get; set; }
    public string? Title { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? Group { get; set; }
    public int? PageCount { get; set; }
    public string? PageHashes { get; set; }
    public string? StripHashes { get; set; }
    public string? Parts { get; set; }
    public string? Url { get; set; }
    public DateTime? FirstSeenAt { get; set; }
}
