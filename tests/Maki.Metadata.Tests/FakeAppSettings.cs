namespace Maki.Metadata.Tests;
public class FakeAppSettings : IAppSettings {
    public Dictionary<string, string?> Values { get; } = [];
    public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(Values.GetValueOrDefault(key));
    public Task SetAsync(string key, string? value, CancellationToken ct = default) { Values[key] = value; return CompletedTask; }
}
