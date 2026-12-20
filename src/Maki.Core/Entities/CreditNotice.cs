namespace Maki.Core.Entities;

public class CreditNotice {
    public const int MaxNameLength = 100;
    public int Id { get; set; }
    public bool Whole { get; set; }
    public double Share { get; set; }
    public int Height { get; set; }
    public byte[] Rows { get; set; } = [];
    public byte[] Fingerprint { get; set; } = [];
    public bool Accepted { get; set; }
    public int Reads { get; set; }
    public string? Text { get; set; }
    public int OcrVersion { get; set; }
    public int TextVersion { get; set; }
    public CreditNoticeKind Kind { get; set; }
    public string? GroupName { get; set; }
    public CreditGroupSource GroupSource { get; set; }
    public string? SuggestedName { get; set; }
    public string? Invite { get; set; }
    public int NameVersion { get; set; }
    public CreditNoticeOverride Override { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public enum CreditNoticeKind { Unknown = 0, Group = 1, Site = 2 }
public enum CreditGroupSource { None = 0, Propagated = 1, Confirmed = 2 }
public enum CreditNoticeOverride { None = 0, Hide = 1, Keep = 2 }
public class CreditNoticeRead {
    public int Id { get; set; }
    public uint Crc { get; set; }
    public long Length { get; set; }
    public int Share { get; set; }
    public bool Bottom { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool Colour { get; set; }
    public int NoticeId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public class ChapterCreditNotice {
    public int Id { get; set; }
    public int ChapterId { get; set; }
    public int SeriesId { get; set; }
    public bool Tail { get; set; }
    public int Page { get; set; }
    public int Share { get; set; }
    public int NoticeId { get; set; }
    public bool Accepted { get; set; }
}
