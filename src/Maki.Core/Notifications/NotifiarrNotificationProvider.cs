namespace Maki.Core.Notifications;

public class NotifiarrNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public const string ChannelIdKey = "error.notifications.notifiarrChannelId";
    public NotificationType Type => NotificationType.Notifiarr;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Notifiarr,
    [
        new("apiKey", NotificationFieldKind.Secret, Required: true),
        new("channelId", NotificationFieldKind.Text, Required: true),
    ]);

    public string? Validate(NotificationFields fields) =>
        fields["channelId"] is { } id && !long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? ChannelIdKey : null;

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var apiKey = fields.Require("apiKey");
        if (!long.TryParse(fields.Require("channelId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var channelId))
            throw new InvalidOperationException("Notifiarr channel id is not a valid number");

        var embedFields = new List<object>();
        if (!string.IsNullOrWhiteSpace(message.SeriesTitle))
            embedFields.Add(new { title = message.SeriesLabel, text = message.SeriesTitle, inline = true });
        if (!string.IsNullOrWhiteSpace(message.ChapterNumber))
            embedFields.Add(new { title = message.ChapterLabel, text = message.ChapterNumber, inline = true });

        var payload = new
        {
            notification = new { name = "Maki", @event = message.EventType.ToString(), update = false },
            discord = new
            {
                color = NotificationHttp.PaletteColor(message).ToString("X6"),
                text = new
                {
                    title = message.Title,
                    description = message.Body,
                    fields = embedFields.Count > 0 ? embedFields.ToArray() : null,
                    footer = "Maki",
                },
                ids = new { channel = channelId },
            },
        };

        return NotificationHttp.PostJsonAsync(httpClientFactory, "Notifiarr",
            $"https://notifiarr.com/api/v1/notification/passthrough/{apiKey}", payload, ct);
    }
}
