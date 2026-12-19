namespace Maki.Core.Notifications;

public class SlackWebhookNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public NotificationType Type => NotificationType.SlackWebhook;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.SlackWebhook,
    [
        new("webhookUrl", NotificationFieldKind.Url, Required: true, Placeholder: "https://hooks.slack.com/services/..."),
        new("channel", NotificationFieldKind.Text, Placeholder: "#manga"),
    ]);

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var webhookUrl = fields.Require("webhookUrl");
        var headline = string.IsNullOrWhiteSpace(message.SeriesTitle) && NotificationHttp.AbsoluteUrl(message) is { } url
            ? $"<{url}|{Escape(message.Title)}>"
            : Escape(message.Title);

        var payload = new Dictionary<string, object?> { ["text"] = $"*{headline}*\n{Escape(message.Body)}" };
        if (fields["channel"] is { } channel) payload["channel"] = channel;
        if (Attachment(message) is { } attachment) payload["attachments"] = new[] { attachment };

        return NotificationHttp.PostJsonAsync(httpClientFactory, "Slack", webhookUrl, payload, ct);
    }

    private static object? Attachment(NotificationMessage message)
    {
        var fields = new List<object>();
        if (!string.IsNullOrWhiteSpace(message.SeriesTitle))
            fields.Add(new { title = Escape(message.SeriesLabel), value = Escape(message.SeriesTitle), @short = true });
        if (!string.IsNullOrWhiteSpace(message.ChapterNumber))
            fields.Add(new { title = Escape(message.ChapterLabel), value = Escape(message.ChapterNumber), @short = true });
        if (fields.Count == 0) return null;

        var attachment = new Dictionary<string, object?>
        {
            ["color"] = $"#{NotificationHttp.PaletteColor(message):x6}",
            ["fields"] = fields,
        };
        if (!string.IsNullOrWhiteSpace(message.SeriesTitle))
        {
            attachment["title"] = Escape(message.SeriesTitle);
            if (NotificationHttp.AbsoluteUrl(message) is { } url) attachment["title_link"] = url;
        }
        return attachment;
    }

    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
