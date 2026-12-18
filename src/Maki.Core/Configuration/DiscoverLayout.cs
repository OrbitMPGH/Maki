using System.Text.Json;

namespace Maki.Core.Configuration;

/// <summary>The sections of Discover's Browse tab, in the order they ship in.</summary>
public static class DiscoverSections
{
    /// <summary>
    /// A retired section key: Start here, three picks drawn from the personal sections. Discover
    /// Weekly took its place at the top; <see cref="DiscoverLayoutSpec.WeeklyReplacesHero"/> reads
    /// layouts that still hold it, and the merge drops it.
    /// </summary>
    public const string Hero = "hero";
    /// <summary>
    /// A retired section key: the "Steering these picks" strip, which moved to the Your taste tab.
    /// Kept for the tests and readers of old layouts; the merge drops it.
    /// </summary>
    public const string Taste = "taste";
    /// <summary>Up to five new series each week.</summary>
    public const string Weekly = "weekly";

    public const string RecentActivity = "recent";
    public const string SideInterests = "sideinterests";
    public const string Cohort = "cohort";

    /// <summary>The newest titles from the creators and studios the reader follows.</summary>
    public const string Following = "following";
    public const string Trending = "trending";
    public const string Catalogue = "catalogue";
    public const string Genres = "genres";

    public static readonly string[] All =
        [Weekly, RecentActivity, Following, SideInterests, Cohort, Trending, Catalogue, Genres];
}

/// <summary>
/// How the Discover Browse tab is arranged: the built-in sections and the user's Discover rails.
/// Same discipline as <see cref="HomeLayoutSpec"/>. A rail the layout has never seen goes after
/// the last rail already placed, or right before Trending, which is where rails rendered before
/// Discover had a layout at all, so a user's first layout keeps their page as it was.
/// </summary>
public record DiscoverLayoutSpec(IReadOnlyList<PageSection>? Sections = null)
{
    public static readonly PageLayoutDefinition Definition = new(
        DiscoverSections.All,
        new Dictionary<string, bool>(),
        new Dictionary<string, IReadOnlyList<string>>(),
        RailAnchor: DiscoverSections.Trending,
        Upgrade: WeeklyReplacesHero);

    /// <summary>
    /// Discover Weekly takes Start here's slot in a stored layout, whatever else the reader arranged.
    /// It keeps its own switch when the layout already placed it elsewhere, and is on otherwise. A
    /// layout without Start here is left to the merge, which appends Discover Weekly if missing.
    /// </summary>
    public static IReadOnlyList<PageSection> WeeklyReplacesHero(IReadOnlyList<PageSection> stored)
    {
        var heroAt = stored.ToList().FindIndex(s => s.Key == DiscoverSections.Hero);
        if (heroAt < 0)
        {
            return stored;
        }

        var weekly = stored.FirstOrDefault(s => s.Key == DiscoverSections.Weekly) ?? new PageSection(DiscoverSections.Weekly);
        return stored
            .Select((s, i) => i == heroAt ? weekly : s)
            .Where((s, i) => i == heroAt || s.Key is not (DiscoverSections.Hero or DiscoverSections.Weekly))
            .ToList();
    }

    public static DiscoverLayoutSpec Default => new DiscoverLayoutSpec().Merge([]);

    public DiscoverLayoutSpec Merge(IReadOnlyList<int> discoverRailIds) =>
        this with { Sections = PageLayouts.Merge(Sections, Definition, discoverRailIds) };

    public static DiscoverLayoutSpec Parse(string? json, IReadOnlyList<int> discoverRailIds)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new DiscoverLayoutSpec().Merge(discoverRailIds);
        }

        try
        {
            return (JsonSerializer.Deserialize<DiscoverLayoutSpec>(json, PageLayouts.Json) ?? new DiscoverLayoutSpec())
                .Merge(discoverRailIds);
        }
        catch (JsonException)
        {
            return new DiscoverLayoutSpec().Merge(discoverRailIds);
        }
    }

    public static string Serialize(DiscoverLayoutSpec spec, IReadOnlyList<int> discoverRailIds) =>
        JsonSerializer.Serialize(spec.Merge(discoverRailIds), PageLayouts.Json);
}
