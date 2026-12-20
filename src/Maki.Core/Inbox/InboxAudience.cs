namespace Maki.Core.Inbox;

public enum InboxAudienceKind { User, Admins, SeriesTrackers }
public readonly record struct InboxAudience {
    private InboxAudience(InboxAudienceKind kind, int userId, int seriesId, int rootFolderId) {
        Kind = kind;
        UserId = userId;
        SeriesId = seriesId;
        RootFolderId = rootFolderId;
    }

    public InboxAudienceKind Kind { get; }
    public int UserId { get; }
    public int SeriesId { get; }
    public int RootFolderId { get; }
    public static InboxAudience User(int userId) => new(InboxAudienceKind.User, userId, 0, 0);
    public static InboxAudience Admins { get; } = new(InboxAudienceKind.Admins, 0, 0, 0);
    public static InboxAudience SeriesTrackers(int seriesId, int rootFolderId) =>
        new(InboxAudienceKind.SeriesTrackers, 0, seriesId, rootFolderId);
}
