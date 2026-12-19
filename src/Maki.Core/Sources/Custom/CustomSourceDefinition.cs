using System.Text.Json.Nodes;

namespace Maki.Core.Sources.Custom;

public sealed record CustomSourceDefinition
{
    public const int CurrentSchema = 1;
    public const string NamePrefix = "custom-";
    public const int DefaultIntervalMs = 1000;

    public int Schema { get; init; } = CurrentSchema;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public string Language { get; init; } = "en";
    public string Kind { get; init; } = "scanlator";
    public List<string> Content { get; init; } = ["manga"];
    public string Rating { get; init; } = "general";
    public bool FlareSolverr { get; init; }
    public int MinIntervalMs { get; init; } = DefaultIntervalMs;
    public Dictionary<string, string> Headers { get; init; } = [];
    public List<string> CoverHosts { get; init; } = [];
    public string? Engine { get; init; }
    public CustomEngineOptions? EngineOptions { get; init; }
    public CustomSearch? Search { get; init; }
    public CustomCatalogue? Catalogue { get; init; }
    public CustomSeries Series { get; init; } = new();
    public CustomChapters Chapters { get; init; } = new();
    public CustomPages Pages { get; init; } = new();
    public CustomSample Sample { get; init; } = new();
    public CustomOrigin? Origin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Detached { get; init; }
    public JsonObject? Previous { get; init; }

    [JsonIgnore] public string SourceName => NamePrefix + Id;
    [JsonIgnore] public bool HasSearch => Engine is not null || Search is not null || Catalogue is not null;

    // Disallow unmapped members so field typos fail loudly instead of being ignored.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static CustomSourceDefinition Parse(string json) =>
        JsonSerializer.Deserialize<CustomSourceDefinition>(json, Json)
        ?? throw new JsonException("A custom source definition cannot be null");

    public static CustomSourceDefinition Parse(JsonElement json) =>
        json.Deserialize<CustomSourceDefinition>(Json)
        ?? throw new JsonException("A custom source definition cannot be null");

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public static class CustomEngines
{
    public const string Madara = "madara";
    public const string MangaThemesia = "mangathemesia";
    public const string Keyoapp = "keyoapp";
    public const string HeanCms = "heancms";
    public static readonly IReadOnlyList<string> All = [Madara, MangaThemesia, Keyoapp, HeanCms];

    public static string DefaultSeriesPath(string engine) => engine is Keyoapp or HeanCms ? "series" : "manga";
}

public sealed record CustomEngineOptions
{
    public const string Inline = "inline";
    public const string Ajax = "ajax";
    public string? SeriesPath { get; init; }
    public string ChapterList { get; init; } = Inline;
    public string? ApiUrl { get; init; }
}

public sealed record CustomSearch
{
    public string Url { get; init; } = "";
    public ListExtractor Item { get; init; } = new();
    public FieldExtractor Id { get; init; } = new();
    public FieldExtractor? Title { get; init; }
    public FieldExtractor? Cover { get; init; }
}

public sealed record CustomCatalogue
{
    public string Url { get; init; } = "";
    public ListExtractor Item { get; init; } = new();
    public FieldExtractor Id { get; init; } = new();
    public FieldExtractor? Title { get; init; }
    public FieldExtractor? Cover { get; init; }
    public FieldExtractor? NextPage { get; init; }
}

public sealed record CustomSeries
{
    public string Url { get; init; } = "";
    public FieldExtractor? Title { get; init; }
    public FieldExtractor? Cover { get; init; }
    public FieldExtractor? Description { get; init; }
    public FieldExtractor? Status { get; init; }
}

public sealed record CustomChapters
{
    public string? ListUrl { get; init; }
    public ListExtractor Item { get; init; } = new();
    public FieldExtractor Id { get; init; } = new();
    public string Url { get; init; } = "";
    public FieldExtractor? Number { get; init; }
    public FieldExtractor? Title { get; init; }
    public FieldExtractor? Volume { get; init; }
    public DateExtractor? Date { get; init; }
    public FieldExtractor? NextPage { get; init; }
    public FieldExtractor? Locked { get; init; }
    public FieldExtractor? Group { get; init; }
}

public sealed record CustomPages
{
    public string? Url { get; init; }
    public ListExtractor List { get; init; } = new();
    public FieldExtractor? Image { get; init; }
}

public sealed record CustomSample
{
    public string SeriesUrl { get; init; } = "";
    public string ChapterUrl { get; init; } = "";
    public string? Query { get; init; }
}

public sealed record CustomOrigin
{
    public string Repository { get; init; } = "";
    public int Version { get; init; }
    public int? SkipVersion { get; init; }
    public string? Sha256 { get; init; }
}

public sealed record ListExtractor
{
    public string? Css { get; init; }
    public string? Regex { get; init; }
    public JsonExtractor? Json { get; init; }
}

public sealed record JsonExtractor
{
    public string Path { get; init; } = "";
    public string? Css { get; init; }
    public string? Attr { get; init; }
    public string? Regex { get; init; }
}

public record FieldExtractor
{
    public string? Css { get; init; }
    public string? Attr { get; init; }
    public string? Regex { get; init; }
    public string? Json { get; init; }
    public string? Value { get; init; }
}

public sealed record DateExtractor : FieldExtractor
{
    public string Format { get; init; } = "relative";
    public string? Culture { get; init; }
}
