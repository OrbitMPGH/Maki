using Maki.Api.Localization;
namespace Maki.Api.Tests;
public class RequestLocaleTests {
    [Fact] public void AnExplicitChoiceWinsOverEverything() { var locale = Build(chosen: "de", negotiated: "pl", stored: "pl", signedIn: true); Equal("de", locale.Locale); }
    [Fact] public void AStoredPreferenceBeatsAcceptLanguage() { var locale = Build(chosen: null, negotiated: "en", stored: "pl", signedIn: true); Equal("pl", locale.Locale); }
    [Fact] public void AcceptLanguageIsUsedWhenNothingIsStored() { var locale = Build(chosen: null, negotiated: "pl", stored: null, signedIn: true); Equal("pl", locale.Locale); }
    [Fact] public void AnAnonymousRequestNeverReadsASetting() {
        var settings = new ThrowingUserSettings();
        var locale = new RequestLocaleContext(new TestCurrentUser(0, authenticated: false), settings, LocaleRes);
        locale.SetRequested(chosen: null, negotiated: "pl");
        Equal("pl", locale.Locale);
        False(settings.WasRead, "An unauthenticated request has no settings row to read.");
    }
    [Fact] public void FallsBackToTheInstanceDefault() { var locale = Build(chosen: null, negotiated: null, stored: null, signedIn: true); Equal("en", locale.Locale); }
    [Fact] public void AnUnsupportedStoredValueIsIgnoredRatherThanServed() { var locale = Build(chosen: null, negotiated: "pl", stored: "klingon", signedIn: true); Equal("pl", locale.Locale); }
    [Fact] public void ResolvesOnceAndRemembers() { var settings = new FakeUserSettings("pl"); var locale = new RequestLocaleContext(new TestCurrentUser(1), settings, LocaleRes); locale.SetRequested(chosen: null, negotiated: null); _ = locale.Locale; _ = locale.Locale; Equal(1, settings.Reads); }
    private static RequestLocaleContext Build(string? chosen, string? negotiated, string? stored, bool signedIn) { var locale = new RequestLocaleContext(new TestCurrentUser(signedIn ? 1 : 0, authenticated: signedIn), new FakeUserSettings(stored), LocaleRes); locale.SetRequested(chosen, negotiated); return locale; }
    private sealed class FakeUserSettings(string? language) : IUserSettings {
        public int Reads { get; private set; }
        public int UserId => 1;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) { if (key == SettingKeys.UiLanguage) Reads++; return FromResult(key == SettingKeys.UiLanguage ? language : null); }
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask;
    }
    private sealed class ThrowingUserSettings : IUserSettings {
        public bool WasRead { get; private set; }
        public int UserId => 0;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) { WasRead = true; return Task.FromResult<string?>(null); }
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask;
    }
}
