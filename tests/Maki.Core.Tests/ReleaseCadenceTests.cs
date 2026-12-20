using Maki.Core.Releases;
namespace Maki.Core.Tests;
public class ReleaseCadenceTests {
    private static readonly DateTime Start = new(2026, 6, 1, 15, 0, 0, DateTimeKind.Utc);
    private static List<DateTime> Every(int days, int count, DateTime? from = null) => [.. Enumerable.Range(0, count).Select(i => (from ?? Start).AddDays(i * days))];
    [Fact] public void A_steady_weekly_series_gets_a_three_day_window_with_high_confidence() {
        var releases = Every(7, 12);
        var last = releases[^1];
        var estimate = ReleaseCadence.Estimate(releases, last.AddDays(2));
        Equal(CadenceState.Expected, estimate.State);
        Equal(7, estimate.Interval);
        Equal(0, estimate.Spread);
        Equal(last.AddDays(6), estimate.WindowStart);
        Equal(last.AddDays(8), estimate.WindowEnd);
        True(estimate.Confidence >= ReleaseCadence.HighConfidence);
        Equal(estimate.Checked, estimate.Hits);
    }
    [Fact] public void Too_few_release_days_is_unknown() { var estimate = ReleaseCadence.Estimate(Every(7, 3), Start.AddDays(20)); Equal(CadenceState.Unknown, estimate.State); Null(estimate.WindowStart); Equal(Start.AddDays(14), estimate.LastRelease); }
    [Fact] public void Too_few_releases_to_test_the_window_is_unknown_rather_than_irregular() { var releases = Every(7, 5); var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1)); Equal(CadenceState.Unknown, estimate.State); Null(estimate.WindowStart); Equal(7, estimate.Interval); }
    [Fact] public void A_daily_series_gets_a_window_instead_of_reading_as_irregular() { var releases = Every(1, 12); var last = releases[^1]; var estimate = ReleaseCadence.Estimate(releases, last.AddHours(6)); Equal(CadenceState.Expected, estimate.State); Equal(last, estimate.WindowStart); Equal(last.AddDays(2), estimate.WindowEnd); }
    [Fact] public void A_same_day_batch_counts_as_one_release() {
        var releases = Every(7, 8).SelectMany(d => new[] { d, d.AddMinutes(3), d.AddHours(1) }).ToList();
        var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1));
        Equal(8, estimate.ReleaseDays);
        Equal(7, estimate.Interval);
    }
    [Fact] public void A_series_whose_windows_keep_missing_is_irregular_and_draws_none() {
        int[] gaps = [3, 19, 6, 30, 2, 14, 41, 5, 9, 25, 4, 17];
        var releases = new List<DateTime> { Start };
        foreach (var gap in gaps) { releases.Add(releases[^1].AddDays(gap)); }
        var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1));
        Equal(CadenceState.Irregular, estimate.State);
        Null(estimate.WindowStart);
        NotNull(estimate.Interval);
        True(estimate.Confidence < ReleaseCadence.MinConfidence);
    }
    [Fact] public void A_window_wider_than_the_cycle_allows_is_not_drawn() {
        int[] gaps = [30, 12, 48, 30, 14, 46, 30, 13, 47, 30, 15, 45];
        var releases = new List<DateTime> { Start };
        foreach (var gap in gaps) { releases.Add(releases[^1].AddDays(gap)); }
        var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1));
        Equal(CadenceState.Irregular, estimate.State);
        Equal(30, estimate.Interval);
    }
    [Fact] public void Past_the_window_it_runs_late_and_then_stalls() {
        var releases = Every(7, 12);
        var last = releases[^1];
        Equal(CadenceState.Late, ReleaseCadence.Estimate(releases, last.AddDays(10)).State);
        var stalled = ReleaseCadence.Estimate(releases, last.AddDays(20));
        Equal(CadenceState.Stalled, stalled.State);
        Null(stalled.WindowEnd);
    }
    [Fact] public void A_monthly_series_gets_a_wider_window() { var releases = Every(30, 10); var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1)); Equal(releases[^1].AddDays(24), estimate.WindowStart); Equal(releases[^1].AddDays(36), estimate.WindowEnd); }
    [Fact] public void A_long_break_in_the_past_does_not_move_the_recent_rhythm() { var releases = Every(7, 6).Concat(Every(7, 9, Start.AddDays(200))).ToList(); var estimate = ReleaseCadence.Estimate(releases, releases[^1].AddDays(1)); Equal(7, estimate.Interval); Equal(CadenceState.Expected, estimate.State); }
    [Fact] public void Future_dated_chapters_are_ignored() { var releases = Every(7, 10); var now = releases[^1].AddDays(1); releases.Add(now.AddDays(30)); Equal(releases[^2], ReleaseCadence.Estimate(releases, now).LastRelease); }
}
