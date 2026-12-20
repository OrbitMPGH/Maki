namespace Maki.Core.Entities;

public class PendingReadImport : IUserOwned {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int UserId { get; set; }
    public string NumbersJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
}
