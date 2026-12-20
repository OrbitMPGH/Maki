namespace Maki.Sources.Common;

public static partial class RelativeDate {
    [GeneratedRegex(@"^(\d+|an?|one)\s+(min|mins|minute|minutes|hour|hours|hr|hrs|day|days|week|weeks|month|months|year|years)(?:\s+ago)?$",
        IgnoreCase)]
    private static partial Regex Pattern();
    public static DateTime? Parse(string? text, DateTime? now = null) {
        if (Blank(text)) return null;
        var match = Pattern().Match(text.Trim());
        if (!match.Success) return null;
        var count = match.Groups[1].Value.ToLowerInvariant() switch {
            "a" or "an" or "one" => 1,
            var digits => int.Parse(digits, Inv)
        };
        TimeSpan? delta = match.Groups[2].Value.ToLowerInvariant() switch {
            "min" or "mins" or "minute" or "minutes" => Mins(count),
            "hour" or "hours" or "hr" or "hrs" => Hours(count),
            "day" or "days" => Days(count),
            "week" or "weeks" => Days(count * 7),
            "month" or "months" => Days(count * 30),
            "year" or "years" => Days(count * 365),
            _ => null
        };
        return delta is null ? null : (now ?? UtcNow) - delta.Value;
    }
}
