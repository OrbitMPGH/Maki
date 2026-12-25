using Maki.Core.Security;

namespace Maki.Core.Entities;

/// <summary>
/// Where a title sits on a tracker's manga list. Titles the reader only plans to read are never
/// stored, so there is no value for them. Stored as an integer: append only, never renumber or reuse.
/// </summary>
public enum MangaListStatus { Reading = 0, Completed = 1, Paused = 2, Dropped = 3 }

/// <summary>
/// One title from a connected tracker's manga list, kept as evidence of what the reader has read
/// outside Maki. It never adds anything to the library. The title itself is left out, so a copy of the
/// database names nothing the ids do not.
/// </summary>
public class MangaListSignal : IUserOwned
{
    public long Id { get; set; }
    public int UserId { get; set; }

    /// <summary>The tracker's <c>Name</c>, such as "anilist".</summary>
    public string Service { get; set; } = string.Empty;

    /// <summary>The title's id on <see cref="Service"/>.</summary>
    public string RemoteId { get; set; } = string.Empty;

    /// <summary>The catalogue series the title resolved to. Null when none did.</summary>
    public long? MangaBakaId { get; set; }

    public MangaListStatus Status { get; set; }

    /// <summary>The reader's score on the 1-10 scale. Null when they gave none.</summary>
    public double? Score { get; set; }

    /// <summary>Chapters read. Null when the tracker did not say.</summary>
    public int? ChaptersRead { get; set; }

    /// <summary>Chapters the work has. Null while it is running or unknown.</summary>
    public int? TotalChapters { get; set; }

    /// <summary>Best guess at the last day they read it. Null when the list gives none worth trusting.</summary>
    public DateOnly? LastReadOn { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
