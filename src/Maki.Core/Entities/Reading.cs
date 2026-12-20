namespace Maki.Core.Entities;

public class ChapterProgress : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }
    public int PageIndex { get; set; }
    public double PageOffset { get; set; }
    public int PageCount { get; set; }
    public bool Completed { get; set; }
    public bool External { get; set; }
    public DateTime? UnreadAt { get; set; }
    public bool Watched { get; set; }
    public int ReadSeconds { get; set; }
    public int ReportedSeconds { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public bool BulkMarked { get; set; }
    public DateTime? CountedAt { get; set; }
    public string? RecentOpIds { get; set; }
}

public class ReadingProfile : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string PrefsJson { get; set; } = string.Empty;
    public string SeriesTypes { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public IReadOnlyList<string> Types() =>
        SeriesTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public class ReaderBookmark : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }
    public int PageIndex { get; set; }
    public DateTime CreatedAt { get; set; }
}
