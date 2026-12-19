namespace Maki.Api.Localization;

// Scoped request locale; intentionally avoids UseRequestLocalization/CurrentCulture so InvariantCulture parsing is never disturbed.
public interface IRequestLocale
{
    string Locale { get; }
}
