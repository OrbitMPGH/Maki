using System.Text.Json.Serialization;

namespace Maki.Api.Json;

/// <summary>Normalizes Unspecified DateTimes to UTC so serialized timestamps always carry the "Z" suffix.</summary>
public sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ToUtc(reader.GetDateTime());

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ToUtc(value));
}
