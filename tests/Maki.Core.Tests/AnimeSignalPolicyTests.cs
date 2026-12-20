using Maki.Core.Recommendations;
namespace Maki.Core.Tests;
public class AnimeSignalPolicyTests {
    [Theory] [InlineData(AnimeWatchStatus.Completed, 7, AnimeSignalRole.Positive)]
    [InlineData(AnimeWatchStatus.Watching, 8, AnimeSignalRole.Positive)]
    [InlineData(AnimeWatchStatus.OnHold, 10, AnimeSignalRole.Positive)]
    [InlineData(AnimeWatchStatus.Completed, 6, AnimeSignalRole.Neutral)]
    [InlineData(AnimeWatchStatus.Completed, 5, AnimeSignalRole.Neutral)]
    [InlineData(AnimeWatchStatus.Completed, 4, AnimeSignalRole.Avoided)]
    [InlineData(AnimeWatchStatus.Dropped, 8, AnimeSignalRole.Avoided)]
    public void Status_and_score_decide_the_role(AnimeWatchStatus status, int score, AnimeSignalRole expected) => Assert.Equal(expected, AnimeSignalPolicy.RoleOf(status, score));
    [Theory] [InlineData(2)]
    [InlineData(10)]
    public void Planning_is_always_ignored(int score) {
        Assert.Equal(AnimeSignalRole.Neutral, AnimeSignalPolicy.RoleOf(AnimeWatchStatus.Planning, score));
        foreach (var level in Enum.GetValues<AnimeSignalStrength>()) { Assert.Equal(0, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Planning, score, level)); Assert.Equal(0, AnimeSignalPolicy.SeedWeightOf(AnimeWatchStatus.Planning, score, level)); }
    }
    [Theory] [InlineData(AnimeSignalStrength.Subtle, 0.35)]
    [InlineData(AnimeSignalStrength.Balanced, 0.5)]
    [InlineData(AnimeSignalStrength.Full, 1.0)]
    public void A_level_is_a_share_of_what_rating_the_manga_would_carry(AnimeSignalStrength level, double share) {
        Assert.Equal(share, AnimeSignalPolicy.RatingShareOf(level), 8);
        foreach (var score in new[] { 7, 8, 9, 10 }) { var asRating = score / 5.0; Assert.Equal(asRating * share, AnimeSignalPolicy.SeedWeightOf(AnimeWatchStatus.Completed, score, level), 8); }
    }
    [Fact] public void The_default_puts_a_loved_anime_exactly_at_neutral() { Assert.Equal(AnimeSignalStrength.Balanced, AnimeSignalPolicy.DefaultStrength); Assert.Equal(1.0, AnimeSignalPolicy.SeedWeightOf(AnimeWatchStatus.Completed, 10, AnimeSignalPolicy.DefaultStrength), 8); }
    [Theory] [InlineData(AnimeSignalStrength.Subtle, 0.35)]
    [InlineData(AnimeSignalStrength.Balanced, 0.5)]
    [InlineData(AnimeSignalStrength.Full, 1.0)]
    public void A_complaint_is_discounted_by_the_same_share_as_a_recommendation(AnimeSignalStrength level, double share) {
        Assert.Equal(share, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Completed, 1, level), 8); Assert.Equal(AnimeSignalPolicy.DroppedStrength * share, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Dropped, 6, level), 8);
        Assert.True(AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Completed, 1, level) <= 1.0);
    }
    [Theory] [InlineData(AnimeWatchStatus.Completed, 9, AnimeSignalRole.Positive)]
    [InlineData(AnimeWatchStatus.Completed, 2, AnimeSignalRole.Avoided)]
    [InlineData(AnimeWatchStatus.Completed, 6, AnimeSignalRole.Neutral)]
    [InlineData(AnimeWatchStatus.Dropped, 6, AnimeSignalRole.Avoided)]
    public void The_level_never_changes_which_way_a_signal_points(AnimeWatchStatus status, int score, AnimeSignalRole expected) {
        Assert.Equal(expected, AnimeSignalPolicy.RoleOf(status, score));
        foreach (var level in Enum.GetValues<AnimeSignalStrength>()) { Assert.Equal(expected == AnimeSignalRole.Avoided, AnimeSignalPolicy.AvoidStrengthOf(status, score, level) > 0); Assert.Equal(expected == AnimeSignalRole.Positive, AnimeSignalPolicy.SeedWeightOf(status, score, level) > 0); }
    }
    [Fact] public void A_readers_own_evidence_replaces_their_watch_history() {
        var precedence = new AnimeSignalPrecedence(Library: new HashSet<long> { 1, 9 }, Opinion: new HashSet<long> { 2, 9 }, Ignored: new HashSet<long> { 3, 9 });
        Assert.Equal(AnimeSupersededBy.Library, precedence.Reason(1)); Assert.Equal(AnimeSupersededBy.Feedback, precedence.Reason(2)); Assert.Equal(AnimeSupersededBy.Ignored, precedence.Reason(3));
        Assert.Equal(AnimeSupersededBy.Library, precedence.Reason(9));
        Assert.All(new long[] { 1, 2, 3, 9 }, id => Assert.True(precedence.Supersedes(id)));
        Assert.Equal(AnimeSupersededBy.None, precedence.Reason(4)); Assert.False(precedence.Supersedes(4));
    }
    [Theory] [InlineData("subtle", AnimeSignalStrength.Subtle)]
    [InlineData("Balanced", AnimeSignalStrength.Balanced)]
    [InlineData("FULL", AnimeSignalStrength.Full)]
    [InlineData(null, AnimeSignalStrength.Balanced)]
    [InlineData("medium", AnimeSignalStrength.Balanced)]
    public void An_unrecognised_stored_level_falls_back_to_the_default(string? raw, AnimeSignalStrength expected) { Assert.Equal(expected, AnimeSignalPolicy.ParseStrength(raw)); Assert.Equal(expected, AnimeSignalPolicy.ParseStrength(AnimeSignalPolicy.NameOf(expected))); }
    [Theory] [InlineData(1, 1.0)]
    [InlineData(4, 0.25)]
    [InlineData(5, 0)]
    [InlineData(10, 0)]
    public void The_avoid_curve_runs_over_the_ten_point_scale(int score, double expected) { Assert.Equal(expected, AnimeSignalPolicy.AvoidStrengthOfScore(score), 8); Assert.Equal(expected, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Completed, score, AnimeSignalStrength.Full), 8); }
    [Fact] public void A_drop_pushes_below_a_thumbs_down_but_never_below_its_own_score() {
        const AnimeSignalStrength full = AnimeSignalStrength.Full;
        Assert.Equal(0.75, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Dropped, 6, full), 8); Assert.Equal(1.0, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Dropped, 1, full), 8);
        Assert.Equal(0.75, AnimeSignalPolicy.AvoidStrengthOf(AnimeWatchStatus.Dropped, 4, full), 8);
    }
    [Fact] public void A_manga_adaptation_beats_the_light_novel_that_sourced_it() {
        var edges = new[] { new AnimeMangaRelation("SOURCE", 20, 200, "MANGA", "NOVEL"), new AnimeMangaRelation("ADAPTATION", 10, 100, "MANGA", "MANGA"), };
        Assert.Equal(10, AnimeRelationPicker.Pick(edges)!.Value.Id); Assert.Null(AnimeRelationPicker.Pick(edges.Where(e => e.Id == 20)));
    }
    [Fact] public void Among_manga_edges_the_source_still_beats_an_adaptation() {
        var edges = new[] { new AnimeMangaRelation("ADAPTATION", 10, 100, "MANGA", "MANGA"), new AnimeMangaRelation("SOURCE", 30, 300, "MANGA", "MANGA"), };
        Assert.Equal(30, AnimeRelationPicker.Pick(edges)!.Value.Id);
    }
    [Fact] public void Anime_relations_and_unranked_relation_types_are_never_picked() { Assert.Null(AnimeRelationPicker.Pick([new AnimeMangaRelation("SOURCE", 1, 2, "ANIME", "TV")])); Assert.Null(AnimeRelationPicker.Pick([new AnimeMangaRelation("SEQUEL", 1, 2, "MANGA", "MANGA")])); Assert.Null(AnimeRelationPicker.Pick([])); }
    [Fact] public void Parent_and_alternative_are_last_resorts_in_that_order() {
        var edges = new[] { new AnimeMangaRelation("ALTERNATIVE", 1, null, "MANGA", "MANGA"), new AnimeMangaRelation("PARENT", 2, null, "MANGA", "MANGA"), };
        Assert.Equal(2, AnimeRelationPicker.Pick(edges)!.Value.Id);
    }
}
