namespace Maki.Core.Inbox;

public static class PushPrefs {
    public static readonly InboxEventType[] Defaults = [InboxEventType.NewChapterAvailable, InboxEventType.ChapterDownloaded];
    public static IReadOnlySet<InboxEventType> Parse(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return Defaults.ToHashSet();
        try { return FromKeys(JsonSerializer.Deserialize<string[]>(json) ?? []); } catch (JsonException) { return Defaults.ToHashSet(); }
    }

    public static IReadOnlySet<InboxEventType> FromKeys(IEnumerable<string> keys) {
        var wanted = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return InboxEventTypes.All.Where(t => wanted.Contains(InboxEventTypes.Key(t))).ToHashSet();
    }

    public static string? Serialize(IReadOnlySet<InboxEventType> types) =>
        types.SetEquals(Defaults)
            ? null
            : JsonSerializer.Serialize(InboxEventTypes.All.Where(types.Contains).Select(InboxEventTypes.Key));
    public static string[] Keys(IReadOnlySet<InboxEventType> types) =>
        InboxEventTypes.All.Where(types.Contains).Select(InboxEventTypes.Key).ToArray();
}
