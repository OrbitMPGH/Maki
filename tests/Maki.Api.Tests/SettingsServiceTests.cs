namespace Maki.Api.Tests;
public class SettingsServiceTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly SettingsService _settings;
    public SettingsServiceTests() => _settings = new SettingsService(_db.ScopeFactory());
    public void Dispose() => _db.Dispose();
    private int RowCount() { return _db.Query(db => db.AppConfig.Count());}
    [Fact] public async Task Set_on_an_existing_key_updates_in_place() { await _settings.SetAsync("prowlarr.apikey", "old"); await _settings.SetAsync("prowlarr.apikey", "new"); Equal("new", await _settings.GetAsync("prowlarr.apikey")); Equal(1, RowCount()); }
    [Fact] public async Task Setting_null_removes_the_entry() { await _settings.SetAsync("kavita.apikey", "token"); await _settings.SetAsync("kavita.apikey", null); Null(await _settings.GetAsync("kavita.apikey")); Equal(0, RowCount()); }
    [Theory] [InlineData("   ")]
    public async Task Setting_blank_removes_the_entry(string blank) { await _settings.SetAsync("mal.secret", "token"); await _settings.SetAsync("mal.secret", blank); Null(await _settings.GetAsync("mal.secret")); Equal(0, RowCount()); }
    [Fact] public async Task Removing_a_missing_key_is_a_no_op() { await _settings.SetAsync("ghost", null); Equal(0, RowCount()); }
    [Fact] public async Task Distinct_keys_coexist() { await _settings.SetAsync("a", "1"); await _settings.SetAsync("b", "2"); Equal("1", await _settings.GetAsync("a")); Equal("2", await _settings.GetAsync("b")); Equal(2, RowCount()); }
    [Fact] public async Task A_write_replaces_a_cached_value_and_a_cached_miss() {
        Null(await _settings.GetAsync("naming.format"));
        await _settings.SetAsync("naming.format", "one");
        Equal("one", await _settings.GetAsync("naming.format"));
        await _settings.SetAsync("naming.format", "two");
        Equal("two", await _settings.GetAsync("naming.format"));
        await _settings.SetAsync("naming.format", null);
        Null(await _settings.GetAsync("naming.format"));
    }
    [Fact] public async Task A_write_behind_the_service_shows_only_after_invalidate() {
        await _settings.SetAsync("naming.format", "one");
        Equal("one", await _settings.GetAsync("naming.format"));
        _db.SetConfig(("naming.format", "two"));
        Equal("one", await _settings.GetAsync("naming.format"));
        _settings.Invalidate();
        Equal("two", await _settings.GetAsync("naming.format"));
    }
}
