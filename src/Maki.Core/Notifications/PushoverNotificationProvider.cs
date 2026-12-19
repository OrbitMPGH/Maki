namespace Maki.Core.Notifications;

public class PushoverNotificationProvider(
    IHttpClientFactory httpClientFactory,
    INotificationCoverStore? covers = null) : INotificationProvider
{
    private const string Endpoint = "https://api.pushover.net/1/messages.json";
    private const int MessageLimit = 1024, TitleLimit = 250, UrlLimit = 512, UrlTitleLimit = 100, EmergencyPriority = 2;

    public NotificationType Type => NotificationType.Pushover;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Pushover,
    [
        new("appToken", NotificationFieldKind.Secret, Required: true),
        new("userKey", NotificationFieldKind.Secret, Required: true),
        new("priority", NotificationFieldKind.Number, Min: -2, Max: 2),
        new("device", NotificationFieldKind.Text),
    ], SupportsPoster: true);

    public async Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(fields.Require("appToken")), "token" },
            { new StringContent(fields.Require("userKey")), "user" },
            { new StringContent(NotificationHttp.Truncate(message.Title, TitleLimit)), "title" },
            { new StringContent(NotificationHttp.Truncate(NotificationHttp.PlainBody(message), MessageLimit)), "message" },
        };

        if (fields.Int("priority") is { } priority)
        {
            form.Add(new StringContent(priority.ToString()), "priority");
            if (priority == EmergencyPriority)
            {
                form.Add(new StringContent("60"), "retry");
                form.Add(new StringContent("3600"), "expire");
            }
        }

        if (fields["device"] is { } device) form.Add(new StringContent(device), "device");
        if (NotificationHttp.AbsoluteUrl(message, UrlLimit) is { } url)
        {
            form.Add(new StringContent(url), "url");
            if (!string.IsNullOrWhiteSpace(message.SeriesTitle))
                form.Add(new StringContent(NotificationHttp.Truncate(message.SeriesTitle, UrlTitleLimit)), "url_title");
        }

        if (NotificationPoster.Read(covers, message) is { } poster)
            NotificationHttp.AddPoster(form, poster, "attachment");

        using var response = await NotificationHttp.Client(httpClientFactory).PostAsync(Endpoint, form, ct);
        NotificationDeliveryException.ThrowIfFailed("Pushover", response);
    }
}
