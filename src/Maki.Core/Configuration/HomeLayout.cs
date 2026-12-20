namespace Maki.Core.Configuration;

public static class HomeSections {
    public const string Glance = "glance";
    public const string ContinueReading = "continue";
    public const string Downloading = "downloading";
    public const string RecentlyAdded = "recent";
    public const string JumpBackIn = "jumpback";
    public const string FromAnime = "fromanime";
    public const string Recommended = "recommended";
    public const string Following = "following";
    public const string Popular = "popular";
    public static readonly string[] All = [ContinueReading, RecentlyAdded, Recommended, FromAnime, Following, Popular];
    internal static readonly string[][] ShippingOrderPredecessors =
    [
        // Before Home opened on its hero.
        [Downloading, ContinueReading, FromAnime, RecentlyAdded, Following, Recommended, Popular],
        // Hero first, with discovery shipping switched off.
        [ContinueReading, FromAnime, RecentlyAdded, Downloading, Following, Recommended, Popular],
    ];
    public static bool IsValid(string? key) => key is not null && All.Contains(key);
    public const string RailPrefix = LayoutRails.Prefix;
    public static string RailKey(int id) => LayoutRails.Key(id);
    public static bool TryParseRail(string? key, out int id) => LayoutRails.TryParse(key, out id);
}

public static class HomeHeroOptions {
    public const string Glance = "glance";
    public const string NextUpBeside = "nextUpBeside";
    public static readonly IReadOnlyDictionary<string, bool> ContinueDefaults =
        new Dictionary<string, bool> { [Glance] = true, [NextUpBeside] = false };
}

public static class HomeGlancePanels {
    public const string Stats = "stats";
    public const string Progress = "progress";
    public const string ToRead = "toread";
    public static readonly string[] All = [Stats, Progress, ToRead];
}

public record HomeLayoutSpec(bool Enabled = true, IReadOnlyList<PageSection>? Sections = null) {
    public static readonly JsonSerializerOptions Json = PageLayouts.Json;
    public static readonly PageLayoutDefinition Definition = new(
        HomeSections.All, new Dictionary<string, bool> { [HomeSections.ContinueReading] = true, },
        new Dictionary<string, IReadOnlyList<string>>(), RailAnchor: null,
        Upgrade: stored => MigrateShippingOrder(MigrateJumpBackIntoContinue(MigrateGlanceIntoContinue(MigrateGlancePanels(MigrateGlance(stored))))),
        Options: new Dictionary<string, IReadOnlyDictionary<string, bool>> { [HomeSections.ContinueReading] = HomeHeroOptions.ContinueDefaults, });
    public static HomeLayoutSpec Default => new HomeLayoutSpec().Merge([]);
    public HomeLayoutSpec Merge(IReadOnlyList<int> homeRailIds) =>
        this with { Sections = PageLayouts.Merge(Sections, Definition, homeRailIds) };
    public HomeLayoutSpec Merge() => Merge([]);
    public static IReadOnlyList<PageSection> MigrateGlance(IReadOnlyList<PageSection> stored) {
        static bool Legacy(PageSection s) => HomeGlancePanels.All.Contains(s.Key);
        if (stored.Any(s => s.Key == HomeSections.Glance)) return stored.Where(s => !Legacy(s)).ToList();
        var legacy = stored.Where(Legacy).DistinctBy(s => s.Key).ToList();
        if (legacy.Count == 0) return stored;
        var enabled = legacy.Any(s => s.Enabled);
        var panels = legacy.Select(s => new PagePanel(s.Key, s.Enabled || !enabled)).ToList();
        var glance = new PageSection(HomeSections.Glance, enabled, Panels: panels);
        var migrated = new List<PageSection>(stored.Count);
        var placed = false;
        foreach (var section in stored)
            if (!Legacy(section)) migrated.Add(section);
            else if (!placed) {
                migrated.Add(glance);
                placed = true;
            }
        return migrated;
    }

    public static IReadOnlyList<PageSection> MigrateGlancePanels(IReadOnlyList<PageSection> stored) =>
        stored
            .Select(
        s => s.Key == HomeSections.Glance && s.Panels is { Count: > 0 } panels && panels.All(p => !p.Enabled) ? s with { Enabled = false } : s)
            .ToList();
    public static IReadOnlyList<PageSection> MigrateGlanceIntoContinue(IReadOnlyList<PageSection> stored) {
        var glance = stored.FirstOrDefault(s => s.Key == HomeSections.Glance);
        if (glance is null) return stored;
        return stored.Where(s => s.Key != HomeSections.Glance)
            .Select(
            s => s.Key == HomeSections.ContinueReading ? s with { Options = WithOption(s.Options, HomeHeroOptions.Glance, glance.Enabled) } : s)
            .ToList();
    }

    public static IReadOnlyList<PageSection> MigrateJumpBackIntoContinue(IReadOnlyList<PageSection> stored) {
        var jumpBack = stored.FirstOrDefault(s => s.Key == HomeSections.JumpBackIn);
        if (jumpBack is null) return stored;
        var cont = stored.FirstOrDefault(s => s.Key == HomeSections.ContinueReading);
        if (cont is null || cont.Enabled || !jumpBack.Enabled)
            return stored.Where(s => s.Key != HomeSections.JumpBackIn).ToList();
        var options = jumpBack.Options is { } own && own.TryGetValue(HomeHeroOptions.NextUpBeside, out var beside)
            ? WithOption(cont.Options, HomeHeroOptions.NextUpBeside, beside)
            : cont.Options;
        var merged = cont with { Enabled = true, Hero = jumpBack.Hero ?? false, Options = options };
        return stored.Where(s => s.Key != HomeSections.ContinueReading)
            .Select(s => s.Key == HomeSections.JumpBackIn ? merged : s)
            .ToList();
    }

    private static Dictionary<string, bool> WithOption(IReadOnlyDictionary<string, bool>? options, string key, bool value) {
        var next = options is null ? new Dictionary<string, bool>() : new Dictionary<string, bool>(options);
        next[key] = value;
        return next;
    }

    public static IReadOnlyList<PageSection> MigrateShippingOrder(IReadOnlyList<PageSection> stored) {
        var builtIn = stored.Where(s => !LayoutRails.TryParse(s.Key, out _)).ToList();
        var keys = builtIn.Select(s => s.Key).ToList();
        if (!HomeSections.ShippingOrderPredecessors.Any(order => keys.SequenceEqual(order))) return stored;
        var migrated = HomeSections.All.Select(key => builtIn.FirstOrDefault(s => s.Key == key) ?? new PageSection(key)).ToList();
        migrated.AddRange(stored.Where(s => LayoutRails.TryParse(s.Key, out _)));
        return migrated;
    }

    public static HomeLayoutSpec Parse(string? json) => Parse(json, []);
    public static HomeLayoutSpec Parse(string? json, IReadOnlyList<int> homeRailIds) {
        if (string.IsNullOrWhiteSpace(json)) return new HomeLayoutSpec().Merge(homeRailIds);
        try { return (JsonSerializer.Deserialize<HomeLayoutSpec>(json, Json) ?? new HomeLayoutSpec()).Merge(homeRailIds); } catch (JsonException) { return new HomeLayoutSpec().Merge(homeRailIds); }
    }

    public static string Serialize(HomeLayoutSpec spec) => Serialize(spec, []);
    public static string Serialize(HomeLayoutSpec spec, IReadOnlyList<int> homeRailIds) =>
        JsonSerializer.Serialize(spec.Merge(homeRailIds), Json);
}
