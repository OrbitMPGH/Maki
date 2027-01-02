using System.Text.Json;
using AngleSharp.Dom;

namespace Maki.Sources.Common;

/// <summary>Reads the writer and artist names a series page credits, for <c>SourceSeriesDetail.Authors</c>.</summary>
internal static class SourceCredits
{
    private static readonly char[] Separators = [',', '/', ';', '、', '，'];

    // What sites print when they do not know.
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "n/a", "tba", "unknown", "updating", "غير معروف",
    };

    /// <summary>The distinct names in the order given, or null when the page credits nobody.</summary>
    public static IReadOnlyList<string>? Of(params IEnumerable<string?>[] names)
    {
        var kept = names
            .SelectMany(n => n)
            .Select(n => n?.Trim())
            .OfType<string>()
            .Where(n => n.Length > 0 && !Placeholders.Contains(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return kept.Count == 0 ? null : kept;
    }

    /// <summary>Names out of one line of text ("A, B / C").</summary>
    public static IEnumerable<string> Split(string? text) =>
        text is null || Placeholders.Contains(text.Trim()) ? [] : text.Split(Separators);

    /// <summary>The text of every match, one name per element.</summary>
    public static IEnumerable<string?> TextsOf(IParentNode node, string selector) =>
        node.QuerySelectorAll(selector).Select(e => e.TextContent);

    /// <summary>
    /// Names from a JSON property that is a line of text, an object with a <c>name</c>, or an array of
    /// either. Empty for anything else, since a changed credit field should never fail the series.
    /// </summary>
    public static IEnumerable<string?> Names(JsonElement parent, string property)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var value))
        {
            return [];
        }

        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().SelectMany(One) : One(value);

        static IEnumerable<string?> One(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => Split(element.GetString()),
            JsonValueKind.Object => JsonRead.Property(element, "name") is { } name ? [name] : [],
            _ => []
        };
    }
}
