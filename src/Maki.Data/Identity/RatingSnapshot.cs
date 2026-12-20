namespace Maki.Data.Identity;

public class RatingSnapshot : IUserOwned {
    public long Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public double Rating { get; set; }
    public bool Final { get; set; }
    public string? BreakdownJson { get; set; }
    public double? AtChapter { get; set; }
    public RatingSnapshotOrigin Origin { get; set; }
    public DateTime CreatedAt { get; set; }
}
