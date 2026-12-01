namespace Maki.Core.Quality;

/// <summary>
/// What <see cref="ChapterFileMeasurer"/> read off a chapter's pages: how many there are, their
/// typical dimensions, and which image format they are in. An archive measurement is sampled
/// rather than exhaustive, so this describes a large file well enough to compare two candidates,
/// not exactly.
/// </summary>
/// <param name="UpscaleFactor">From <see cref="UpscaleDetector"/>; null when it was not asked for or no page could be read.</param>
public record ChapterFileMeasurement(int PageCount, int? MedianWidth, int? MedianHeight, string ImageFormat,
    double? UpscaleFactor = null);
