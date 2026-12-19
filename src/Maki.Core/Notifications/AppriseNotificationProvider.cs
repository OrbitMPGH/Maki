namespace Maki.Core.Notifications;

public class AppriseNotificationProvider(IHttpClientFactory httpClientFactory) : INotificationProvider
{
    public const string TargetRequiredKey = "error.notifications.appriseTarget";
    public NotificationType Type => NotificationType.Apprise;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Apprise,
    [
        new("serverUrl", NotificationFieldKind.Url, Required: true, Placeholder: "https://apprise.example.com"),
        new("configKey", NotificationFieldKind.Text),
        new("urls", NotificationFieldKind.Secret, Placeholder: "discord://..., mailto://..."),
        new("tag", NotificationFieldKind.Text),
    ]);

    public string? Validate(NotificationFields fields) =>
        fields["configKey"] is null && fields["urls"] is null ? TargetRequiredKey : null;

    public Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var serverUrl = fields.Require("serverUrl").TrimEnd('/');
        var configKey = fields["configKey"];
        var urls = fields["urls"];
        var tag = fields["tag"];
        if (configKey is null && urls is null)
            throw new InvalidOperationException("Apprise config requires either a config key or a list of URLs");

        var title = message.Title;
        var body = NotificationHttp.PlainBody(message, includeUrl: true);
        var type = message.Level switch
        {
            NotificationLevel.Error => "failure",
            NotificationLevel.Warning => "warning",
            _ => message.EventType is NotificationEventType.ChapterDownloaded or NotificationEventType.ImportCompleted ? "success" : "info",
        };

        var (endpoint, payload) = configKey is not null
            ? ($"{serverUrl}/notify/{Uri.EscapeDataString(configKey)}",
               (object)(tag is null ? new { title, body, type, format = "text" } : new { title, body, type, format = "text", tag }))
            : ($"{serverUrl}/notify", new { urls, title, body, type, format = "text" });
        return NotificationHttp.PostJsonAsync(httpClientFactory, "Apprise", endpoint, payload, ct);
    }
}
