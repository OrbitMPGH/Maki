namespace Maki.Api.Tests;
public class KavitaLiveCoverageTests {
    private sealed class Clock : TimeProvider {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private readonly Clock _clock = new();
    private static KavitaClient.KavitaSeriesSummary Series(int id, int pages = 100, int pagesRead = 10) => new(id, $"Series {id}", null, 1, pages, pagesRead);
    private static List<KavitaProgress.KavitaVolumeDto> Volumes(int pagesRead) => [new(1, 1, 100, pagesRead, [new(1, 1, 100, pagesRead, false)])];
    private KavitaLiveCoverage SweptCoverage(params KavitaClient.KavitaSeriesSummary[] series) {
        var coverage = new KavitaLiveCoverage(_clock);
        coverage.Connected();
        var pass = coverage.Begin();
        True(pass.Full);
        foreach (var s in series) { Null(pass.Reuse(s)); pass.Fetched(s, Volumes(s.PagesRead)); }
        pass.Complete();
        return coverage;
    }
    [Fact] public void Without_the_hub_every_pass_is_a_full_sweep() { var coverage = new KavitaLiveCoverage(_clock); var pass = coverage.Begin(); pass.Fetched(Series(1), Volumes(10)); pass.Complete(); var next = coverage.Begin(); True(next.Full); Null(next.Reuse(Series(1))); }
    [Fact] public void After_a_full_sweep_only_series_the_hub_reported_are_fetched() { var coverage = SweptCoverage(Series(1), Series(2)); coverage.Saw(2); var pass = coverage.Begin(); False(pass.Full); NotNull(pass.Reuse(Series(1))); Null(pass.Reuse(Series(2))); }
    [Fact] public void A_series_never_fetched_or_whose_summary_moved_is_fetched() { var coverage = SweptCoverage(Series(1)); var pass = coverage.Begin(); Null(pass.Reuse(Series(3))); Null(pass.Reuse(Series(1, pagesRead: 11))); Null(pass.Reuse(Series(1, pages: 120))); NotNull(pass.Reuse(Series(1))); }
    [Fact] public void A_reported_series_is_fetched_once_and_then_reused() { var coverage = SweptCoverage(Series(1)); coverage.Saw(1); var first = coverage.Begin(); Null(first.Reuse(Series(1))); first.Fetched(Series(1), Volumes(20)); first.Complete(); var second = coverage.Begin(); Equal(20, second.Reuse(Series(1))![0].PagesRead); }
    [Fact] public void An_event_during_a_pass_is_kept_for_the_next_one() { var coverage = SweptCoverage(Series(1)); var pass = coverage.Begin(); NotNull(pass.Reuse(Series(1))); coverage.Saw(1); pass.Complete(); Null(coverage.Begin().Reuse(Series(1))); }
    [Fact] public void A_failed_fetch_is_tried_again_on_the_next_pass() { var coverage = SweptCoverage(Series(1)); coverage.Saw(1); var pass = coverage.Begin(); pass.Failed(1); pass.Complete(); Null(coverage.Begin().Reuse(Series(1))); }
    [Fact] public void A_reconnect_forces_a_full_sweep() { var coverage = SweptCoverage(Series(1)); coverage.Disconnected(); coverage.Connected(); var pass = coverage.Begin(); True(pass.Full); Null(pass.Reuse(Series(1))); }
    [Fact] public void A_drop_during_the_sweep_leaves_the_next_pass_full() { var coverage = new KavitaLiveCoverage(_clock); coverage.Connected(); var pass = coverage.Begin(); pass.Fetched(Series(1), Volumes(10)); coverage.Disconnected(); coverage.Connected(); pass.Complete(); True(coverage.Begin().Full); }
    [Fact] public void A_sweep_that_did_not_finish_is_run_again() { var coverage = new KavitaLiveCoverage(_clock); coverage.Connected(); var pass = coverage.Begin(); pass.Fetched(Series(1), Volumes(10)); True(coverage.Begin().Full); }
    [Fact] public void The_full_sweep_comes_back_after_the_interval() { var coverage = SweptCoverage(Series(1)); _clock.Now += KavitaLiveCoverage.FullSweepEvery - Mins(1); var pass = coverage.Begin(); False(pass.Full); pass.Complete(); _clock.Now += Mins(1); True(coverage.Begin().Full); }
    [Fact] public void A_partial_pass_that_does_not_finish_hands_its_dirty_series_to_the_next_pass() {
        var series = Series(1);
        var coverage = SweptCoverage(series);
        coverage.Saw(series.Id);
        var broken = coverage.Begin();
        False(broken.Full);
        Null(broken.Reuse(series));
        var next = coverage.Begin();
        False(next.Full);
        Null(next.Reuse(series));
        next.Complete();
        NotNull(coverage.Begin().Reuse(series));
    }
}
