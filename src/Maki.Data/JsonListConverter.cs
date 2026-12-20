using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace Maki.Data;

internal static class JsonListConverter<T> where T : class {
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };
    public static readonly ValueConverter<List<T>, string> Instance = new(v => JsonSerializer.Serialize(v, Options), v => Read(v));
    public static readonly ValueComparer<List<T>> Comparer = new(
        (a, b) => (a ?? new List<T>()).SequenceEqual(b ?? new List<T>()),
        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x == null ? 0 : x.GetHashCode())), v => v.ToList());
    private static List<T> Read(string? json) {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<T>>(json, Options) ?? []; } catch (JsonException ex) {
            DataDiagnostics.Logger?.LogWarning(ex,
                "Stored {Type} list could not be read and was treated as empty; saving this row would overwrite it",
                typeof(T).Name);
            return [];
        }
    }
}
