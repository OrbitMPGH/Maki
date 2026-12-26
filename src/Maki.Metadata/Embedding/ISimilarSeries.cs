using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

/// <summary>The "More like this" ranking, for a search that asks for "something like X".</summary>
public interface ISimilarSeries
{
    Task<IReadOnlyList<MangaBakaRecommendation>> LikeAsync(
        IReadOnlyList<long> seriesIds, RecommendationFilters filters, int limit, CancellationToken ct = default);
}
