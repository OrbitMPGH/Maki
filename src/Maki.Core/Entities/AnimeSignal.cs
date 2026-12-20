namespace Maki.Core.Entities;

public enum AnimeWatchStatus { Watching = 0, Completed = 1, OnHold = 2, Dropped = 3, Planning = 4 }
public class AnimeSignal : IUserOwned {
    public long Id { get; set; }
    public int UserId { get; set; }
    public string Service { get; set; } = string.Empty;
    public long AnimeId { get; set; }
    public long? MalAnimeId { get; set; }
    public string? Title { get; set; }
    public int? Score { get; set; }
    public AnimeWatchStatus Status { get; set; }
    public string? Format { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public int? Episodes { get; set; }
    public int? Progress { get; set; }
    public DateTime? ListUpdatedAtUtc { get; set; }
    public long? MangaBakaId { get; set; }
    public long? AniListMangaId { get; set; }
    public long? MalMangaId { get; set; }
    public DateTime? MatchAttemptedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
