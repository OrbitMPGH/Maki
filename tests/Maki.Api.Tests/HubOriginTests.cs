using System.Net;
using Maki.Api.Auth;
using Maki.Core.Configuration;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

/// <summary>
/// The events hub rides the session cookie, so a browser page on another origin must not be able to
/// open it. Requests without an Origin (API keys, native clients) still connect.
/// </summary>
public class HubOriginTests
{
    private static HttpContext Context(string? host, bool https = false, params string[] origins)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = https ? "https" : "http";
        context.Request.Path = "/signalr/events/negotiate";
        if (host is not null)
        {
            context.Request.Host = new HostString(host);
        }

        if (origins.Length > 0)
        {
            context.Request.Headers.Origin = origins;
        }

        return context;
    }

    private static async Task<AuthRuntimeOptions> OptionsAsync(bool requireHttps)
    {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, requireHttps ? "true" : "false"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        return options;
    }

    [Fact]
    public void ARequestWithoutAnOriginIsAllowed()
    {
        Assert.True(HubOriginMiddleware.IsAllowedOrigin(Context("maki.example.com"), new AuthRuntimeOptions()));
    }

    [Theory]
    [InlineData("localhost:5173", false, "http://localhost:5173")]
    [InlineData("[::1]:8990", false, "http://[::1]:8990")]
    [InlineData("192.168.1.10:8990", false, "http://192.168.1.10:8990")]
    [InlineData("maki.example.com", true, "https://maki.example.com")]
    [InlineData("MAKI.example.com", true, "https://maki.EXAMPLE.com")]
    [InlineData("maki.example.com", false, "http://maki.example.com:80")]
    [InlineData("maki.example.com", true, "https://maki.example.com:443")]
    [InlineData("maki.example.com:443", true, "https://maki.example.com")]
    [InlineData("bücher.example", true, "https://xn--bcher-kva.example")]
    [InlineData("xn--bcher-kva.example", true, "https://xn--bcher-kva.example")]
    [InlineData("BÜCHER.example:8990", false, "http://xn--bcher-kva.example:8990")]
    public void TheSameOriginIsAllowed(string host, bool https, string origin)
    {
        Assert.True(HubOriginMiddleware.IsAllowedOrigin(Context(host, https, origin), new AuthRuntimeOptions()));
    }

    [Theory]
    [InlineData("localhost:8990", false, "http://localhost:5173")]
    [InlineData("maki.example.com", true, "https://maki.example.com:8443")]
    [InlineData("maki.example.com:8443", true, "https://maki.example.com")]
    [InlineData("maki.example.com", true, "https://evil.example.com")]
    [InlineData("maki.example.com", true, "https://maki.example.com.evil.test")]
    [InlineData("maki.example.com", true, "http://maki.example.com")]
    [InlineData("maki.example.com", false, "null")]
    [InlineData("maki.example.com", false, "")]
    [InlineData("maki.example.com", false, "file:///etc/passwd")]
    [InlineData("maki.example.com", false, "http://maki.example.com/")]
    [InlineData("maki.example.com", false, "http://maki.example.com/page")]
    [InlineData("maki.example.com", false, "http://maki.example.com?x=1")]
    [InlineData("maki.example.com", false, "http://maki.example.com#x")]
    [InlineData("maki.example.com", false, "http://user@maki.example.com")]
    [InlineData("maki.example.com", false, "ws://maki.example.com")]
    [InlineData("maki.example.com", false, " http://maki.example.com")]
    [InlineData("[::1]:8990", false, "http://[::2]:8990")]
    [InlineData("bücher.example", true, "https://bucher.example")]
    public void AnythingElseIsRefused(string host, bool https, string origin)
    {
        Assert.False(HubOriginMiddleware.IsAllowedOrigin(Context(host, https, origin), new AuthRuntimeOptions()));
    }

    [Fact]
    public void MoreThanOneOriginIsRefused()
    {
        Assert.False(HubOriginMiddleware.IsAllowedOrigin(
            Context("maki.example.com", false, "http://maki.example.com", "http://maki.example.com"),
            new AuthRuntimeOptions()));
    }

    [Fact]
    public void AMissingHostIsRefused()
    {
        Assert.False(HubOriginMiddleware.IsAllowedOrigin(
            Context(null, false, "http://maki.example.com"), new AuthRuntimeOptions()));
    }

    // A TLS proxy outside auth.trustedproxies reaches Kestrel as plain http while the browser's page
    // is https. Its Host has no port, so the expected port follows the origin's scheme.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUntrustedTlsProxyIsAllowed(bool requireHttps)
    {
        var options = await OptionsAsync(requireHttps);

        Assert.True(HubOriginMiddleware.IsAllowedOrigin(
            Context("maki.example.com", false, "https://maki.example.com"), options));
    }

    [Fact]
    public async Task RequireHttpsRefusesAPlainHttpOriginOffLoopback()
    {
        var options = await OptionsAsync(requireHttps: true);

        Assert.False(HubOriginMiddleware.IsAllowedOrigin(
            Context("maki.example.com", false, "http://maki.example.com"), options));
        Assert.True(HubOriginMiddleware.IsAllowedOrigin(
            Context("localhost:8990", false, "http://localhost:8990"), options));
    }

    [Fact]
    public async Task WithoutRequireHttpsAPlainHttpOriginIsAllowed()
    {
        var options = await OptionsAsync(requireHttps: false);

        Assert.True(HubOriginMiddleware.IsAllowedOrigin(
            Context("maki.example.com", false, "http://maki.example.com"), options));
    }
}

/// <summary>Through the real pipeline: the hub is guarded, the rest of the app is not.</summary>
[Collection(ConfigDirCollection.Name)]
public sealed class HubOriginPipelineTests : IDisposable
{
    private readonly string _configDir;
    private readonly string? _previousConfigDir;

    public HubOriginPipelineTests()
    {
        CookieSession.EnsureWebRoot();
        _configDir = Path.Combine(Path.GetTempPath(), "maki-huborigin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_configDir);
        _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _configDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
        }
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
        using var factory = new WebApplicationFactory<Program>();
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
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.SendAsync(Negotiate("http://evil.localhost"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AnApiKeyWithoutAnOriginNegotiates()
    {
        using var factory = new WebApplicationFactory<Program>();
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
