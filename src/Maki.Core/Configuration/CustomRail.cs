namespace Maki.Core.Configuration;

public static class CustomRailSources {
    public const string Library = "library";
    public const string Recommendations = "recommendations";
    public const string Catalogue = "catalogue";
    public static readonly string[] All = [Library, Recommendations, Catalogue];
}

public static class CustomRailPlacements {
    public const string Home = "home";
    public const string Discover = "discover";
    public const string HomeScope = "homerail";
    public const string DiscoverScope = "discoverrail";
    public static string? ScopeFor(string? placement) => placement?.ToLowerInvariant() switch {
        Home => HomeScope,
        Discover => DiscoverScope,
        _ => null,
    };
    public static string? PlacementOf(string scope) => scope switch {
        HomeScope => Home,
        DiscoverScope => Discover,
        _ => null,
    };
    public static bool Allows(string placement, string source) => placement == Home || source != CustomRailSources.Library;
}

public static class CustomRailSorts {
    public const string Added = "added";
    public const string Read = "read";
    public const string Title = "title";
    public const string Popular = "popular";
    public const string Rating = "rating";
    public const string Newest = "newest";
    public const string Oldest = "oldest";
    private static readonly string[] LibrarySorts = [Added, Read, Title, Popular];
    private static readonly string[] CatalogueSorts = [Popular, Rating, Newest, Oldest];
    public static IReadOnlyList<string> For(string source) => source switch {
        CustomRailSources.Library => LibrarySorts,
        CustomRailSources.Catalogue => CatalogueSorts,
        _ => [],
    };
    public static string? DefaultFor(string source) => For(source).FirstOrDefault();
}

public record CustomRailSpec(
    string Source = CustomRailSources.Catalogue, SearchDefaultsSpec? Filters = null, string? Sort = null,
    bool ExcludeOwned = true, IReadOnlyList<RecommendationSeed>? Seeds = null, double Obscurity = 0, double Diversity = 0,
    int? LibraryFilterId = null) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public static readonly CustomRailSpec Empty = new();
    private const int MaxSeeds = 100;
    public CustomRailSpec Normalize() {
        var source = Source?.ToLowerInvariant() is { } s && CustomRailSources.All.Contains(s) ? s : CustomRailSources.Catalogue;
        var sorts = CustomRailSorts.For(source);
        var sort = Sort?.ToLowerInvariant() is { } requested && sorts.Contains(requested)
            ? requested
            : CustomRailSorts.DefaultFor(source);
        var recs = source == CustomRailSources.Recommendations;
        return new CustomRailSpec(
            source, (Filters ?? SearchDefaultsSpec.Empty).Normalize(), sort,
            source == CustomRailSources.Catalogue && ExcludeOwned,
            recs ? Seeds?.Where(x => x.Id > 0).DistinctBy(x => x.Id).Take(MaxSeeds).ToList() : null,
            recs ? Math.Clamp(double.IsFinite(Obscurity) ? Obscurity : 0, -1, 1) : 0,
            recs ? Math.Clamp(double.IsFinite(Diversity) ? Diversity : 0, 0, 1) : 0,
            source == CustomRailSources.Library && LibraryFilterId > 0 ? LibraryFilterId : null);
    }

    public static CustomRailSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Empty.Normalize();
        try { return (JsonSerializer.Deserialize<CustomRailSpec>(json, Json) ?? Empty).Normalize(); } catch (JsonException) { return Empty.Normalize(); }
    }

    public static string Serialize(CustomRailSpec spec) => JsonSerializer.Serialize(spec.Normalize(), Json);
}
