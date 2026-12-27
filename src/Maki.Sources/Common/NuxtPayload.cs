using System.Text.Json;
using AngleSharp.Dom;

namespace Maki.Sources.Common;

/// <summary>
/// The state a Nuxt page ships in <c>&lt;script id="__NUXT_DATA__"&gt;</c>: one flat array in which every
/// object and array holds indexes into that same array, and <c>["ShallowReactive", 2]</c> stands for entry 2.
/// Most of the page's fetches are filed under keys made from a build hash, so a reader finds the one it
/// wants by its shape.
/// </summary>
internal sealed class NuxtPayload
{
    private readonly JsonElement[] _entries;

    private NuxtPayload(JsonElement[] entries) => _entries = entries;

    /// <summary>The page's payload, or null when it carries none or one that is not the expected array.</summary>
    public static NuxtPayload? Of(IParentNode doc)
    {
        if (doc.QuerySelector("script#__NUXT_DATA__")?.TextContent is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            var root = JsonRead.Parse(json);
            return root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                ? new NuxtPayload([.. root.EnumerateArray()])
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What the page fetched while it was rendered, by key.</summary>
    public IEnumerable<(string Key, Value Value)> Fetches => new Value(this, 0)["data"].Properties;

    internal readonly struct Value(NuxtPayload payload, int index)
    {
        /// <summary>A property of an object; a value with nothing in it when there is none.</summary>
        public Value this[string name] =>
            Element is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var at)
                ? payload.At(at)
                : new Value(payload, -1);

        public IEnumerable<(string Key, Value Value)> Properties
        {
            get
            {
                var owner = payload;
                return Element is { ValueKind: JsonValueKind.Object } element
                    ? element.EnumerateObject().Select(p => (p.Name, owner.At(p.Value)))
                    : [];
            }
        }

        public bool IsArray => Element is { ValueKind: JsonValueKind.Array };

        public IEnumerable<Value> Items
        {
            get
            {
                var owner = payload;
                return Element is { ValueKind: JsonValueKind.Array } element ? element.EnumerateArray().Select(owner.At) : [];
            }
        }

        /// <summary>A string, or a number's literal text; null for anything else.</summary>
        public string? Text => Element is { } element ? JsonRead.Text(element) : null;

        /// <summary>The entry, past the wrappers. Negative indexes are how undefined and NaN are written.</summary>
        private JsonElement? Element
        {
            get
            {
                var at = index;
                for (var hop = 0; hop < 8 && payload is not null && at >= 0 && at < payload._entries.Length; hop++)
                {
                    var element = payload._entries[at];
                    if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 2 ||
                        element[0].ValueKind != JsonValueKind.String)
                    {
                        return element;
                    }

                    if (element[1].ValueKind != JsonValueKind.Number || !element[1].TryGetInt32(out at))
                    {
                        return element[1];
                    }
                }

                return null;
            }
        }
    }

    private Value At(JsonElement reference) =>
        new(this, reference.ValueKind == JsonValueKind.Number && reference.TryGetInt32(out var index) ? index : -1);
}
