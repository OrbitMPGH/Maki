namespace Maki.Core.Entities;

public class CreditBankEntry {
    public int Id { get; set; }
    public bool Tail { get; set; }
    public int SeriesId { get; set; }
    public int? SourceChapterId { get; set; }
    public byte[] Strip { get; set; } = [];
    public int SignatureFirst { get; set; }
    public byte[] Signature { get; set; } = [];
    public int Hits { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
