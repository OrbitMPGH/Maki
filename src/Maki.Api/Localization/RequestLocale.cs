using Maki.Core.Localization;

namespace Maki.Api.Localization;

public sealed class RequestLocaleContext(
    ICurrentUser currentUser,
    IUserSettings userSettings,
    IUserLocaleResolver resolver) : IRequestLocale
{
    private string? _chosen;
    private string? _negotiated;
    private string? _resolved;

    public void SetRequested(string? chosen, string? negotiated)
    {
        _chosen = chosen;
        _negotiated = negotiated;
    }

    public string Locale => _resolved ??= Resolve();

    private string Resolve()
    {
        if (_chosen is not null) return _chosen;

        // User's stored preference outranks Accept-Language (browsers always send Accept-Language).
        if (currentUser.IsAuthenticated)
        {
            var stored = userSettings.GetAsync(SettingKeys.UiLanguage).GetAwaiter().GetResult();
            if (SupportedLanguages.Match(stored) is { } fromSettings) return fromSettings;
        }

        return _negotiated ?? resolver.DefaultAsync().GetAwaiter().GetResult();
    }
}
