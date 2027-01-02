using System.Text.Json;
using Maki.Core.Inbox;

namespace Maki.Api.Localization;

/// <summary>
/// Turns a stored notification back into the two sentences a reader sees, in the reader's language.
/// <para>
/// Rendering happens here, at read time, rather than at the raise site, because one event fans out
/// to several people who do not necessarily share a language. Rendering once at the raise site would
/// freeze whichever language the job happened to run in, and a language change afterwards would
/// leave the bell full of the old one.
/// </para>
/// </summary>
public sealed class InboxRenderer(ILocalizer localizer)
{
    /// <summary>
    /// The rendered pair. Falls back to the stored English for a row written before notifications
    /// were keyed, which is the only reason <c>UserNotification.Title</c> and <c>.Body</c> still
    /// exist.
    /// </summary>
    /// <param name="seriesTitle">
    /// The reader's own display title for the series, or null when the row names none or it has
    /// since been deleted. Passed in rather than looked up here because the caller is already
    /// holding the series rows, and because resolving it per notification would be a query each.
    /// </param>
    public (string Title, string Body) Render(
        string locale,
        string? messageKey,
        string? paramsJson,
        string storedTitle,
        string storedBody,
        string? seriesTitle)
    {
        if (string.IsNullOrEmpty(messageKey))
        {
            return (storedTitle, storedBody);
        }

        var args = Arguments(locale, paramsJson, seriesTitle);
        var title = localizer.GetFor(locale, $"{messageKey}.title", args);
        var body = localizer.GetFor(
            locale,
            messageKey == InboxEventTypes.RewindKey && seriesTitle is not null ? "inbox.rewind.namedBody" : $"{messageKey}.body",
            args);

        // A free-text note somebody typed (an admin's reason for declining a request). It is their
        // words, in whatever language they wrote them, so it is appended rather than translated.
        if (args.TryGetValue("note", out var note) && note is string { Length: > 0 } text)
        {
            body = $"{body}. {text}";
        }

        return (title, body);
    }

    /// <summary>
    /// The body without the series in front of it, for a row that already leads with the title. Null
    /// for a row with no key or no series left, and for a message that names no series.
    /// </summary>
    public string? RenderNews(string locale, string? messageKey, string? paramsJson, string? seriesTitle)
    {
        if (string.IsNullOrEmpty(messageKey) || seriesTitle is null)
        {
            return null;
        }

        var key = $"{messageKey}.news";
        var news = localizer.GetForOrKey(locale, key, Arguments(locale, paramsJson, seriesTitle));
        return news == key ? null : news;
    }

