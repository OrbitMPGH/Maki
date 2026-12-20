namespace Maki.Core.Sources.Custom;

public sealed record CustomRepository {
    public string Url { get; init; } = "";
    public string Name { get; init; } = "";
    public bool AutoUpdate { get; init; }
    public DateTime? LastCheckedUtc { get; init; }
    public CustomRepositoryError? LastError { get; init; }
    public CustomRepositoryIndex? Index { get; init; }
    public bool Secure => Uri.TryCreate(Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

public sealed record CustomRepositoryError(string Key, Dictionary<string, string>? Args = null);

public sealed record CustomRepositoryIndex {
    public const int MaxBytes = 256 * 1024;
    public string Name { get; init; } = "";
    public List<CustomRepositoryEntry> Definitions { get; init; } = [];
}

public sealed record CustomRepositoryEntry {
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Language { get; init; } = "en";
    public int Schema { get; init; } = CustomSourceDefinition.CurrentSchema;
    public int Version { get; init; }
    public string Url { get; init; } = "";
    public string? Sha256 { get; init; }
}
