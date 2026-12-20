namespace Maki.Core.Configuration;

public record PagePanel(string Key, bool Enabled = true);

public record PageSection(
    string Key, bool Enabled = true, bool? Hero = null, IReadOnlyList<PagePanel>? Panels = null,
    IReadOnlyDictionary<string, bool>? Options = null);

public sealed record PageLayoutDefinition(
    IReadOnlyList<string> Keys, IReadOnlyDictionary<string, bool> HeroDefaults,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Panels, string? RailAnchor = null,
    Func<IReadOnlyList<PageSection>, IReadOnlyList<PageSection>>? Upgrade = null, IReadOnlyCollection<string>? DefaultOff = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, bool>>? Options = null);

public static class LayoutRails {
    public const string Prefix = "rail:";
    public static string Key(int id) => Prefix + id.ToString(CultureInfo.InvariantCulture);
    public static bool TryParse(string? key, out int id) {
        id = 0;
        return key is not null && key.StartsWith(Prefix, StringComparison.Ordinal) &&
            int.TryParse(key.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out id) &&
            id > 0;
    }
}

public static class PageLayouts {
    public static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull};
    public static List<PageSection> Merge(IReadOnlyList<PageSection>? stored, PageLayoutDefinition def, IReadOnlyList<int> railIds) {
        IReadOnlyList<PageSection> sections = stored is null
            ? []
            : stored.Where(s => s?.Key is not null)
                .Select(s => s.Panels is null ? s : s with { Panels = s.Panels.Where(p => p?.Key is not null).ToList() })
                .ToList();
        if (def.Upgrade is { } upgrade) sections = upgrade(sections);
        var seen = new HashSet<string>();
        var ordered = new List<PageSection>(def.Keys.Count + railIds.Count);
        foreach (var section in sections) {
            if (section?.Key is not { } key) continue;
            var known = def.Keys.Contains(key) || (LayoutRails.TryParse(key, out var id) && railIds.Contains(id));
            if (known && seen.Add(key)) ordered.Add(Normalize(section, def));
        }
        foreach (var key in def.Keys)
            if (seen.Add(key)) ordered.Add(Normalize(new PageSection(key, Enabled: def.DefaultOff?.Contains(key) != true), def));
        foreach (var id in railIds) {
            var key = LayoutRails.Key(id);
            if (!seen.Add(key)) continue;
            ordered.Insert(RailInsertAt(ordered, def.RailAnchor), new PageSection(key));
        }
        return ordered;
    }

    private static int RailInsertAt(List<PageSection> ordered, string? anchor) {
        if (anchor is null) return ordered.Count;
        var lastRail = ordered.FindLastIndex(s => LayoutRails.TryParse(s.Key, out _));
        if (lastRail >= 0) return lastRail + 1;
        var at = ordered.FindIndex(s => s.Key == anchor);
        return at >= 0 ? at : ordered.Count;
    }

    private static PageSection Normalize(PageSection section, PageLayoutDefinition def) => section with {
        Hero = def.HeroDefaults.TryGetValue(section.Key, out var hero) ? section.Hero ?? hero : null,
        Panels = def.Panels.TryGetValue(section.Key, out var panels) ? MergePanels(section.Panels, panels) : null,
        Options = def.Options is not null && def.Options.TryGetValue(section.Key, out var options) ? MergeOptions(section.Options, options) : null};
    public static Dictionary<string, bool> MergeOptions(IReadOnlyDictionary<string, bool>? stored, IReadOnlyDictionary<string, bool> defaults) {
        var merged = new Dictionary<string, bool>(defaults.Count);
        foreach (var (key, fallback) in defaults)
            merged[key] = stored is not null && stored.TryGetValue(key, out var value) ? value : fallback;
        return merged;
    }

    public static List<PagePanel> MergePanels(IReadOnlyList<PagePanel>? stored, IReadOnlyList<string> canonical) {
        var seen = new HashSet<string>();
        var merged = new List<PagePanel>(canonical.Count);
        foreach (var panel in stored ?? [])
            if (panel?.Key is { } key && canonical.Contains(key) && seen.Add(key)) merged.Add(panel);
        foreach (var key in canonical)
            if (seen.Add(key)) merged.Add(new PagePanel(key));
        return merged;
    }
}
