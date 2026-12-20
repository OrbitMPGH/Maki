namespace Maki.Core.Inbox;

public record InboxMessage(
    string Key, IReadOnlyDictionary<string, object?>? Params = null, NotificationLevel Level = NotificationLevel.Info,
    int? SeriesId = null, int? ChapterId = null, string? Url = null, string? UnkeyedTitle = null, string? UnkeyedBody = null) {
    public static InboxMessage Unkeyed(
        string title, string body, NotificationLevel level = NotificationLevel.Info, string? url = null, int? seriesId = null,
        int? chapterId = null) =>
        new(string.Empty, Level: level, SeriesId: seriesId, ChapterId: chapterId, Url: url, UnkeyedTitle: title, UnkeyedBody: body);
    public static IReadOnlyDictionary<string, object?> Args(object values) =>
        values.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(values));
}
