using System.Globalization;

namespace Maki.Sources.Common;

/// <summary>Release dates as UTC; a date that names no zone is taken as UTC. Null when it does not parse.</summary>
internal static class UtcDate
{
    private const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    public static DateTime? Parse(string? text, CultureInfo? culture = null) =>
        DateTime.TryParse(text, culture ?? CultureInfo.InvariantCulture, Styles, out var date) ? date : null;

    public static DateTime? ParseExact(string? text, string format, CultureInfo? culture = null) =>
        DateTime.TryParseExact(text, format, culture ?? CultureInfo.InvariantCulture, Styles, out var date) ? date : null;
}
