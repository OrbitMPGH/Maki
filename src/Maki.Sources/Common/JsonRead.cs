namespace Maki.Sources.Common;

internal static class JsonRead {
    public static string? Text(this JsonElement el) => el.ValueKind switch {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        _ => null
    };

    public static int? Int(this JsonElement el) => el.ValueKind switch {
        JsonValueKind.Number when el.TryGetInt32(out var whole) => whole,
        JsonValueKind.Number when el.TryGetDouble(out var real) && real == Truncate(real)
            && real is >= int.MinValue and <= int.MaxValue => (int)real,
        JsonValueKind.String when int.TryParse(el.GetString(), Integer, Inv, out var parsed) => parsed,
        _ => null
    };

    public static long? Long(this JsonElement el) => el.ValueKind switch {
        JsonValueKind.Number when el.TryGetInt64(out var whole) => whole,
        JsonValueKind.String when long.TryParse(el.GetString(), Integer, Inv, out var parsed) => parsed,
        _ => null
    };

    public static decimal? Dec(this JsonElement el) => el.ValueKind switch {
        JsonValueKind.Number when el.TryGetDecimal(out var d) => d,
        JsonValueKind.String when decimal.TryParse(el.GetString(), Number, Inv, out var d) => d,
        _ => null
    };

    public static JsonElement? Prop(this JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? v : null;

    public static string? Property(this JsonElement el, string name) => el.Prop(name) is { } v ? v.Text() : null;
    public static string? Property(this JsonElement el, string a, string b) => el.Property(a) ?? el.Property(b);

    public static string? Str(this JsonElement el, string name) =>
        el.Prop(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static string? Str(this JsonElement el, string a, string b) => el.Str(a) ?? el.Str(b);
    public static string? NonEmpty(this JsonElement el, string name) => SourceHelp.NonEmpty(el.Str(name));
    public static int? Int(this JsonElement el, string name) => el.Prop(name) is { } v ? v.Int() : null;
    public static long? Long(this JsonElement el, string name) => el.Prop(name) is { } v ? v.Long() : null;
    public static decimal? Dec(this JsonElement el, string name) => el.Prop(name) is { } v ? v.Dec() : null;

    public static bool? Bool(this JsonElement el, string name) =>
        el.Prop(name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;

    public static JsonElement? Obj(this JsonElement el, string name) =>
        el.Prop(name) is { ValueKind: JsonValueKind.Object } v ? v : null;

    public static JsonElement? Arr(this JsonElement el, string name) =>
        el.Prop(name) is { ValueKind: JsonValueKind.Array } v ? v : null;

    public static IEnumerable<JsonElement> Items(this JsonElement el, string name) =>
        el.Arr(name) is { } a ? a.EnumerateArray() : [];

    public static DateTime? Date(this JsonElement el, string name) => SourceHelp.ParseUtc(el.Str(name));

    public static DateTimeOffset? DateOffset(this JsonElement el, string name) =>
        el.Str(name) is { } s && DateTimeOffset.TryParse(s, Inv, AssumeUniversal, out var dto)
            ? dto
            : null;

    public static JsonElement Parse(string json) {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static async Task<JsonElement> GetAsync(HttpClient client, string path, CancellationToken ct) =>
        Parse(await client.GetStringAsync(path, ct));
}
