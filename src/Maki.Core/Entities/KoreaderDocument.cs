namespace Maki.Core.Entities;

public enum KoreaderDigestKind { Binary = 0, FileName = 1 }
public class KoreaderDocument {
    public int Id { get; set; }
    public int ChapterFileId { get; set; }
    public KoreaderDigestKind Kind { get; set; }
    public string Digest { get; set; } = string.Empty;
    public string? FileVersion { get; set; }
    public DateTime CreatedAt { get; set; }
}
