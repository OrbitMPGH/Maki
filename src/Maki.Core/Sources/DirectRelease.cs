using Maki.Core.Entities;
using Maki.Core.Parsing;

namespace Maki.Core.Sources;

/// <summary>
/// An archive a linked source lists (<see cref="SourceRelease"/>), carried by a search result, a proposal and
/// a queue row the way a torrent's link and hash are. The size and upload time say which upload was chosen, so
/// one replaced since is not downloaded in its place.
/// </summary>
public sealed record DirectRelease(
    int MappingId, string Source, string Path, string Language, long? SizeBytes, DateTime? UploadedAt,
    int? VolumeStart = null, int? VolumeEnd = null)
{
    /// <summary>The <c>Protocol</c> of a search result that is one, and the first part of its guid and provenance.</summary>
    public const string Protocol = "direct";

    public static DirectRelease From(SourceRelease release, string source) => new(
        release.SourceMappingId, source, release.Path, release.Language, release.SizeBytes, release.UploadedAt,
        release.VolumeStart, release.VolumeEnd);

    public static string GuidOf(string source, string path) => $"{Protocol}:{source}:{path}";

    public static bool IsGuid(string guid) => guid.StartsWith(Protocol + ":", StringComparison.Ordinal);

    /// <summary>
    /// The <c>ChapterFile.SourceName</c> of a file imported from it. Not the source's own name, which says a
    /// chapter was downloaded page by page.
    /// </summary>
    public static string ProvenanceOf(string source) => $"{Protocol}:{source}";

    /// <summary>Whether both are the file the site had at one time, not one it was replaced with since.</summary>
    public bool SameUpload(DirectRelease other) => SizeBytes == other.SizeBytes && UploadedAt == other.UploadedAt;

    /// <summary>What the name covers: the volumes the source files it under, else what the title says.</summary>
    public ReleaseSpan SpanOf(string title) => VolumeStart is { } start
        ? new ReleaseSpan(new NumberRange(start, VolumeEnd ?? start), [])
        : ReleaseTitleParser.Parse(title).Span;
}
