namespace Maki.Sources.Common;

// Readers for upstream JSON fields that may arrive as either strings or numbers.
internal static class JsonRead
{
    public static string? Text(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        _ => null
    };

    public static int? Int(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt32(out var whole) => whole,
        JsonValueKind.Number when el.TryGetDouble(out var real) && real == Math.Truncate(real)
            && real is >= int.MinValue and <= int.MaxValue => (int)real,
        JsonValueKind.String when int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    public static long? Long(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt64(out var whole) => whole,
        JsonValueKind.String when long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    public static string? Property(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? Text(v) : null;

    public static string? Property(JsonElement el, string a, string b) => Property(el, a) ?? Property(el, b);

    public static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static string? Str(JsonElement el, string a, string b) => Str(el, a) ?? Str(el, b);

    public static string? NonEmpty(JsonElement el, string name) => SourceHelp.NonEmpty(Str(el, name));

    public static int? Int(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? Int(v) : null;

    public static long? Long(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? Long(v) : null;

    public static bool? Bool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    public static JsonElement? Obj(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    public static JsonElement? Arr(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v : null;

    public static DateTime? Date(JsonElement el, string name) =>
        Str(el, name) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt
            : null;

    public static DateTimeOffset? DateOffset(JsonElement el, string name) =>
        Str(el, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            ? dto
            : null;

    public static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static async Task<JsonElement> GetAsync(HttpClient client, string path, CancellationToken ct) =>
        Parse(await client.GetStringAsync(path, ct));
}
