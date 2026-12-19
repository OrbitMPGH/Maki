namespace Maki.Api.Localization;

// Renders stored keyed notifications at read time in the reader's language.
public sealed class InboxRenderer(ILocalizer localizer)
{
    public (string Title, string Body) Render(
        string locale,
        string? messageKey,
        string? paramsJson,
        string storedTitle,
        string storedBody,
        string? seriesTitle)
    {
        if (string.IsNullOrEmpty(messageKey)) return (storedTitle, storedBody);

        var args = Parse(paramsJson);
        args["series"] = seriesTitle ?? localizer.GetFor(locale, "inbox.unknownSeries");

        if (args.TryGetValue("achievement", out var achievement) && achievement is string key)
        {
            args["achievement"] = localizer.GetFor(locale, $"achievement.{key}.name");
            var tier = args.TryGetValue("tier", out var t) ? Convert.ToInt32(t) : 0;
            args["tier"] = tier > 0
                ? localizer.GetFor(locale, "achievement.tierSuffix",
                    new Dictionary<string, object?> { ["tier"] = localizer.GetFor(locale, $"achievement.tier.{tier}") })
                : string.Empty;
        }

        if (args.TryGetValue("error", out var error) && error is string { Length: > 0 } errorKey)
            args["error"] = localizer.GetForOrKey(locale, errorKey, args);

        if (args.TryGetValue("range", out var range) && range is string { Length: > 0 } rangeKey)
            args["range"] = localizer.GetForOrKey(locale, rangeKey, args);

        if (args.TryGetValue("detail", out var detail) && detail is string { Length: > 0 } detailKey)
        {
            var detailArgs = args
                .Where(a => a.Key.StartsWith("detail.", StringComparison.Ordinal))
                .ToDictionary(a => a.Key["detail.".Length..], a => a.Value, StringComparer.Ordinal);
            Services.HealthMonitor.WordedKeys(detailArgs, k => localizer.GetFor(locale, k));
            args["detail"] = localizer.GetForOrKey(locale, detailKey, detailArgs);
        }

        if (args.TryGetValue("job", out var job) && job is string { Length: > 0 } jobKey)
            args["job"] = localizer.GetForOrKey(locale, jobKey);

        if (args.TryGetValue("sizeBytes", out var sizeBytes) && sizeBytes is long or double)
        {
            var bytes = Convert.ToDouble(sizeBytes, CultureInfo.InvariantCulture);
            var gigabytes = bytes >= 1024d * 1024 * 1024;
            var value = gigabytes ? bytes / (1024d * 1024 * 1024) : bytes / (1024d * 1024);
            args["size"] = localizer.GetFor(locale, gigabytes ? "inbox.size.gigabytes" : "inbox.size.megabytes",
                new Dictionary<string, object?> { ["value"] = value.ToString(gigabytes ? "0.0" : "0", Culture(locale)) });
        }

        var title = localizer.GetFor(locale, $"{messageKey}.title", args);
        var body = localizer.GetFor(locale, $"{messageKey}.body", args);

        if (args.TryGetValue("note", out var note) && note is string { Length: > 0 } text)
            body = $"{body}. {text}";

        return (title, body);
    }

    private static CultureInfo Culture(string locale)
    {
        try { return CultureInfo.GetCultureInfo(locale); }
        catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
    }

    private static Dictionary<string, object?> Parse(string? json)
    {
        var into = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return into;

        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var property in doc.RootElement.EnumerateObject())
                into[property.Name] = ParamValue(property.Value);
        }
        catch (JsonException) { }

        return into;
    }

    public static object? ParamValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.String when value.GetString() is { Length: >= 19 } s && s[10] == 'T' && value.TryGetDateTimeOffset(out var at) => at.UtcDateTime,
        _ => value.GetString(),
    };

    public static string? Serialize(IReadOnlyDictionary<string, object?>? args) =>
        args is null || args.Count == 0 ? null : JsonSerializer.Serialize(args);
}
