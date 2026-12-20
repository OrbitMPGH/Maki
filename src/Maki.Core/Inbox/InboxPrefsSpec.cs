namespace Maki.Core.Inbox;

public static class SeriesDefaults {
    public const string All = nameof(SeriesNotificationMode.All);
    public const string Reading = nameof(SeriesNotificationMode.Reading);
    public static readonly string[] Allowed = [All, Reading];
    public static bool IsAllowed(string? value) => value is not null && Allowed.Contains(value, StringComparer.OrdinalIgnoreCase);
}

public record InboxPrefsSpec(
    IReadOnlyDictionary<string, bool>? Types = null, bool Toasts = true, string SeriesDefault = SeriesDefaults.All,
    int Version = 0) {
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public const int CurrentVersion = 1;
    public static InboxPrefsSpec Default => new InboxPrefsSpec().Merge();
    public SeriesNotificationMode ResolvedSeriesDefault =>
        SeriesDefaults.IsAllowed(SeriesDefault)
        && Enum.TryParse<SeriesNotificationMode>(SeriesDefault, true, out var mode)
            ? mode
            : SeriesNotificationMode.All;
    public InboxPrefsSpec Merge() {
        var merged = new Dictionary<string, bool>(InboxEventTypes.All.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var type in InboxEventTypes.All) {
            var key = InboxEventTypes.Key(type);
            merged[key] = InboxEventTypes.IsMandatory(type)
                || (Types is not null && Types.TryGetValue(key, out var stored) ? stored : !InboxEventTypes.DefaultsOff(type));
        }
        return this with { Types = merged, SeriesDefault = ResolvedSeriesDefault.ToString(), Version = CurrentVersion };
    }

    public bool Wants(InboxEventType type) =>
        InboxEventTypes.IsMandatory(type)
        || (Types is not null && Types.TryGetValue(InboxEventTypes.Key(type), out var enabled)
            ? enabled
            : !InboxEventTypes.DefaultsOff(type));
    public static InboxPrefsSpec Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try { return Upgrade(JsonSerializer.Deserialize<InboxPrefsSpec>(json, Json) ?? new InboxPrefsSpec()).Merge(); } catch (JsonException) { return Default; }
    }

    private static InboxPrefsSpec Upgrade(InboxPrefsSpec spec) {
        if (spec.Version >= 1 || spec.Types is null) return spec;
        var backup = InboxEventTypes.Key(InboxEventType.BackupFinished);
        var types = new Dictionary<string, bool>(spec.Types, StringComparer.OrdinalIgnoreCase);
        if (types.ContainsKey(backup)) types[backup] = false;
        return spec with { Types = types };
    }

    public static string Serialize(InboxPrefsSpec spec) => JsonSerializer.Serialize(spec.Merge(), Json);
}