    /// <summary>A row's stored parameters as its message wants them, worded in the reader's language.</summary>
    private Dictionary<string, object?> Arguments(string locale, string? paramsJson, string? seriesTitle)
    {
        var args = Parse(paramsJson);

        // Never stored on the row: this app resolves a series' display title per user, so somebody
        // who prefers Japanese titles sees the Japanese one here too. A row whose series is gone
        // renders the placeholder as the word the catalogue falls back to.
        args["series"] = seriesTitle ?? localizer.GetFor(locale, "inbox.unknownSeries");

        // An achievement arrives as its own key plus a tier number, not as a rendered phrase, so the
        // name and the tier are looked up here in the reader's language rather than baked in English
        // at unlock time. Tier 0 means the achievement is ungraded and has no tier to name.
        if (args.TryGetValue("achievement", out var achievement) && achievement is string key)
        {
            args["achievement"] = localizer.GetFor(locale, $"achievement.{key}.name");
            var tier = args.TryGetValue("tier", out var t) ? Convert.ToInt32(t) : 0;
            args["tier"] = tier > 0
                ? localizer.GetFor(locale, "achievement.tierSuffix",
                    new Dictionary<string, object?> { ["tier"] = localizer.GetFor(locale, $"achievement.tier.{tier}") })
                : string.Empty;
        }

        // A reason is stored as its own key, not as a rendered sentence, for the same reason the
        // row is: the download failed once, but several people may read about it in several
        // languages. Anything that is not a key we recognise is text somebody else wrote (a
        // scraper's, a torrent client's) and is passed through as it arrived.
        if (args.TryGetValue("error", out var error) && error is string { Length: > 0 } errorKey)
        {
            // Asked rather than pattern-matched on a prefix: a key the catalogue does not have comes
            // back as itself, which is exactly the right answer for text somebody else wrote.
            args["error"] = localizer.GetForOrKey(locale, errorKey, args);
        }

        // An edited request's chapter range, stored as one of four keys plus its bounds. A row from
        // before the range was keyed stores English, which is not a key and comes back as itself.
        if (args.TryGetValue("range", out var range) && range is string { Length: > 0 } rangeKey)
        {
            args["range"] = localizer.GetForOrKey(locale, rangeKey, args);
        }

        // A health check's sentence, stored as its key with its values under a `detail.` prefix (see
        // HealthMonitor.InboxDetailArgs). A row from before the checks were keyed stores its English,
        // which is not a key and comes back as itself.
        if (args.TryGetValue("detail", out var detail) && detail is string { Length: > 0 } detailKey)
        {
            var detailArgs = args
                .Where(a => a.Key.StartsWith("detail.", StringComparison.Ordinal))
                .ToDictionary(a => a.Key["detail.".Length..], a => a.Value, StringComparer.Ordinal);
            Services.HealthMonitor.WordedKeys(detailArgs, k => localizer.GetFor(locale, k));
            args["detail"] = localizer.GetForOrKey(locale, detailKey, detailArgs);
        }

        // A scheduled job is stored as its label key. A row from before the jobs had names stores the
        // scheduler's own key, which is not a catalogue key and comes back as itself.
        if (args.TryGetValue("job", out var job) && job is string { Length: > 0 } jobKey)
        {
            args["job"] = localizer.GetForOrKey(locale, jobKey);
        }

        // A Rewind's month is stored as its number, a year as it is written.
        if (args.TryGetValue("month", out var month) && month is long or double &&
            Convert.ToInt32(month) is >= 1 and <= 12 and var number)
        {
            args["period"] = Culture(locale).DateTimeFormat.GetMonthName(number);
        }

        // A size is stored as bytes and worded here, in the reader's number format.
        if (args.TryGetValue("sizeBytes", out var sizeBytes) && sizeBytes is long or double)
        {
            var bytes = Convert.ToDouble(sizeBytes, System.Globalization.CultureInfo.InvariantCulture);
            var gigabytes = bytes >= 1024d * 1024 * 1024;
            var value = gigabytes ? bytes / (1024d * 1024 * 1024) : bytes / (1024d * 1024);
            args["size"] = localizer.GetFor(locale, gigabytes ? "inbox.size.gigabytes" : "inbox.size.megabytes",
                new Dictionary<string, object?> { ["value"] = value.ToString(gigabytes ? "0.0" : "0", Culture(locale)) });
        }

        return args;
    }

    private static System.Globalization.CultureInfo Culture(string locale)
    {
        try
        {
            return System.Globalization.CultureInfo.GetCultureInfo(locale);
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return System.Globalization.CultureInfo.InvariantCulture;
        }
    }

    private static Dictionary<string, object?> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var into = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                into[property.Name] = ParamValue(property.Value);
            }

            return into;
        }
        catch (JsonException)
        {
            // A row whose parameters cannot be read still has a message worth showing, with its
            // placeholders unfilled. Losing the whole notification would be worse.
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// One stored parameter as the formatter wants it. A full timestamp comes back as a
    /// <see cref="DateTime"/>, since JSON stored it as text and ICU's <c>{x, date}</c> prints text
    /// untouched. Only strings with a time part qualify, so a title like "2026" stays a string.
    /// </summary>
    public static object? ParamValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.String when value.GetString() is { Length: >= 19 } s && s[10] == 'T' && value.TryGetDateTimeOffset(out var at) => at.UtcDateTime,
        _ => value.GetString(),
    };

    /// <summary>Serializes parameters for storage. Null when there are none, so the column stays empty.</summary>
    public static string? Serialize(IReadOnlyDictionary<string, object?>? args) =>
        args is null || args.Count == 0 ? null : JsonSerializer.Serialize(args);
}
