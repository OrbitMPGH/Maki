using Jeffijoe.MessageFormat;
using Maki.Core.Localization;

namespace Maki.Api.Localization;

public sealed class MessageCatalog(
    ServerCatalogs catalogs,
    IMessageFormatter formatter,
    ILogger<MessageCatalog> logger) : IMessageCatalog
{
    public string GetFor(string locale, string key, object? args = null) => Render(locale, key, args, logMissing: true);
    public string GetForOrKey(string locale, string key, object? args = null) => Render(locale, key, args, logMissing: false);

    private string Render(string locale, string key, object? args, bool logMissing)
    {
        var resolved = SupportedLanguages.Resolve(locale);
        var pattern = catalogs.Lookup(resolved, key) ?? catalogs.Lookup(SupportedLanguages.Default, key);
        if (pattern is null)
        {
            if (logMissing) logger.LogWarning("No message for key {Key} in {Locale} or English", key, resolved);
            return key;
        }

        if (args is null) return pattern;

        try
        {
            // Dictionary must use the dictionary overload; the object overload reflects over Dictionary properties.
            var culture = CultureInfo.GetCultureInfo(resolved);
            return args is IReadOnlyDictionary<string, object?> map
                ? formatter.FormatMessage(pattern, map!, culture)
                : formatter.FormatMessage(pattern, args, culture);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Message {Key} in {Locale} failed to format", key, resolved);
            return pattern;
        }
    }
}

public sealed class Localizer(IMessageCatalog catalog, IRequestLocale requestLocale) : ILocalizer
{
    public string Get(string key, object? args = null) => catalog.GetFor(requestLocale.Locale, key, args);
    public string GetFor(string locale, string key, object? args = null) => catalog.GetFor(locale, key, args);
    public string GetForOrKey(string locale, string key, object? args = null) => catalog.GetForOrKey(locale, key, args);
}
