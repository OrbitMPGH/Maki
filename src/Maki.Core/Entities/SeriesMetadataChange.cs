namespace Maki.Core.Entities;

public enum MetadataChangeSource { Refresh = 0, User = 1 }
public class SeriesMetadataChange {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public SeriesMetadataField Field { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public MetadataChangeSource Source { get; set; }
    public int? UserId { get; set; }
    public DateTime ChangedAtUtc { get; set; }
}
