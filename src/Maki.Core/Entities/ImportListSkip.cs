namespace Maki.Core.Entities;

public enum ImportListSkipReason { Unmatched = 0, Removed = 1, Ignored = 2, Added = 3, Shortlisted = 4 }
public class ImportListSkip : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Service { get; set; } = string.Empty;
    public string RemoteId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public ImportListSkipReason Reason { get; set; }
    public int? MangaBakaId { get; set; }
    public DateTime CreatedAt { get; set; }
}
