using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Maki.Api.Auth;
using Maki.Api.Komga;
using Maki.Core.Configuration;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

/// <summary>
/// The Komga API's credentials through the real host. <see cref="KomgaAuthFilter"/> is what
/// authenticates every action, <see cref="ApiKeyAuthenticationHandler"/> must let a Komga client's
/// <c>X-API-Key</c> through untouched, and the tracker's PUT rides on the issued cookie alone; the
/// controller tests start past all three.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class KomgaPipelineTests : IDisposable
{
    private readonly ConfigDirCollection.SharedHostFixture _shared;
    private readonly string _libraryDir;
    private readonly ReadingAppSeed.Seeded _seeded;

    public KomgaPipelineTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
        _libraryDir = Path.Combine(_shared.ConfigDir, "komga-" + Guid.NewGuid().ToString("N"));
        _seeded = ReadingAppSeed.SeedAsync(_shared.Factory, _libraryDir,
            (SettingKeys.KomgaEnabled, "true")).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { Directory.Delete(_libraryDir, recursive: true); } catch (IOException) { }
    }

    private static HttpRequestMessage Get(string path, Action<HttpRequestHeaders>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        headers?.Invoke(request.Headers);
        return request;
    }

    [Fact]
    public async Task The_opds_token_opens_the_api_and_nothing_else_does()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var seeded = _seeded;
        string full;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            full = ApiKeyCrypto.Generate();
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = seeded.UserId, Name = "full", KeyHash = ApiKeyCrypto.Hash(full), Prefix = ApiKeyCrypto.Prefix(full),
                Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        const string series = "/komga/api/v1/series";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get(series))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Get(series, h => h.Add(KomgaAuthenticator.ApiKeyHeader, full)))).StatusCode);

        var keyed = await client.SendAsync(Get(series, h => h.Add(KomgaAuthenticator.ApiKeyHeader, seeded.Token)));
        Assert.Equal(HttpStatusCode.OK, keyed.StatusCode);
        Assert.Contains(keyed.Headers.GetValues("Set-Cookie"), c => c.StartsWith(KomgaAuthenticator.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains($"\"id\":\"{seeded.SeriesId}\"", await keyed.Content.ReadAsStringAsync());

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("anyone:" + seeded.Token));
        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Get(series, h => h.Authorization = new AuthenticationHeaderValue("Basic", basic)))).StatusCode);
    }

    [Fact]
    public async Task An_app_can_look_for_the_server_before_it_signs_in()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        Assert.Equal("""{"isClaimed":true}""", await client.GetStringAsync("/komga/api/v1/claim"));
        Assert.Equal("{}", await client.GetStringAsync("/komga/api/v1/client-settings/global/list"));

        const string mine = "/komga/api/v1/client-settings/user/list";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(mine)).StatusCode);
        var settings = await client.SendAsync(Get(mine, h => h.Add(KomgaAuthenticator.ApiKeyHeader, _seeded.Token)));
        Assert.Equal("{}", await settings.Content.ReadAsStringAsync());

        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MakiDbContext>().UserSettings.IgnoreQueryFilters()
                .Where(s => s.Key == SettingKeys.KomgaEnabled).ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, "false"));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/komga/api/v1/claim")).StatusCode);
    }

    [Theory]
    [InlineData("series", HttpStatusCode.Unauthorized, "Unauthorized", false)]
    [InlineData("books/999999", HttpStatusCode.NotFound, "Not Found", true)]
    [InlineData("nothing/here", HttpStatusCode.NotFound, "Not Found", true)]
    public async Task Errors_look_like_komgas(string path, HttpStatusCode status, string error, bool signedIn)
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var response = await client.SendAsync(Get("/komga/api/v1/" + path, h =>
        {
            if (signedIn)
            {
                h.Add(KomgaAuthenticator.ApiKeyHeader, _seeded.Token);
            }
        }));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(error, body.GetProperty("error").GetString());
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.Equal("/komga/api/v1/" + path, body.GetProperty("path").GetString());
    }

    [Fact]
    public async Task The_session_goes_out_in_the_form_the_app_keeps()
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        const string me = "/komga/api/v2/users/me";
        var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("someone@example.com:" + _seeded.Token)));

        var plain = await client.SendAsync(Get(me, h => h.Authorization = basic));
        Assert.False(plain.Headers.Contains(KomgaAuthenticator.SessionHeader));
        Assert.DoesNotContain(plain.Headers.GetValues("Set-Cookie"), c => c.StartsWith(KomgaAuthenticator.RememberMeCookieName));
        // Aidoku signs out when the server names somebody else.
        Assert.Contains("\"email\":\"someone@example.com\"", await plain.Content.ReadAsStringAsync());

        var signedIn = await client.SendAsync(Get(me + "?remember-me=true", h =>
        {
            h.Authorization = basic;
            h.Add(KomgaAuthenticator.SessionHeader, "none");
        }));
        var session = signedIn.Headers.GetValues(KomgaAuthenticator.SessionHeader).Single();
        var remembered = signedIn.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(KomgaAuthenticator.RememberMeCookieName)).Split(';')[0];

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get(me, h => h.Add(KomgaAuthenticator.SessionHeader, session)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get(me, h => h.Add("Cookie", remembered)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get(me, h => h.Add(KomgaAuthenticator.SessionHeader, "made-up")))).StatusCode);
    }

    [Theory]
    [InlineData("/komga", HttpStatusCode.Found, "/")]
    [InlineData("/komga/series/12", HttpStatusCode.Found, "/series/12")]
    [InlineData("/komga/book/12", HttpStatusCode.Found, "/read/12")]
    [InlineData("/komga/sse/v1/events", HttpStatusCode.NotFound, null)]
    public async Task Outside_the_api_komgas_pages_lead_to_makis_and_the_rest_is_a_404(string path, HttpStatusCode status, string? target)
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var response = await client.GetAsync(path);

        Assert.Equal((status, target), (response.StatusCode, response.Headers.Location?.OriginalString));
    }

    [Theory]
    [InlineData("v1/age-ratings")]
    [InlineData("v1/sharing-labels")]
    [InlineData("v1/tags/book")]
    [InlineData("v1/languages")]
    [InlineData("v1/series/release-dates")]
    public async Task Every_filter_list_an_app_loads_is_a_list(string path)
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var response = await client.SendAsync(Get("/komga/api/" + path, h => h.Add(KomgaAuthenticator.ApiKeyHeader, _seeded.Token)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("[", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Every_time_is_written_in_whole_seconds()
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add(KomgaAuthenticator.ApiKeyHeader, _seeded.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PatchAsJsonAsync(
            $"/komga/api/v1/books/{_seeded.ChapterId}/read-progress", new { page = 1, completed = true })).StatusCode);

        var json = await client.GetStringAsync($"/komga/api/v1/series/{_seeded.SeriesId}") +
                   await client.GetStringAsync($"/komga/api/v1/books/{_seeded.ChapterId}");

        var times = System.Text.RegularExpressions.Regex.Matches(json, @"""\d{4}-\d\d-\d\dT[^""]*""");
        Assert.True(times.Count >= 14, json);
        Assert.All(times, t => Assert.Matches(@"^""\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ""$", t.Value));
    }

    [Fact]
    public async Task An_opds_download_names_itself_to_a_head_request()
    {
        using var client = _shared.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using (var scope = _shared.Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MakiDbContext>().Series.IgnoreQueryFilters()
                .Where(s => s.Id == _seeded.SeriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Title, "漫画 \"A\""));
        }

        var file = $"/api/v1/opds/{_seeded.Token}/chapter/{_seeded.ChapterId}/file";
        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, file));

        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.True(head.Content.Headers.ContentLength > 0);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        // KOReader reads the first of the two, up to the next quote.
        Assert.StartsWith($"attachment; filename=\"__ _A_ - Ch.1 [{_seeded.ChapterId}].cbz\"; filename*=",
            head.Content.Headers.GetValues("Content-Disposition").Single());
        Assert.Equal("漫画 _A_ - Ch.1.cbz", head.Content.Headers.ContentDisposition!.FileNameStar);

        using (var scope = _shared.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            Assert.False(await db.KoreaderDocuments.IgnoreQueryFilters().AnyAsync());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(file)).StatusCode);
            var served = KoreaderDigest.FileName($"__ _A_ - Ch.1 [{_seeded.ChapterId}].cbz");
            Assert.True(await db.KoreaderDocuments.IgnoreQueryFilters().AnyAsync(d => d.Digest == served));
        }
    }

    [Fact]
    public async Task The_issued_cookie_alone_carries_the_trackers_put_and_patch_but_never_a_browsers_post()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var seeded = _seeded;

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(
            Get("/komga/api/v1/login/set-cookie", h => h.Add(KomgaAuthenticator.ApiKeyHeader, seeded.Token)))).StatusCode);

        // From here the client sends nothing but the cookie, as the Mihon tracker does.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(FromABrowser(seeded.SeriesId))).StatusCode);

        var patched = await client.PatchAsJsonAsync($"/komga/api/v1/books/{seeded.ChapterId}/read-progress", new { page = 1 });
        Assert.Equal(HttpStatusCode.NoContent, patched.StatusCode);

        var put = await client.PutAsJsonAsync($"/komga/api/v2/series/{seeded.SeriesId}/read-progress/tachiyomi",
            new { lastBookNumberSortRead = 1 });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        Assert.True(await db.ChapterProgress.IgnoreQueryFilters()
            .AnyAsync(p => p.ChapterId == seeded.ChapterId && p.UserId == seeded.UserId && p.Completed));
    }

    [Fact]
    public async Task The_issued_cookie_alone_carries_the_list_apis_read_only_posts()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var seeded = _seeded;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(
            Get("/komga/api/v1/login/set-cookie", h => h.Add(KomgaAuthenticator.ApiKeyHeader, seeded.Token)))).StatusCode);

        // From here the client sends nothing but the cookie, as the Mihon extension's first try does.
        HttpRequestMessage List(string path) =>
            new(HttpMethod.Post, path + "?page=0&sort=lastModifiedDate%2Cdesc")
            {
                Content = new StringContent("""{"condition":{"allOf":[{"deleted":{"operator":"isFalse"}}]}}""",
                    Encoding.UTF8, "application/json")
            };

        var series = await client.SendAsync(List("/komga/api/v1/series/list"));
        Assert.Equal(HttpStatusCode.OK, series.StatusCode);
        Assert.Contains($"\"id\":\"{seeded.SeriesId}\"", await series.Content.ReadAsStringAsync());

        var books = await client.SendAsync(List("/komga/api/v1/books/list"));
        Assert.Equal(HttpStatusCode.OK, books.StatusCode);
        Assert.Contains($"\"id\":\"{seeded.ChapterId}\"", await books.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(FromABrowser(seeded.SeriesId))).StatusCode);
        // An app names no origin, and Komelia marks a series read with nothing but its cookie.
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsync($"/komga/api/v1/series/{seeded.SeriesId}/read-progress", null)).StatusCode);
    }

    private static HttpRequestMessage FromABrowser(int seriesId) =>
        new(HttpMethod.Post, $"/komga/api/v1/series/{seriesId}/read-progress") { Headers = { { "Origin", "https://elsewhere.example" } } };

    [Fact]
    public async Task A_maki_session_cookie_in_the_jar_does_not_refuse_komga_writes()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var seeded = _seeded;

        // Mihon shares its cookie jar with its WebView, so a Maki sign-in there rides along, without
        // the antiforgery header the SPA would add.
        await CookieSession.SignInAsync(factory, client,
            new MakiUser { UserName = "web-reader", Permissions = MakiPermission.Admin }, "correct-horse-battery");
        client.DefaultRequestHeaders.Remove(AntiforgeryCookieFilter.HeaderName);
        var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("mihon:" + seeded.Token)));

        var search = new HttpRequestMessage(HttpMethod.Post, "/komga/api/v1/series/list?page=0&sort=relevance%2Casc")
        {
            Content = new StringContent(
                """{"condition":{"allOf":[{"deleted":{"operator":"isFalse"}}]},"fullTextSearch":"pipeline"}""",
                Encoding.UTF8, "application/json")
        };
        search.Headers.Authorization = basic;
        var series = await client.SendAsync(search);
        Assert.Equal(HttpStatusCode.OK, series.StatusCode);
        Assert.Contains($"\"id\":\"{seeded.SeriesId}\"", await series.Content.ReadAsStringAsync());

        var patch = new HttpRequestMessage(HttpMethod.Patch, $"/komga/api/v1/books/{seeded.ChapterId}/read-progress")
        {
            Content = JsonContent.Create(new { completed = true })
        };
        patch.Headers.Authorization = basic;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(patch)).StatusCode);
    }

    [Fact]
    public async Task The_built_in_readers_offset_within_a_page_stays_out_of_komga()
    {
        var factory = _shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var seeded = _seeded;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var chapter = await db.Chapters.SingleAsync(c => c.Id == seeded.ChapterId);
            db.ChapterProgress.Add(new Maki.Core.Entities.ChapterProgress
            {
                UserId = seeded.UserId, SeriesId = chapter.SeriesId, ChapterId = chapter.Id,
                PageIndex = 0, PageOffset = 0.75, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var book = await client.SendAsync(Get($"/komga/api/v1/books/{seeded.ChapterId}",
            h => h.Add(KomgaAuthenticator.ApiKeyHeader, seeded.Token)));
        Assert.Equal(HttpStatusCode.OK, book.StatusCode);
        Assert.DoesNotContain("offset", await book.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var patch = new HttpRequestMessage(HttpMethod.Patch, $"/komga/api/v1/books/{seeded.ChapterId}/read-progress")
        {
            Content = JsonContent.Create(new { page = 1 })
        };
        patch.Headers.Add(KomgaAuthenticator.ApiKeyHeader, seeded.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(patch)).StatusCode);

        using var after = factory.Services.CreateScope();
        var row = await after.ServiceProvider.GetRequiredService<MakiDbContext>().ChapterProgress.IgnoreQueryFilters()
            .SingleAsync(p => p.ChapterId == seeded.ChapterId && p.UserId == seeded.UserId);
        Assert.Equal(0, row.PageIndex);
        Assert.Equal(0, row.PageOffset);
    }
}
