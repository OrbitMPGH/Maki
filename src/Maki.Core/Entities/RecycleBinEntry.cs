namespace Maki.Core.Entities;

public enum RecycleReason { DeleteFile, RemoveChapter, SeriesDelete, SeriesArchive }
public class RecycleBinEntry {
    public int Id { get; set; }
    public int RootFolderId { get; set; }
    public string RootPath { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public string BinPath { get; set; } = "";
    public int SeriesId { get; set; }
    public string SeriesTitle { get; set; } = "";
    public int? ChapterFileId { get; set; }
    public string? FileJson { get; set; }
    public string ChaptersJson { get; set; } = "[]";
    public long Size { get; set; }
    public RecycleReason Reason { get; set; }
    public DateTime DeletedAtUtc { get; set; }
    public int? DeletedByUserId { get; set; }
    public string? DeletedByName { get; set; }
}
