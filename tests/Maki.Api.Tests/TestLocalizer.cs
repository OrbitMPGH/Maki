using Maki.Api.Localization;
namespace Maki.Api.Tests;
public sealed class TestLocalizer : ILocalizer, IMessageCatalog {
    public string Get(string key, object? args = null) => Render(key, args);
    public string GetFor(string locale, string key, object? args = null) => $"{locale}:{Render(key, args)}";
    private static string Render(string key, object? args) {
        if (args is null) return key;
        var parts = args is IReadOnlyDictionary<string, object?> map ? map.Select(p => $"{p.Key}={p.Value}").ToArray() : args.GetType().GetProperties().Select(p => $"{p.Name}={p.GetValue(args)}").ToArray();
        return parts.Length == 0 ? key : $"{key}({string.Join(", ", parts)})";
    }
}
public sealed class TestUserLocaleResolver : IUserLocaleResolver {
    public Task<string> ResolveAsync(int userId, CancellationToken ct = default) => Task.FromResult("en");
    public Task<string> DefaultAsync(CancellationToken ct = default) => Task.FromResult("en");
    public void Forget(int userId) { }
}
public sealed class TestRequestLocale : IRequestLocale { public string Locale => "en"; }
