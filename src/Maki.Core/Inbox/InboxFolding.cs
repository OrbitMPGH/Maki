using System.Text.Json;

namespace Maki.Core.Inbox;

/// <summary>
/// Small news a client may fold into one line when several of a kind follow each other. Drawing only:
/// the rows, the counts and <see cref="InboxStacking"/> know nothing of it. A chapter, a request, a
/// failure, a note or anything that asks for an answer has no kind.
/// </summary>
public static class InboxFolding
{
    public const string Status = "status";
    public const string Sources = "sources";
    public const string Upgrade = "upgrade";

    private const string StatusChangedKey = "inbox.series.statusChanged";

    public static string? KindOf(string? messageKey) => messageKey switch
    {
        StatusChangedKey => Status,
        "inbox.sourceMatch.matched" or "inbox.sourceMatch.discovered" => Sources,
        "inbox.upgrade.chapter" or "inbox.upgrade.batch" => Upgrade,
        _ => null,
    };

    /// <summary>The two status keys of a status change, or nulls for any other row.</summary>
    public static (string? From, string? To) StatusChange(string? messageKey, string? paramsJson)
    {
        if (messageKey != StatusChangedKey || string.IsNullOrEmpty(paramsJson))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(paramsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? (Text(doc.RootElement, "from"), Text(doc.RootElement, "to"))
                : (null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
