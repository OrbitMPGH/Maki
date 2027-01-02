using System.Text.Json.Serialization;
using Maki.Core.Releases;

namespace Maki.Api.Dtos;

/// <summary>
/// What the series page and the Upcoming tab say about a series' next chapter. The window is a
/// span with a measured confidence, never a promised date; only <see cref="AnnouncedAt"/> is a
/// date, and only because a source stated it.
/// </summary>
/// <param name="Interval">Median gap between release days, in days.</param>
/// <param name="Spread">Median distance of a gap from <see cref="Interval"/>, in days.</param>
/// <param name="Hits">How many of the last <see cref="Checked"/> releases landed inside the window drawn for them.</param>
/// <param name="AnnouncedBy">Display name of the source that announced <see cref="AnnouncedAt"/>.</param>
/// <param name="Refreshing">False when the monitored refresh no longer visits the series (finished and caught up, or no usable source).</param>
public record ReleaseOutlookDto(
    CadenceState State,
    int ReleaseDays,
    double? Interval,
    double? Spread,
    DateTime? LastRelease,
    DateTime? WindowStart,
    DateTime? WindowEnd,
    double Confidence,
    int Hits,
    int Checked,
    DateTime? AnnouncedAt,
    string? AnnouncedBy,
    bool Refreshing,
    RefreshTier RefreshTier,
    DateTime? LastCheckAt,
    DateTime? NextCheckAt)
{
    /// <summary>The last release days the estimate worked from, oldest first. Only for a single series.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReleaseDayDto>? Releases { get; init; }

    /// <summary>The year MangaBaka says the series ended. Only for a single, finished series.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EndYear { get; init; }
}

/// <summary>One day on which chapters came out.</summary>
/// <param name="At">The latest release of that day.</param>
/// <param name="Label">The highest chapter number of the day, or null when none of them has one.</param>
/// <param name="Chapters">How many chapters, the same number in two languages counted once.</param>
public record ReleaseDayDto(DateTime At, string? Label, int Chapters);

public record UpcomingSeriesDto(int SeriesId, string Title, string? CoverUrl, ReleaseOutlookDto Outlook);
