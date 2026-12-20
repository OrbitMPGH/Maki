namespace Maki.Core.Entities;

public enum CreditJudge { Ocr, Colour }
public class ChapterCredits {
    public int ChapterId { get; set; }
    public int SeriesId { get; set; }
    public int ChapterFileId { get; set; }
    public long FileSize { get; set; }
    public string EdgeKey { get; set; } = string.Empty;
    public string ReferencesKey { get; set; } = string.Empty;
    public int PageCount { get; set; }
    public int BankSeen { get; set; }
    public int HeadPages { get; set; }
    public double HeadOffset { get; set; }
    public int TailPages { get; set; }
    public double TailOffset { get; set; }
    public int DetectorVersion { get; set; }
    public int TextVersion { get; set; }
    public int OcrVersion { get; set; }
    public CreditJudge Judge { get; set; }
    public string? CandidatesJson { get; set; }
    public bool Skipped { get; set; }
    public bool? ProbeHit { get; set; }
    public bool Failed { get; set; }
    public DateTime ScannedAtUtc { get; set; }
}
