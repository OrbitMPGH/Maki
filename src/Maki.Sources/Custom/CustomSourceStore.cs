using System.Text.Json.Nodes;

namespace Maki.Sources.Custom;

public sealed record StoredCustomSource(string? Id, JsonObject Raw, CustomSourceDefinition? Definition, string? Problem);

public sealed class CustomSourceStore(IAppSettings settings) {
    private readonly SemaphoreSlim _gate = new(1, 1);
    public async Task<IReadOnlyList<StoredCustomSource>> ReadAsync(CancellationToken ct = default) =>
        Read(await settings.GetAsync(SettingKeys.CustomSources, ct)).Select(Describe).ToList();
    public async Task<T> UpdateAsync<T>(Func<List<JsonObject>, (bool Changed, T Result)> mutate, CancellationToken ct = default) {
        await _gate.WaitAsync(ct);
        try {
            var entries = Read(await settings.GetAsync(SettingKeys.CustomSources, ct), forWrite: true);
            var (changed, result) = mutate(entries);
            if (changed) await settings.SetAsync(SettingKeys.CustomSources, new JsonArray([.. entries]).ToJsonString(), ct);
            return result;
        } finally { _gate.Release(); }
    }

    public static string? IdOf(JsonObject raw) =>
        raw.TryGetPropertyValue("id", out var id) && id is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    public static JsonObject ToJson(CustomSourceDefinition definition) => JsonNode.Parse(definition.ToJson())!.AsObject();
    private static StoredCustomSource Describe(JsonObject raw) {
        var id = IdOf(raw);
        try {
            var definition = CustomSourceDefinition.Parse(raw.ToJsonString());
            var problems = CustomSourceValidator.Validate(definition);
            return problems.Count == 0
                ? new StoredCustomSource(id, raw, definition, null)
                : new StoredCustomSource(id, raw, null, string.Join("; ", problems));
        } catch (JsonException ex) { return new StoredCustomSource(id, raw, null, ex.Message); }
    }

    private static List<JsonObject> Read(string? json, bool forWrite = false) {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try {
            if (JsonNode.Parse(json) is JsonArray array)
                return array.OfType<JsonObject>().Select(o => o.DeepClone().AsObject()).ToList();
        } catch (JsonException) { }
        return forWrite
            ? throw new InvalidOperationException($"The stored {SettingKeys.CustomSources} value doesn't parse; refusing to overwrite it")
            : [];
    }
}
