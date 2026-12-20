namespace Maki.Api.Services;

public record SourceLanguagePreference(IReadOnlyList<string> Order, IReadOnlyList<string> Disabled) {
    public IReadOnlyList<string> EnabledInOrder { get; } =
        Order.Where(code => !Disabled.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList() is { Count: > 0 } enabled
            ? enabled
            : [SourceLanguages.Default];
    public bool Wants(string? language) => language is null || EnabledInOrder.Any(code => LocalizedTitle.Matches(language, code));
    public static SourceLanguagePreference Parse(string? orderCsv, string? disabledCsv) =>
        new(SourceAvailability.Parse(orderCsv), SourceAvailability.Parse(disabledCsv));
    public static async Task<SourceLanguagePreference> LoadAsync(IAppSettings settings, CancellationToken ct = default) =>
        Parse(
            await settings.GetAsync(SettingKeys.SourceLanguageOrder, ct),
            await settings.GetAsync(SettingKeys.SourceLanguagesDisabled, ct));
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
        var seen = new List<string>();
        foreach (var code in all.SelectMany(s => s.SupportedLanguages))
            if (!string.IsNullOrWhiteSpace(code) && !seen.Contains(code, StringComparer.OrdinalIgnoreCase)) seen.Add(code);
        int Rank(string code) {
            if (code.Equals(SourceLanguages.Default, StringComparison.OrdinalIgnoreCase)) return -1;
            var index = Array.FindIndex(Core.Localization.SupportedLanguages.All, c => c.Equals(code, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? int.MaxValue : index;
        }
        return seen.OrderBy(Rank).ThenBy(code => code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int BucketOf(ISource source, SourceLanguagePreference pref) {
        for (var i = 0; i < pref.EnabledInOrder.Count; i++)
            if (Publishes(source, pref.EnabledInOrder[i])) return i;
        return -1;
    }

    private static bool Publishes(ISource source, string language) =>
        source.SupportedLanguages.Any(declared => LocalizedTitle.Matches(declared, language));
}
