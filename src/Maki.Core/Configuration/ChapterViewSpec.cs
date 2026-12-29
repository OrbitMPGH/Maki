using System.Text.Json;

namespace Maki.Core.Configuration;

/// <summary>
/// How one person likes the chapter list of every series drawn. Stored like
/// <see cref="SeriesSectionsSpec"/>: serialize only through <see cref="Json"/> and never rename a
/// property, since a name that doesn't match reads as its default without an error.
/// </summary>
/// <param name="FoldFinished">Volumes with every chapter read or watched start as one line.</param>
/// <param name="HideUnwanted">Leaves out chapters with Wanted off that have no file.</param>
/// <param name="ShowAs"><see cref="List"/> or <see cref="Shelf"/>.</param>
public record ChapterViewSpec(bool FoldFinished = false, bool HideUnwanted = false, string ShowAs = ChapterViewSpec.List)
{
    public const string List = "list";
    public const string Shelf = "shelf";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static ChapterViewSpec Default => new();

    /// <summary>The same choices with a <see cref="ShowAs"/> this version knows.</summary>
    public ChapterViewSpec Normalize() => ShowAs is List or Shelf ? this : this with { ShowAs = List };

    /// <summary>Reads a stored blob, falling back to the default for null/blank/bad JSON.</summary>
    public static ChapterViewSpec Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            return (JsonSerializer.Deserialize<ChapterViewSpec>(json, Json) ?? Default).Normalize();
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public static string Serialize(ChapterViewSpec spec) => JsonSerializer.Serialize(spec.Normalize(), Json);
}
