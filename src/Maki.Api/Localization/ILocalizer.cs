namespace Maki.Api.Localization;

public interface ILocalizer
{
    string Get(string key, object? args = null);
    string GetFor(string locale, string key, object? args = null);
    string GetForOrKey(string locale, string key, object? args = null) => GetFor(locale, key, args);
}
