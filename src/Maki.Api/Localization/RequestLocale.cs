namespace Maki.Api.Localization;

public sealed class RequestLocaleContext(ICurrentUser currentUser, IUserSettings userSettings, IUserLocaleResolver resolver) : IRequestLocale {
    string? _chosen;
    string? _negotiated;
    string? _resolved;
    public void SetRequested(string? chosen, string? negotiated) {
        _chosen = chosen;
        _negotiated = negotiated;
    }

    public string Locale => _resolved ??= Resolve();
    string Resolve() {
        if (_chosen is not null) return _chosen;

        if (currentUser.IsAuthenticated) {
            var stored = userSettings.GetAsync(UiLanguage).GetAwaiter().GetResult();
            if (SupportedLanguages.Match(stored) is { } fromSettings) return fromSettings;
        }
        return _negotiated ?? resolver.DefaultAsync().GetAwaiter().GetResult();
    }
}
