namespace Maki.Api.Services;

public class SourceAvailability(IAppSettings settings, SourceRegistry sourceRegistry) {
    public async Task<List<string>> DisabledAsync(CancellationToken ct = default) {
        var explicitlyDisabled = Parse(await settings.GetAsync(SettingKeys.SourcesDisabled, ct));
        var decided = Parse(await settings.GetAsync(SettingKeys.SourcePriorityOrder, ct));
        var instanceLanguage = Core.Localization.SupportedLanguages.Resolve(await settings.GetAsync(SettingKeys.UiDefaultLanguage, ct));
        foreach (var source in sourceRegistry.All) {
            if (source is SuwayomiSource { NeedsSetup: true }) {
                if (!explicitlyDisabled.Contains(source.Name, StringComparer.OrdinalIgnoreCase))
                    explicitlyDisabled.Add(source.Name);
                continue;
            }
            if (decided.Contains(source.Name, StringComparer.OrdinalIgnoreCase)) continue; // Already has an explicit on/off choice; the setting above is authoritative.
            if (!DefaultsOn(source, instanceLanguage)) explicitlyDisabled.Add(source.Name);
        }
        return explicitlyDisabled;
    }

    public static bool DefaultsOn(ISource source, string instanceLanguage) =>
        // An admin created a custom source on purpose, whatever its language.
        source is CustomSource or InvalidCustomSource ||
        // English always defaults on (today's behaviour for the thirteen English-only sources);
        // a non-English source also defaults on when it matches the instance's own language.
        source is not SuwayomiSource &&
        source.SupportedLanguages.Any(lang => LocalizedTitle.Matches(lang, "en") || LocalizedTitle.Matches(lang, instanceLanguage));
    public async Task<bool> IsEnabledAsync(string sourceName, CancellationToken ct = default) =>
        !(await DisabledAsync(ct)).Contains(sourceName, StringComparer.OrdinalIgnoreCase);
    public static List<string> Parse(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
