namespace Maki.Core.Inbox;

public static class InboxStacking {
    public static readonly TimeSpan Window = TimeSpan.FromHours(12);
    private static readonly HashSet<string> Summed = new(StringComparer.Ordinal) { "count", "completed", "failed", "cancelled", "unfinished", "queued", };
    private static readonly HashSet<InboxEventType> OnePerItem =
    [
        InboxEventType.AchievementUnlocked, InboxEventType.LevelUp, InboxEventType.UpgradeRestoreFailed,
        InboxEventType.TorrentProposalPending, InboxEventType.VolumeUpgraded, InboxEventType.NoteReply,
        InboxEventType.NewRelatedWork, InboxEventType.SeriesStatusChanged];
    private static readonly HashSet<string> OnePerItemKeys = new(StringComparer.Ordinal) { "inbox.import.awaiting" };
    public static bool Stacks(InboxEventType type, InboxMessage message) => Stacks(type, message.SeriesId, message.Key);
    public static bool Stacks(InboxEventType type, int? seriesId, string? key) =>
        seriesId is not null && !OnePerItem.Contains(type) && !OnePerItemKeys.Contains(key ?? string.Empty);
    public static string? StackKey(InboxEventType type, int? seriesId, string? key) =>
        Stacks(type, seriesId, key) ? $"{InboxEventTypes.Key(type)}:{seriesId}:{key}" : null;
    public static string? MergeParams(string? olderJson, string? newerJson) {
        if (string.IsNullOrEmpty(olderJson)) return newerJson;
        JsonObject? older;
        JsonObject? newer;
        try {
            older = JsonNode.Parse(olderJson) as JsonObject;
            newer = string.IsNullOrEmpty(newerJson) ? new JsonObject() : JsonNode.Parse(newerJson) as JsonObject;
        } catch (JsonException) { return newerJson; }
        if (older is null || newer is null) return newerJson;
        foreach (var (name, oldValue) in older) {
            var newValue = newer[name];
            if (Summed.Contains(name) && Number(oldValue) is { } a && Number(newValue) is { } b) newer[name] = a + b;
            else if (name == "hasError" && Text(oldValue) == "yes") newer[name] = "yes";
            else if (name == "error" && !string.IsNullOrEmpty(Text(oldValue))) newer[name] = oldValue!.DeepClone();
            else if (!newer.ContainsKey(name)) newer[name] = oldValue?.DeepClone();
        }
        return newer.ToJsonString();
    }

    public static NotificationLevel MergeLevel(NotificationLevel older, NotificationLevel newer) => older > newer ? older : newer;
    private static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
}
