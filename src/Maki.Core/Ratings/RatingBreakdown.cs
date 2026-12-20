namespace Maki.Core.Ratings;

public static partial class RatingBreakdown {
    public const int MaxEntries = 16;
    public static IReadOnlyDictionary<string, int>? Validate(IReadOnlyDictionary<string, JsonElement>? scores) {
        if (scores is null || scores.Count > MaxEntries) return null;
        var result = new Dictionary<string, int>(scores.Count, StringComparer.Ordinal);
        foreach (var (key, value) in scores) {
            if (!KeyRegex().IsMatch(key) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var score) || score is < 1 or > 10)
                return null;
            result[key] = score;
        }
        return result;
    }

    public static string? Serialize(IReadOnlyDictionary<string, int> scores) =>
        scores.Count == 0 ? null : JsonSerializer.Serialize(scores);
    public static IReadOnlyDictionary<string, int>? Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
            return parsed is { Count: > 0 } ? parsed : null;
        } catch (JsonException) { return null; }
    }

    [GeneratedRegex("^[a-z0-9-]{1,40}$")]
    private static partial Regex KeyRegex();
}
