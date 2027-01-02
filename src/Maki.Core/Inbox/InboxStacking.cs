using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Core.Notifications;

namespace Maki.Core.Inbox;

/// <summary>
/// Folds a repeat of a series notification into the unread row already there, so five Smart
/// top-ups during one reading session read as one row with a count instead of five.
/// </summary>
public static class InboxStacking
{
    /// <summary>
    /// How long after its last repeat an unread row still takes new ones. Every merge moves the
    /// row's <c>CreatedAt</c> to now, so this is a gap between events, not a cap on the row's age.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(12);

    private static readonly HashSet<string> Summed = new(StringComparer.Ordinal)
    {
        "count", "completed", "failed", "cancelled", "unfinished", "queued",
    };

    /// <summary>
    /// Each of these names one thing (a file in the trash, a release to review, a replaced volume, a
    /// reply, a new work, a status it moved to, a month's Rewind), so folding two would leave only the newer one.
    /// </summary>
    private static readonly HashSet<InboxEventType> OnePerItem =
    [
        InboxEventType.AchievementUnlocked, InboxEventType.LevelUp, InboxEventType.UpgradeRestoreFailed,
        InboxEventType.TorrentProposalPending, InboxEventType.VolumeUpgraded, InboxEventType.NoteReply,
        InboxEventType.NewRelatedWork, InboxEventType.SeriesStatusChanged,
        InboxEventType.RewindReady,
    ];

    private static readonly HashSet<string> OnePerItemKeys = new(StringComparer.Ordinal) { "inbox.import.awaiting" };

    /// <summary>Only series notifications stack, and not the ones that each point at their own item.</summary>
    public static bool Stacks(InboxEventType type, InboxMessage message) =>
        Stacks(type, message.SeriesId, message.Key);

    public static bool Stacks(InboxEventType type, int? seriesId, string? key) =>
        seriesId is not null && !OnePerItem.Contains(type) && !OnePerItemKeys.Contains(key ?? string.Empty);

    /// <summary>
    /// What a client keys a stack's toast on, so a repeat replaces it and an older push arriving late
    /// can be told apart from a newer one. Null for a notification that never stacks.
    /// </summary>
    public static string? StackKey(InboxEventType type, int? seriesId, string? key) =>
        Stacks(type, seriesId, key) ? $"{InboxEventTypes.Key(type)}:{seriesId}:{key}" : null;

    /// <summary>
    /// The newer message's params with the older row's counts added in. A count is summed, an error
    /// flag stays raised once either side raised it, the first error is kept (the message calls it
    /// that), and anything else is the newer value.
    /// </summary>
    public static string? MergeParams(string? olderJson, string? newerJson)
    {
        if (string.IsNullOrEmpty(olderJson))
        {
            return newerJson;
        }

        JsonObject? older;
        JsonObject? newer;
        try
        {
            older = JsonNode.Parse(olderJson) as JsonObject;
            newer = string.IsNullOrEmpty(newerJson) ? new JsonObject() : JsonNode.Parse(newerJson) as JsonObject;
        }
        catch (JsonException)
        {
            return newerJson;
        }

        if (older is null || newer is null)
        {
            return newerJson;
        }

        foreach (var (name, oldValue) in older)
        {
            var newValue = newer[name];
            if (Summed.Contains(name) && Number(oldValue) is { } a && Number(newValue) is { } b)
            {
                newer[name] = a + b;
            }
            else if (name == "hasError" && Text(oldValue) == "yes")
            {
                newer[name] = "yes";
            }
            else if (name == "error" && !string.IsNullOrEmpty(Text(oldValue)))
            {
                newer[name] = oldValue!.DeepClone();
            }
            else if (!newer.ContainsKey(name))
            {
                newer[name] = oldValue?.DeepClone();
            }
        }

        return newer.ToJsonString();
    }

    /// <summary>The louder of the two, so a stack that held a failure still reads as one.</summary>
    public static NotificationLevel MergeLevel(NotificationLevel older, NotificationLevel newer) =>
        older > newer ? older : newer;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
}
