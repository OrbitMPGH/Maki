using Maki.Core.Parsing;
using Maki.Core.Sources;

namespace Maki.Core.Quality;

/// <summary>
/// Assigns a <see cref="QualityTier"/> to a chapter file. A scraped file already carries its
/// source's <c>SourceKind</c>, which maps straight across except for a web release an aggregator
/// mirrors (<see cref="TierOf"/>). Anything else has no source kind at
/// all (an import, a torrent, or a sentinel such as "Manual", "rescan" or "relink"), so its tier
/// comes from reading the release name's own tags instead.
/// </summary>
public static class QualityTierResolver
{
    public static QualityTier Resolve(SourceKind? sourceKind, string? releaseName, string fileName, bool isVolume)
    {
        if (sourceKind is not null)
        {
            return sourceKind.Value switch
            {
                SourceKind.Official => QualityTier.Official,
                SourceKind.Scanlator => QualityTier.Scanlator,
                SourceKind.Aggregator => QualityTier.Aggregator,
                _ => QualityTier.Unknown
            };
        }

        return OfName(releaseName ?? fileName, isVolume);
    }

    /// <summary>
    /// The tier of one chapter as <paramref name="source"/> serves it: its kind's, or Official for a web
    /// release it mirrors (<see cref="IWebReleaseSource"/>). A folded chapter is judged by its first part,
    /// whose id stands for it.
    /// </summary>
    public static QualityTier TierOf(this ISource source, string? sourceChapterId) =>
        source.IsWebRelease(sourceChapterId) ? QualityTier.Official : Resolve(source.Kind, null, string.Empty, isVolume: false);

    public static bool IsWebRelease(this ISource source, string? sourceChapterId) =>
        !string.IsNullOrEmpty(sourceChapterId) && source is IWebReleaseSource web && web.IsWebRelease(sourceChapterId);

    /// <summary>The tier of a file no source served, from its release name's tags.</summary>
    public static QualityTier OfName(string name, bool isVolume)
    {
        var parsed = ReleaseNameParser.ParseFileName(name);
        if (isVolume && ReleaseTags.IsDigital(parsed.Tags)) return QualityTier.Volume;
        if (ReleaseTags.Group(parsed.Tags) is not null) return QualityTier.Scanlator;
        return QualityTier.Unknown;
    }
}
