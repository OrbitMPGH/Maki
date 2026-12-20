namespace Maki.Api.Tests;
public sealed class MonitorDefaultsTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private Task<NewChapterMonitorMode> Resolve(params (string Key, string Value)[] config) { _db.SetConfig(config); return MonitorDefaults.ForNewSeriesAsync(new SettingsService(_db.ScopeFactory()), default); }
    [Fact] public async Task Unset_is_All_as_it_always_was() => Equal(NewChapterMonitorMode.All, await Resolve());
    [Fact] public async Task The_setting_picks_the_mode() => Equal(NewChapterMonitorMode.Smart, await Resolve((SettingKeys.MonitoringDefaultMode, "Smart")));
    [Fact] public async Task Skipping_specials_narrows_All_but_leaves_Smart_alone() { Equal(NewChapterMonitorMode.MainOnly, await Resolve((SettingKeys.MonitoringUnmonitorSpecials, "true"))); Equal(NewChapterMonitorMode.Smart, await Resolve((SettingKeys.MonitoringUnmonitorSpecials, "true"), (SettingKeys.MonitoringDefaultMode, "Smart"))); }
    [Fact] public async Task None_or_garbage_falls_back_to_All() { Equal(NewChapterMonitorMode.All, await Resolve((SettingKeys.MonitoringDefaultMode, "None"))); Equal(NewChapterMonitorMode.All, await Resolve((SettingKeys.MonitoringDefaultMode, "lots"))); }
}
