namespace Maki.Core.Progress;

public record UserMetrics {
    public long ChaptersRead { get; init; }
    public long VolumesRead { get; init; }
    public long ReadingSeconds { get; init; }
    public long SeriesFinished { get; init; }
    public long DaysRead { get; init; }
    public long CurrentStreak { get; init; }
    public long LongestStreak { get; init; }
    public long DistinctGenres { get; init; }
    public IReadOnlySet<string> TypesRead { get; init; } = new HashSet<string>();
    public long BestDaySeconds { get; init; }
    public long BestWeekendSeconds { get; init; }
    public long LongestSeriesFinished { get; init; }
    public long SeriesFullyRead { get; init; }
    public bool ReadAfterMidnight { get; init; }
    public bool ReadAtDawn { get; init; }
    public bool ResumedAbandonedSeries { get; init; }
    public bool ReadOnNewYearsDay { get; init; }
    // Instance-wide, from the null-UserId events.
    public long LibrarySeries { get; init; }
    public long ChaptersDownloaded { get; init; }
    public IReadOnlyList<ReadingDay> Days { get; init; } = [];
}

public record ReadingDay(DateOnly Date, int Chapters, int Seconds);
