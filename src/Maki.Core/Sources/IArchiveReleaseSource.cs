namespace Maki.Core.Sources;

/// <summary>
/// Optional source capability: a source whose series folder also holds archives of whole volumes, packs and
/// chapter ranges. Those are releases, grabbed whole like a torrent, and are left out of the chapter list.
/// </summary>
public interface IArchiveReleaseSource
{
    /// <summary>
    /// <see cref="ISource.ListChaptersAsync"/> and the archives behind it, from the same requests
    /// (<see cref="ChapterListing.Releases"/>).
    /// </summary>
    Task<ChapterListing> ListWithReleasesAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default);

    /// <summary>The archive's page names in reading order, without downloading it.</summary>
    /// <exception cref="ReleaseUnreadableException">The source cannot list this archive, now or later.</exception>
    Task<IReadOnlyList<string>> ReadPageNamesAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Downloads the archive as it is to <paramref name="target"/>, whose folder exists. Throws when the site stops
    /// sending: the caller sets no time limit.
    /// </summary>
    /// <param name="progress">Bytes received so far, and the total when the source says.</param>
    Task DownloadReleaseAsync(string path, string target, Action<long, long?>? progress = null, CancellationToken ct = default);
}

/// <param name="Path">The archive's id on the source.</param>
/// <param name="SizeBytes">Rounded, as the listing shows it.</param>
/// <param name="VolumeStart">Null for a chapter range that names no volume.</param>
/// <param name="NamedChapters">The chapters the file name says it holds ("c006-014"); empty when it gives no range.</param>
public sealed record SourceReleaseFile(
    string Path, string Language, long? SizeBytes, DateTime? UploadedAt, int? VolumeStart, int? VolumeEnd,
    IReadOnlyList<decimal> NamedChapters);

/// <param name="Complete">False when part of the listing was left out, so an archive missing from it may still exist.</param>
public sealed record ReleaseListing(IReadOnlyList<SourceReleaseFile> Files, bool Complete);

/// <summary>An archive whose pages the source will not list, as opposed to a request that failed.</summary>
public sealed class ReleaseUnreadableException(string message) : InvalidOperationException(message);
