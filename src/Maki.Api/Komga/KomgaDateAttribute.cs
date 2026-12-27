using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Api.Json;

namespace Maki.Api.Komga;

/// <summary>
/// Writes a time as Komga does, UTC in whole seconds (<c>2026-12-27T10:15:00Z</c>). Aidoku reads no
/// other form, and .NET would add up to seven decimals.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class KomgaDateAttribute() : JsonConverterAttribute(typeof(Converter))
{
    public sealed class Converter : JsonConverter<DateTime>
    {
        private static readonly UtcDateTimeConverter Utc = new();

        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Utc.Read(ref reader, typeToConvert, options);

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue((value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value)
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }
}
