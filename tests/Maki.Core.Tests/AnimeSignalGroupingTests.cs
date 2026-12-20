using Maki.Core.Recommendations;
namespace Maki.Core.Tests;
public class AnimeSignalGroupingTests {
    private static AnimeSignalRow Row(string service, long animeId, AnimeWatchStatus status, int? score, long? malAnimeId = null, long? mangaBakaId = null, string? title = null) => new(service, animeId, malAnimeId, title ?? $"Anime {animeId}", score, status, mangaBakaId);
    [Fact] public void The_same_show_on_two_trackers_collapses_to_one_entry() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 101, AnimeWatchStatus.Completed, 9, malAnimeId: 55, mangaBakaId: 7), Row("mal", 55, AnimeWatchStatus.Completed, 9, malAnimeId: 55, mangaBakaId: 7),]);
        var group = Assert.Single(groups); Assert.Equal(9, group.Score); Assert.Equal(1, group.AnimeCount); Assert.Equal(["anilist", "mal"], group.Services);
    }
    [Fact] public void Two_trackers_disagreeing_about_a_score_average_before_anything_else() { var groups = AnimeSignalGrouping.Group([Row("anilist", 101, AnimeWatchStatus.Completed, 10, malAnimeId: 55, mangaBakaId: 7), Row("mal", 55, AnimeWatchStatus.Completed, 8, malAnimeId: 55, mangaBakaId: 7),]); Assert.Equal(9, Assert.Single(groups).Score); }
    [Fact] public void Duplicates_do_not_get_a_vote_in_the_season_average() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 101, AnimeWatchStatus.Completed, 9, malAnimeId: 55, mangaBakaId: 7), Row("mal", 55, AnimeWatchStatus.Completed, 9, malAnimeId: 55, mangaBakaId: 7), Row("anilist", 102, AnimeWatchStatus.Completed, 5, malAnimeId: 56, mangaBakaId: 7),]);
        var group = Assert.Single(groups); Assert.Equal(7, group.Score); Assert.Equal(2, group.AnimeCount);
    }
    [Fact] public void A_planning_row_on_one_tracker_does_not_dilute_a_completed_row_on_another() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 101, AnimeWatchStatus.Completed, 9, malAnimeId: 55, mangaBakaId: 7), Row("mal", 55, AnimeWatchStatus.Planning, 3, malAnimeId: 55, mangaBakaId: 7),]);
        var group = Assert.Single(groups); Assert.Equal(9, group.Score); Assert.Equal(AnimeWatchStatus.Completed, group.Status);
    }
    [Fact] public void Seasons_over_one_manga_average_into_a_single_signal() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Completed, 10, mangaBakaId: 7, title: "Vinland Saga"), Row("anilist", 2, AnimeWatchStatus.Completed, 6, mangaBakaId: 7, title: "Vinland Saga Season 2"),]);
        var group = Assert.Single(groups); Assert.Equal(8, group.Score); Assert.Equal(2, group.AnimeCount); Assert.Equal("Vinland Saga", group.Title); Assert.Equal(AnimeSignalRole.Positive, group.Role);
    }
    [Fact] public void A_franchise_that_fell_off_lands_between_the_two_verdicts() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Completed, 9, mangaBakaId: 7), Row("anilist", 2, AnimeWatchStatus.Completed, 4, mangaBakaId: 7),]); var group = Assert.Single(groups);
        Assert.Equal(6.5, group.Score); Assert.Equal(AnimeSignalRole.Neutral, group.Role); Assert.Equal(0, AnimeSignalPolicy.SeedWeightOf(group.Status, group.Score, AnimeSignalPolicy.DefaultStrength));
        Assert.Equal(0, AnimeSignalPolicy.AvoidStrengthOf(group.Status, group.Score, AnimeSignalPolicy.DefaultStrength));
    }
    [Fact] public void Finishing_one_season_outranks_dropping_another() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Completed, 9, mangaBakaId: 7), Row("anilist", 2, AnimeWatchStatus.Dropped, 6, mangaBakaId: 7),]); var group = Assert.Single(groups);
        Assert.Equal(AnimeWatchStatus.Completed, group.Status); Assert.Equal(AnimeSignalRole.Positive, group.Role);
    }
    [Fact] public void A_franchise_only_ever_dropped_stays_a_complaint() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Dropped, 6, mangaBakaId: 7), Row("anilist", 2, AnimeWatchStatus.Planning, 9, mangaBakaId: 7),]); var group = Assert.Single(groups);
        Assert.Equal(AnimeWatchStatus.Dropped, group.Status); Assert.Equal(AnimeSignalPolicy.DroppedStrength, AnimeSignalPolicy.AvoidStrengthOf(group.Status, group.Score, AnimeSignalStrength.Full), 8);
    }
    [Fact] public void A_plan_to_watch_season_stays_out_of_the_average() { var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Completed, 8, mangaBakaId: 7), Row("anilist", 2, AnimeWatchStatus.Planning, 2, mangaBakaId: 7),]); Assert.Equal(8, Assert.Single(groups).Score); }
    [Fact] public void Without_a_shared_id_an_unmatched_row_is_its_own_entry() { var groups = AnimeSignalGrouping.Group([Row("anilist", 101, AnimeWatchStatus.Completed, 9, title: "Frieren"), Row("mal", 55, AnimeWatchStatus.Completed, 9, malAnimeId: 55, title: "Sousou no Frieren"),]); Assert.Equal(2, groups.Count); }
    [Fact] public void Grouping_does_not_depend_on_row_order() {
        AnimeSignalRow[] rows =
        [Row("mal", 55, AnimeWatchStatus.Completed, 8, malAnimeId: 55, mangaBakaId: 7, title: "B"), Row("anilist", 101, AnimeWatchStatus.Completed, 9, malAnimeId: 56, mangaBakaId: 7, title: "A"), Row("anilist", 102, AnimeWatchStatus.Dropped, 3, mangaBakaId: 9, title: "C"),];
        var forwards = AnimeSignalGrouping.Group(rows); var backwards = AnimeSignalGrouping.Group(rows.Reverse());
        Assert.Equal(forwards.OrderBy(g => g.Key).Select(g => (g.Key, g.Title, g.Score, g.Status)), backwards.OrderBy(g => g.Key).Select(g => (g.Key, g.Title, g.Score, g.Status)));
    }
    [Fact] public void Group_drops_unscored_rows() {
        var groups = AnimeSignalGrouping.Group([Row("anilist", 1, AnimeWatchStatus.Completed, null, mangaBakaId: 7), Row("anilist", 2, AnimeWatchStatus.Dropped, null, mangaBakaId: 8), Row("anilist", 3, AnimeWatchStatus.Completed, 9, mangaBakaId: 9),]);
        var group = Assert.Single(groups); Assert.Equal(9, group.MangaBakaId); Assert.Equal(1, group.AnimeCount);
    }
    [Fact] public void Watched_keeps_seasons_apart_and_keeps_unscored_rows() {
        var seasons = AnimeSignalGrouping.Watched([Row("anilist", 1, AnimeWatchStatus.Completed, null, mangaBakaId: 7, title: "Vinland Saga"), Row("anilist", 2, AnimeWatchStatus.Watching, 8, mangaBakaId: 7, title: "Vinland Saga Season 2"),]);
        Assert.Equal(2, seasons.Count); Assert.Equal([1L, 2L], seasons.Select(s => s.AnimeId).Order()); Assert.All(seasons, s => Assert.Equal(7, s.MangaBakaId)); Assert.Null(seasons.Single(s => s.AnimeId == 1).Score);
    }
    [Fact] public void Watched_dedupes_trackers_preferring_known_fields_and_max_progress() {
        var seasons = AnimeSignalGrouping.Watched([new AnimeSignalRow("mal", 55, 55, "Shingeki no Kyojin", 8, AnimeWatchStatus.Watching, 7, Format: "TV", StartDate: new DateOnly(2013, 4, 7), EndDate: null, Episodes: 25, Progress: 20), new AnimeSignalRow("anilist", 101, 55, "Attack on Titan", 9, AnimeWatchStatus.Completed, null,
                Format: null, StartDate: null, EndDate: new DateOnly(2013, 9, 29), Episodes: null, Progress: 12),
        ]);
        var season = Assert.Single(seasons); Assert.Equal(101, season.AnimeId); Assert.Equal(55, season.MalAnimeId); Assert.Equal("Attack on Titan", season.Title); Assert.Equal(["anilist", "mal"], season.Services);
        Assert.Equal(9, season.Score); Assert.Equal(AnimeWatchStatus.Completed, season.Status); Assert.Equal("TV", season.Format); Assert.Equal(new DateOnly(2013, 4, 7), season.StartDate);
        Assert.Equal(new DateOnly(2013, 9, 29), season.EndDate); Assert.Equal(25, season.Episodes); Assert.Equal(20, season.Progress); Assert.Equal(7, season.MangaBakaId);
    }
}
