namespace Maki.Core.Notifications;

// Never include request URLs in exception messages: some providers place tokens/keys in the URL.
public sealed class NotificationDeliveryException(string provider, int? statusCode, string? detail)
    : Exception(Format(provider, statusCode, detail))
{
    public string Provider { get; } = provider;
    public int? StatusCode { get; } = statusCode;
    public string? Detail { get; } = detail;

    public static void ThrowIfFailed(string provider, HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new NotificationDeliveryException(provider, (int)response.StatusCode, null);
    }

    private static string Format(string provider, int? statusCode, string? detail)
    {
        var head = statusCode is { } status ? $"{provider} returned {status}" : $"{provider} failed";
        return string.IsNullOrWhiteSpace(detail) ? head : $"{head}: {detail}";
    }
}

public static class NotificationDeliveryHealth
{
    public const int FailingThreshold = 5;
    public const string Timeout = "timeout";
    public const string Network = "network";
    public const string Other = "error";
    public const string StatusPrefix = "status:";

    public static string Classify(Exception ex) => ex switch
    {
        NotificationDeliveryException { StatusCode: { } status } => StatusPrefix + status.ToString(CultureInfo.InvariantCulture),
        TaskCanceledException or TimeoutException => Timeout,
        HttpRequestException { StatusCode: { } status } => StatusPrefix + ((int)status).ToString(CultureInfo.InvariantCulture),
        HttpRequestException => Network,
        _ => Other,
    };
}
