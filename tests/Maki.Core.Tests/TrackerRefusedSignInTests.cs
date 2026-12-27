using System.Net;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Core.Tests;

/// <summary>A revoked sign-in has to show as signed out, and an outage has to look like one.</summary>
public class TrackerRefusedSignInTests
{
    private const int User = 1;
    private readonly TokenStore _tokens = new();
    private readonly Settings _settings = new();

    private sealed class Handler(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Settings : IAppSettings, IUserSettingsStore
    {
        public string Token { get; set; } = "pat";
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>("x");
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => Task.FromResult<string?>(Token);
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TokenStore : IScrobbleTokenStore
    {
        public ScrobbleToken? Token { get; set; } = new()
        {
            UserId = User, Service = "anilist", AccessToken = "old", Username = "reader", ExpiresAt = DateTime.UtcNow.AddDays(1),
        };

        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) => Task.FromResult(Token);

        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default)
        {
            Token = token;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(int userId, string service, CancellationToken ct = default)
        {
            Token = null;
            return Task.CompletedTask;
        }
    }

    private static readonly ScrobbleTrackerOptions Options = new(
        "https://anilist.test/graphql", "https://anilist.test/oauth", "https://mal.test", "https://mal.test/oauth",
        "https://mangabaka.test", "https://kitsu.test/api/edge", "https://kitsu.test/api/oauth");

    private AniListTracker AniList(Handler handler) =>
        new(new Factory(handler), _settings, _tokens, Options, NullLogger<AniListTracker>.Instance);

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"message":"Invalid token","status":400}]}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"errors":[{"message":"Unauthorized.","status":401}]}""")]
    public async Task A_revoked_AniList_token_signs_the_reader_out(HttpStatusCode status, string body)
    {
        var tracker = AniList(new Handler(_ => (status, body)));

        await Assert.ThrowsAsync<TrackerSignInRefusedException>(() => tracker.GetEntryAsync(User, "1"));

        Assert.False(await tracker.AuthenticatedAsync(User));
        // The row stays, which is what tells "signed out" from "never connected".
        Assert.Equal(("", "reader"), (_tokens.Token!.AccessToken, _tokens.Token.Username));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html>Just a moment...</html>")]
    [InlineData(HttpStatusCode.Unauthorized, "{}")]
    public async Task A_failed_MyAnimeList_profile_lookup_leaves_the_account_that_was_connected(HttpStatusCode status, string body)
    {
        var tokenCalls = 0;
        var tracker = new MalTracker(new Factory(new Handler(r => r.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, $$"""{"access_token":"new{{++tokenCalls}}","refresh_token":"r"}""")
            : (status, body))), _settings, _tokens, Options, NullLogger<MalTracker>.Instance);

        await Assert.ThrowsAnyAsync<Exception>(() => tracker.ExchangeCodeAsync(User, "code", "verifier", "uri"));

        Assert.Equal(("old", 1), (_tokens.Token!.AccessToken, tokenCalls));
    }

    [Fact]
    public async Task An_AniList_id_that_is_not_one_counts_as_an_entry_that_is_gone() =>
        await Assert.ThrowsAsync<TrackerEntryNotFoundException>(() =>
            AniList(new Handler(_ => (HttpStatusCode.OK, "{}"))).GetEntryAsync(User, "99999999999"));

    [Fact]
    public async Task Another_AniList_error_keeps_the_sign_in()
    {
        var tracker = AniList(new Handler(_ => (HttpStatusCode.BadRequest, """{"errors":[{"message":"validation"}]}""")));

        await Assert.ThrowsAsync<TrackerException>(() => tracker.GetEntryAsync(User, "1"));

        Assert.True(await tracker.AuthenticatedAsync(User));
    }

    [Theory]
    [InlineData("<html>Just a moment...</html>")]
    [InlineData("""{"errors":[{"message":"The AniList API has been temporarily disabled","status":403}]}""")]
    public async Task An_AniList_outage_page_pauses_the_tracker(string body)
    {
        var handler = new Handler(_ => (HttpStatusCode.Forbidden, body));
        var tracker = AniList(handler);

        for (var i = 0; i < TrackerCircuit.Threshold - 1; i++)
        {
            await Assert.ThrowsAsync<TrackerUnreachableException>(() => tracker.GetEntryAsync(User, "1"));
        }

        await Assert.ThrowsAsync<TrackerBackOffException>(() => tracker.GetEntryAsync(User, "1"));
        await Assert.ThrowsAsync<TrackerBackOffException>(() => tracker.GetEntryAsync(User, "1"));
        Assert.Equal(TrackerCircuit.Threshold, handler.Requests);
        Assert.True(await tracker.AuthenticatedAsync(User));
    }

    [Fact]
    public async Task A_failed_profile_lookup_leaves_the_account_that_was_connected()
    {
        var tracker = AniList(new Handler(r => r.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, """{"access_token":"new"}""")
            : (HttpStatusCode.Forbidden, "<html></html>")));

        await Assert.ThrowsAnyAsync<TrackerException>(() => tracker.ExchangeCodeAsync(User, "code", "uri"));

        Assert.Equal("old", _tokens.Token!.AccessToken);
    }

    [Fact]
    public async Task A_refused_MangaBaka_token_is_not_sent_again_until_it_changes()
    {
        var handler = new Handler(r => r.Headers.TryGetValues("x-api-key", out var key) && key.Single() == "pat"
            ? (HttpStatusCode.Unauthorized, "{}")
            : (HttpStatusCode.OK, """{"data":{"preferred_username":"reader"}}"""));
        _tokens.Token = null;
        var tracker = new MangaBakaTracker(new Factory(handler), _settings, _tokens, Options, NullLogger<MangaBakaTracker>.Instance);

        Assert.Null(await tracker.UsernameAsync(User));
        Assert.True(tracker.SignInRefused(User));
        Assert.False(await tracker.AuthenticatedAsync(User));

        tracker.Forget(User);
        _settings.Token = "another";
        Assert.True(await tracker.AuthenticatedAsync(User));
        Assert.Equal("reader", await tracker.UsernameAsync(User));
        Assert.False(tracker.SignInRefused(User));
    }
}
