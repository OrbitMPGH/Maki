namespace Maki.Api.Localization;

// Singleton-safe half of ILocalizer for background jobs and webhooks without a request scope.
public interface IMessageCatalog {
    string GetFor(string locale, string key, object? args = null);
    string GetForOrKey(string locale, string key, object? args = null) => GetFor(locale, key, args);
}
