namespace Maki.Api.Localization;

public interface IMessageCatalog {
    string GetFor(string locale, string key, object? args = null);
    string GetForOrKey(string locale, string key, object? args = null) => GetFor(locale, key, args);
}
