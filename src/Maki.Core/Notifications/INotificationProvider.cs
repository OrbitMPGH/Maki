namespace Maki.Core.Notifications;

public interface INotificationProvider
{
    NotificationType Type { get; }
    NotificationProviderDescriptor Descriptor { get; }
    Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default);
    string? Validate(NotificationFields fields) => null;
}

public interface INotificationCoverStore
{
    string? PosterPathFor(int seriesId);
}

public enum NotificationFieldKind { Text, Secret, Url, Number, Boolean }

public record NotificationField(
    string Key,
    NotificationFieldKind Kind,
    bool Required = false,
    string? Placeholder = null,
    int? Min = null,
    int? Max = null);

public record NotificationProviderDescriptor(
    NotificationType Type,
    IReadOnlyList<NotificationField> Fields,
    bool SupportsPoster = false);

internal static class NotificationHttp
{
    public static HttpClient Client(IHttpClientFactory factory) =>
        factory.CreateClient(DiscordNotificationProvider.HttpClientName);

    public static async Task PostJsonAsync(
        IHttpClientFactory factory, string provider, string url, object payload, CancellationToken ct,
        string? bearerToken = null, (string Name, string Value)? header = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        if (!string.IsNullOrWhiteSpace(bearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (header is { } h)
            request.Headers.Add(h.Name, h.Value);
        using var response = await Client(factory).SendAsync(request, ct);
        NotificationDeliveryException.ThrowIfFailed(provider, response);
    }

    public static string? AbsoluteUrl(NotificationMessage message, int? maxLength = null) =>
        Uri.IsWellFormedUriString(message.Url, UriKind.Absolute) &&
        (maxLength is null || message.Url!.Length <= maxLength.Value)
            ? message.Url
            : null;

    public static string PlainBody(NotificationMessage message, bool includeUrl = false)
    {
        var sb = new StringBuilder(message.Body);
        if (!string.IsNullOrWhiteSpace(message.SeriesTitle))
            sb.Append('\n').Append(message.SeriesLabel).Append(": ").Append(message.SeriesTitle);
        if (!string.IsNullOrWhiteSpace(message.ChapterNumber))
            sb.Append('\n').Append(message.ChapterLabel).Append(": ").Append(message.ChapterNumber);
        if (includeUrl && AbsoluteUrl(message) is { } url)
            sb.Append('\n').Append(url);
        return sb.ToString();
    }

    public static void AddPoster(MultipartFormDataContent form, byte[] poster, string fieldName)
    {
        var file = new ByteArrayContent(poster);
        file.Headers.ContentType = new MediaTypeHeaderValue(NotificationPoster.ContentType);
        form.Add(file, fieldName, NotificationPoster.FileName);
    }

    public static int PaletteColor(NotificationMessage message) => message.Level switch
    {
        NotificationLevel.Error => 0xED4245,
        NotificationLevel.Warning => 0xFAA61A,
        _ => message.EventType switch
        {
            NotificationEventType.ChapterDownloaded => 0x57F287,
            NotificationEventType.DownloadFailed => 0xED4245,
            NotificationEventType.NewChapterAvailable => 0x5865F2,
            NotificationEventType.ImportCompleted => 0x1ABC9C,
            NotificationEventType.HealthIssue => 0xFAA61A,
            NotificationEventType.UpdateAvailable => 0x9B59B6,
            _ => 0x5865F2,
        },
    };

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    public static string? Truncate(string? value, int limit) =>
        value is null || value.Length <= limit ? value
        : limit <= 0 ? ""
        : value[..(limit - 1)] + "…";
}
