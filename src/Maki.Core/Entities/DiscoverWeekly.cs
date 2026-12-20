namespace Maki.Core.Entities;

public enum WeeklyIssueOutcome { Published = 1, InsufficientSignals = 2, NoMatches = 3 }
public enum WeeklyPickSource { FocusOutside = 1, ShelfBelow = 2, Wildcard = 3, FocusInside = 4 }
public class WeeklyIssue : IUserOwned {
    public long Id { get; set; }
    public int UserId { get; set; }
    public DateOnly WeekStart { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public WeeklyIssueOutcome Outcome { get; set; }
    public string? Focus { get; set; }
    public string FocusSeedIds { get; set; } = "";
    public int SelectorVersion { get; set; }
    public int SignalCount { get; set; }
    public DateTime? NotifiedAtUtc { get; set; }
    public List<WeeklyPick> Picks { get; set; } = [];
}

public class WeeklyPick : IUserOwned {
    public long Id { get; set; }
    public long IssueId { get; set; }
    public int UserId { get; set; }
    public int Position { get; set; }
    public long WorkId { get; set; }
    public long CatalogueId { get; set; }
    public int? FranchiseRef { get; set; }
    public WeeklyPickSource Source { get; set; }
    public string ReasonKey { get; set; } = "";
    public string? ReasonTerm { get; set; }
    public string SupportingIds { get; set; } = "";
}

public class DiscoverySighting : IUserOwned {
    public const int RetentionDays = 90;
    public int UserId { get; set; }
    public long MangaBakaId { get; set; }
    public DateTime LastSeenUtc { get; set; }
}
