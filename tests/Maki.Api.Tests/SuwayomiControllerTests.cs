using Maki.Sources.Suwayomi;
namespace Maki.Api.Tests;
public sealed class SuwayomiControllerTests : IDisposable {
    private const string Base = "http://192.168.1.20:4567";
    private static readonly byte[] Png =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly FakeSuwayomiServer _server = new();
    private readonly SuwayomiSettings _suwayomiSettings;
    private readonly SuwayomiTokenStore _tokens;
    private readonly SuwayomiClient _client;
    private readonly SuwayomiMangaIdCache _cache = new();
    private readonly SourceRegistry _registry;
    public SuwayomiControllerTests() {
        _suwayomiSettings = new SuwayomiSettings(_settings);
        var factory = new SuwayomiChainFactory(_suwayomiSettings, () => _tokens!, _server);
        _tokens = new SuwayomiTokenStore(_suwayomiSettings, factory);
        _client = new SuwayomiClient(factory, _suwayomiSettings, TimeProvider.System);
        var provider = new SuwayomiSourceProvider(_suwayomiSettings, _client, _cache, NullLogger<SuwayomiSourceProvider>.Instance);
        _registry = new SourceRegistry([], [provider]);
        _server.Ops["AboutServer"] = _ => FakeSuwayomiServer.Data(new { aboutServer = new { name = "Suwayomi", version = "v2.4.2366", buildType = "Stable" } });
        LiveSources(("100", "MangaDex", "MangaDex (EN)", "en"), ("200", "Comick", "Comick (ALL)", "all"));
    }
    public void Dispose() => _db.Dispose();
    private ConnectionTestStore Tests() => new(_db.NewContext(), _settings, _suwayomiSettings, Loc);
    private SuwayomiController Controller(ConnectionTestStore? tests = null) {
        var controller = new SuwayomiController(Loc, _settings, _suwayomiSettings, _client, _tokens, _cache, new SuwayomiConnectionTester(() => _server), _registry, new SourceAvailability(_settings, _registry), _db.NewContext(), new SuwayomiChainFactory(_suwayomiSettings, () => _tokens, _server), NullLogger<SuwayomiController>.Instance, tests) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return controller;
    }
    private void Configure(string authMode = "none", string? username = null, string? password = null) {
        _settings.Set(SettingKeys.SuwayomiUrl, Base).Set(SettingKeys.SuwayomiAuthMode, authMode);
        if (username is not null) { _settings.Set(SettingKeys.SuwayomiUsername, username); }
        if (password is not null) { _settings.Set(SettingKeys.SuwayomiPassword, password); }
    }
    private void LiveSources(params (string Id, string Name, string DisplayName, string Lang)[] sources) => _server.Sources(sources);
    private Task<List<string>> DisabledAsync() => new SourceAvailability(_settings, _registry).DisabledAsync();
    private void SwitchOn(params string[] names) => _settings.Set(SettingKeys.SourcePriorityOrder, string.Join(',', names)).Set(SettingKeys.SourcesDisabled, "");
    private static string Error(IActionResult result) => JsonSerializer.SerializeToElement(IsAssignableFrom<ObjectResult>(result).Value).GetProperty("code").GetString()!;
    private static T Body<T>(IActionResult result) => Ok<T>(result);
    [Fact] public async Task The_password_is_never_returned_and_null_leaves_it_alone() {
        Configure("basic", "maki", "secret");
        var read = Body<SuwayomiController.SuwayomiConnectionSettings>(await Controller().GetConnection(default));
        Null(read.Password);
        True(read.PasswordSet);
        await Controller().SetConnection(new(Base, "basic", "maki", Password: null), default);
        Equal("secret", await _settings.GetAsync(SettingKeys.SuwayomiPassword));
        await Controller().SetConnection(new(Base, "basic", "maki", Password: ""), default);
        Null(await _settings.GetAsync(SettingKeys.SuwayomiPassword));
    }
    [Fact] public async Task Switching_to_no_authentication_clears_the_stored_password() {
        Configure("basic", "maki", "secret");
        await Controller().SetConnection(new(Base, "none", null, Password: null), default);
        Null(await _settings.GetAsync(SettingKeys.SuwayomiPassword));
        False(Body<SuwayomiController.SuwayomiConnectionSettings>(await Controller().GetConnection(default)).PasswordSet);
    }
    [Fact] public async Task A_new_url_without_a_new_password_does_not_carry_the_old_one_over() {
        Configure("basic", "maki", "secret");
        await Controller().SetConnection(new("http://192.168.1.99:4567", "basic", "maki", Password: null), default);
        Null(await _settings.GetAsync(SettingKeys.SuwayomiPassword));
        await Controller().SetConnection(new("http://192.168.1.99:4567", "basic", "maki", Password: "other"), default);
        await Controller().SetConnection(new("", "none", null), default);
        await Controller().SetConnection(new("http://192.168.1.99:4567", "basic", "maki"), default);
        Null(await _settings.GetAsync(SettingKeys.SuwayomiPassword));
    }
    [Theory] [InlineData("suwayomi:4567", "none", null, "error.settings.urlInvalid")]
    [InlineData(Base, "token", null, "error.suwayomi.authModeInvalid")]
    [InlineData(Base, "uilogin", " ", "error.suwayomi.usernameRequired")]
    public async Task Bad_connection_settings_are_refused(string url, string mode, string? username, string expected) => Equal(expected, Error(await Controller().SetConnection(new(url, mode, username), default)));
    [Fact] public async Task Saving_the_connection_reloads_the_sources_and_clearing_the_url_turns_them_off() {
        _settings.Set(SettingKeys.SuwayomiSources, SuwayomiSettings.Serialize([new SuwayomiStoredSource("100", "MangaDex", "MangaDex (EN)", "en")]));
        await Controller().SetConnection(new(Base + "/", "none", null), default);
        Equal(Base, await _settings.GetAsync(SettingKeys.SuwayomiUrl));
        NotNull(_registry.Find("suwayomi-100"));
        await Controller().SetConnection(new("", "none", null), default);
        Null(_registry.Find("suwayomi-100"));
        NotNull(await _settings.GetAsync(SettingKeys.SuwayomiSources));
    }
    [Fact] public async Task The_test_reports_version_and_source_count_using_the_stored_password() {
        Configure("uilogin", "maki", "secret");
        _server.Ops["Login"] = vars => vars.GetProperty("password").GetString() == "secret" ? FakeSuwayomiServer.Data(new { login = new { accessToken = "a1", refreshToken = "r1" } }) : FakeSuwayomiServer.Errors(FakeSuwayomiServer.LoginRefused);
        var result = await Controller().TestConnection(new(Base, "uilogin", "maki"), default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        Equal("v2.4.2366", body.GetProperty("version").GetString());
        Equal(2, body.GetProperty("sourceCount").GetInt32());
        Equal(1, _server.Count("Login"));
    }
    [Fact] public async Task The_test_says_which_version_a_sign_in_mode_needs() {
        _server.Ops["AboutServer"] = _ => FakeSuwayomiServer.Data(new { aboutServer = new { name = "Suwayomi", version = "v2.1.1867", buildType = "Stable" } });
        Equal("error.suwayomi.versionUnsupported", Error(await Controller().TestConnection(new(Base, "uilogin", "maki", "pw"), default)));
        Equal(0, _server.Count("Login"));
        IsType<OkObjectResult>(await Controller().TestConnection(new(Base, "none", null), default));
    }
    [Fact] public async Task A_test_of_the_saved_connection_is_kept_for_the_card() { Configure(); await Controller(Tests()).TestConnection(new(null, null, null), default); var status = Single(await Tests().CurrentAsync()); Equal(ConnectionTestStore.Suwayomi, status.Key); True(status.Ok); Null(status.Message); }
    [Fact] public async Task A_failed_test_keeps_its_reason_and_a_new_url_reads_as_not_tested() {
        Configure("uilogin", "maki", "wrong");
        _server.Ops["Login"] = _ => FakeSuwayomiServer.Errors(FakeSuwayomiServer.LoginRefused);
        await Controller(Tests()).TestConnection(new(null, null, null), default);
        var status = Single(await Tests().CurrentAsync());
        False(status.Ok);
        Equal("error.suwayomi.loginFailed", status.Message);
        _settings.Set(SettingKeys.SuwayomiUrl, "http://192.168.1.99:4567");
        Empty(await Tests().CurrentAsync());
    }
    [Fact] public async Task A_refused_login_reads_as_a_login_failure_not_an_outage() {
        _server.Ops["Login"] = _ => FakeSuwayomiServer.Errors(FakeSuwayomiServer.LoginRefused);
        var result = await Controller().TestConnection(new(Base, "uilogin", "maki", "wrong"), default);
        Equal(StatusCodes.Status502BadGateway, IsType<ObjectResult>(result).StatusCode);
        Equal("error.suwayomi.loginFailed", Error(result));
    }
    [Fact] public async Task The_stored_password_is_not_sent_to_a_different_server() {
        Configure("uilogin", "maki", "secret");
        string? sent = null;
        _server.Ops["Login"] = vars => { sent = vars.GetProperty("password").GetString(); return FakeSuwayomiServer.Errors(FakeSuwayomiServer.LoginRefused); };
        await Controller().TestConnection(new("http://192.168.1.99:4567", "uilogin", "maki"), default);
        Equal("", sent);
    }
    [Fact] public async Task Saving_the_connection_stores_every_installed_source_switched_off() {
        await Controller().SetConnection(new(Base, "none", null), default);
        Equal(["Comick (ALL)", "MangaDex (EN)"], (await _suwayomiSettings.StoredAsync()).Select(s => s.DisplayName));
        NotNull(_registry.Find("suwayomi-100"));
        True(IsType<SuwayomiSource>(_registry.Find("suwayomi-200")).NeedsSetup);
        Equal(["suwayomi-100", "suwayomi-200"], (await DisabledAsync()).Order());
    }
    [Fact] public async Task Saving_the_connection_while_suwayomi_is_down_still_saves() {
        _server.Ops["Sources"] = _ => new HttpResponseMessage(BadGateway);
        IsType<OkObjectResult>(await Controller().SetConnection(new(Base, "none", null), default));
        Equal(Base, await _settings.GetAsync(SettingKeys.SuwayomiUrl));
        Null(await _settings.GetAsync(SettingKeys.SuwayomiSources));
    }
    [Fact] public async Task A_refresh_keeps_chosen_languages_and_drops_uninstalled_sources_nothing_is_linked_to() {
        Configure();
        _settings.Set(SettingKeys.SuwayomiSources, SuwayomiSettings.Serialize([new SuwayomiStoredSource("200", "Comick", "Comick (ALL)", "all", ChapterLanguage: "fr"), new SuwayomiStoredSource("300", "Gone", "Gone (EN)", "en"), new SuwayomiStoredSource("400", "Unused", "Unused (EN)", "en")]));
        _db.SeedSeries(mappings: [new SourceMapping { SourceName = "suwayomi-300", SourceSeriesId = "/m/1", Url = "u" }]);
        var result = Body<SuwayomiController.SuwayomiRefreshResult>(await Controller().RefreshSources(default));
        True(result.Reachable);
        Equal(2, result.Installed);
        var stored = await _suwayomiSettings.StoredAsync();
        Equal(["200", "300", "100"], stored.Select(s => s.Id));
        Equal("fr", stored[0].ChapterLanguage);
        True(stored[1].Missing);
        False(stored[2].Missing);
        Equal(["fr"], _registry.GetRequired("suwayomi-200").SupportedLanguages);
        Null(_registry.Find("suwayomi-400"));
    }
    [Fact] public async Task An_unreachable_server_leaves_the_stored_sources_alone() {
        Configure();
        var stored = SuwayomiSettings.Serialize([new SuwayomiStoredSource("100", "MangaDex", "MangaDex (EN)", "en")]);
        _settings.Set(SettingKeys.SuwayomiSources, stored);
        _server.Ops["Sources"] = _ => new HttpResponseMessage(BadGateway);
        var result = Body<SuwayomiController.SuwayomiRefreshResult>(await Controller().RefreshSources(default));
        False(result.Reachable);
        Equal("error.suwayomi.noResponse", result.Error);
        Equal(stored, await _settings.GetAsync(SettingKeys.SuwayomiSources));
    }
    [Fact] public async Task A_mixed_language_source_stays_off_until_it_has_a_chapter_language() {
        Configure();
        await Controller().RefreshSources(default);
        SwitchOn("suwayomi-100", "suwayomi-200");
        Equal(["suwayomi-200"], await DisabledAsync());
        NoContentRes(await Controller().SetSourceLanguage("200", new(" pt-BR "), default));
        var source = IsType<SuwayomiSource>(_registry.Find("suwayomi-200"));
        False(source.NeedsSetup);
        Equal(["pt-BR"], source.SupportedLanguages);
        Empty(await DisabledAsync());
        await Controller().RefreshSources(default);
        Equal("pt-BR", Single(await _suwayomiSettings.StoredAsync(), s => s.Id == "200").ChapterLanguage);
    }
    [Theory] [InlineData("200", null, "error.suwayomi.chapterLanguageRequired")]
    [InlineData("200", "French", "error.suwayomi.chapterLanguageInvalid")]
    [InlineData("100", "fr", "error.suwayomi.chapterLanguageFixed")]
    [InlineData("999", "fr", "error.suwayomi.unknownSource")]
    public async Task A_chapter_language_that_cannot_apply_is_refused(string id, string? language, string expected) {
        Configure();
        await Controller().RefreshSources(default);
        Equal(expected, Error(await Controller().SetSourceLanguage(id, new(language), default)));
        All(await _suwayomiSettings.StoredAsync(), s => Null(s.ChapterLanguage));
    }
    [Fact] public async Task A_thumbnail_is_served_only_for_a_manga_of_a_source_that_is_on() {
        Configure();
        await Controller().RefreshSources(default);
        SwitchOn("suwayomi-100");
        _server.Ops["MangaSource"] = vars => FakeSuwayomiServer.Data(new { manga = new { sourceId = vars.GetProperty("id").GetInt32() == 7 ? "100" : "200" } });
        _server.OnGet = request => request.RequestUri!.AbsolutePath == "/api/v1/manga/7/thumbnail" ? new HttpResponseMessage(OK) { Content = new ByteArrayContent(Png) }
            : new HttpResponseMessage(NotFound);
        var controller = Controller();
        var served = IsType<FileContentResult>(await controller.Thumbnail(100, 7, default));
        Equal("image/png", served.ContentType);
        Equal("default-src 'none'; sandbox", controller.Response.Headers.ContentSecurityPolicy.ToString());
        Equal("private,max-age=86400", controller.Response.Headers.CacheControl.ToString());
        NotFoundRes(await Controller().Thumbnail(100, 8, default));
        NotFoundRes(await Controller().Thumbnail(200, 8, default));
        Equal(1, _server.Calls.Count(c => c == "GET /api/v1/manga/7/thumbnail"));
    }
    [Fact] public async Task A_thumbnail_that_is_not_an_image_is_refused() {
        Configure();
        await Controller().RefreshSources(default);
        SwitchOn("suwayomi-100");
        _cache.SetOwner(new Uri(Base), 7, "100");
        _server.OnGet = _ => new HttpResponseMessage(OK) { Content = new StringContent("<script>alert(1)</script>", UTF8, "text/html") };
        Equal("error.search.notAnImage", Error(await Controller().Thumbnail(100, 7, default)));
    }
    [Fact] public void Every_action_but_the_thumbnail_relay_is_admin_only() {
        var actions = typeof(SuwayomiController).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly).Where(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute), true).Length > 0).ToList();
        Equal(6, actions.Count);
        foreach (var action in actions) {
            var policies = action.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true).Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Select(a => a.Policy).ToArray();
            Equal(action.Name == nameof(SuwayomiController.Thumbnail) ? [] : [Policies.Admin], policies);
        }
    }
}
