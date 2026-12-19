using System.Text.Json.Serialization;

namespace Maki.Api.Json;

/// <summary>Shared JSON converters applied to both MVC and SignalR so wire formats match.</summary>
public static class MakiJson
{
    public static void ApplyConverters(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new UtcDateTimeConverter());
    }
}
