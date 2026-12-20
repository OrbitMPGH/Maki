namespace Maki.Core.Entities;

public class ShortlistEntry : IUserOwned {
    public const int MaxPerUser = 2000;
    public const int TitleMaxLength = 300;
    public const int NoteMaxLength = 500;
    public const int SavedFromDetailMaxLength = 200;
    public long Id { get; set; }
    public int UserId { get; set; }
    public int MangaBakaId { get; set; }
    public string Title { get; set; } = "";
    public string? Note { get; set; }
    public string SavedFrom { get; set; } = "";
    public string? SavedFromDetail { get; set; }
    public SeriesStatus? SavedStatus { get; set; }
    public int? SavedTotalChapters { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
