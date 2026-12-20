namespace Maki.Core.Configuration;

public static class IncognitoRatingRules {
    public static readonly IReadOnlyDictionary<string, IncognitoMode> Default =
        new Dictionary<string, IncognitoMode>(StringComparer.OrdinalIgnoreCase) { ["pornographic"] = IncognitoMode.Full, };
    public static IReadOnlyDictionary<string, IncognitoMode> Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        Dictionary<string, string>? raw;
        try { raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json); } catch (JsonException) { return Default; }
        if (raw is null) return Default;
        var parsed = new Dictionary<string, IncognitoMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rating, mode) in raw)
            if (Enum.TryParse<IncognitoMode>(mode, true, out var parsedMode)) parsed[rating] = parsedMode;
        return parsed;
    }

    public static string Serialize(IReadOnlyDictionary<string, IncognitoMode> rules) =>
        JsonSerializer.Serialize(rules.ToDictionary(r => r.Key, r => r.Value.ToString()));
    public static IncognitoMode Resolve(IReadOnlyDictionary<string, IncognitoMode> rules, string? contentRating) =>
        contentRating is not null && rules.TryGetValue(contentRating, out var mode) ? mode : IncognitoMode.Off;
    public static async Task<IncognitoMode> ResolveAsync(IAppSettings settings, string? contentRating, CancellationToken ct = default) =>
        Resolve(Parse(await settings.GetAsync(SettingKeys.LibraryIncognitoByRating, ct)), contentRating);
}
