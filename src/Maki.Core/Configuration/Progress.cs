namespace Maki.Core.Configuration;

public record ProgressSpec(bool Enabled = true, bool ShowStreaks = true, bool ShowOnLeaderboard = false) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public static readonly ProgressSpec Default = new();
    public static ProgressSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try { return JsonSerializer.Deserialize<ProgressSpec>(json, Json) ?? Default; } catch (JsonException) { return Default; }
    }

    public static string Serialize(ProgressSpec spec) => JsonSerializer.Serialize(spec, Json);
}
