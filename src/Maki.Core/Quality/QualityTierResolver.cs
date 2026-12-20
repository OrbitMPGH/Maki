namespace Maki.Core.Quality;

public static class QualityTierResolver {
    public static QualityTier Resolve(SourceKind? sourceKind, string? releaseName, string fileName, bool isVolume) {
        if (sourceKind is not null)
            return sourceKind.Value switch {
                SourceKind.Official => QualityTier.Official,
                SourceKind.Scanlator => QualityTier.Scanlator,
                SourceKind.Aggregator => QualityTier.Aggregator,
                _ => QualityTier.Unknown
            };
        var parsed = ReleaseNameParser.ParseFileName(releaseName ?? fileName);
        if (isVolume && ReleaseTags.IsDigital(parsed.Tags)) return QualityTier.Volume;
        if (ReleaseTags.Group(parsed.Tags) is not null) return QualityTier.Scanlator;
        return QualityTier.Unknown;
    }
}
