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
    [InlineData("maki.example.com", true, "https://maki.example.com")]
    [InlineData("MAKI.example.com", true, "https://maki.EXAMPLE.com")]
    [InlineData("maki.example.com", false, "http://maki.example.com:80")]
    [InlineData("maki.example.com:443", true, "https://maki.example.com")]
    [InlineData("bücher.example", true, "https://xn--bcher-kva.example")]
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
}
