namespace Maki.Api.Json;

public static class MakiJson {
    public static void ApplyConverters(JsonSerializerOptions options) {
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new UtcDateTimeConverter());
    }
}
