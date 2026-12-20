namespace Maki.Core.Entities;

public class SourceQualitySample {
    public int Id { get; set; }
    public int SourceMappingId { get; set; }
    public SourceMapping? SourceMapping { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }
    public SourceQualityOrigin Origin { get; set; }
    public int PageCount { get; set; }
    public int MedianWidth { get; set; }
    public int MedianHeight { get; set; }
    public long SizeBytes { get; set; }
    public string? ImageFormat { get; set; }
    public double? UpscaleFactor { get; set; }
    public DateTime MeasuredAtUtc { get; set; }
}

public enum SourceQualityOrigin { Library = 0, Download = 1, Probe = 2 }
