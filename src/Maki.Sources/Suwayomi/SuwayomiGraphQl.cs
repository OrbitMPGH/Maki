using System.Text.Json.Nodes;

namespace Maki.Sources.Suwayomi;

public sealed class SuwayomiGraphQlException(string message, IReadOnlyList<string> messages) : SourceErrorException(message) {
    public IReadOnlyList<string> Messages { get; } = messages;
    public bool IsUndefinedField(string field) =>
        Messages.Any(m => m.Contains(field, Ordinal) &&
            (m.Contains("undefined", OrdinalIgnoreCase) || m.Contains("Validation", OrdinalIgnoreCase)));
}

internal static class SuwayomiGraphQl {
    public static readonly HttpRequestOptionsKey<bool> SkipAuth = new("Maki.Suwayomi.SkipAuth");
    public const string UnauthorizedMarker = "Unauthorized";
    static readonly TimeSpan BodyTimeout = Secs(60);
    public static async Task<JsonElement> PostAsync(
        HttpClient client, Uri endpoint, string operationName, string query, object? variables,
        CancellationToken ct, bool skipAuth = false, bool skipLimit = false) {
        var body = new JsonObject {
            ["operationName"] = operationName, ["query"] = query,
            ["variables"] = variables is null ? new JsonObject() : JsonSerializer.SerializeToNode(variables)};

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (skipAuth) request.Options.Set(SkipAuth, true);
        if (skipLimit) request.Options.Set(RateLimitingHandler.Skip, true);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await BufferBodyAsync(response.Content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Suwayomi answered {(int)response.StatusCode} ({response.StatusCode}) to {operationName}", null, response.StatusCode);
        JsonElement root;
        try { root = JsonRead.Parse(text); } catch (JsonException ex) { throw new InvalidOperationException($"Suwayomi answered {operationName} with something other than JSON", ex); }
        var errors = ErrorMessages(root);
        if (errors.Count > 0) {
            if (errors.Any(IsUnauthorized))
                throw new HttpRequestException($"Suwayomi refused the credentials for {operationName}", null, HttpStatusCode.Unauthorized);
            if (errors.Any(m => m.Contains("HTTP error 429", OrdinalIgnoreCase)))
                throw new RateLimitException($"Rate limited by the site behind Suwayomi ({operationName})");
            if (errors.Any(m => m.Contains("HTTP error 404", OrdinalIgnoreCase)))
                throw new HttpRequestException($"The site behind Suwayomi answered 404 to {operationName}", null, HttpStatusCode.NotFound);
            throw new SuwayomiGraphQlException($"Suwayomi: {string.Join("; ", errors)}", errors);
        }
        return root.Obj("data")
            ?? throw new InvalidOperationException($"Suwayomi answered {operationName} without a data object");
    }

    public static async Task BufferBodyAsync(HttpContent content, CancellationToken ct, TimeSpan? timeout = null) {
        var limit = timeout ?? BodyTimeout;
        using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyTimeout.CancelAfter(limit);
        try { await content.LoadIntoBufferAsync(bodyTimeout.Token); } catch (OperationCanceledException) when (bodyTimeout.IsCancellationRequested && !ct.IsCancellationRequested) {
            throw new TaskCanceledException($"Reading the response timed out after {limit.TotalSeconds:0.###} seconds.", new TimeoutException());
        }
    }

    public static bool IsUnauthorizedBody(string text) {
        if (!text.Contains(UnauthorizedMarker, OrdinalIgnoreCase)) return false;
        try {
            using var doc = JsonDocument.Parse(text);
            return ErrorMessages(doc.RootElement).Any(IsUnauthorized);
        } catch (JsonException) { return false; }
    }

    internal static bool IsUnauthorized(string message) {
        var text = message.Trim();
        if (text.StartsWith("Exception while fetching data", Ordinal) &&
            text.LastIndexOf(" : ", Ordinal) is var at and >= 0)
            text = text[(at + 3)..];
        return text.Trim().TrimEnd('.').Equals(UnauthorizedMarker, OrdinalIgnoreCase);
    }

    static List<string> ErrorMessages(JsonElement root) =>
        root.Arr("errors") is not { } errors ? []
        : [.. errors.EnumerateArray().Select(e => e.Str("message") is { } s && !Blank(s) ? s : "an error without a message")];
    public static string? LongString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var v)
            ? v.ValueKind switch {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetInt64().ToString(Inv),
                _ => null
            }
            : null;
    public static long Long(JsonElement parent, string name) => parent.Long(name) ?? 0;
    public static int Int(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
    public static string? String(JsonElement parent, string name) => parent.Str(name);
}
