namespace Maki.Api.Services;

public record SourceLanguagePreference(IReadOnlyList<string> Order, IReadOnlyList<string> Disabled) {
    public IReadOnlyList<string> EnabledInOrder { get; } =
        Order.Where(code => !Disabled.Contains(code, OrdIgnoreCase)).ToList() is { Count: > 0 } enabled
            ? enabled
            : [SourceLanguages.Default];
    public bool Wants(string? language) => language is null || EnabledInOrder.Any(code => LocalizedTitle.Matches(language, code));
    public static SourceLanguagePreference Parse(string? orderCsv, string? disabledCsv) =>
        new(SourceAvailability.Parse(orderCsv), SourceAvailability.Parse(disabledCsv));
    public static async Task<SourceLanguagePreference> LoadAsync(IAppSettings settings, CancellationToken ct = default) =>
        Parse(
            await settings.GetAsync(SourceLanguageOrder, ct),
            await settings.GetAsync(SourceLanguagesDisabled, ct));
    public static List<ISource> Rank(IReadOnlyList<ISource> baseOrder, SourceLanguagePreference pref) =>
        baseOrder.Select((source, position) => (source, position, bucket: BucketOf(source, pref)))
            .Where(item => item.bucket >= 0)
            .OrderBy(item => item.bucket)
            .ThenBy(item => item.position)
            .Select(item => item.source)
            .ToList();
    public static List<ISource> Unranked(IReadOnlyList<ISource> baseOrder, SourceLanguagePreference pref) =>
        baseOrder.Where(source => BucketOf(source, pref) < 0).ToList();
    public static string? SeedFilter(ISource source, SourceLanguagePreference pref) {
        if (!source.Capabilities.HasFlag(SourceCapabilities.SupportsLanguageFilter)) return null;
        var wanted = pref.EnabledInOrder.Where(code => Publishes(source, code)).ToList();
        return wanted.Count == 0 ? null : SourceLanguages.Serialize(wanted);
    }

    public static IReadOnlyList<string> Offered(IReadOnlyCollection<ISource> all) {
        List<string> seen = [];
        foreach (var code in all.SelectMany(s => s.SupportedLanguages))
            if (!Blank(code) && !seen.Contains(code, OrdIgnoreCase)) seen.Add(code);
        int Rank(string code) {
            if (code.Equals(SourceLanguages.Default, OrdinalIgnoreCase)) return -1;
            var index = Array.FindIndex(Core.Localization.SupportedLanguages.All, c => c.Equals(code, OrdinalIgnoreCase));
            return index < 0 ? int.MaxValue : index;
        }
        return seen.OrderBy(Rank).ThenBy(code => code, OrdIgnoreCase).ToList();
    }

    static int BucketOf(ISource source, SourceLanguagePreference pref) {
        for (var i = 0; i < pref.EnabledInOrder.Count; i++)
            if (Publishes(source, pref.EnabledInOrder[i])) return i;
        return -1;
    }

    static bool Publishes(ISource source, string language) =>
        source.SupportedLanguages.Any(declared => LocalizedTitle.Matches(declared, language));
}
