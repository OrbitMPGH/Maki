using System.Text;
using Maki.Api.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Tests;

public class ApiETagMiddlewareTests
{
    [Fact]
    public async Task AddsWeakETagAndPrivateNoCacheForAllowlistedJsonGet()
    {
        var middleware = new ApiETagMiddleware(async ctx =>
        {
            ctx.Response.Headers.CacheControl = "no-cache, no-store";
            ctx.Response.Headers.Pragma = "no-cache";
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync("""{"ok":true}""");
        });

        var context = CreateContext(HttpMethods.Get, "/api/v1/series");
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var etag = context.Response.Headers.ETag.ToString();
        Assert.StartsWith("W/\"", etag);
        Assert.Equal("private, no-cache", context.Response.Headers.CacheControl.ToString());
        Assert.False(context.Response.Headers.ContainsKey(HeaderNames.Pragma));
        Assert.Equal("""{"ok":true}""", ReadBody(context));
    }

    [Fact]
    public async Task Returns304WithEmptyBodyAndNoContentLengthWhenIfNoneMatchMatches()
    {
        var middleware = new ApiETagMiddleware(async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"items":[1,2,3]}""");
        });

        var first = CreateContext(HttpMethods.Get, "/api/v1/series");
        await middleware.InvokeAsync(first);
        var etag = first.Response.Headers.ETag.ToString();

        var second = CreateContext(HttpMethods.Get, "/api/v1/series");
        second.Request.Headers.IfNoneMatch = etag;
        await middleware.InvokeAsync(second);

        Assert.Equal(StatusCodes.Status304NotModified, second.Response.StatusCode);
        Assert.Equal(etag, second.Response.Headers.ETag.ToString());
        Assert.Null(second.Response.ContentLength);
        Assert.Equal(0, second.Response.Body.Length);
    }

    [Fact]
    public async Task PreservesNoStoreOnCredentialBearingSettingsRoutes()
    {
        var middleware = new ApiETagMiddleware(async ctx =>
        {
            ctx.Response.Headers.CacheControl = "no-cache, no-store";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"password":"secret"}""");
        });

        var context = CreateContext(HttpMethods.Get, "/api/v1/settings/downloadclients");
        await middleware.InvokeAsync(context);

        Assert.Equal("no-cache, no-store", context.Response.Headers.CacheControl.ToString());
        Assert.False(context.Response.Headers.ContainsKey(HeaderNames.ETag));
    }

    [Theory]
    [InlineData("POST", "/api/v1/series")]
    [InlineData("GET", "/api/v1/mediacover/1/cover.jpg")]
    [InlineData("GET", "/api/v1/reader/chapter/5/page/0")]
    [InlineData("GET", "/api/v1/reader/chapter/5/thumb/0")]
    [InlineData("GET", "/api/v1/opds/v1.2/catalog")]
    [InlineData("GET", "/api/v1/auth/me")]
    [InlineData("GET", "/api/v1/bootstrap")]
    [InlineData("GET", "/api/v1/settings/downloadclients")]
    [InlineData("GET", "/api/v1/settings/kavita")]
    [InlineData("GET", "/api/v1/settings/metadata")]
    [InlineData("GET", "/api/v1/customsources")]
    [InlineData("GET", "/api/v1/suwayomi/settings")]
    [InlineData("GET", "/api/v1/backup/1")]
    [InlineData("GET", "/api/v1/logs/download")]
    public void SkipsNonGetSecretAndBinaryRoutes(string method, string path)
    {
        var context = CreateContext(method, path);
        Assert.False(ApiETagMiddleware.ShouldHandle(context.Request));
    }

    [Theory]
    [InlineData("/api/v1/series")]
    [InlineData("/api/v1/library/bundle")]
    [InlineData("/api/v1/stats/activity")]
    [InlineData("/api/v1/shortlist")]
    [InlineData("/api/v1/discover/filters")]
    [InlineData("/api/v1/chapter")]
    [InlineData("/api/v1/recommendations/discover")]
    [InlineData("/api/v1/reader/chapter/5")]
    [InlineData("/api/v1/settings/ui")]
    [InlineData("/initialize.json")]
    public void HandlesAllowlistedJsonApiRoutes(string path)
    {
        var context = CreateContext(HttpMethods.Get, path);
        Assert.True(ApiETagMiddleware.ShouldHandle(context.Request));
    }

    private static DefaultHttpContext CreateContext(string method, string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
