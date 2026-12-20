namespace Maki.Api.Localization;

public sealed class UserLocaleResolver(IUserSettingsStore store, IAppSettings settings, IMemoryCache cache) : IUserLocaleResolver {
    static readonly TimeSpan Ttl = Mins(5);
    static string Key(int userId) => $"locale:{userId}";
    public async Task<string> ResolveAsync(int userId, CancellationToken ct = default) {
        if (cache.TryGetValue(Key(userId), out string? cached) && cached is not null) return cached;
        var stored = await store.GetAsync(userId, UiLanguage, ct);
        var locale = SupportedLanguages.Match(stored) ?? await DefaultAsync(ct);
        cache.Set(Key(userId), locale, Ttl);
        return locale;
    }

    public async Task<string> DefaultAsync(CancellationToken ct = default) =>
        SupportedLanguages.Resolve(await settings.GetAsync(UiDefaultLanguage, ct));
    public void Forget(int userId) => cache.Remove(Key(userId));
}
