namespace Maki.Core.Notifications;

public class DiscordNotificationProvider(
    IHttpClientFactory httpClientFactory,
    INotificationCoverStore? covers = null) : INotificationProvider
{
    public const string HttpClientName = "notifications";
    private const int TitleLimit = 256, DescriptionLimit = 4096, FieldValueLimit = 1024;
    private static readonly string[] SeriesSeparators = [" \u2014 ", " - ", ": "];
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public NotificationType Type => NotificationType.Discord;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Discord,
        [new("webhookUrl", NotificationFieldKind.Url, Required: true, Placeholder: "https://discord.com/api/webhooks/...")],
        SupportsPoster: true);

    public async Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var config = NotificationConfig.Discord(connection.ConfigJson);
        if (string.IsNullOrWhiteSpace(config.WebhookUrl))
            throw new InvalidOperationException("Discord webhook URL is not configured");

        var poster = NotificationPoster.Read(covers, message);
        using var request = new HttpRequestMessage(HttpMethod.Post, config.WebhookUrl)
        {
            Content = poster is null
                ? JsonContent.Create(Payload(message, withPoster: false), options: PayloadOptions)
                : MultipartWithPoster(message, poster),
        };
        using var response = await NotificationHttp.Client(httpClientFactory).SendAsync(request, ct);
        NotificationDeliveryException.ThrowIfFailed("Discord", response);
    }

    private static MultipartFormDataContent MultipartWithPoster(NotificationMessage message, byte[] poster)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(JsonSerializer.Serialize(Payload(message, withPoster: true), PayloadOptions), Encoding.UTF8, "application/json"), "payload_json" },
        };
        NotificationHttp.AddPoster(form, poster, "files[0]");
        return form;
    }

    private static object Payload(NotificationMessage message, bool withPoster) => new
    {
        username = "Maki",
        embeds = new[]
        {
            new
            {
                author = new
                {
                    name = NotificationHttp.Truncate($"{IconFor(message.EventType)} {message.Title}", TitleLimit),
                    url = NotificationHttp.AbsoluteUrl(message),
                },
                title = NotificationHttp.Truncate(NullIfBlank(message.SeriesTitle), TitleLimit),
                url = NotificationHttp.AbsoluteUrl(message),
                description = NotificationHttp.Truncate(Description(message), DescriptionLimit),
                color = message.Level switch
                {
                    NotificationLevel.Error => 0xED4245,
                    NotificationLevel.Warning => 0xFAA61A,
                    _ => EventColor(message.EventType),
                },
                thumbnail = withPoster ? new { url = $"attachment://{NotificationPoster.FileName}" } : null,
                fields = NullIfBlank(message.ChapterNumber) is { } chapter
                    ? new[] { new { name = message.ChapterLabel, value = NotificationHttp.Truncate(chapter, FieldValueLimit), inline = true } }
                    : null,
                footer = new { text = "Maki" },
                timestamp = DateTimeOffset.UtcNow.ToString("o"),
            },
        },
    };

    private static string? Description(NotificationMessage message)
    {
        var body = message.Body;
        if (NullIfBlank(message.SeriesTitle) is { } series)
        {
            foreach (var sep in SeriesSeparators)
            {
                var prefix = series + sep;
                if (body.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { body = body[prefix.Length..]; break; }
            }
        }
        return NullIfBlank(body);
    }

    internal static int EventColor(NotificationEventType eventType) => eventType switch
    {
        NotificationEventType.Test => 0x5865F2,
        NotificationEventType.ChapterDownloaded => 0x57F287,
        NotificationEventType.DownloadFailed => 0xED4245,
        NotificationEventType.NewChapterAvailable => 0x5865F2,
        NotificationEventType.ImportCompleted => 0x1ABC9C,
        NotificationEventType.HealthIssue => 0xFAA61A,
        NotificationEventType.UpdateAvailable => 0x9B59B6,
        NotificationEventType.SeriesAdded => 0x3BA55C,
        NotificationEventType.SeriesRemoved => 0x99AAB5,
        NotificationEventType.RequestSubmitted => 0xEB459E,
        NotificationEventType.RequestResolved => 0x2ECC71,
        NotificationEventType.ManualMatchNeeded => 0xE67E22,
        NotificationEventType.SeriesStatusChanged => 0x3498DB,
        NotificationEventType.SeriesArchived => 0x747F8D,
        _ => 0x5865F2,
    };

    internal static string IconFor(NotificationEventType eventType) => eventType switch
    {
        NotificationEventType.Test => "🔔",
        NotificationEventType.ChapterDownloaded => "📥",
        NotificationEventType.DownloadFailed => "❌",
        NotificationEventType.NewChapterAvailable => "🆕",
        NotificationEventType.ImportCompleted => "📦",
        NotificationEventType.HealthIssue => "⚠️",
        NotificationEventType.UpdateAvailable => "🚀",
        NotificationEventType.SeriesAdded => "➕",
        NotificationEventType.SeriesRemoved => "🗑️",
        NotificationEventType.RequestSubmitted => "🙋",
        NotificationEventType.RequestResolved => "✅",
        NotificationEventType.ManualMatchNeeded => "🔍",
        NotificationEventType.SeriesStatusChanged => "🔄",
        NotificationEventType.SeriesArchived => "🗄️",
        _ => "🔔",
    };

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
