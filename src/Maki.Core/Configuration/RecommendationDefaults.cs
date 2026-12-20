namespace Maki.Core.Configuration;

public record RecommendationSeed(int Id, string? Title = null);

public record RecommendationDefaultsSpec(
    IReadOnlyList<RecommendationSeed>? Seeds = null, int? YearMin = null, int? YearMax = null,
    IReadOnlyList<string>? Types = null, IReadOnlyList<string>? Statuses = null, IReadOnlyList<string>? Genres = null,
    IReadOnlyList<string>? Tags = null, int? MinChapters = null, int? MaxChapters = null, double? MinRating = null,
    double Obscurity = 0, double Diversity = 0, IReadOnlyList<string>? ContentRatings = null,
    IReadOnlyList<Maki.Core.Recommendations.CatalogueRule>? Rules = null) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public static readonly RecommendationDefaultsSpec Empty = new();
    private const int MaxListLength = 100;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty =>
        (Seeds?.Count ?? 0) == 0 && YearMin is null && YearMax is null && (Types?.Count ?? 0) == 0 && (Statuses?.Count ?? 0) == 0 &&
        (Genres?.Count ?? 0) == 0 && (Tags?.Count ?? 0) == 0 &&
        MinChapters is null && MaxChapters is null &&
        MinRating is null &&
        Obscurity == 0 && Diversity == 0 && (ContentRatings?.Count ?? 0) == 0 &&
        (Rules?.Count ?? 0) == 0;
    public RecommendationDefaultsSpec Normalize() => this with {
        Seeds = Trim(Seeds?.Where(s => s is { Id: > 0 }).ToList()),
        Types = TrimNames(Types),
        Statuses = TrimNames(Statuses),
        Genres = TrimNames(Genres),
        Tags = TrimNames(Tags),
        MinRating = MinRating is double r ? Math.Clamp(r, 0, 100) : null,
        Obscurity = Math.Clamp(Obscurity, -1, 1),
        Diversity = Math.Clamp(Diversity, 0, 1),
        ContentRatings = TrimNames(ContentRatings),
        Rules = Maki.Core.Recommendations.CatalogueRules.Normalize(Rules),
    };
    private static IReadOnlyList<T>? Trim<T>(IReadOnlyList<T>? values) =>
        values is null || values.Count == 0 ? null : [.. values.Take(MaxListLength)];
    private static IReadOnlyList<string>? TrimNames(IReadOnlyList<string>? values) =>
        Trim(values?.Where(v => !string.IsNullOrWhiteSpace(v)).ToList());
    public static RecommendationDefaultsSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try { return (JsonSerializer.Deserialize<RecommendationDefaultsSpec>(json, Json) ?? Empty).Normalize(); } catch (JsonException) { return Empty; }
    }

    public static string Serialize(RecommendationDefaultsSpec spec) => JsonSerializer.Serialize(spec.Normalize(), Json);
}
