namespace Maki.Core.Entities;

public class PageConversionHistory {
    public int Id { get; set; }
    public int ChapterFileId { get; set; }
    public int SeriesId { get; set; }
    public int? ChapterId { get; set; }
    public string? PassId { get; set; }
    public string? TrashPath { get; set; }
    public long? TrashBytes { get; set; }
    public string Action { get; set; } = "";
    public long BytesBefore { get; set; }
    public long BytesAfter { get; set; }
    public string? SourceFormat { get; set; }
    public string? ResultFormat { get; set; }
    public string? SplitPages { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UndoneAtUtc { get; set; }
}
