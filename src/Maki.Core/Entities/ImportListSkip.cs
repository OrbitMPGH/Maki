namespace Maki.Core.Entities;

public enum ImportListSkipReason { Unmatched = 0, Removed = 1, Ignored = 2, Added = 3, Shortlisted = 4 }
public class ImportListSkip : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Service { get; set; } = "";
    public string RemoteId { get; set; } = "";
    public string Title { get; set; } = "";
    public ImportListSkipReason Reason { get; set; }
    public int? MangaBakaId { get; set; }
    public DateTime CreatedAt { get; set; }
}
