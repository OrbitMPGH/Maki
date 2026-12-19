namespace Maki.Core.Notifications;

public class NtfyNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public NotificationType Type => NotificationType.Ntfy;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Ntfy,
    [
        new("serverUrl", NotificationFieldKind.Url, Required: true, Placeholder: "https://ntfy.sh"),
        new("topic", NotificationFieldKind.Text, Required: true),
        new("token", NotificationFieldKind.Secret),
        new("priority", NotificationFieldKind.Number, Min: 1, Max: 5),
    ]);

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var serverUrl = fields.Require("serverUrl").TrimEnd('/');
        var payload = new Dictionary<string, object?>
        {
            ["topic"] = fields.Require("topic"),
            ["title"] = message.Title,
            ["message"] = NotificationHttp.PlainBody(message),
            ["priority"] = fields.Int("priority") ?? DefaultPriority(message),
            ["tags"] = new[] { message.Level switch { NotificationLevel.Error => "x", NotificationLevel.Warning => "warning", _ => EventTag(message.EventType) } },
        };
        if (NotificationHttp.AbsoluteUrl(message) is { } url) payload["click"] = url;

        return NotificationHttp.PostJsonAsync(httpClientFactory, "ntfy", serverUrl, payload, ct, bearerToken: fields["token"]);
    }

    internal static int DefaultPriority(NotificationMessage message) =>
        message.Level == NotificationLevel.Error ||
        message.EventType is NotificationEventType.DownloadFailed or NotificationEventType.HealthIssue ? 4 : 3;

    internal static string EventTag(NotificationEventType eventType) => eventType switch
    {
        NotificationEventType.Test => "bell",
        NotificationEventType.ChapterDownloaded => "inbox_tray",
        NotificationEventType.DownloadFailed => "x",
        NotificationEventType.NewChapterAvailable => "new",
        NotificationEventType.ImportCompleted => "package",
        NotificationEventType.HealthIssue => "warning",
        NotificationEventType.UpdateAvailable => "rocket",
        NotificationEventType.SeriesAdded => "heavy_plus_sign",
        NotificationEventType.SeriesRemoved => "wastebasket",
        NotificationEventType.RequestSubmitted => "raising_hand",
        NotificationEventType.RequestResolved => "white_check_mark",
        NotificationEventType.ManualMatchNeeded => "mag",
        NotificationEventType.SeriesStatusChanged => "arrows_counterclockwise",
        NotificationEventType.SeriesArchived => "card_file_box",
        _ => "bell",
    };
}
