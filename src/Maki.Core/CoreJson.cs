namespace Maki.Core;

public static class CoreJson {
    public static JsonElement? Prop(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    public static string? Str(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static int? Int(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;

    public static long? Long(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : null;

    public static double? Dbl(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    public static bool Bool(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.True };

    public static bool? BoolOrNull(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;

    public static JsonElement Obj(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.Object } v ? v : default;

    public static bool TryArr(this JsonElement e, string name, out JsonElement arr) {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out arr) && arr.ValueKind == JsonValueKind.Array)
            return true;
        arr = default;
        return false;
    }

    public static IEnumerable<JsonElement> ArrItems(this JsonElement e, string name) =>
        e.TryArr(name, out var arr) ? arr.EnumerateArray() : [];

    public static JsonElement? FirstItem(this JsonElement e, string name) =>
        e.TryArr(name, out var arr) && arr.GetArrayLength() > 0 ? arr[0] : null;

    public static long? FlexLong(this JsonElement e, string name) => e.Prop(name) switch {
        { ValueKind: JsonValueKind.Number } p when p.TryGetInt64(out var n) => n,
        { ValueKind: JsonValueKind.String } p when long.TryParse(p.GetString(), Integer, Inv, out var n) => n,
        _ => null
    };

    public static double? FlexDbl(this JsonElement e, string name) => e.Prop(name) switch {
        { ValueKind: JsonValueKind.Number } p => p.GetDouble(),
        { ValueKind: JsonValueKind.String } p when double.TryParse(p.GetString(), Float, Inv, out var v) => v,
        _ => null
    };

    public static int? FlexInt(this JsonElement e, string name) => e.FlexDbl(name) is { } v ? (int)v : null;

    public static JsonElement ParseJson(string text) {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
