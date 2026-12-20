using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Maki.Data;

internal static class LocalizedTitleListConverter {
    public static readonly ValueConverter<List<LocalizedTitle>, string> Instance = new(v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), v => Read(v));
    internal static List<LocalizedTitle> Read(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var titles = new List<LocalizedTitle>();
            foreach (var element in doc.RootElement.EnumerateArray())
                switch (element.ValueKind) {
                    case JsonValueKind.String:
                        var bare = element.GetString();
                        if (!string.IsNullOrWhiteSpace(bare)) titles.Add(new LocalizedTitle(bare, null));
                        break;
                    case JsonValueKind.Object:
                        var title = Property(element, "Title");
                        if (!string.IsNullOrWhiteSpace(title))
                            titles.Add(new LocalizedTitle(title, Property(element, "Language")));
                        break;
                }
            return titles;
        } catch (JsonException) { return []; }
    }

    private static string? Property(JsonElement element, string name) {
        foreach (var property in element.EnumerateObject())
            if (property.NameEquals(name) || string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        return null;
    }
}

internal static class LocalizedTitleListComparer {
    public static readonly ValueComparer<List<LocalizedTitle>> Instance = new(
        (a, b) => (a ?? new List<LocalizedTitle>()).SequenceEqual(b ?? new List<LocalizedTitle>()),
        v => v.Aggregate(0, (h, t) => HashCode.Combine(h, t.GetHashCode())), v => v.ToList());
}
