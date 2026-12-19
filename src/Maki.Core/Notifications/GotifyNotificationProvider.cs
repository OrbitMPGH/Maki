namespace Maki.Core.Notifications;

public class GotifyNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public NotificationType Type => NotificationType.Gotify;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Gotify,
    [
        new("serverUrl", NotificationFieldKind.Url, Required: true),
        new("appToken", NotificationFieldKind.Secret, Required: true),
        new("priority", NotificationFieldKind.Number, Min: 0, Max: 10),
    ]);

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var serverUrl = fields.Require("serverUrl").TrimEnd('/');
        var appToken = fields.Require("appToken");
        var payload = new
        {
            title = message.Title,
            message = NotificationHttp.PlainBody(message),
            priority = fields.Int("priority") ?? (message.Level == NotificationLevel.Error ? 8 : 5),
        };
        return NotificationHttp.PostJsonAsync(httpClientFactory, "Gotify", $"{serverUrl}/message", payload, ct,
            header: ("X-Gotify-Key", appToken));
    }
}
