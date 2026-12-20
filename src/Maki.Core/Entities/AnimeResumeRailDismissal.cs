namespace Maki.Core.Entities;

public class AnimeResumeRailDismissal : IUserOwned {
    public long Id { get; set; }
    public int UserId { get; set; }
    public int MangaBakaId { get; set; }
    public double? CoveredTo { get; set; }
    public DateTime DismissedAtUtc { get; set; }
}
