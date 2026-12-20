namespace Maki.Core.Quality;

public record QualityCandidate(
    QualityTier Tier, string? SourceName, SourceKind? SourceKind, string? Group, string? ReleaseName, int? PageCount,
    int? MedianWidth, string? ImageFormat, long? SizeBytes, string? Language, int? MedianHeight = null,
    double? EstimatedBitsPerPixel = null, double? UpscaleFactor = null);

public record QualityScore(QualityTier Tier, int Score, IReadOnlyList<int> MatchedFormatIds, int ResolutionPoints = 0, int CompressionPoints = 0);
