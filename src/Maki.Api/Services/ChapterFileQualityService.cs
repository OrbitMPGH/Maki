using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Quality;
using Maki.Core.Sources;

namespace Maki.Api.Services;

public class ChapterFileQualityService(
    SourceRegistry sources, TimeProvider time, ILogger<ChapterFileQualityService> logger)
{
    public SourceKind? KindOf(string sourceName) => sources.Find(sourceName)?.Kind;

    public static string? SiteGroup(ISource? source) =>
        source?.Kind == SourceKind.Scanlator ? source.DisplayName : null;

    public (SourceKind? Kind, string? Group) ResolveProvenance(ChapterFile file, Chapter? chapter)
    {
        var source = sources.Find(file.SourceName);
        var link = chapter?.SourceLinks.FirstOrDefault(l =>
            l.SourceMapping is { } mapping &&
            string.Equals(mapping.SourceName, file.SourceName, StringComparison.OrdinalIgnoreCase));
        if (link?.Group is { } linkGroup) return (source?.Kind, linkGroup);

        if (source is null)
            return (null, TagGroup(file.ReleaseName)
                          ?? (file.NamedByMaki ? null : TagGroup(Path.GetFileName(file.RelativePath))));

        return (source.Kind, SiteGroup(source));
    }

    private static string? TagGroup(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : ReleaseTags.Group(ReleaseNameParser.ParseFileName(name).Tags);

    public static void StampTierOnly(ChapterFile file, SourceKind? sourceKind, string? group)
    {
        var fileName = Path.GetFileName(file.RelativePath);
        var isVolume = ReleaseNameParser.ParseFileName(fileName).IsVolume;
        var tier = QualityTierResolver.Resolve(sourceKind, file.ReleaseName, fileName, isVolume);
        if (tier != QualityTier.Unknown) file.Tier = tier;

        file.Group = group ?? file.Group;
    }

    public void Stamp(ChapterFile file, string absolutePath, SourceKind? sourceKind, string? group,
        int sampleSize, CancellationToken ct, byte[]? headerBuffer = null)
    {
        StampTierOnly(file, sourceKind, group);

        if (!File.Exists(absolutePath))
        {
            logger.LogDebug("Not measuring chapter file {Id}: {Path} is not on disk", file.Id, absolutePath);
            return;
        }

        ChapterFileMeasurement measurement;
        try { measurement = ChapterFileMeasurer.MeasureArchive(absolutePath, sampleSize, ct, headerBuffer); }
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

    public void Stamp(ChapterFile file, ChapterFileMeasurement measurement, SourceKind? sourceKind, string? group)
    {
        StampTierOnly(file, sourceKind, group);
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

    public void StampUpscale(ChapterFile file, double? factor)
    {
        file.UpscaleFactor = factor;
        file.UpscaleCheckedAtUtc = time.GetUtcNow().UtcDateTime;
    }

    public async Task<bool> StampUpscaleAsync(ChapterFile file, string absolutePath, CancellationToken ct)
    {
        double? factor = null;
        if (file.OriginalImageFormat is null && UpscaleDetector.Judges(file.MedianWidth))
        {
            if (!File.Exists(absolutePath)) return false;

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
