using System.Net;
using Maki.Api.Auth;
using Maki.Api.Tests;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Host.Tests;

/// <summary>Through the real pipeline: the hub is guarded, the rest of the app is not.</summary>
[Collection(ConfigDirCollection.Name)]
public sealed class HubOriginPipelineTests : IDisposable
{
    private readonly ConfigDirCollection.SharedHostFixture _shared;

    public HubOriginPipelineTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
    }

    public void Dispose()
    {
    }

    private static HttpRequestMessage Negotiate(string? origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/signalr/events/negotiate?negotiateVersion=1");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return request;
    }

    [Fact]
    public async Task ACookieSessionNegotiatesOnlyFromItsOwnOrigin()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await CookieSession.SignInAsync(factory, client,
            new MakiUser { UserName = "reader", Permissions = MakiPermission.None }, "a long enough password");

        using var same = await client.SendAsync(Negotiate("http://localhost"));
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);

        using var other = await client.SendAsync(Negotiate("http://evil.localhost"));
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.False(other.Headers.Contains("Set-Cookie"));

        using var otherPort = await client.SendAsync(Negotiate("http://localhost:5173"));
        Assert.Equal(HttpStatusCode.Forbidden, otherPort.StatusCode);

        // Not a hub path: the same foreign Origin goes through untouched.
        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        me.Headers.Add("Origin", "http://evil.localhost");
        using var meResponse = await client.SendAsync(me);
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
    }

    [Fact]
    public async Task ASignedOutCallerStillGets401()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.SendAsync(Negotiate("http://evil.localhost"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AnApiKeyWithoutAnOriginNegotiates()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var user = new MakiUser { UserName = "script", NormalizedUserName = "SCRIPT" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            const string secret = "hub-origin-test-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = user.Id, Name = "script", KeyHash = ApiKeyCrypto.Hash(secret), Prefix = "huborg",
                Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, secret);
        }

        using var response = await client.SendAsync(Negotiate(null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
