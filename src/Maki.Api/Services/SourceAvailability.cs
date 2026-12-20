namespace Maki.Api.Services;

public class SourceAvailability(IAppSettings settings, SourceRegistry sourceRegistry) {
    public async Task<List<string>> DisabledAsync(CancellationToken ct = default) {
        var explicitlyDisabled = Parse(await settings.GetAsync(SourcesDisabled, ct));
        var decided = Parse(await settings.GetAsync(SourcePriorityOrder, ct));
        var instanceLanguage = Core.Localization.SupportedLanguages.Resolve(await settings.GetAsync(UiDefaultLanguage, ct));
        foreach (var source in sourceRegistry.All) {
            if (source is SuwayomiSource { NeedsSetup: true }) {
                if (!explicitlyDisabled.Contains(source.Name, OrdIgnoreCase))
                    explicitlyDisabled.Add(source.Name);
                continue;
            }
            if (decided.Contains(source.Name, OrdIgnoreCase)) continue;
            if (!DefaultsOn(source, instanceLanguage)) explicitlyDisabled.Add(source.Name);
        }
        return explicitlyDisabled;
    }

    public static bool DefaultsOn(ISource source, string instanceLanguage) =>

        source is CustomSource or InvalidCustomSource ||

        source is not SuwayomiSource &&
        source.SupportedLanguages.Any(lang => LocalizedTitle.Matches(lang, "en") || LocalizedTitle.Matches(lang, instanceLanguage));
    public async Task<bool> IsEnabledAsync(string sourceName, CancellationToken ct = default) =>
        !(await DisabledAsync(ct)).Contains(sourceName, OrdIgnoreCase);
    public static List<string> Parse(string? csv) =>
        (csv ?? "").Split(',', RemoveEmptyEntries | TrimEntries)
            .Distinct(OrdIgnoreCase)
            .ToList();
}
