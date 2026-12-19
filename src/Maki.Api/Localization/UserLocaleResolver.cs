using Maki.Core.Localization;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Localization;

public sealed class UserLocaleResolver(
    IUserSettingsStore store,
    IAppSettings settings,
    IMemoryCache cache) : IUserLocaleResolver
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static string Key(int userId) => $"locale:{userId}";

    public async Task<string> ResolveAsync(int userId, CancellationToken ct = default)
    {
        if (cache.TryGetValue(Key(userId), out string? cached) && cached is not null) return cached;

        var stored = await store.GetAsync(userId, SettingKeys.UiLanguage, ct);
        var locale = SupportedLanguages.Match(stored) ?? await DefaultAsync(ct);
        cache.Set(Key(userId), locale, Ttl);
        return locale;
    }

    public async Task<string> DefaultAsync(CancellationToken ct = default) =>
        SupportedLanguages.Resolve(await settings.GetAsync(SettingKeys.UiDefaultLanguage, ct));

    public void Forget(int userId) => cache.Remove(Key(userId));
}
