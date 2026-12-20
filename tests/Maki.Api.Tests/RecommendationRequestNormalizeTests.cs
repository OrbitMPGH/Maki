namespace Maki.Api.Tests;
public class RecommendationRequestNormalizeTests {
    [Fact] public void ABodyBoundRequestIsClampedBeforeItKeysAPool() {
        var request = new RecommendationRequest(SeedIds: Enumerable.Range(1, 5000).Select(x => (long)x).Append(1).ToList(), Obscurity: 40, Diversity: -3, Page: int.MaxValue, Cursor: int.MaxValue);
        var normalized = RecommendationService.Normalize(request);
        Equal(RecommendationService.MaxSeeds, normalized.SeedIds!.Count);
        Equal(1, normalized.Obscurity);
        Equal(0, normalized.Diversity);
        Equal(RecommendationService.MaxPage, normalized.Page);
        Equal(RecommendationService.PoolSize, normalized.Cursor);
    }
    [Fact] public void AnOrdinaryRequestIsLeftAlone() {
        var request = new RecommendationRequest(SeedIds: [3, 1, 2], Obscurity: -0.5, Diversity: 0.25, Page: 2, Cursor: 80);
        var normalized = RecommendationService.Normalize(request);
        Equal([3L, 1L, 2L], normalized.SeedIds);
        Equal(-0.5, normalized.Obscurity);
        Equal(0.25, normalized.Diversity);
        Equal(2, normalized.Page);
        Equal(80, normalized.Cursor);
    }
}
