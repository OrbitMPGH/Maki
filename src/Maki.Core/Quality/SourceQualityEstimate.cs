namespace Maki.Core.Quality;

public sealed record SourceQualityEstimate(
    int Samples, int MedianWidth, int MedianHeight, double BitsPerPixel, string? ImageFormat, DateTime LatestUtc,
    double? UpscaleFactor = null) {
    public const int MinSamples = 2;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
    public bool IsReliable(DateTime nowUtc) => Samples >= MinSamples && nowUtc - LatestUtc <= MaxAge;
    public static SourceQualityEstimate? From(IReadOnlyCollection<SourceQualitySample> samples) {
        var usable = samples.Where(s => s is { PageCount: > 0, MedianWidth: > 0, MedianHeight: > 0, SizeBytes: > 0 }).ToList();
        if (usable.Count == 0) return null;
        var format = usable.GroupBy(s => s.ImageFormat ?? "", StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Max(s => s.MeasuredAtUtc))
            .First().Key;
        return new SourceQualityEstimate(
            usable.Count, (int)Median(usable.Select(s => (double)s.MedianWidth)),
            (int)Median(usable.Select(s => (double)s.MedianHeight)),
            Median(usable.Select(s => s.SizeBytes * 8.0 / s.PageCount / ((double)s.MedianWidth * s.MedianHeight) * MeasuredQuality.FormatEfficiency(s.ImageFormat))),
            format.Length == 0 ? null : format, usable.Max(s => s.MeasuredAtUtc), UpscaledFactor(usable));
    }

    private static double? UpscaledFactor(List<SourceQualitySample> samples) {
        var flagged = samples.Count(s => s.UpscaleFactor is > UpscaleDetector.Native);
        return flagged >= MinSamples && flagged * 2 > samples.Count ? UpscaleDetector.Upscaled : null;
    }

    public QualityCandidate Apply(QualityCandidate listing) => listing with {
        MedianWidth = MedianWidth, MedianHeight = MedianHeight, ImageFormat = ImageFormat, EstimatedBitsPerPixel = BitsPerPixel,
        UpscaleFactor = UpscaleFactor};
    private static double Median(IEnumerable<double> values) {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
