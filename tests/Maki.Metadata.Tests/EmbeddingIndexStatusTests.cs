namespace Maki.Metadata.Tests;
public class EmbeddingIndexStatusTests {
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private EmbeddingIndexStatus NewStatus() => new(() => _now);
    private void Advance(double seconds) => _now = _now.AddSeconds(seconds);
    [Fact] public void Eta_IsNullUntilTwoReportsGiveARate() {
        var status = NewStatus();
        status.Begin();
        status.SetTotal(1000);
        status.SetPhase("indexing");
        Null(status.Snapshot().EstimatedSecondsRemaining);
        status.Report(32, 32);
        Null(status.Snapshot().EstimatedSecondsRemaining);
        Advance(1);
        status.Report(64, 64);
        NotNull(status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void Eta_IsRemainingRowsOverTheMeasuredRate() {
        var status = NewStatus();
        status.Begin();
        status.SetTotal(1000);
        status.SetPhase("indexing");
        status.Report(32, 32);
        for (var scanned = 64; scanned <= 160; scanned += 32) { Advance(1); status.Report(scanned, scanned); }
        Equal(26, status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void Eta_TracksASlowdownRatherThanTheRunAverage() {
        var status = NewStatus();
        status.Begin();
        status.SetTotal(10_000);
        status.SetPhase("indexing");
        status.Report(32, 32);
        for (var scanned = 64; scanned <= 320; scanned += 32) { Advance(1); status.Report(scanned, scanned); }
        var fast = status.Snapshot().EstimatedSecondsRemaining;
        for (var scanned = 352; scanned <= 640; scanned += 32) { Advance(8); status.Report(scanned, scanned); }
        var slow = status.Snapshot().EstimatedSecondsRemaining;
        NotNull(fast);
        NotNull(slow);
        True(slow > fast * 3, $"expected the estimate to grow with the slowdown, got {fast} then {slow}");
    }
    [Fact] public void Eta_ChargesTimeSpentSinceTheLastReport() {
        var status = NewStatus();
        status.Begin();
        status.SetTotal(1000);
        status.SetPhase("indexing");
        status.Report(32, 32);
        Advance(1);
        status.Report(64, 64);
        var immediately = status.Snapshot().EstimatedSecondsRemaining;
        Advance(10);
        Equal(immediately - 10, status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void Eta_IsNullWhenNotIndexing() {
        var status = NewStatus();
        status.Begin();
        status.SetTotal(1000);
        status.SetPhase("indexing");
        status.Report(32, 32);
        Advance(1);
        status.Report(64, 64);
        NotNull(status.Snapshot().EstimatedSecondsRemaining);
        status.SetPhase("preparing");
        Null(status.Snapshot().EstimatedSecondsRemaining);
        status.End(64, 0, null);
        Null(status.Snapshot().EstimatedSecondsRemaining);
    }
    [Fact] public void Eta_IsNullWithoutATotal() { var status = NewStatus(); status.Begin(); status.SetPhase("indexing"); status.Report(32, 32); Advance(1); status.Report(64, 64); Null(status.Snapshot().EstimatedSecondsRemaining); }
    [Fact] public void Eta_PastTheTotal_IsZeroNotNegative() { var status = NewStatus(); status.Begin(); status.SetTotal(50); status.SetPhase("indexing"); status.Report(32, 32); Advance(1); status.Report(64, 64); Equal(0, status.Snapshot().EstimatedSecondsRemaining); }
    [Fact]
    public void Begin_ResetsTheRateFromAPreviousRun() { var status = NewStatus(); status.Begin(); status.SetTotal(1000); status.SetPhase("indexing"); status.Report(32, 32); Advance(1); status.Report(64, 64); status.End(64, 0, null); status.Begin(); status.SetTotal(1000); status.SetPhase("indexing"); Null(status.Snapshot().EstimatedSecondsRemaining); }
}
