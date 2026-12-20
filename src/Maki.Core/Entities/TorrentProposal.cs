namespace Maki.Core.Entities;

public enum TorrentProposalStatus { Pending = 0, Accepted = 1, Dismissed = 2, Expired = 3 }
public class TorrentProposal {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string ReleaseGuid { get; set; } = "";
    public string ReleaseInfoJson { get; set; } = "{}";
    public string Title { get; set; } = "";
    public string Indexer { get; set; } = "";
    public long SizeBytes { get; set; }
    public string SpanJson { get; set; } = "{}";
    public string ReasonsJson { get; set; } = "[]";
    public int UpgradeCount { get; set; }
    public int AlreadyMetCount { get; set; }
    public int SkippedCount { get; set; }
    public int MissingCount { get; set; }
    public int UnknownCount { get; set; }
    public int Score { get; set; }
    public bool VolumeFirst { get; set; }
    public TorrentProposalStatus Status { get; set; }
    public int? QueueItemId { get; set; }
    public int? ResolvedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
}
