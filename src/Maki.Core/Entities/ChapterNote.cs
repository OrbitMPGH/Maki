namespace Maki.Core.Entities;

public class ChapterNote {
    public const int MaxBodyLength = 4000;
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int ChapterId { get; set; }
    public int? AuthorId { get; set; }
    public int? ParentId { get; set; }
    public int? PageIndex { get; set; }
    public NoteVisibility Visibility { get; set; }
    public string Body { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? EditedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public bool DeletedByModerator { get; set; }
}

public enum NoteVisibility { Private = 0, Shared = 1 }
