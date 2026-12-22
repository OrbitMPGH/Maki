using System.Text.Json;

namespace Maki.Core.Entities;

/// <summary>What Maki knows about the chapters inside a <see cref="SourceRelease"/>.</summary>
public enum ReleaseContentState
{
    /// <summary>Nobody looked yet, or the upload changed since.</summary>
    Unread = 0,

    /// <summary>The file name gives a chapter range ("c006-014 (v02)").</summary>
    FromName = 1,

    /// <summary>The page names carry chapter markers.</summary>
    FromPages = 2,

    /// <summary>The pages were listed and none names a chapter.</summary>
    NoMarkers = 3,

    /// <summary>The source cannot list this archive's pages. Not asked again until the upload changes.</summary>
    Unsupported = 4,

    /// <summary>Reading failed for now; tried again at <see cref="SourceRelease.ContentsRetryAt"/>.</summary>
    Failed = 5,
}

/// <summary>
/// One archive of several chapters a mapping's source lists: a volume, a pack of volumes or a chapter range.
/// Every group's upload keeps its own row, where the chapter list keeps one entry per volume. Kept apart from
/// <see cref="Chapter"/> and <see cref="ChapterSourceLink"/>, whose volume entries go once real chapters replace them.
/// </summary>
public class SourceRelease
{
    public int Id { get; set; }

    public int SourceMappingId { get; set; }
    public SourceMapping? SourceMapping { get; set; }

    /// <summary>The archive's id on the source: its path, unique within the mapping.</summary>
    public string Path { get; set; } = string.Empty;

    public string Language { get; set; } = "en";

    /// <summary>As the listing shows it, so rounded: comparable with another listing, never with a file on disk.</summary>
    public long? SizeBytes { get; set; }

    public DateTime? UploadedAt { get; set; }

    /// <summary>Null for a chapter range that names no volume.</summary>
    public int? VolumeStart { get; set; }

    /// <summary>The last volume of a pack; equal to <see cref="VolumeStart"/> for a single one.</summary>
    public int? VolumeEnd { get; set; }

    public ReleaseContentState Contents { get; set; }

    /// <summary>
    /// The chapter numbers found, ascending, as a JSON array. They are what the names say, not yet that they
    /// follow the series' numbering (<c>ReleaseContents.Judge</c>).
    /// </summary>
    public string? MarkersJson { get; set; }

    public DateTime? ContentsReadAt { get; set; }
    public int ContentsFailures { get; set; }
    public DateTime? ContentsRetryAt { get; set; }

    public DateTime FirstSeenAt { get; set; }

    public string FileName => Path[(Path.LastIndexOf('/') + 1)..];

    public IReadOnlyList<decimal> Markers =>
        MarkersJson is null ? [] : JsonSerializer.Deserialize<List<decimal>>(MarkersJson) ?? [];

    public static string? FormatMarkers(IReadOnlyCollection<decimal> markers) =>
        markers.Count == 0 ? null : JsonSerializer.Serialize(markers.Distinct().Order());

    /// <summary>Drops what was read, for an upload that changed.</summary>
    public void ForgetContents()
    {
        Contents = ReleaseContentState.Unread;
        MarkersJson = null;
        ContentsReadAt = null;
        ContentsFailures = 0;
        ContentsRetryAt = null;
    }
}
