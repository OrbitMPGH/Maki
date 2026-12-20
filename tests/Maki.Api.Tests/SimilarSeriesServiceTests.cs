using Maki.Metadata.CoRead;
using Maki.Metadata.RecoGraph;
namespace Maki.Api.Tests;
public class SimilarSeriesServiceTests {
    private sealed class CountingRecommender(bool ready = true) : SemanticRecommender(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), new MangaBakaDumpOptions("", ""), new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)), null!, null!, RecoGraphTuning.Default, null!, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance) {
        public int Calls;
        public TaskCompletionSource? Gate;
        public EmbeddingMath.Weights? LastWeights;
        public bool SawWeightsOverride;
        public bool LastCoGraph = true;
        public bool LastCoRead = true;
        public bool LastTaste = true;
        public bool LastEase = true;
        public bool LastLanes = true;
        public bool? LastFeel;
        public double? LastGraphWeight;
        public string? Stamp;
        public override bool IsReady() => ready;
        public override string? IndexStamp => Stamp;
        public int VoteGraph;
        public override int VoteGraphGeneration => VoteGraph;
        public long Generation;
        public override long IndexGeneration => Interlocked.Read(ref Generation);
        public override async Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, RecommendationFilters? filters = null, double obscurity = 0, IReadOnlyDictionary<long, double>? seedWeights = null, IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool? feel = null,
            CancellationToken ct = default) {
            Interlocked.Increment(ref Calls);
            LastWeights = weights;
            SawWeightsOverride |= weights is not null;
            LastCoGraph = coGraph;
            LastCoRead = coRead;
            LastTaste = taste;
            LastEase = ease;
            LastLanes = lanes;
            LastFeel = feel;
            LastGraphWeight = graphWeight;
            if (Gate is not null) { await Gate.Task; }
            return [Recommendation("77") with { TasteMatch = taste, CoRecommended = coGraph }];
        }
    }
    private static MangaBakaRecommendation Recommendation(string providerId) => new(providerId, "Title", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null);
    private static SimilarSeriesService Service(SemanticRecommender recommender, FakeAppSettings? settings = null) => new(recommender, settings ?? new FakeAppSettings(), NullLogger<SimilarSeriesService>.Instance);
    [Fact] public async Task The_rail_runs_the_taste_vectors_and_the_votes_and_never_co_read() {
        var recommender = new CountingRecommender();
        await Service(recommender).GetAsync(1, ["safe"]);
        True(recommender.LastCoGraph);
        Equal(RecoGraphTuning.SingleSeedWeight, recommender.LastGraphWeight);
        False(recommender.LastCoRead);
        True(recommender.LastTaste);
    }
    [Fact] public async Task The_rail_never_runs_the_also_finished_table() { var recommender = new CountingRecommender(); var settings = new FakeAppSettings(); await settings.SetAsync(SettingKeys.RecommendationsEase, "true"); await Service(recommender, settings).GetAsync(1, ["safe"]); False(recommender.LastEase); }
    [Fact] public async Task The_rail_never_tops_up_side_tastes() { var recommender = new CountingRecommender(); await Service(recommender, new FakeAppSettings()).GetAsync(1, ["safe"]); False(recommender.LastLanes); }
    [Fact] public async Task The_instance_switch_turns_the_taste_vectors_off_and_is_its_own_pool() {
        var recommender = new CountingRecommender();
        var settings = new FakeAppSettings();
        var service = Service(recommender, settings);
        await service.GetAsync(1, ["safe"]);
        await settings.SetAsync(SettingKeys.RecommendationsTasteVectors, "false");
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
        False(recommender.LastTaste);
    }
    [Fact] public async Task The_co_read_setting_does_not_reach_this_rail() {
        var recommender = new CountingRecommender();
        var settings = new FakeAppSettings();
        var service = Service(recommender, settings);
        await service.GetAsync(1, ["safe"]);
        await settings.SetAsync(SettingKeys.RecommendationsCoRead, "true");
        await service.GetAsync(1, ["safe"]);
        Equal(1, recommender.Calls);
        False(recommender.LastCoRead);
    }
    [Fact] public async Task The_instance_switch_turns_the_votes_off_and_is_its_own_pool() {
        var recommender = new CountingRecommender();
        var settings = new FakeAppSettings();
        var service = Service(recommender, settings);
        await service.GetAsync(1, ["safe"]);
        await settings.SetAsync(SettingKeys.RecommendationsCoGraph, "false");
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
        False(recommender.LastCoGraph);
    }
    [Fact] public async Task The_rail_enables_feel_vectors_by_default_and_honours_its_kill_switch() {
        var recommender = new CountingRecommender();
        var settings = new FakeAppSettings();
        var service = Service(recommender, settings);
        await service.GetAsync(1, ["safe"]);
        Equal(true, recommender.LastFeel);
        await settings.SetAsync(SettingKeys.RecommendationsFeelVectors, "false");
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
        Equal(false, recommender.LastFeel);
    }
    [Fact] public async Task No_card_on_the_rail_makes_a_claim_about_the_viewer() { var picks = await Service(new CountingRecommender()).GetAsync(1, ["safe"]); All(picks, p => False(p.TasteMatch)); All(picks, p => False(p.CoRecommended)); }
    [Fact] public async Task The_rail_asks_for_the_same_channel_weights_Discover_does() { var recommender = new CountingRecommender(); await Service(recommender).GetAsync(1, ["safe"]); False(recommender.SawWeightsOverride); Null(recommender.LastWeights); }
    [Fact] public async Task An_unbuilt_index_yields_an_empty_rail_rather_than_a_dump_scan() { var recommender = new CountingRecommender(ready: false); Empty(await Service(recommender).GetAsync(1, ["safe"])); Equal(0, recommender.Calls); }
    [Fact] public async Task A_rebuilt_index_recomputes_a_cached_pool() {
        var recommender = new CountingRecommender { Stamp = "dump-1" };
        var service = Service(recommender);
        await service.GetAsync(1, ["safe"]);
        await service.GetAsync(1, ["safe"]);
        Equal(1, recommender.Calls);
        recommender.Stamp = "dump-2";
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
    }
    [Fact] public async Task A_newly_installed_vote_graph_recomputes_a_cached_pool() {
        var recommender = new CountingRecommender();
        var service = Service(recommender);
        await service.GetAsync(1, ["safe"]);
        await service.GetAsync(1, ["safe"]);
        Equal(1, recommender.Calls);
        recommender.VoteGraph++;
        await service.GetAsync(1, ["safe"]);
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
    }
    [Fact] public async Task A_first_layer_install_recomputes_a_pool_cached_while_the_index_was_unloaded() {
        var recommender = new CountingRecommender();
        var service = Service(recommender);
        await service.GetAsync(1, ["safe"]);
        await service.GetAsync(1, ["safe"]);
        Equal(1, recommender.Calls);
        Interlocked.Increment(ref recommender.Generation);
        await service.GetAsync(1, ["safe"]);
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
    }
    [Fact] public async Task A_layer_swapped_during_a_scan_leaves_that_scan_stale() {
        var recommender = new CountingRecommender { Gate = new TaskCompletionSource() };
        var service = Service(recommender);
        var first = service.GetAsync(1, ["safe"]);
        while (Volatile.Read(ref recommender.Calls) == 0) { await Task.Delay(10); }
        Interlocked.Increment(ref recommender.Generation);
        recommender.Gate.SetResult();
        await first;
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
        await service.GetAsync(1, ["safe"]);
        Equal(2, recommender.Calls);
    }
    [Fact] public async Task Distinct_series_do_not_scan_the_index_all_at_once() {
        var recommender = new CountingRecommender { Gate = new TaskCompletionSource() };
        var service = Service(recommender);
        var visits = Enumerable.Range(1, 4).Select(id => service.GetAsync(id, ["safe"])).ToList();
        await Wait.UntilAsync(() => Volatile.Read(ref recommender.Calls) >= 2, "two visits never started scanning");
        Equal(2, Volatile.Read(ref recommender.Calls));
        recommender.Gate.SetResult();
        await WhenAll(visits);
        Equal(4, recommender.Calls);
    }
    [Fact] public async Task A_different_content_rating_ceiling_is_a_different_pool() { var recommender = new CountingRecommender(); var service = Service(recommender); await service.GetAsync(1, ["safe"]); await service.GetAsync(1, ["safe", "suggestive"]); await service.GetAsync(1, ["safe"]); Equal(2, recommender.Calls); }
    [Fact] public async Task Concurrent_callers_for_one_series_share_a_single_scan() {
        var recommender = new CountingRecommender { Gate = new TaskCompletionSource() };
        var service = Service(recommender);
        var calls = Enumerable.Range(0, 5).Select(_ => service.GetAsync(1, ["safe"])).ToList();
        recommender.Gate.SetResult();
        await WhenAll(calls);
        Equal(1, recommender.Calls);
        All(calls, c => Equal("77", c.Result.Single().ProviderId));
    }
}
