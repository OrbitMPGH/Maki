namespace Maki.Core.Entities;

/// <summary>What the last real search of one source for one series said.</summary>
public enum SourceSearchOutcome
{
    NoMatch = 0,
    NearMiss = 1,
    Failed = 2,
}

/// <summary>
/// When one source was last asked about one series and when source discovery may ask it again. A
/// source with no row for a series has never been searched for it; a source with a mapping has no
/// row, since the mapping is its state.
/// </summary>
public class SourceSearchState
{
    public int SeriesId { get; set; }
    public string SourceName { get; set; } = string.Empty;

    /// <summary>The last search that reached the site (not a cooldown skip).</summary>
    public DateTime LastAttemptAt { get; set; }

    public SourceSearchOutcome LastOutcome { get; set; }

    /// <summary>Answers in a row that matched nothing.</summary>
    public int NoMatchStreak { get; set; }

    /// <summary>Searches in a row that failed.</summary>
    public int FailureStreak { get; set; }

    public DateTime NextSearchAt { get; set; }
}
