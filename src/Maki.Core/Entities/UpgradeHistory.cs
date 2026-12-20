namespace Maki.Core.Entities;

public class UpgradeHistory {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }
    public int ChapterFileId { get; set; }
    public int? QueueItemId { get; set; }
    public int ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public int? QueuedByUserId { get; set; }
    public string BeforeJson { get; set; } = "{}";
    public string AfterJson { get; set; } = "{}";
    public string? TrashPath { get; set; }
    public long TrashBytes { get; set; }
    public Guid? GroupId { get; set; }
    public string? DetailJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? RevertedAtUtc { get; set; }
}
