namespace Maki.Core.Configuration;

public record SearchDefaultsSpec(
    int? YearMin = null, int? YearMax = null, IReadOnlyList<string>? Types = null, IReadOnlyList<string>? Statuses = null,
    IReadOnlyList<string>? Genres = null, IReadOnlyList<string>? Tags = null, int? MinChapters = null, int? MaxChapters = null,
    double? MinRating = null, IReadOnlyList<string>? ContentRatings = null,
    IReadOnlyList<Maki.Core.Recommendations.CatalogueRule>? Rules = null,
    IReadOnlyList<Maki.Core.Recommendations.CatalogueCredit>? Credits = null) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public static readonly SearchDefaultsSpec Empty = new();
    private const int MaxListLength = 100;
    [JsonIgnore]
    public bool IsEmpty =>
        YearMin is null && YearMax is null && (Types?.Count ?? 0) == 0 && (Statuses?.Count ?? 0) == 0 &&
        (Genres?.Count ?? 0) == 0 && (Tags?.Count ?? 0) == 0 &&
        MinChapters is null && MaxChapters is null &&
        MinRating is null && (ContentRatings?.Count ?? 0) == 0 && (Rules?.Count ?? 0) == 0 &&
        (Credits?.Count ?? 0) == 0;
    public SearchDefaultsSpec Normalize() => this with {
        Types = TrimNames(Types), Statuses = TrimNames(Statuses), Genres = TrimNames(Genres), Tags = TrimNames(Tags),
        MinRating = MinRating is double r ? Math.Clamp(r, 0, 100) : null, ContentRatings = TrimNames(ContentRatings),
        Rules = Maki.Core.Recommendations.CatalogueRules.Normalize(Rules),
        Credits = Maki.Core.Recommendations.CatalogueCredits.Normalize(Credits)};
    private static IReadOnlyList<string>? TrimNames(IReadOnlyList<string>? values) {
        var kept = values?.Where(v => !string.IsNullOrWhiteSpace(v)).Take(MaxListLength).ToList();
        return kept is null || kept.Count == 0 ? null : kept;
    }

    public static SearchDefaultsSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try { return (JsonSerializer.Deserialize<SearchDefaultsSpec>(json, Json) ?? Empty).Normalize(); } catch (JsonException) { return Empty; }
    }

    public static string Serialize(SearchDefaultsSpec spec) => JsonSerializer.Serialize(spec.Normalize(), Json);
}
