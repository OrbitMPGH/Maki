using Maki.Core.Security;

namespace Maki.Core.Entities;

/// <summary>How a weekly issue ended. Stored as an integer: append only, never renumber or reuse.</summary>
public enum WeeklyIssueOutcome
{
    /// <summary>At least one pick was published.</summary>
    Published = 1,

    /// <summary>The reader has no eligible positive signal to choose from. Revisited when one arrives.</summary>
    InsufficientSignals = 2,

    /// <summary>The selector ran and nothing passed the exclusions. Stays empty for the week.</summary>
    NoMatches = 3,
}

/// <summary>Which list a pick was taken from. Stored as an integer: append only.</summary>
public enum WeeklyPickSource
{
    /// <summary>The focused query, outside the whole-shelf top 200.</summary>
    FocusOutside = 1,

    /// <summary>The whole-shelf ranking, below its first page.</summary>
    ShelfBelow = 2,

    /// <summary>An adjacent pick with its own supporting evidence.</summary>
    Wildcard = 3,

    /// <summary>The focused query, inside the whole-shelf top 200 because nothing outside it qualified.</summary>
    FocusInside = 4,
}

/// <summary>
/// One reader's Discover Weekly for one local week. Written once, atomically with its picks, and
/// never regenerated after that, so Home and Discover show the same picks in the same order all week.
/// </summary>
public class WeeklyIssue : IUserOwned
{
    public long Id { get; set; }
    public int UserId { get; set; }

    /// <summary>The Monday the week starts on, in the reader's time zone when it was generated.</summary>
    public DateOnly WeekStart { get; set; }

    public DateTime GeneratedAtUtc { get; set; }
    public WeeklyIssueOutcome Outcome { get; set; }

    /// <summary>The interest the focused query used (a story tag), or null for the reader's favourites.</summary>
    public string? Focus { get; set; }

    /// <summary>The seeds of the focused query, comma separated MangaBaka ids.</summary>
    public string FocusSeedIds { get; set; } = "";

    /// <summary>Which version of the selector wrote this issue, so later tuning can be told apart.</summary>
    public int SelectorVersion { get; set; }

    /// <summary>How many eligible signals the reader had. An insufficient issue is retried once this grows.</summary>
    public int SignalCount { get; set; }

    /// <summary>Set once the optional inbox notification for this week went out, so it goes out once.</summary>
    public DateTime? NotifiedAtUtc { get; set; }

    public List<WeeklyPick> Picks { get; set; } = [];
}

/// <summary>One pick of a <see cref="WeeklyIssue"/>. Never stores display text: reasons are a key and ids.</summary>
public class WeeklyPick : IUserOwned
{
    public long Id { get; set; }
    public long IssueId { get; set; }

    /// <summary>Repeated from the issue so a work can be unique per reader across every week.</summary>
    public int UserId { get; set; }

    public int Position { get; set; }

    /// <summary>
    /// The work this pick stands for: the canonical MangaBaka id at selection time. Unique per reader,
    /// which is what keeps a work from being offered twice.
    /// </summary>
    public long WorkId { get; set; }

    /// <summary>The MangaBaka id the pick was selected as. Usually equal to <see cref="WorkId"/>.</summary>
    public long CatalogueId { get; set; }

    /// <summary>The franchise component at selection time. Diagnostic only: components renumber per index build.</summary>
    public int? FranchiseRef { get; set; }

    public WeeklyPickSource Source { get; set; }

    /// <summary>A reason key (<c>feel</c>, <c>coread</c>, <c>theme</c>, <c>readers</c>, <c>focus</c>).</summary>
    public string ReasonKey { get; set; } = "";

    /// <summary>The story tag a <c>theme</c> reason names. Catalogue data, not a caption.</summary>
    public string? ReasonTerm { get; set; }

    /// <summary>MangaBaka ids of the reader's titles the reason can name, best first, comma separated.</summary>
    public string SupportingIds { get; set; } = "";
}

/// <summary>
/// When a reader last actually saw a catalogue title on a discovery surface (at least half of the
/// card on screen for a second). Kept apart from recommendation feedback: seeing is not an opinion.
/// Expires after <see cref="RetentionDays"/>.
/// </summary>
public class DiscoverySighting : IUserOwned
{
    public const int RetentionDays = 90;

    public int UserId { get; set; }
    public long MangaBakaId { get; set; }
    public DateTime LastSeenUtc { get; set; }
}
