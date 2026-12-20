namespace Maki.Core.Configuration;

public record SeriesSectionsSpec(bool Related = true, bool Similar = true) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public static SeriesSectionsSpec Default => new();
    public static SeriesSectionsSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try { return JsonSerializer.Deserialize<SeriesSectionsSpec>(json, Json) ?? Default; } catch (JsonException) { return Default; }
    }

    public static string Serialize(SeriesSectionsSpec spec) => JsonSerializer.Serialize(spec, Json);
}
