namespace Maki.Api.Services;

public sealed record ProbeResult(int PageCount, int? MedianWidth, int? MedianHeight,
    string ImageFormat, long SampleBytes, int SampledPages, double? UpscaleFactor = null) {
    public long? SizeBytes => SampledPages > 0 ? SampleBytes / SampledPages * PageCount : null;
}

public sealed class SourceProbeService(PageDownloader pageDownloader, DownloadQueueService queue, AppPaths paths, ILogger<SourceProbeService> logger) {
    public async Task<ProbeResult?> ProbeAsync(ISource source, string sourceName, SourceChapter chapter, int sampleCount, CancellationToken ct) {
        if (queue.CooldownRemaining(sourceName) > TimeSpan.Zero) return null;
        var dir = Path.Combine(paths.DownloadCacheDir, "probe", Guid.NewGuid().ToString("N"));
        try {
            using var pages = await source.GetPagesAsync(chapter, ct);
            if (pages.Pages.Count == 0) return null;
            var downloaded = new List<ChapterFileMeasurer.PageFile>();
            long bytes = 0;
            foreach (var index in SampleIndexes(pages.Pages.Count, sampleCount)) {
                // One page at a time, each in its own folder: PageDownloader fails the whole batch on
                // one bad page, and a probe only needs most of its sample to say something.
                if (queue.CooldownRemaining(sourceName) > TimeSpan.Zero) return null;
                try {
                    var files = await pageDownloader.DownloadAsync(
                        new ChapterPages([pages.Pages[index]]), sourceName,
                        Path.Combine(dir, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), null, ct,
                        source as IPageClientSource);
                    var file = files[0];
                    bytes += new FileInfo(file).Length;
                    downloaded.Add(new ChapterFileMeasurer.PageFile(Path.GetFileName(file), file));
                } catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _)) {
                    logger.LogDebug(ex, "Probe page {Index} of {Source} chapter {Chapter} failed",
                        index, sourceName, chapter.SourceChapterId);
                }
            }
            if (downloaded.Count == 0) return null;
            var measurement = ChapterFileMeasurer.MeasurePageFiles(downloaded, sampleSize: 0, ct);
            double? upscaleFactor = null;
            if (UpscaleDetector.Judges(measurement.MedianWidth))
                try {
                    upscaleFactor = await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync([.. downloaded.Select(p => p.Path)], measurement.MedianWidth, ct);
                } finally { UpscaleDetector.ResetPools(); }
            return new ProbeResult(pages.Pages.Count, measurement.MedianWidth, measurement.MedianHeight,
                measurement.ImageFormat, bytes, downloaded.Count, upscaleFactor);
        } catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter)) {
            var until = queue.EnterRateLimitCooldown(sourceName, retryAfter);
            logger.LogInformation("Upgrade probe rate-limited by {Source} until {Until:u}", sourceName, until);
            return null;
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            logger.LogInformation(ex, "Upgrade probe of {Source} chapter {Chapter} failed", sourceName, chapter.SourceChapterId);
            return null;
        } finally { TryDelete(dir); }
    }

    public static IReadOnlyList<int> SampleIndexes(int pageCount, int sampleCount) {
        if (sampleCount <= 0 || pageCount <= sampleCount) return [.. Enumerable.Range(0, pageCount)];
        var indexes = new List<int>(sampleCount);
        for (var i = 0; i < sampleCount; i++) indexes.Add((int)((2L * i + 1) * pageCount / (2L * sampleCount)));
        return indexes;
    }

    private void TryDelete(string dir) {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not delete probe folder {Dir}", dir); }
    }
}
