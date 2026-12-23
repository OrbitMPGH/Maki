using System.Buffers;
using System.Text;
using System.Text.Json;
using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Maki.Data;

/// <summary>
/// Stores List&lt;LocalizedTitle&gt; columns as JSON text, the same way
/// <see cref="StringListConverter"/> stores the plain lists beside them.
/// <para>
/// Reads are deliberately lenient about the element shape. The column held a bare
/// <c>["a","b"]</c> before titles carried a language, and a strict
/// <c>Deserialize&lt;List&lt;LocalizedTitle&gt;&gt;</c> throws on every one of those rows — which is a
/// crash on read, not a missing field. The <c>AddSeriesAltTitleLanguages</c> migration rewrites the
/// stored rows, so this path only has to cover a database restored from an older backup or edited
/// by hand; it costs one token check per element.
/// </para>
/// </summary>
internal static class LocalizedTitleListConverter
{
    public static readonly ValueConverter<List<LocalizedTitle>, string> Instance = new(
        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
        v => Read(v));

    internal static List<LocalizedTitle> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        // Every series list parses one of these per row, so this reads the text once and builds nothing
        // but the titles.
        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(json.Length));
        try
        {
            var reader = new Utf8JsonReader(buffer.AsSpan(0, Encoding.UTF8.GetBytes(json, buffer)));
            var titles = new List<LocalizedTitle>();
            reader.Read();
            var isArray = reader.TokenType == JsonTokenType.StartArray;
            if (!isArray)
            {
                reader.Skip();
            }

            while (isArray && reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.String:
                        var bare = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(bare))
                        {
                            titles.Add(new LocalizedTitle(bare, null));
                        }

                        break;

                    case JsonTokenType.StartObject:
                        var (title, language) = ReadObject(ref reader);
                        if (!string.IsNullOrWhiteSpace(title))
                        {
                            titles.Add(new LocalizedTitle(title, language));
                        }

                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            // Text after the array makes the whole value unreadable, and only reading on finds it.
            reader.Read();
            return titles;
        }
        // InvalidOperationException: half a surrogate pair in a string.
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return [];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The first property of each name counts, and only as a string. Case-insensitive so a row
    /// written by a differently-cased serializer still reads.
    /// </summary>
    private static (string? Title, string? Language) ReadObject(ref Utf8JsonReader reader)
    {
        string? title = null, language = null;
        bool hasTitle = false, hasLanguage = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isTitle = !hasTitle && IsNamed(ref reader, "Title");
            var isLanguage = !isTitle && !hasLanguage && IsNamed(ref reader, "Language");
            reader.Read();
            var value = (isTitle || isLanguage) && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            if (isTitle)
            {
                (hasTitle, title) = (true, value);
            }
            else if (isLanguage)
            {
                (hasLanguage, language) = (true, value);
            }

            reader.Skip();
        }

        return (title, language);
    }

    private static bool IsNamed(ref Utf8JsonReader reader, string name) =>
        reader.ValueTextEquals(name) ||
        (reader.ValueSpan.Length >= name.Length && string.Equals(reader.GetString(), name, StringComparison.OrdinalIgnoreCase));
}

internal static class LocalizedTitleListComparer
{
    public static readonly ValueComparer<List<LocalizedTitle>> Instance = new(
        (a, b) => (a ?? new List<LocalizedTitle>()).SequenceEqual(b ?? new List<LocalizedTitle>()),
        v => v.Aggregate(0, (h, t) => HashCode.Combine(h, t.GetHashCode())),
        v => v.ToList());
}
