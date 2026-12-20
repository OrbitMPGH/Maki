namespace Maki.Core.Tests;

public class MangaUpdatesTrackerTests
{
    private const int UserId = 1;
    private const string OnePiece = "pb8uwds";
    private const long OnePieceId = 55099564912;
    private const string Base = "https://mu.test/v1";
    private const string OkJson = """{"status":"success"}""";
    private const string ProfileJson = """{"user_id":7,"username":"MuReader"}""";
    private const string EmptyListPage = """{"total_hits":0,"page":1,"per_page":100,"results":[]}""";
    private static readonly string SeriesPath = $"/series/{OnePieceId}";
    private static readonly string ListPath = $"/lists/series/{OnePieceId}";
    private static readonly string RatingPath = $"/series/{OnePieceId}/rating";

    private sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        private readonly List<(HttpMethod Method, string Path, Func<HttpRequestMessage, HttpResponseMessage>[] Responses)> _rules = [];
        private readonly Dictionary<int, int> _served = [];
        public List<(HttpMethod Method, string Path, string Body, string? Bearer)> Requests { get; } = [];

        public Handler On(HttpMethod method, string path, params Func<HttpRequestMessage, HttpResponseMessage>[] responses) { _rules.Add((method, path, responses)); return this; }
        public Handler On(HttpMethod method, string path, string json, HttpStatusCode status = OK) => On(method, path, _ => Json(json, status));
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath["/v1".Length..];
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, path, body, request.Headers.Authorization?.Parameter));
            for (var i = _rules.Count - 1; i >= 0; i--)
            {
                var (method, rulePath, responses) = _rules[i];
                if (method == request.Method && rulePath == path)
                {
                    var n = _served.GetValueOrDefault(i);
                    _served[i] = n + 1;
                    return responses[Math.Min(n, responses.Length - 1)](request);
                }
            }
            return Json(Err("unmatched"), NotFound);
        }

        public IEnumerable<(HttpMethod Method, string Path, string Body, string? Bearer)> To(HttpMethod method, string path) =>
            Requests.Where(r => r.Method == method && r.Path == path);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = OK) =>
        new(status) { Content = new StringContent(json, UTF8, "application/json") };

    private static string Err(string reason) => $$$"""{"status":"exception","reason":"{{{reason}}}"}""";

    private sealed class UserSettings(Dictionary<string, string> values) : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => FromResult(values.GetValueOrDefault(key));
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) { values[key] = value ?? ""; return CompletedTask; }
    }

    private sealed class TokenStore : IScrobbleTokenStore
    {
        public ScrobbleToken? Token { get; set; }
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => FromResult(Token);
        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) { Token = token; return CompletedTask; }
        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) { Token = null; return CompletedTask; }
    }

    private sealed record Rig(MangaUpdatesTracker Tracker, TokenStore Tokens, FakeTimeProvider Time, List<TimeSpan> Delays);

    private static Rig Build(Handler handler, bool loggedIn = true)
    {
        var time = new FakeTimeProvider(UtcOff(2026, 10, 17, 12, 0, 0));
        var tokens = new TokenStore
        {
            Token = loggedIn ? new ScrobbleToken { UserId = UserId, Service = "mangaupdates", AccessToken = "old-token", ExpiresAt = time.GetUtcNow().UtcDateTime.AddDays(20), Username = "reader" } : null,
        };
        var delays = new List<TimeSpan>();
        var tracker = new MangaUpdatesTracker(
            handler,
            new UserSettings(new() { [SettingKeys.ScrobbleMangaUpdatesUsername] = "reader", [SettingKeys.ScrobbleMangaUpdatesPassword] = "pw" }),
            tokens,
            new ScrobbleTrackerOptions(MangaUpdatesApiUrl: Base),
            NullLogger<MangaUpdatesTracker>.Instance)
        {
            Time = time,
            Delay = (d, _) => { delays.Add(d); time.Advance(d); return CompletedTask; },
        };
        return new(tracker, tokens, time, delays);
    }

    private static string Jwt(DateTimeOffset expires)
    {
        static string B64(string s) => Convert.ToBase64String(UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"HS256"}""")}.{B64($$$"""{"exp":{{{expires.ToUnixTimeSeconds()}}}}""")}.sig";
    }

    private static string LoginJson(string token) => $$$"""{"status":"success","reason":"Successfully logged in","context":{"session_token":"{{{token}}}","uid":7}}""";
    private static string ListedJson(int listId, int chapter = 3, int volume = 0) => $$$"""{"series":{"id":{{{OnePieceId}}},"url":"https://www.mangaupdates.com/series/pb8uwds/one-piece","title":"One Piece"},"list_id":{{{listId}}},"list_type":"read","status":{"volume":{{{volume}}},"chapter":{{{chapter}}}}}""";
    private static string SeriesJson(bool completed = false, int latest = 1130) => $$$"""{"series_id":{{{OnePieceId}}},"title":"One Piece","url":"https://www.mangaupdates.com/series/pb8uwds/one-piece","latest_chapter":{{{latest}}},"completed":{{{(completed ? "true" : "false")}}}}""";
    private static string OtherSlug(int n) => MangaUpdatesIds.ToSlug(OnePieceId + n);

    private static Handler WithSeries(bool completed = false, int latest = 1130)
    {
        var h = new Handler().On(HttpMethod.Get, SeriesPath, SeriesJson(completed, latest));
        for (var i = 0; i < 5; i++) { h.On(HttpMethod.Post, $"/lists/{i}/search", EmptyListPage); }
        return h;
    }

    private static Handler Listed(int listId, int chapter = 3, int volume = 0) => WithSeries().On(HttpMethod.Get, ListPath, ListedJson(listId, chapter, volume));
    private static Handler Unlisted() => WithSeries().On(HttpMethod.Get, ListPath, Err("not on list"), NotFound);
    private static Handler WithLogin(Handler h, string token) => h.On(HttpMethod.Put, "/account/login", LoginJson(token)).On(HttpMethod.Get, "/account/profile", ProfileJson);

    [Fact]
    public void SlugAndSeriesIdRoundTrip()
    {
        Equal(OnePiece, MangaUpdatesIds.ToSlug(OnePieceId));
        True(MangaUpdatesIds.TryToSeriesId(OnePiece, out var id));
        Equal(OnePieceId, id);
        True(MangaUpdatesIds.TryToSeriesId("PB8UWDS", out var upper));
        Equal(OnePieceId, upper);
        True(MangaUpdatesIds.TryToSeriesId(MangaUpdatesIds.ToSlug(long.MaxValue), out var max));
        Equal(long.MaxValue, max);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pb8-uwds")]
    [InlineData("zzzzzzzzzzzzzz")]
    public void RejectsMalformedSlugs(string slug) => False(MangaUpdatesIds.TryToSeriesId(slug, out _));

    [Theory]
    [InlineData(" PB8UWDS ", "pb8uwds")]
    [InlineData("https://www.mangaupdates.com/series/pb8uwds/one-piece", "pb8uwds")]
    [InlineData("mangaupdates.com/series/PB8UWDS", "pb8uwds")]
    [InlineData("6028577", "6028577")]
    [InlineData("https://www.mangaupdates.com/series/6028577/some-title", "6028577")]
    public void ParsesSlugsAndSeriesUrls(string input, string expected)
    {
        True(MangaUpdatesIds.TryParse(input, out var slug));
        Equal(expected, slug);
    }

    [Theory]
    [InlineData("602857")]
    [InlineData("https://www.mangaupdates.com/series.html?id=12345")]
    [InlineData("https://www.mangaupdates.com/releases.html")]
    [InlineData("https://mangaupdates.com.evil.example/series/pb8uwds")]
    public void RefusesLegacyIdsAndForeignUrls(string input) => False(MangaUpdatesIds.TryParse(input, out _));

    [Fact]
    public void ReadsTokenExpiryFromTheJwt()
    {
        var expires = UtcOff(2026, 12, 1);
        Equal(expires.UtcDateTime, MangaUpdatesTracker.TokenExpiry(Jwt(expires)));
        Null(MangaUpdatesTracker.TokenExpiry("not-a-jwt"));
    }

    [Fact]
    public async Task LogsInLazilyOnce_AndStoresTheProfileName()
    {
        var expires = UtcOff(2026, 11, 17, 12, 0, 0);
        var jwt = Jwt(expires);
        var handler = WithLogin(new Handler(), jwt);
        var rig = Build(handler, loggedIn: false);
        True(await rig.Tracker.AuthenticatedAsync(UserId));
        True(await rig.Tracker.AuthenticatedAsync(UserId));
        var login = Single(handler.To(HttpMethod.Put, "/account/login"));
        Contains("\"username\":\"reader\"", login.Body);
        Contains("\"password\":\"pw\"", login.Body);
        Equal(jwt, Single(handler.To(HttpMethod.Get, "/account/profile")).Bearer);
        Equal((2, jwt, "MuReader", (DateTime?)expires.UtcDateTime), (handler.Requests.Count, rig.Tokens.Token!.AccessToken, await rig.Tracker.UsernameAsync(UserId), rig.Tokens.Token.ExpiresAt));
    }

    [Fact]
    public async Task AnExpired401LogsInAgainOnce_AndRetriesWithTheNewToken()
    {
        var handler = WithLogin(WithSeries(), "new-token")
            .On(HttpMethod.Get, ListPath, r => r.Headers.Authorization?.Parameter == "old-token" ? Json(Err("expired"), Unauthorized) : Json(ListedJson(0)));
        var entry = await Build(handler).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal(ScrobbleStatus.Reading, entry.Status);
        Single(handler.To(HttpMethod.Put, "/account/login"));
        Equal(["old-token", "new-token"], handler.To(HttpMethod.Get, ListPath).Select(r => r.Bearer));
    }

    [Fact]
    public async Task ConcurrentFirstLoginsCostOneLogin()
    {
        var handler = WithLogin(new Handler(), Jwt(UtcOff(2026, 11, 17)));
        var tracker = Build(handler, loggedIn: false).Tracker;
        All(await WhenAll(Task.Run(() => tracker.AuthenticatedAsync(UserId)), Task.Run(() => tracker.AuthenticatedAsync(UserId)), Task.Run(() => tracker.AuthenticatedAsync(UserId))), True);
        Single(handler.To(HttpMethod.Put, "/account/login"));
    }

    [Fact]
    public async Task A401WhoseReloginFailsDropsTheTokenAndStopsAsking()
    {
        var handler = WithSeries().On(HttpMethod.Put, "/account/login", Err("bad password"), Unauthorized).On(HttpMethod.Get, ListPath, Err("revoked"), Unauthorized);
        var rig = Build(handler);
        await ThrowsAnyAsync<TrackerException>(() => rig.Tracker.GetEntryAsync(UserId, OnePiece));
        Null(rig.Tokens.Token);
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        await ThrowsAnyAsync<TrackerException>(() => rig.Tracker.GetEntryAsync(UserId, OnePiece));
        Single(handler.To(HttpMethod.Put, "/account/login"));
        Single(handler.To(HttpMethod.Get, ListPath));
    }

    [Fact]
    public async Task AFailedLoginIsCached_UntilForgotten()
    {
        var handler = new Handler().On(HttpMethod.Put, "/account/login", Err("bad password"), Unauthorized);
        var rig = Build(handler, loggedIn: false);
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        await ThrowsAnyAsync<TrackerException>(() => rig.Tracker.GetEntryAsync(UserId, OnePiece));
        Single(handler.To(HttpMethod.Put, "/account/login"));
        rig.Tracker.Forget(UserId);
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        Equal(2, handler.To(HttpMethod.Put, "/account/login").Count());
    }

    [Fact]
    public async Task ALoginTimeoutIsAFailedLogin_NotACancellation()
    {
        var handler = new Handler().On(HttpMethod.Put, "/account/login", _ => throw new TaskCanceledException("timed out"));
        var rig = Build(handler, loggedIn: false);
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        False(await rig.Tracker.AuthenticatedAsync(UserId));
        Single(handler.To(HttpMethod.Put, "/account/login"));
    }

    [Fact]
    public async Task ACallerCancellationStaysACancellation()
    {
        var handler = new Handler().On(HttpMethod.Put, "/account/login", _ => throw new TaskCanceledException("cancelled"));
        var rig = Build(handler, loggedIn: false);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => rig.Tracker.AuthenticatedAsync(UserId, cts.Token));
    }

    [Fact]
    public async Task NoCredentialsMeansNotAuthenticated_EvenWithAStoredToken()
    {
        var handler = new Handler();
        var tracker = new MangaUpdatesTracker(handler, new UserSettings([]), new TokenStore { Token = new ScrobbleToken { UserId = UserId, Service = "mangaupdates", AccessToken = "t" } }, new ScrobbleTrackerOptions(MangaUpdatesApiUrl: Base), NullLogger<MangaUpdatesTracker>.Instance);
        True(await tracker.ConfiguredAsync());
        False(await tracker.AuthenticatedAsync(UserId));
        Empty(handler.Requests);
    }

    [Theory]
    [InlineData(0, ScrobbleStatus.Reading)]
    [InlineData(1, ScrobbleStatus.PlanToRead)]
    [InlineData(2, ScrobbleStatus.Completed)]
    [InlineData(3, ScrobbleStatus.Dropped)]
    [InlineData(4, ScrobbleStatus.Paused)]
    [InlineData(101, ScrobbleStatus.Other)]
    public async Task MapsListsToStatuses(int listId, ScrobbleStatus expected)
    {
        var entry = await Build(Listed(listId, chapter: 12, volume: 2)).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal((expected, 12, 2, "One Piece"), (entry.Status, entry.ProgressChapter, entry.ProgressVolume, entry.Title));
    }

    [Fact]
    public async Task AnUnlistedSeriesHasNoStatus_AndADeadOneIsNotFound()
    {
        var unlisted = await Build(Unlisted()).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal(((ScrobbleStatus?)null, "One Piece"), (unlisted.Status, unlisted.Title));
        var dead = new Handler().On(HttpMethod.Get, ListPath, "{}", NotFound).On(HttpMethod.Get, SeriesPath, Err("Series not found"), NotFound);
        await ThrowsAsync<TrackerEntryNotFoundException>(() => Build(dead).Tracker.GetEntryAsync(UserId, OnePiece));
    }

    [Fact]
    public async Task AMalformedStoredIdIsNotFound() =>
        await ThrowsAsync<TrackerEntryNotFoundException>(() => Build(new Handler()).Tracker.GetEntryAsync(UserId, "not-a-slug"));

    [Fact]
    public async Task LatestChapterIsOnlyATotalOnceTheSeriesIsComplete()
    {
        var ongoing = await Build(Unlisted()).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal(((int?)null, true), (ongoing.TotalChapters, ongoing.Releasing));
        var done = WithSeries(completed: true, latest: 89).On(HttpMethod.Get, ListPath, "{}", NotFound);
        var finished = await Build(done).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal(((int?)89, false), (finished.TotalChapters, finished.Releasing));
    }

    [Fact]
    public async Task SeriesInfoIsCachedForSixHours()
    {
        var handler = Unlisted();
        var rig = Build(handler);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        Single(handler.To(HttpMethod.Get, SeriesPath));
        rig.Time.Advance(Hours(6) + Mins(1));
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        Equal(2, handler.To(HttpMethod.Get, SeriesPath).Count());
    }

    [Fact]
    public async Task ScoreComesFromOneRatingSnapshot_NotARequestPerSeries()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/0/search", $$$"""{"total_hits":1,"page":1,"per_page":100,"results":[{"record":{"series":{"id":{{{OnePieceId}}},"title":"One Piece"},"list_id":0,"status":{"chapter":3}},"metadata":{"user_rating":6.5}}]}""");
        var rig = Build(handler);
        Equal(6.5, (await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece)).Score);
        Equal(6.5, (await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece)).Score);
        Single(handler.To(HttpMethod.Post, "/lists/0/search"));
        Single(handler.To(HttpMethod.Post, "/lists/4/search"));
        DoesNotContain(handler.Requests, r => r.Path.EndsWith("/rating"));
        rig.Time.Advance(Mins(16));
        await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        Equal(2, handler.To(HttpMethod.Post, "/lists/0/search").Count());
    }

    [Fact]
    public async Task APlainReadNeverBuildsTheRatingSnapshot()
    {
        var handler = Listed(0, chapter: 4);
        var entry = await Build(handler).Tracker.GetEntryAsync(UserId, OnePiece);
        Equal((4, (double?)null), (entry.ProgressChapter, entry.Score));
        DoesNotContain(handler.Requests, r => r.Path.EndsWith("/search"));
    }

    [Fact]
    public async Task AFailedRatingSnapshotIsNotRebuiltForAMinute()
    {
        var handler = Listed(0, chapter: 4).On(HttpMethod.Post, "/lists/2/search", Err("oops"), InternalServerError);
        var rig = Build(handler);
        await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        Single(handler.To(HttpMethod.Post, "/lists/0/search"));
        rig.Time.Advance(Mins(2));
        await rig.Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        Equal(2, handler.To(HttpMethod.Post, "/lists/0/search").Count());
    }

    [Fact]
    public async Task ARatingWriteDropsTheSnapshot()
    {
        var handler = Listed(0).On(HttpMethod.Put, RatingPath, OkJson);
        var tracker = Build(handler).Tracker;
        await tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        await tracker.UpdateRatingAsync(UserId, OnePiece, 9);
        await tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        Equal(2, handler.To(HttpMethod.Post, "/lists/0/search").Count());
    }

    [Fact]
    public async Task AFailedRatingSnapshotLeavesTheScoreUnknown_WithoutFailingTheRead()
    {
        var handler = Listed(0, chapter: 4).On(HttpMethod.Post, "/lists/2/search", Err("oops"), InternalServerError);
        var entry = await Build(handler).Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        Equal((ScrobbleStatus.Reading, 4, (double?)null), (entry.Status, entry.ProgressChapter, entry.Score));
    }

    [Fact]
    public async Task AnUnlistedSeriesDoesNotBuildTheRatingSnapshot()
    {
        var handler = Unlisted();
        await Build(handler).Tracker.GetEntryWithScoreAsync(UserId, OnePiece);
        DoesNotContain(handler.Requests, r => r.Path.EndsWith("/search"));
    }

    [Fact]
    public async Task AnUnlistedSeriesIsAdded_WithChapterAndVolume()
    {
        var handler = Unlisted().On(HttpMethod.Post, "/lists/series", OkJson);
        var tracker = Build(handler).Tracker;
        await tracker.GetEntryAsync(UserId, OnePiece);
        await tracker.UpdateAsync(UserId, OnePiece, chapter: 5, volume: 1, ScrobbleStatus.Reading);
        Equal($$$"""[{"series":{"id":{{{OnePieceId}}}},"list_id":0,"status":{"chapter":5,"volume":1}}]""", Single(handler.To(HttpMethod.Post, "/lists/series")).Body);
        Empty(handler.To(HttpMethod.Post, "/lists/series/update"));
    }

    [Fact]
    public async Task AListedSeriesIsUpdated_AndVolumeIsLeftOutWhenUnknown()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", OkJson);
        var tracker = Build(handler).Tracker;
        await tracker.GetEntryAsync(UserId, OnePiece);
        await tracker.UpdateAsync(UserId, OnePiece, chapter: 9, volume: 0, ScrobbleStatus.Completed);
        Equal($$$"""[{"series":{"id":{{{OnePieceId}}}},"list_id":2,"status":{"chapter":9}}]""", Single(handler.To(HttpMethod.Post, "/lists/series/update")).Body);
        Empty(handler.To(HttpMethod.Post, "/lists/series"));
    }

    [Fact]
    public async Task AWriteWithoutAPrecedingReadLooksTheEntryUp()
    {
        var handler = Unlisted().On(HttpMethod.Post, "/lists/series", OkJson);
        await Build(handler).Tracker.UpdateAsync(UserId, OnePiece, 1, 0, ScrobbleStatus.PlanToRead);
        Single(handler.To(HttpMethod.Get, ListPath));
        Contains("\"list_id\":1", Single(handler.To(HttpMethod.Post, "/lists/series")).Body);
    }

    [Fact]
    public async Task AnUpdateRefusedBecauseTheEntryWentAwayFallsBackToAnAdd()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", Err("Series not on list"), BadRequest).On(HttpMethod.Post, "/lists/series", OkJson);
        var rig = Build(handler);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        await rig.Tracker.UpdateAsync(UserId, OnePiece, 5, 0, ScrobbleStatus.Reading);
        Single(handler.To(HttpMethod.Post, "/lists/series/update"));
        Single(handler.To(HttpMethod.Post, "/lists/series"));
        Contains(rig.Delays, d => d >= Secs(5));
    }

    [Fact]
    public async Task KeepStatusLeavesTheEntryOnItsCurrentList()
    {
        var handler = Listed(4).On(HttpMethod.Post, "/lists/series/update", OkJson);
        var tracker = Build(handler).Tracker;
        await tracker.GetEntryAsync(UserId, OnePiece);
        await tracker.UpdateAsync(UserId, OnePiece, 7, 0, ScrobbleStatus.Reading, keepStatus: true);
        Contains("\"list_id\":4", Single(handler.To(HttpMethod.Post, "/lists/series/update")).Body);
    }

    [Fact]
    public async Task ManySeriesAreWrittenInOneUpdateCallAndOneAddCall()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", OkJson).On(HttpMethod.Post, "/lists/series", OkJson);
        var rig = Build(handler);
        All(await rig.Tracker.UpdateManyAsync(UserId, [new(OnePiece, 9, 0, ScrobbleStatus.Reading), new(OtherSlug(1), 3, 0, ScrobbleStatus.Reading), new(OtherSlug(2), 0, 0, ScrobbleStatus.PlanToRead)]), Null);
        Equal($$$"""[{"series":{"id":{{{OnePieceId}}}},"list_id":0,"status":{"chapter":9}}]""", Single(handler.To(HttpMethod.Post, "/lists/series/update")).Body);
        Equal($$$"""[{"series":{"id":{{{OnePieceId + 1}}}},"list_id":0,"status":{"chapter":3}},{"series":{"id":{{{OnePieceId + 2}}}},"list_id":1,"status":{"chapter":0}}]""", Single(handler.To(HttpMethod.Post, "/lists/series")).Body);
        Equal([MangaUpdatesTracker.WriteSpacing], rig.Delays);
    }

    [Fact]
    public async Task ARefusedBatchIsRedoneOneSeriesAtATime_SoOneBadEntryFailsAlone()
    {
        var bad = OnePieceId + 2;
        var handler = new Handler().On(HttpMethod.Post, "/lists/series", r => r.Content!.ReadAsStringAsync().Result.Contains($"\"id\":{bad}") ? Json(Err("bad series"), BadRequest) : Json(OkJson));
        var errors = await Build(handler).Tracker.UpdateManyAsync(UserId, [new(OtherSlug(1), 3, 0, ScrobbleStatus.Reading), new(OtherSlug(2), 4, 0, ScrobbleStatus.Reading)]);
        Null(errors[0]);
        IsAssignableFrom<TrackerException>(errors[1]);
        Equal(3, handler.To(HttpMethod.Post, "/lists/series").Count());
    }

    [Fact]
    public async Task AMalformedIdInABatchFailsThatEntryOnly()
    {
        var handler = new Handler().On(HttpMethod.Post, "/lists/series", OkJson);
        var errors = await Build(handler).Tracker.UpdateManyAsync(UserId, [new("not-a-slug", 3, 0, ScrobbleStatus.Reading), new(OtherSlug(1), 3, 0, ScrobbleStatus.Reading)]);
        IsType<TrackerEntryNotFoundException>(errors[0]);
        Null(errors[1]);
        Single(handler.To(HttpMethod.Post, "/lists/series"));
    }

    [Fact]
    public async Task A412IsRetriedOnceAfterFiveSeconds()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", _ => Json(Err("Five second update delay"), PreconditionFailed), _ => Json(OkJson));
        var rig = Build(handler);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        await rig.Tracker.UpdateAsync(UserId, OnePiece, 5, 0, ScrobbleStatus.Reading);
        Equal(2, handler.To(HttpMethod.Post, "/lists/series/update").Count());
        Equal([Secs(5)], rig.Delays);
    }

    [Fact]
    public async Task ASecond412Fails()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", "{}", PreconditionFailed);
        var tracker = Build(handler).Tracker;
        await tracker.GetEntryAsync(UserId, OnePiece);
        await ThrowsAnyAsync<TrackerException>(() => tracker.UpdateAsync(UserId, OnePiece, 5, 0, ScrobbleStatus.Reading));
        Equal(2, handler.To(HttpMethod.Post, "/lists/series/update").Count());
    }

    [Fact]
    public async Task ListWritesAreSpacedFiveAndAHalfSecondsApart_RatingsAreNot()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", OkJson).On(HttpMethod.Put, RatingPath, OkJson);
        var rig = Build(handler);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        await rig.Tracker.UpdateAsync(UserId, OnePiece, 5, 0, ScrobbleStatus.Reading);
        Empty(rig.Delays);
        rig.Time.Advance(Secs(2));
        await rig.Tracker.UpdateRatingAsync(UserId, OnePiece, 8);
        Empty(rig.Delays);
        await rig.Tracker.UpdateAsync(UserId, OnePiece, 6, 0, ScrobbleStatus.Reading);
        Equal([Secs(3.5)], rig.Delays);
        rig.Time.Advance(Secs(10));
        await rig.Tracker.UpdateAsync(UserId, OnePiece, 7, 0, ScrobbleStatus.Reading);
        Single(rig.Delays);
    }

    [Fact]
    public async Task ConcurrentListWritesQueueBehindTheGate()
    {
        var handler = Listed(0).On(HttpMethod.Post, "/lists/series/update", OkJson);
        var rig = Build(handler);
        await rig.Tracker.GetEntryAsync(UserId, OnePiece);
        await WhenAll(Task.Run(() => rig.Tracker.UpdateAsync(UserId, OnePiece, 5, 0, ScrobbleStatus.Reading)), Task.Run(() => rig.Tracker.UpdateAsync(UserId, OnePiece, 6, 0, ScrobbleStatus.Reading)));
        Equal(2, handler.To(HttpMethod.Post, "/lists/series/update").Count());
        Equal([MangaUpdatesTracker.WriteSpacing], rig.Delays);
    }

    [Fact]
    public async Task RatingsArePutAndCleared()
    {
        var handler = new Handler().On(HttpMethod.Put, RatingPath, OkJson).On(HttpMethod.Delete, RatingPath, OkJson);
        var tracker = Build(handler).Tracker;
        await tracker.UpdateRatingAsync(UserId, OnePiece, 8);
        await tracker.UpdateRatingAsync(UserId, OnePiece, 7.8);
        await tracker.UpdateRatingAsync(UserId, OnePiece, 0);
        Equal(["""{"rating":8}""", """{"rating":7.8}"""], handler.To(HttpMethod.Put, RatingPath).Select(r => r.Body));
        Single(handler.To(HttpMethod.Delete, RatingPath));
    }

    [Fact]
    public async Task ARating401RightAfterLoginIsARoleProblem_NotAnExpiredToken()
    {
        var handler = WithLogin(new Handler(), "fresh-token").On(HttpMethod.Put, RatingPath, Err("role"), Unauthorized);
        var rig = Build(handler, loggedIn: false);
        True(await rig.Tracker.AuthenticatedAsync(UserId));
        await ThrowsAnyAsync<TrackerException>(() => rig.Tracker.UpdateRatingAsync(UserId, OnePiece, 8));
        Single(handler.To(HttpMethod.Put, "/account/login"));
        Single(handler.To(HttpMethod.Put, RatingPath));
    }

    [Fact]
    public async Task ARating401OnAnOldTokenLogsInAgainOnce()
    {
        var handler = WithLogin(new Handler(), "new-token").On(HttpMethod.Put, RatingPath, r => r.Headers.Authorization?.Parameter == "old-token" ? Json("{}", Unauthorized) : Json(OkJson));
        await Build(handler).Tracker.UpdateRatingAsync(UserId, OnePiece, 8);
        Single(handler.To(HttpMethod.Put, "/account/login"));
        Equal(2, handler.To(HttpMethod.Put, RatingPath).Count());
    }

    [Fact]
    public async Task SearchReturnsSlugsWithTheHitTitleAsAnAlt()
    {
        var handler = new Handler().On(HttpMethod.Post, "/series/search", $$"""{"total_hits":2,"page":1,"per_page":6,"results":[{"record":{"series_id":{{OnePieceId}},"title":"One Piece","url":"https://www.mangaupdates.com/series/pb8uwds/one-piece"},"hit_title":"Wan Pisu"},{"record":{"title":"Only A Url &amp; Title","url":"https://www.mangaupdates.com/series/abc12/x"},"hit_title":"Only A Url & Title"}]}""");
        var results = await Build(handler).Tracker.SearchAsync(UserId, "One Piece");
        Equal([OnePiece, "abc12"], results.Select(r => r.Id));
        Equal(["Wan Pisu"], results[0].AltTitles);
        Equal("https://www.mangaupdates.com/series/pb8uwds", results[0].Url);
        Equal("Only A Url & Title", results[1].Title);
        Empty(results[1].AltTitles);
        var request = Single(handler.Requests);
        Contains("\"search\":\"One Piece\"", request.Body);
        Null(request.Bearer);
    }

    [Fact]
    public async Task ACloudflareChallengeBacksTheTrackerOff()
    {
        var handler = new Handler().On(HttpMethod.Get, ListPath, _ => new HttpResponseMessage(Forbidden) { Content = new StringContent("<html><title>Just a moment...</title></html>", UTF8, "text/html") });
        var tracker = Build(handler).Tracker;
        var first = await ThrowsAsync<TrackerBackOffException>(() => tracker.GetEntryAsync(UserId, OnePiece));
        DoesNotMatch(@"\d+ (min|h) |backing off for|another", first.Message);
        Equal(first.Until, tracker.BackOffUntil);
        var after = handler.Requests.Count;
        False(await tracker.AuthenticatedAsync(UserId));
        var blocked = await ThrowsAsync<TrackerBackOffException>(() => tracker.GetEntryAsync(UserId, OnePiece));
        DoesNotMatch(@"\d+ (min|h) |backing off for|another", blocked.Message);
        Equal((first.Until, after), (blocked.Until, handler.Requests.Count));
    }
}
