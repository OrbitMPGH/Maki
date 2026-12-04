using System.Net;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class PageBundleEndpointTests : IDisposable
{
    private readonly string _configDir;
    private readonly string? _previousConfigDir;

    public PageBundleEndpointTests()
    {
        CookieSession.EnsureWebRoot();
        _configDir = Path.Combine(Path.GetTempPath(), "maki-bundles-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task Bundle_endpoints_require_auth_and_return_aggregated_payloads()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var anon = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var readerClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var admin = new MakiUser
            {
                UserName = "bundle-admin",
                NormalizedUserName = "BUNDLE-ADMIN",
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            var reader = new MakiUser
            {
                UserName = "bundle-reader",
                NormalizedUserName = "BUNDLE-READER",
                Permissions = MakiPermission.None,
                AllRootFolders = true,
            };
            db.Users.AddRange(admin, reader);
            await db.SaveChangesAsync();

            const string adminKey = "bundle-admin-test-key";
            const string readerKey = "bundle-reader-test-key";
            db.UserApiKeys.AddRange(
                new UserApiKey
                {
                    UserId = admin.Id,
                    Name = "admin",
                    KeyHash = ApiKeyCrypto.Hash(adminKey),
                    Prefix = "adm",
                    Scope = UserApiKeyScope.Full,
                    CreatedAt = DateTime.UtcNow,
                },
                new UserApiKey
                {
                    UserId = reader.Id,
                    Name = "reader",
                    KeyHash = ApiKeyCrypto.Hash(readerKey),
                    Prefix = "rdr",
                    Scope = UserApiKeyScope.Full,
                    CreatedAt = DateTime.UtcNow,
                });

            var root = new RootFolder { Path = Path.Combine(_configDir, "library") };
            Directory.CreateDirectory(root.Path);
            db.RootFolders.Add(root);
            await db.SaveChangesAsync();

            var series = new Series
            {
                Title = "Bundle Test Manga",
                FolderName = "Bundle Test Manga",
                RootFolderId = root.Id,
                Monitored = true,
                Added = DateTime.UtcNow,
            };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            seriesId = series.Id;

            var file = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = "ch1.cbz",
                DateAdded = DateTime.UtcNow,
            };
            db.ChapterFiles.Add(file);
            await db.SaveChangesAsync();

            db.Chapters.AddRange(
                new Chapter { SeriesId = series.Id, Number = 1, Wanted = true, ChapterFileId = file.Id },
                new Chapter { SeriesId = series.Id, Number = 2, Wanted = true },
                new Chapter { SeriesId = series.Id, Number = 3, Wanted = false });
            await db.SaveChangesAsync();

            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, adminKey);
            readerClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, readerKey);
        }

        // Unauthenticated requests are rejected on every bundle endpoint.
        foreach (var path in new[]
                 {
                     "/api/v1/bootstrap",
                     "/api/v1/home/bundle",
                     "/api/v1/library/bundle",
                     "/api/v1/recommendations/discover/browse",
                     $"/api/v1/series/{seriesId}/page",
                 })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);
        }

        // Bootstrap includes admin-only fields only for admins.
        var adminBootRes = await adminClient.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, adminBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await adminBootRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("bundle-admin", root.GetProperty("me").GetProperty("username").GetString());
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("ui").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("metadata").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("seriesLookup").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("customRails").ValueKind);
        }

        var readerBootRes = await readerClient.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, readerBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerBootRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("bundle-reader", root.GetProperty("me").GetProperty("username").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("pendingRequests").ValueKind);
        }

        // Home bundle returns core rails and shortlist ids.
        var homeRes = await adminClient.GetAsync("/api/v1/home/bundle");
        Assert.Equal(HttpStatusCode.OK, homeRes.StatusCode);
        using (var doc = JsonDocument.Parse(await homeRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, root.GetProperty("reading").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("recentlyAdded").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("shortlistIds").ValueKind);
        }

        // Library bundle returns series list and supporting lookups.
        var libraryRes = await adminClient.GetAsync("/api/v1/library/bundle");
        Assert.Equal(HttpStatusCode.OK, libraryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await libraryRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("series").GetArrayLength());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("filters").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("tags").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("ratings").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("sources").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("upgradeProfiles").ValueKind);
        }

        // Discover browse bundle succeeds even without a local MangaBaka dump.
        var discoverRes = await adminClient.GetAsync("/api/v1/recommendations/discover/browse");
        Assert.Equal(HttpStatusCode.OK, discoverRes.StatusCode);
        using (var doc = JsonDocument.Parse(await discoverRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, root.GetProperty("shortlistIds").ValueKind);
        }

        // Series page bundle returns 404 for unknown id, chapterSummary counters for seeded series,
        // and omits source-management fields for non-privileged readers.
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync("/api/v1/series/999999/page")).StatusCode);

        var seriesRes = await adminClient.GetAsync($"/api/v1/series/{seriesId}/page");
        Assert.Equal(HttpStatusCode.OK, seriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await seriesRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(seriesId, root.GetProperty("series").GetProperty("id").GetInt32());
            var summary = root.GetProperty("chapterSummary");
            Assert.Equal(1, summary.GetProperty("missingWanted").GetInt32());
            Assert.Equal(1, summary.GetProperty("totalMissingWanted").GetInt32());
            Assert.Equal(2, summary.GetProperty("wantedCount").GetInt32());
            Assert.Equal(3m, summary.GetProperty("lastChapterNumber").GetDecimal());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("sourceMappings").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }

        var readerSeriesRes = await readerClient.GetAsync($"/api/v1/series/{seriesId}/page");
        Assert.Equal(HttpStatusCode.OK, readerSeriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerSeriesRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sourceMappings").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }
    }
}
