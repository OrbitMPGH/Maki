namespace Maki.Metadata.Tests;
public class MangaBakaDumpStatusTests {
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private MangaBakaDumpStatus NewStatus() => new(() => _now);
    private void Advance(double seconds) => _now = _now.AddSeconds(seconds);
    [Fact] public void Begin_entersCheckingRatherThanDownloading() { var status = NewStatus(); status.Begin(); var snapshot = status.Snapshot(); True(snapshot.Running); Equal("checking", snapshot.Phase); Equal(0, snapshot.DownloadedBytes); Null(snapshot.TotalBytes); }
    [Fact] public void Reports_closerTogetherThanHalfASecondStillMoveTheByteCount() { var status = NewStatus(); status.Begin(); status.BeginDownload(1000); Advance(0.1); status.ReportDownloaded(80); Equal(80, status.Snapshot().DownloadedBytes); Null(status.Snapshot().BytesPerSecond); }
    [Fact] public void Eta_isRemainingBytesOverTheMeasuredRate() {
        var status = NewStatus();
        status.Begin();
        status.BeginDownload(1000);
        for (var sent = 100; sent <= 200; sent += 100) { Advance(1); status.ReportDownloaded(sent); }
        var snapshot = status.Snapshot();
        Equal(100, snapshot.BytesPerSecond);
        Equal(8, snapshot.EstimatedSecondsRemaining);
    }
    [Fact] public void Eta_isNullWithoutATotalOrOutsideTheDownload() {
        var status = NewStatus();
        status.Begin();
        status.BeginDownload(null);
        Advance(1);
        status.ReportDownloaded(100);
        Advance(1);
        status.ReportDownloaded(200);
        Null(status.Snapshot().EstimatedSecondsRemaining);
        status.SetPhase("installing");
        Null(status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void Indexing_reportsItsShareAndNeverMovesBack() {
        var status = NewStatus();
        status.Begin();
        status.BeginDownload(1000);
        Null(status.Snapshot().IndexProgress);
        status.BeginIndexing();
        Equal("indexing", status.Snapshot().Phase);
        Equal(0, status.Snapshot().IndexProgress);
        status.ReportIndexed(0.4);
        status.ReportIndexed(0.3);
        Equal(0.4, status.Snapshot().IndexProgress);
        status.SetPhase("installing");
        Null(status.Snapshot().IndexProgress);
    }
    [Fact] public void Indexing_eta_extrapolatesTheElapsedTime_onceThereIsEnoughToGoOn() {
        var status = NewStatus();
        status.Begin();
        status.BeginDownload(1000);
        Advance(1);
        status.ReportDownloaded(1000);
        status.BeginIndexing();
        Null(status.Snapshot().EstimatedSecondsRemaining);
        Advance(1);
        status.ReportIndexed(0.25);
        Null(status.Snapshot().EstimatedSecondsRemaining);
        Advance(9);
        Equal(30, status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void End_clearsRunningAndKeepsTheOutcome() {
        var status = NewStatus();
        status.Begin();
        status.BeginDownload(1000);
        status.End(installed: false, error: "boom");
        var snapshot = status.Snapshot();
        False(snapshot.Running);
        Equal("idle", snapshot.Phase);
        Equal("boom", snapshot.LastError);
        False(snapshot.LastInstalled);
        NotNull(snapshot.FinishedAt);
        status.Begin();
        Null(status.Snapshot().LastError);
    }
}
