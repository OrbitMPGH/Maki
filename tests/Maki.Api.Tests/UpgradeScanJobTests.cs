using Quartz;
namespace Maki.Api.Tests;
[Collection(OneRunPerProcessCollection.Name)]
public class UpgradeScanJobTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    public UpgradeScanJobTests() { _world.Seed(); _world.Chapter(1); _world.Settings.Set(SettingKeys.UpgradesScanHour, "0"); }
    public void Dispose() => _world.Dispose();
    private Task RunJobAsync(bool force, MakiDbContext? db = null) => RunJobAsync(force ? new JobDataMap { [UpgradeScanJob.ForceKey] = true } : null, db);
    private readonly UpgradeScanTracker _tracker = new();
    private async Task RunJobAsync(JobDataMap? data, MakiDbContext? db = null, CancellationToken ct = default) {
        using var own = _world.Db.NewContext();
        using var batches = _world.Batches();
        var job = new UpgradeScanJob(_world.Scanner(db ?? own, batches), _world.Settings, TimeProvider.System, NullLogger<UpgradeScanJob>.Instance, _tracker);
        await job.Execute(new TestJobContext(data, ct));
    }
    [Fact] public async Task A_shutdown_mid_scan_leaves_the_day_open() { _world.Settings.Set(SettingKeys.UpgradesEnabled, "true"); using var cts = new CancellationTokenSource(); cts.Cancel(); await RunJobAsync(null, ct: cts.Token); Null(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate)); Equal(0, UpgradeRows()); }
    [Fact] public async Task An_admin_stop_mid_scan_closes_the_day() {
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        JobOutcome.MarkStopped("test");
        try { await RunJobAsync(null, ct: cts.Token); }
        finally { JobOutcome.Unmark("test"); }
        NotNull(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
    }
    [Fact] public async Task A_stopped_series_scan_ends_as_cancelled() {
        _tracker.Queued(_world.SeriesId);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await RunJobAsync(new JobDataMap { [UpgradeScanJob.SeriesKey] = _world.SeriesId }, ct: cts.Token);
        var status = _tracker.Status(_world.SeriesId)!;
        Equal("cancelled", status.State);
        NotNull(status.FinishedAtUtc);
    }
    private int UpgradeRows() { using var db = _world.Db.NewContext(); return db.DownloadQueue.AsNoTracking().Count(q => q.Origin == DownloadOrigin.Upgrade); }
    [Fact] public async Task The_scheduled_run_honours_the_global_switch() {
        await RunJobAsync(force: false);
        Equal(0, UpgradeRows());
        Null(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        await RunJobAsync(force: false);
        Equal(1, UpgradeRows());
        NotNull(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
    }
    [Fact] public async Task A_forced_run_scans_with_the_switch_off() { await RunJobAsync(force: true); Equal(1, UpgradeRows()); }
    [Fact] public async Task A_series_run_scans_that_series_with_the_switch_off_and_leaves_the_marker() {
        await RunJobAsync(new JobDataMap { [UpgradeScanJob.SeriesKey] = _world.SeriesId });
        Equal(1, UpgradeRows());
        Null(await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
        var status = _tracker.Status(_world.SeriesId)!;
        Equal(("done", 1, 1), (status.State, status.Probed, status.Queued));
        True(status.ChaptersChecked > 0);
        NotNull(status.FinishedAtUtc);
    }
    [Fact] public async Task A_crashed_scan_still_writes_the_marker() {
        _world.Settings.Set(SettingKeys.UpgradesEnabled, "true");
        var broken = _world.Db.NewContext();
        await broken.DisposeAsync();
        await RunJobAsync(force: false, broken);
        Equal(UpgradeOptions.MarkerDate(UpgradeOptions.LocalNow(TimeProvider.System)), await _world.Settings.GetAsync(SettingKeys.UpgradesLastScanDate));
        False(UpgradeScanService.IsRunning);
    }
}
