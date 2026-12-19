namespace Maki.Core.Notifications;

public class TelegramNotificationProvider(
    IHttpClientFactory httpClientFactory,
    INotificationCoverStore? covers = null) : INotificationProvider
{
    private const int CaptionLimit = 1024, MessageLimit = 4096;

    public NotificationType Type => NotificationType.Telegram;

    public NotificationProviderDescriptor Descriptor { get; } = new(NotificationType.Telegram,
    [
        new("botToken", NotificationFieldKind.Secret, Required: true),
        new("chatId", NotificationFieldKind.Text, Required: true),
        new("threadId", NotificationFieldKind.Text),
        new("silent", NotificationFieldKind.Boolean),
    ], SupportsPoster: true);

    public async Task SendAsync(Notification connection, NotificationMessage message, CancellationToken ct = default)
    {
        var fields = NotificationConfig.Fields(connection.ConfigJson);
        var botToken = fields.Require("botToken");
        var chatId = fields.Require("chatId");
        var threadId = fields["threadId"];
        var silent = fields.Flag("silent");
        var client = NotificationHttp.Client(httpClientFactory);

        HttpResponseMessage response;
        if (NotificationPoster.Read(covers, message) is { } poster)
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent(chatId), "chat_id" },
                { new StringContent(Text(message, CaptionLimit)), "caption" },
                { new StringContent("HTML"), "parse_mode" },
            };
            if (threadId is not null) form.Add(new StringContent(threadId), "message_thread_id");
            if (silent) form.Add(new StringContent("true"), "disable_notification");
            NotificationHttp.AddPoster(form, poster, "photo");
            response = await client.PostAsync($"https://api.telegram.org/bot{botToken}/sendPhoto", form, ct);
        }
        else
        {
            var payload = new Dictionary<string, object?>
            {
                ["chat_id"] = chatId,
                ["text"] = Text(message, MessageLimit),
                ["parse_mode"] = "HTML",
                ["disable_web_page_preview"] = true,
            };
            if (threadId is not null) payload["message_thread_id"] = threadId;
            if (silent) payload["disable_notification"] = true;
            response = await client.PostAsJsonAsync($"https://api.telegram.org/bot{botToken}/sendMessage", payload, ct);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new NotificationDeliveryException("Telegram", (int)response.StatusCode, await DescriptionAsync(response, ct));
        }
    }

    // Cut raw text before HTML-encoding so truncation never splits an HTML entity.
    internal static string Text(NotificationMessage message, int limit)
    {
        var url = NotificationHttp.AbsoluteUrl(message);
        var text = Fit(cap => Build(message, message.Title, NotificationHttp.Truncate(message.Body, cap), message.SeriesTitle, message.ChapterNumber, url),
            message.Body.Length, limit);
        if (text is not null) return text;

        var longest = Math.Max(message.Title.Length, Math.Max(message.SeriesTitle?.Length ?? 0, message.ChapterNumber?.Length ?? 0));
        return Fit(cap => Build(message, NotificationHttp.Truncate(message.Title, cap), "",
            NotificationHttp.Truncate(message.SeriesTitle, cap), NotificationHttp.Truncate(message.ChapterNumber, cap), null),
            longest, limit) ?? "";
    }

    private static string? Fit(Func<int, string> render, int max, int limit)
    {
        var full = render(max);
        if (full.Length <= limit) return full;

        int lo = 0, hi = max - 1;
        string? best = null;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var candidate = render(mid);
            if (candidate.Length <= limit) { best = candidate; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best;
    }

    private static string Build(NotificationMessage message, string title, string body, string? series, string? chapter, string? url)
    {
        var sb = new StringBuilder();
        sb.Append("<b>").Append(WebUtility.HtmlEncode(title)).Append("</b>\n").Append(WebUtility.HtmlEncode(body));
        if (!string.IsNullOrWhiteSpace(series)) sb.Append('\n').Append(WebUtility.HtmlEncode(series));
        if (!string.IsNullOrWhiteSpace(chapter)) sb.Append('\n').Append(WebUtility.HtmlEncode($"{message.ChapterLabel} {chapter}"));
        if (url is not null) sb.Append('\n').Append(WebUtility.HtmlEncode(url));
        return sb.ToString();
    }

    private static async Task<string?> DescriptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                ? NotificationHttp.Truncate(d.GetString(), 300)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
