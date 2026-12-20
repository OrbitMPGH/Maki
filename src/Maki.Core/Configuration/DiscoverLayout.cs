namespace Maki.Core.Configuration;

public static class DiscoverSections {
    public const string Hero = "hero";
    public const string Taste = "taste";
    public const string Weekly = "weekly";
    public const string RecentActivity = "recent";
    public const string SideInterests = "sideinterests";
    public const string Cohort = "cohort";
    public const string Following = "following";
    public const string Trending = "trending";
    public const string Catalogue = "catalogue";
    public const string Genres = "genres";
    public static readonly string[] All = [Weekly, RecentActivity, Following, SideInterests, Cohort, Trending, Catalogue, Genres];
}

public record DiscoverLayoutSpec(IReadOnlyList<PageSection>? Sections = null) {
    public static readonly PageLayoutDefinition Definition = new(
        DiscoverSections.All, new Dictionary<string, bool>(), new Dictionary<string, IReadOnlyList<string>>(),
        RailAnchor: DiscoverSections.Trending, Upgrade: WeeklyReplacesHero);
    public static IReadOnlyList<PageSection> WeeklyReplacesHero(IReadOnlyList<PageSection> stored) {
        var heroAt = stored.ToList().FindIndex(s => s.Key == DiscoverSections.Hero);
        if (heroAt < 0) return stored;
        var weekly = stored.FirstOrDefault(s => s.Key == DiscoverSections.Weekly) ?? new PageSection(DiscoverSections.Weekly);
        return stored.Select((s, i) => i == heroAt ? weekly : s)
            .Where((s, i) => i == heroAt || s.Key is not (DiscoverSections.Hero or DiscoverSections.Weekly))
            .ToList();
    }

    public static DiscoverLayoutSpec Default => new DiscoverLayoutSpec().Merge([]);
    public DiscoverLayoutSpec Merge(IReadOnlyList<int> discoverRailIds) =>
        this with { Sections = PageLayouts.Merge(Sections, Definition, discoverRailIds) };
    public static DiscoverLayoutSpec Parse(string? json, IReadOnlyList<int> discoverRailIds) {
        if (string.IsNullOrWhiteSpace(json)) return new DiscoverLayoutSpec().Merge(discoverRailIds);
        try {
            return (JsonSerializer.Deserialize<DiscoverLayoutSpec>(json, PageLayouts.Json) ?? new DiscoverLayoutSpec())
                .Merge(discoverRailIds);
        } catch (JsonException) { return new DiscoverLayoutSpec().Merge(discoverRailIds); }
    }

    public static string Serialize(DiscoverLayoutSpec spec, IReadOnlyList<int> discoverRailIds) =>
        JsonSerializer.Serialize(spec.Merge(discoverRailIds), PageLayouts.Json);
}
