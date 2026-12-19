namespace Maki.Core.Notifications;

public class WebhookNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public NotificationType Type => NotificationType.Webhook;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Webhook,
    [
        new("url", NotificationFieldKind.Url, Required: true, Placeholder: "https://example.com/hook"),
        new("bearerToken", NotificationFieldKind.Secret),
    ]);

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var config = NotificationConfig.Webhook(connection.ConfigJson);
        if (string.IsNullOrWhiteSpace(config.Url))
            throw new InvalidOperationException("Webhook URL is not configured");

        var payload = new
        {
            eventType = message.EventType.ToString(),
            level = message.Level.ToString(),
            title = message.Title,
            body = message.Body,
            seriesTitle = message.SeriesTitle,
            seriesId = message.SeriesId,
            chapterNumber = message.ChapterNumber,
            url = message.Url,
        };
        return NotificationHttp.PostJsonAsync(httpClientFactory, "Webhook", config.Url, payload, ct, bearerToken: config.BearerToken);
    }
}
