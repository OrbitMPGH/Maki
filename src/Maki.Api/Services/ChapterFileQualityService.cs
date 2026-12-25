using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Quality;
using Maki.Core.Sources;

namespace Maki.Api.Services;

/// <summary>
/// Stamps a <see cref="ChapterFile"/> with its quality tier, release group and page measurement.
/// Write sites that already hold the finished archive call <see cref="Stamp"/>; the ones that must
/// not open it call <see cref="StampTierOnly"/> and leave <c>MeasuredAtUtc</c> null, so
/// <see cref="ChapterFileMeasureService"/> measures them later.
/// </summary>
public class ChapterFileQualityService(
    SourceRegistry sources, TimeProvider time, ILogger<ChapterFileQualityService> logger)
{
    public SourceKind? KindOf(string sourceName) => sources.Find(sourceName)?.Kind;

    /// <summary>The tier of a source's copy of one chapter; null when no such source is registered.</summary>
    public QualityTier? TierOf(string sourceName, string? sourceChapterId) =>
        sources.Find(sourceName)?.TierOf(sourceChapterId);

    /// <summary>The whole site is the group when a scanlator source's chapter doesn't name one itself.</summary>
    public static string? SiteGroup(ISource? source) =>
        source?.Kind == SourceKind.Scanlator ? source.DisplayName : null;

    /// <summary>
    /// Where a file came from. The group is the one the chapter's link to the same source recorded,
    /// falling back to <see cref="SiteGroup"/>; for a file with no registered source (an import, a
    /// torrent, a relink) it is whatever the release name's tags name, else the file name's, since a
    /// pack's title often names no group while every file inside it does. A name Maki built is never
    /// read: its brackets hold a chapter title or a format token, not a group.
    /// Expects <paramref name="chapter"/>'s <c>SourceLinks</c> and their <c>SourceMapping</c> loaded.
    /// </summary>
    public (QualityTier? Tier, string? Group) ResolveProvenance(ChapterFile file, Chapter? chapter)
    {
        var source = sources.Find(file.SourceName);
        var link = chapter?.SourceLinks.FirstOrDefault(l =>
            l.SourceMapping is { } mapping &&
            string.Equals(mapping.SourceName, file.SourceName, StringComparison.OrdinalIgnoreCase));
        if (link?.Group is { } linkGroup)
        {
            return (source?.TierOf(file.SourceChapterId), linkGroup);
        }

        if (source is null)
        {
            return (null, TagGroup(file.ReleaseName)
                          ?? (file.NamedByMaki ? null : TagGroup(Path.GetFileName(file.RelativePath))));
        }

        return (source.TierOf(file.SourceChapterId), SiteGroup(source));
    }

    private static string? TagGroup(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : ReleaseTags.Group(ReleaseNameParser.ParseFileName(name).Tags);

    /// <summary>
    /// Never downgrades: an Unknown tier or a null group leaves whatever the row already had, so a
    /// re-stamp that learns less than an earlier one keeps the earlier answer.
    /// </summary>
    /// <param name="sourceTier">The source copy's tier; null for a file no source served, which its name decides.</param>
    public static void StampTierOnly(ChapterFile file, QualityTier? sourceTier, string? group)
    {
        var fileName = Path.GetFileName(file.RelativePath);
        var tier = sourceTier ?? QualityTierResolver.OfName(
            file.ReleaseName ?? fileName, ReleaseNameParser.ParseFileName(fileName).IsVolume);
        if (tier != QualityTier.Unknown)
        {
            file.Tier = tier;
        }

        file.Group = group ?? file.Group;
    }

    /// <summary>
    /// Tier, group and a measurement of the archive at <paramref name="absolutePath"/>. A file that
    /// is not on disk, or that cannot be read right now (locked, share offline), stays unmeasured so
    /// a later pass retries it. One whose bytes fail to measure is still stamped, as zero pages of
    /// unknown format, so the backfill never retries the same bad file forever.
    /// </summary>
    /// <param name="sampleSize">Pages to decode; 0 reads every page.</param>
    /// <param name="headerBuffer">A buffer a caller stamping many files reuses (see <see cref="ChapterFileMeasurer.MeasureArchive"/>).</param>
    public void Stamp(ChapterFile file, string absolutePath, QualityTier? sourceTier, string? group,
        int sampleSize, CancellationToken ct, byte[]? headerBuffer = null)
    {
        StampTierOnly(file, sourceTier, group);

        if (!File.Exists(absolutePath))
        {
            logger.LogDebug("Not measuring chapter file {Id}: {Path} is not on disk", file.Id, absolutePath);
            return;
        }

        ChapterFileMeasurement measurement;
        try
        {
            measurement = ChapterFileMeasurer.MeasureArchive(absolutePath, sampleSize, ct, headerBuffer);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Not measuring chapter file {Id}: {Path} could not be read", file.Id, absolutePath);
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not measure chapter file {Id} at {Path}", file.Id, absolutePath);
            measurement = new ChapterFileMeasurement(0, null, null, "unknown");
        }

        ApplyMeasurement(file, measurement);
    }

    /// <summary>
    /// <see cref="Stamp"/> with a measurement the caller already took, for a download that measured its
    /// pages before packaging them rather than reading the placed archive back.
    /// </summary>
    public void Stamp(ChapterFile file, ChapterFileMeasurement measurement, QualityTier? sourceTier, string? group)
    {
        StampTierOnly(file, sourceTier, group);
        ApplyMeasurement(file, measurement);
    }

    private void ApplyMeasurement(ChapterFile file, ChapterFileMeasurement measurement)
    {
        file.PageCount = measurement.PageCount;
        file.MedianWidth = measurement.MedianWidth;
        file.MedianHeight = measurement.MedianHeight;
        file.ImageFormat = measurement.ImageFormat;
        file.MeasuredAtUtc = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// Stamps a verdict <see cref="StampUpscaleAsync"/> would have reached, taken by the caller from the same
    /// pages before they were packaged. Null is a check without a verdict.
    /// </summary>
    public void StampUpscale(ChapterFile file, double? factor)
    {
        file.UpscaleFactor = factor;
        file.UpscaleCheckedAtUtc = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// Runs the upscale check on a measured file and stamps <c>UpscaleCheckedAtUtc</c>, with a verdict
    /// in <c>UpscaleFactor</c> or none. A file Maki converted gets none without being read (its own
    /// re-encode can soften pages like an upscale), and so does a copy narrower than
    /// <see cref="UpscaleDetector.MinWidth"/>. False, with nothing stamped, when the file is not on disk
    /// or cannot be read right now, so a later pass tries again.
    /// </summary>
    public async Task<bool> StampUpscaleAsync(ChapterFile file, string absolutePath, CancellationToken ct)
    {
        double? factor = null;
        if (file.OriginalImageFormat is null && UpscaleDetector.Judges(file.MedianWidth))
        {
            if (!File.Exists(absolutePath))
            {
                return false;
            }

            try
            {
                factor = await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(absolutePath, file.MedianWidth, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Not checking chapter file {Id}: {Path} could not be read", file.Id, absolutePath);
                return false;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not check chapter file {Id} at {Path} for upscaling", file.Id, absolutePath);
            }
        }

        StampUpscale(file, factor);
        return true;
    }
}
