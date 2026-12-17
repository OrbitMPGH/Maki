using System.Text.Json;

namespace Maki.Core.Configuration;

/// <summary>The sections of Discover's Browse tab, in the order they ship in.</summary>
public static class DiscoverSections
{
    public const string Hero = "hero";
    /// <summary>
    /// A retired section key: the "Steering these picks" strip, which moved to the Your taste tab.
    /// Kept for the tests and readers of old layouts; the merge drops it.
    /// </summary>
    public const string Taste = "taste";
    /// <summary>Up to five new series each week, the same ones Home shows.</summary>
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
        [Hero, Weekly, RecentActivity, Following, SideInterests, Cohort, Trending, Catalogue, Genres];

    /// <summary>The shipping order before <see cref="Weekly"/>, which <see cref="DiscoverLayoutSpec.PlaceWeekly"/> recognises.</summary>
    internal static readonly string[] BeforeWeekly =
        [Hero, RecentActivity, Following, SideInterests, Cohort, Trending, Catalogue, Genres];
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
        Upgrade: PlaceWeekly);

    /// <summary>
    /// A stored layout still in the previous shipping order gets Discover Weekly where a new one has
    /// it, above recent activity, rather than at the end. A layout the reader arranged is left to the
    /// merge, which appends it.
    /// </summary>
    public static IReadOnlyList<PageSection> PlaceWeekly(IReadOnlyList<PageSection> stored)
    {
        var keys = stored.Where(s => !LayoutRails.TryParse(s.Key, out _) && s.Key != DiscoverSections.Taste)
            .Select(s => s.Key).ToList();
        if (!keys.SequenceEqual(DiscoverSections.BeforeWeekly))
        {
            return stored;
        }

        var placed = stored.ToList();
        placed.Insert(placed.FindIndex(s => s.Key == DiscoverSections.RecentActivity), new PageSection(DiscoverSections.Weekly));
        return placed;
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
