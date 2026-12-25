namespace Maki.Core.Entities;

/// <summary>
/// A source entry the user unlinked from a series. Automatic matching never links the same entry
/// again; linking it by hand deletes the row. Ids compare through
/// <see cref="Maki.Core.Sources.ISource.CanonicalSeriesId"/>, since a source may spell one entry two ways.
/// </summary>
public class SourceMappingRejection
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string SourceSeriesId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
