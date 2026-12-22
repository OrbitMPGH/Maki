using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Maki.Api.Host.Tests;

/// <summary>
/// "Sign out everywhere" reissues the caller's cookie through <c>RefreshSignInAsync</c>. That must not give a
/// session from before the sign-in time was recorded a fresh one, which would let it mint as if it had just
/// signed in, and must keep the time of a session that has one.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class SessionRefreshStampTests
{
    private const string Password = "correct-horse-battery";
    private readonly ConfigDirCollection.SharedHostFixture _shared;

    public SessionRefreshStampTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
    }

    [Fact]
    public async Task A_session_without_a_sign_in_time_gains_none_from_revoke_all()
    {
        var session = await SignInAsync("old-session");
        session.Cookie = Rewrite(session.Cookie, at: null);

        var refreshed = await RevokeAllAsync(session);

        Assert.Equal(0, await SecondsLeftAsync(refreshed));
    }

    [Fact]
    public async Task A_stamped_session_keeps_its_sign_in_time_through_revoke_all()
    {
        var session = await SignInAsync("stamped-session");
        session.Cookie = Rewrite(session.Cookie, at: DateTimeOffset.UtcNow.AddMinutes(-7));

        var refreshed = await RevokeAllAsync(session);

        var left = await SecondsLeftAsync(refreshed);
        Assert.InRange(left, 1, 3 * 60);
    }

    private sealed class Session(HttpClient client, Dictionary<string, string> cookies)
    {
        public HttpClient Client { get; } = client;
        public Dictionary<string, string> Cookies { get; } = cookies;

        public string Cookie
        {
            get => Cookies[SessionCookie];
            set => Cookies[SessionCookie] = value;
        }
    }

    private const string SessionCookie = "Maki.Session";

    private async Task<Session> SignInAsync(string userName)
    {
        var factory = _shared.Factory;
        using (var scope = factory.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<MakiUser>>()
                .CreateAsync(new MakiUser { UserName = userName, Permissions = MakiPermission.None }, Password);
            Assert.True(created.Succeeded);
        }

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = userName, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return new Session(client, SetCookies(login));
    }

    private static async Task<string> RevokeAllAsync(Session session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/account/sessions/revoke-all");
        request.Headers.Add("Cookie", string.Join("; ", session.Cookies.Select(c => $"{c.Key}={c.Value}")));
        request.Headers.Add(AntiforgeryCookieFilter.HeaderName,
            Uri.UnescapeDataString(session.Cookies[AntiforgeryTokenMiddleware.CookieName]));
        var response = await session.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return SetCookies(response)[SessionCookie];
    }

    private async Task<int> SecondsLeftAsync(string cookie)
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account/mint-proof");
        request.Headers.Add("Cookie", $"{SessionCookie}={cookie}");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("recentSignInSecondsLeft").GetInt32();
    }

    /// <summary>Re-protects the session ticket with its sign-in time replaced, or removed when null.</summary>
    private string Rewrite(string cookie, DateTimeOffset? at)
    {
        var format = _shared.Factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).TicketDataFormat;
        var ticket = format.Unprotect(cookie);
        Assert.NotNull(ticket);
        Assert.True(ticket.Properties.Items.ContainsKey(AccountCredentials.SignedInAtItem));
        if (at is { } time)
        {
            ticket.Properties.Items[AccountCredentials.SignedInAtItem] = time.ToString("O", CultureInfo.InvariantCulture);
        }
        else
        {
            ticket.Properties.Items.Remove(AccountCredentials.SignedInAtItem);
        }

        return format.Protect(new AuthenticationTicket(ticket.Principal, ticket.Properties, ticket.AuthenticationScheme));
    }

    private static Dictionary<string, string> SetCookies(HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in response.Headers.GetValues("Set-Cookie"))
        {
            var pair = header.Split(';', 2)[0];
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            cookies[pair[..eq]] = pair[(eq + 1)..];
        }

        return cookies;
    }
}
