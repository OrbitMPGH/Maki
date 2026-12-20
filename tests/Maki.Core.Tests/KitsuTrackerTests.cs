namespace Maki.Core.Tests;
public class KitsuTrackerTests {
    private const int MakiUserId = 1;
    private const string KitsuUserId = "42603";
    private sealed class RecordingHandler : HttpMessageHandler {
        private readonly List<(string Pattern, Func<HttpResponseMessage> Respond)> _rules = [];
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public RecordingHandler On(string pattern, string json, HttpStatusCode status = OK) {
            _rules.Add((pattern, () => new HttpResponseMessage(status) { Content = new StringContent(json, UTF8, "application/vnd.api+json"), }));
            return this;
        }
        public RecordingHandler On(string pattern, Func<HttpResponseMessage> respond) { _rules.Add((pattern, respond)); return this; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var url = request.RequestUri!.ToString();
            foreach (var (pattern, respond) in _rules) {
                if (url.Contains(pattern, OrdinalIgnoreCase)) { return respond(); }
            }
            return new HttpResponseMessage(NotFound) {
                Content = new StringContent("{}", UTF8, "application/vnd.api+json"),
            };
        }
        public IEnumerable<string> Urls => Requests.Select(r => r.RequestUri!.ToString());
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Settings(Dictionary<string, string> values) : IAppSettings {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(values.GetValueOrDefault(key));
        public Task SetAsync(string key, string? value, CancellationToken ct = default) { values[key] = value ?? ""; return CompletedTask; }
    }
    private sealed class UserSettings(Dictionary<string, string> values) : IUserSettingsStore {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => FromResult(values.GetValueOrDefault(key));
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) { values[key] = value ?? ""; return CompletedTask; }
    }
    private sealed class TokenStore : IScrobbleTokenStore {
        public ScrobbleToken? Token { get; set; }
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => FromResult(Token);
        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) { Token = token; return CompletedTask; }
        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) { Token = null; return CompletedTask; }
    }
    private const string ProfileJson =
        """{"data":[{"id":"42603","type":"users","attributes":{"name":"reader"}}]}""";
    private static string EntryJson(string entryId = "14990645", int progress = 3) => $$$"""
        {"data":[{"id":"{{{entryId}}}","type":"libraryEntries",
          "attributes":{"status":"current","progress":{{{progress}}},"ratingTwenty":null}}],
         "included":[{"id":"8","type":"manga",
          "attributes":{"canonicalTitle":"Berserk","chapterCount":374,"volumeCount":41}}]}
        """;
    private const string NoEntryJson = """{"data":[],"included":[]}""";
    private static KitsuTracker Build(RecordingHandler handler, TokenStore? tokens = null) {
        tokens ??= new TokenStore {
            Token = new ScrobbleToken { UserId = MakiUserId, Service = "kitsu", AccessToken = "access", ExpiresAt = DateTime.UtcNow.AddDays(20), },
        };
        return new KitsuTracker(new Factory(handler), new Settings(new Dictionary<string, string> { [SettingKeys.ScrobbleKitsuClientId] = "client", [SettingKeys.ScrobbleKitsuClientSecret] = "secret", }), new UserSettings(new Dictionary<string, string> { [SettingKeys.ScrobbleKitsuEmail] = "reader@example.test", [SettingKeys.ScrobbleKitsuPassword] = "pw", }), tokens, new ScrobbleTrackerOptions(
                "https://anilist.test", "https://anilist.test/oauth",
                "https://mal.test", "https://mal.test/oauth",
                "https://mangabaka.test",
                "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth"),
            NullLogger<KitsuTracker>.Instance);
    }
    private static RecordingHandler HandlerWithProfile() => new RecordingHandler().On("filter[self]=true", ProfileJson);
    [Fact] public async Task ALoginThatTimesOutReadsAsNotConnected() { var handler = new RecordingHandler().On("/token", () => throw new TaskCanceledException("timed out")); var kitsu = Build(handler, new TokenStore()); False(await kitsu.AuthenticatedAsync(MakiUserId)); }
    [Fact] public async Task LibraryReadsAreFilteredByTheKitsuUserId_NotMakisOwn() {
        var handler = HandlerWithProfile().On("/library-entries", EntryJson());
        var entry = await Build(handler).GetEntryAsync(MakiUserId, "8");
        Equal(3, entry.ProgressChapter);
        Equal(ScrobbleStatus.Reading, entry.Status);
        Equal(374, entry.TotalChapters);
        var libraryUrl = Single(handler.Urls, u => u.Contains("/library-entries"));
        Contains($"filter[userId]={KitsuUserId}", libraryUrl);
        DoesNotContain($"filter[userId]={MakiUserId}&", libraryUrl);
    }
    [Fact] public async Task CreatingAnEntryAddressesTheKitsuUser_NotMakisOwnId() {
        var handler = HandlerWithProfile().On("/library-entries?", NoEntryJson).On("/manga/8", """{"data":{"id":"8","type":"manga","attributes":{"canonicalTitle":"Berserk"}}}""").On("/library-entries", """{"data":{"id":"999","type":"libraryEntries"}}""");
        var kitsu = Build(handler);
        await kitsu.GetEntryAsync(MakiUserId, "8");
        await kitsu.UpdateAsync(MakiUserId, "8", chapter: 5, volume: 0, ScrobbleStatus.Reading);
        var post = Single(handler.Requests, r => r.Method == HttpMethod.Post);
        var body = handler.Bodies[handler.Requests.IndexOf(post)];
        Contains($"\"id\":\"{KitsuUserId}\"", body);
        DoesNotContain($"\"id\":{MakiUserId}", body);
    }
    [Fact] public async Task AReadFollowedByAWriteCostsTwoRequests_NotFour() {
        var handler = HandlerWithProfile().On("/library-entries/14990645", """{"data":{"id":"14990645","type":"libraryEntries"}}""").On("/library-entries", EntryJson());
        var kitsu = Build(handler);
        await kitsu.GetEntryAsync(MakiUserId, "8");
        var afterRead = handler.Requests.Count;
        await kitsu.UpdateAsync(MakiUserId, "8", chapter: 5, volume: 0, ScrobbleStatus.Reading);
        Equal(1, afterRead - 1);
        Equal(afterRead + 1, handler.Requests.Count);
        Equal(HttpMethod.Patch, handler.Requests[^1].Method);
        EndsWith("/library-entries/14990645", handler.Requests[^1].RequestUri!.ToString());
    }
    [Fact] public async Task AStaleCachedEntryIdFallsBackToACreate_WithoutReportingTheSeriesMissing() {
        var handler = HandlerWithProfile().On("/library-entries/14990645", () => new HttpResponseMessage(NotFound) { Content = new StringContent("{}", UTF8, "application/vnd.api+json"), }).On("/library-entries?", EntryJson()).On("/library-entries", """{"data":{"id":"999","type":"libraryEntries"}}""");
        var kitsu = Build(handler);
        await kitsu.GetEntryAsync(MakiUserId, "8");
        await kitsu.UpdateAsync(MakiUserId, "8", chapter: 5, volume: 0, ScrobbleStatus.Reading);
        Contains(handler.Requests, r => r.Method == HttpMethod.Patch);
        Contains(handler.Requests, r => r.Method == HttpMethod.Post);
    }
    [Fact] public async Task ACloudflareChallengeBacksTheWholeTrackerOff_RatherThanRetryingIntoIt() {
        var handler = HandlerWithProfile().On("/library-entries", () => new HttpResponseMessage(Forbidden) { Content = new StringContent("<html><head><title>Just a moment...</title></head><body></body></html>", UTF8, "text/html"), });
        var kitsu = Build(handler);
        var first = await ThrowsAsync<TrackerBackOffException>(() => kitsu.GetEntryAsync(MakiUserId, "8"));
        DoesNotMatch(@"\d+ (min|h)|backing off for|another", first.Message);
        True(first.Until > DateTimeOffset.UtcNow);
        Equal(first.Until, kitsu.BackOffUntil);
        var afterFailure = handler.Requests.Count;
        False(await kitsu.AuthenticatedAsync(MakiUserId));
        var blocked = await ThrowsAsync<TrackerBackOffException>(() => kitsu.GetEntryAsync(MakiUserId, "8"));
        DoesNotMatch(@"\d+ (min|h)|backing off for|another", blocked.Message); Equal(first.Until, blocked.Until);
        Equal(afterFailure, handler.Requests.Count);
    }
    [Fact] public async Task ChallengeIsRecognisedByTheCfMitigatedHeaderAlone() {
        var handler = HandlerWithProfile().On("/library-entries", () => { var r = new HttpResponseMessage(Forbidden) { Content = new StringContent("<html>irgendwas</html>", UTF8, "text/html"), }; r.Headers.Add("cf-mitigated", "challenge"); return r; });
        var kitsu = Build(handler);
        await ThrowsAnyAsync<TrackerException>(() => kitsu.GetEntryAsync(MakiUserId, "8"));
        False(await kitsu.AuthenticatedAsync(MakiUserId));
    }
    [Fact] public async Task ALongRetryAfterBacksOffInsteadOfBlockingTheTick() {
        var handler = HandlerWithProfile().On("/library-entries", () => { var r = new HttpResponseMessage(TooManyRequests) { Content = new StringContent("{}", UTF8, "application/vnd.api+json"), }; r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(Mins(10)); return r; });
        var kitsu = Build(handler);
        var started = DateTime.UtcNow;
        await ThrowsAnyAsync<TrackerException>(() => kitsu.GetEntryAsync(MakiUserId, "8"));
        True(DateTime.UtcNow - started < Secs(5));
        False(await kitsu.AuthenticatedAsync(MakiUserId));
    }
}
