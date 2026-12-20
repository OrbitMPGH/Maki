using Maki.Core.Inbox;

namespace Maki.Core.Entities;

public class UserNotification : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public InboxEventType Type { get; set; }
    public NotificationLevel Level { get; set; }
    public string? MessageKey { get; set; }
    public string? ParamsJson { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public int? SeriesId { get; set; }
    public int? ChapterId { get; set; }
    public string? Url { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public int RepeatCount { get; set; } = 1;
}
