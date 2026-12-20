namespace Maki.Core.Tests;
public class MalTrackerRelatedMangaTests {
    private sealed class RecordingHandler : HttpMessageHandler {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<HttpRequestMessage> Requests { get; } = [];
        public RecordingHandler Then(Func<HttpResponseMessage> respond) { _responses.Enqueue(respond); return this; }
        public RecordingHandler Then(HttpStatusCode status, string json) => Then(() => new HttpResponseMessage(status) { Content = new StringContent(json, UTF8, "application/json"), });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Requests.Add(request); return FromResult(_responses.Count > 0 ? _responses.Dequeue()() : new HttpResponseMessage(InternalServerError)); }
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Settings : IAppSettings { public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null); public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask; }
    private sealed class TokenStore : IScrobbleTokenStore {
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => Task.FromResult<ScrobbleToken?>(null);
        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) => CompletedTask;
        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) => CompletedTask;
    }
    private static MalTracker Build(RecordingHandler handler) => new(new Factory(handler), new Settings(), new TokenStore(), new ScrobbleTrackerOptions("https://anilist.test/graphql", "https://anilist.test/oauth", "https://mal.test", "https://mal.test/oauth", "https://mangabaka.test", "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth"), NullLogger<MalTracker>.Instance);
    [Fact] public async Task Picks_the_adaptation_manga_off_AniLists_relations() {
        const string json = """
            {"data":{"Media":{"id":21,"relations":{"edges":[
              {"relationType":"ADAPTATION","node":{"id":100937,"idMal":111512,"type":"MANGA","format":"MANGA"}},
              {"relationType":"SEQUEL","node":{"id":5,"idMal":6,"type":"ANIME","format":"TV"}}
            ]}}}}
            """;
        var handler = new RecordingHandler().Then(OK, json);
        var result = await Build(handler).RelatedMangaAsync(userId: 1, animeId: 35849);
        NotNull(result);
        Equal(100937, result!.AniListMangaId);
        Equal(111512, result.MalMangaId);
        var request = Single(handler.Requests);
        Equal("https://anilist.test/graphql", request.RequestUri!.ToString());
        Null(request.Headers.Authorization);
    }
    [Fact] public async Task No_AniList_entry_for_the_MAL_id_returns_null() {
        var handler = new RecordingHandler().Then(OK, """{"data":{"Media":null}}""");
        Null(await Build(handler).RelatedMangaAsync(userId: 1, animeId: 999999));
    }
    [Fact] public async Task A_2xx_GraphQL_errors_array_is_treated_as_a_transport_failure() {
        var handler = new RecordingHandler().Then(OK, """{"errors":[{"message":"bad request"}]}""");
        await ThrowsAsync<HttpRequestException>(() => Build(handler).RelatedMangaAsync(userId: 1, animeId: 1));
    }
    [Fact] public async Task A_404_with_a_GraphQL_errors_array_is_a_real_not_found() {
        var handler = new RecordingHandler().Then(NotFound, """{"errors":[{"message":"Not Found."}]}""");
        Null(await Build(handler).RelatedMangaAsync(userId: 1, animeId: 999999));
    }
    [Fact] public async Task A_500_is_a_transport_failure() { var handler = new RecordingHandler().Then(InternalServerError, "internal error"); await ThrowsAsync<HttpRequestException>(() => Build(handler).RelatedMangaAsync(userId: 1, animeId: 1)); }
    [Fact] public async Task A_429_is_waited_out_once_and_then_retried() {
        const string json = """{"data":{"Media":{"id":1,"relations":{"edges":[]}}}}""";
        var handler = new RecordingHandler().Then(() => { var response = new HttpResponseMessage(TooManyRequests); response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero); return response; }).Then(OK, json);
        Null(await Build(handler).RelatedMangaAsync(userId: 1, animeId: 1));
        Equal(2, handler.Requests.Count);
    }
    [Fact] public async Task A_second_429_gives_up_rather_than_waiting_again() {
        var handler = new RecordingHandler().Then(() => { var response = new HttpResponseMessage(TooManyRequests); response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero); return response; })
            .Then(() => { var response = new HttpResponseMessage(TooManyRequests); response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero); return response; });
        await ThrowsAsync<HttpRequestException>(() => Build(handler).RelatedMangaAsync(userId: 1, animeId: 1));
        Equal(2, handler.Requests.Count);
    }
}
