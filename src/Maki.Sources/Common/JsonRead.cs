using System.Globalization;
using System.Text.Json;

namespace Maki.Sources.Common;

/// <summary>
/// Readers for upstream JSON. <see cref="Text"/>, <see cref="Int"/> and <see cref="Property"/> are for
/// fields an API may send as either a string or a number (an id, a chapter number, a page order), where
/// a strict read turns a harmless type change into an exception that fails the whole search, list or
/// chapter. The extension methods each say what they do with a missing or wrongly typed field.
/// </summary>
internal static class JsonRead
{
    /// <summary>The string, or the number's literal text; null for anything else.</summary>
    public static string? Text(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        _ => null
    };

    /// <summary>An integer from a number (whole or "3.0") or a numeric string; null when it is neither.</summary>
    public static int? Int(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetInt32(out var whole))
                {
                    return whole;
                }

                return element.TryGetDouble(out var real) && real == Math.Truncate(real) &&
                       real is >= int.MinValue and <= int.MaxValue
                    ? (int)real
                    : null;
            case JsonValueKind.String:
                return int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : null;
            default:
                return null;
        }
    }

    /// <summary>A property of an object as <see cref="Text"/>; null when the element is not an object or lacks it.</summary>
    public static string? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? Text(value) : null;

    // The readers below keep JsonElement's own strictness: like TryGetProperty, they throw
    // InvalidOperationException when the element is not an object, so a changed payload still fails
    // the call instead of reading as an empty result.

    /// <summary>
    /// A string property; null when it is missing or JSON null. Throws when it holds another type,
    /// which <see cref="StringOrNull"/> does not.
    /// </summary>
    public static string? GetString(this JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() : null;

    /// <summary>A string property; null when it is missing or holds anything but a string.</summary>
    public static string? StringOrNull(this JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary><see cref="StringOrNull"/>, with a blank string read as null too.</summary>
    public static string? NonBlankOrNull(this JsonElement element, string name) =>
        element.StringOrNull(name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>A number property; null when it is missing or holds anything but a number.</summary>
    public static int? Int32OrNull(this JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    /// <summary><see cref="Int32OrNull"/> for an id or timestamp that may not fit an int.</summary>
    public static long? Int64OrNull(this JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    /// <summary>A date property through <see cref="UtcDate.Parse"/>; null when it is not a string or not a date.</summary>
    public static DateTime? UtcDateOrNull(this JsonElement element, string name) =>
        UtcDate.Parse(element.StringOrNull(name));

    /// <summary>True only for a property holding JSON true.</summary>
    public static bool IsTrue(this JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>Whether the element has an array property of this name.</summary>
    public static bool TryGetArray(this JsonElement element, string name, out JsonElement array) =>
        element.TryGetProperty(name, out array) && array.ValueKind == JsonValueKind.Array;

    /// <summary>Parses a JSON document and returns a root that outlives the parse.</summary>
    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// <see cref="Parse"/> that reports a body which is not JSON as <see cref="BodyText.Unexpected"/>.
    /// <paramref name="received"/> is the body to quote when <paramref name="json"/> was unwrapped from it.
    /// </summary>
    public static JsonElement ParseOrThrow(string json, object url, string? received = null)
    {
        try
        {
            return Parse(json);
        }
        catch (JsonException)
        {
            throw BodyText.Unexpected(url, received ?? json);
        }
    }

    /// <summary>Fetches a JSON document through the client and returns a root that outlives the parse.</summary>
    public static async Task<JsonElement> GetAsync(HttpClient client, string path, CancellationToken ct) =>
        ParseOrThrow(await client.GetStringAsync(path, ct), path);
}
