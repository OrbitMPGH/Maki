using System.Net;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class PageBundleEndpointTests : IDisposable
{
    private readonly ConfigDirCollection.SharedHostFixture _shared;
    private readonly string _configDir;

    public PageBundleEndpointTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
        _configDir = Path.Combine(_shared.ConfigDir, "bundles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_configDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Bundle_endpoints_enforce_permissions_data_scope_and_return_aggregated_payloads()
    {
        var factory = _shared.Factory;
        using var anon = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var readerClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var sourceMgrClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var restrictedClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesAId;
        int seriesBId;
        int ch2Id;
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
            var sourceMgr = new MakiUser
            {
                UserName = "bundle-sourcemgr",
                NormalizedUserName = "BUNDLE-SOURCEMGR",
                Permissions = MakiPermission.ManageSources,
                AllRootFolders = true,
            };
            var restricted = new MakiUser
            {
                UserName = "bundle-restricted",
                NormalizedUserName = "BUNDLE-RESTRICTED",
                Permissions = MakiPermission.None,
                AllRootFolders = false,
            };
            db.Users.AddRange(admin, reader, sourceMgr, restricted);
            await db.SaveChangesAsync();

            var rootA = new RootFolder { Path = Path.Combine(_configDir, "library-a") };
            var rootB = new RootFolder { Path = Path.Combine(_configDir, "library-b") };
            Directory.CreateDirectory(rootA.Path);
            Directory.CreateDirectory(rootB.Path);
            db.RootFolders.AddRange(rootA, rootB);
            await db.SaveChangesAsync();

            db.UserRootFolders.Add(new UserRootFolder { UserId = restricted.Id, RootFolderId = rootA.Id });

            const string adminKey = "bundle-admin-test-key";
            const string readerKey = "bundle-reader-test-key";
            const string sourceMgrKey = "bundle-sourcemgr-test-key";
            const string restrictedKey = "bundle-restricted-test-key";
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
                },
                new UserApiKey
                {
                    UserId = sourceMgr.Id,
                    Name = "sourcemgr",
                    KeyHash = ApiKeyCrypto.Hash(sourceMgrKey),
                    Prefix = "src",
                    Scope = UserApiKeyScope.Full,
                    CreatedAt = DateTime.UtcNow,
                },
                new UserApiKey
                {
                    UserId = restricted.Id,
                    Name = "restricted",
                    KeyHash = ApiKeyCrypto.Hash(restrictedKey),
                    Prefix = "rst",
                    Scope = UserApiKeyScope.Full,
                    CreatedAt = DateTime.UtcNow,
                });

            var seriesA = new Series
            {
                Title = "Bundle Test Manga A",
                FolderName = "Bundle Test Manga A",
                RootFolderId = rootA.Id,
                Added = DateTime.UtcNow,
            };
            var seriesB = new Series
            {
                Title = "Bundle Test Manga B",
                FolderName = "Bundle Test Manga B",
                RootFolderId = rootB.Id,
                Added = DateTime.UtcNow,
            };
            db.Series.AddRange(seriesA, seriesB);
            await db.SaveChangesAsync();
            seriesAId = seriesA.Id;
            seriesBId = seriesB.Id;

            var file1 = new ChapterFile { SeriesId = seriesA.Id, RelativePath = "ch1.cbz", DateAdded = DateTime.UtcNow };
            var file2 = new ChapterFile { SeriesId = seriesA.Id, RelativePath = "ch2.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(file1, file2);
            await db.SaveChangesAsync();

            var ch1 = new Chapter { SeriesId = seriesA.Id, Number = 1, Wanted = true, ChapterFileId = file1.Id };
            var ch2 = new Chapter { SeriesId = seriesA.Id, Number = 2, Wanted = true, ChapterFileId = file2.Id };
            var ch3 = new Chapter { SeriesId = seriesA.Id, Number = 3, Wanted = true };
            var ch4 = new Chapter { SeriesId = seriesA.Id, Number = 4, Wanted = false };
            var ch5 = new Chapter { SeriesId = seriesA.Id, Number = 5, Wanted = true };
            db.Chapters.AddRange(ch1, ch2, ch3, ch4, ch5);
            await db.SaveChangesAsync();
            ch2Id = ch2.Id;

            // A volume on its way in place of chapter 5, which is missing but not left to queue. Awaiting review,
            // because the host's worker would take a queued one and fail it.
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = seriesA.Id,
                Protocol = AcquisitionProtocol.Direct,
                Status = QueueStatus.AwaitingImport,
                ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("direct:x", "Vol 1", "madokami", null, RequestedChapterIds: [ch5.Id])),
            });
            await db.SaveChangesAsync();

            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = admin.Id,
                SeriesId = seriesA.Id,
                ChapterId = ch1.Id,
                PageIndex = 19,
                PageCount = 20,
                Completed = true,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, adminKey);
            readerClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, readerKey);
            sourceMgrClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, sourceMgrKey);
            restrictedClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, restrictedKey);
        }

        // Unauthenticated requests are rejected on every bundle endpoint.
        foreach (var path in new[]
                 {
                     "/api/v1/bootstrap",
                     "/api/v1/home/bundle",
                     "/api/v1/library/bundle",
                     "/api/v1/recommendations/discover/browse",
                     $"/api/v1/series/{seriesAId}/page",
                     $"/api/v1/series/{seriesAId}/chapter-summary",
                 })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);
        }

        // Bootstrap gates admin-only and AddSeries-only fields properly.
        var adminBootRes = await adminClient.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, adminBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await adminBootRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("bundle-admin", root.GetProperty("me").GetProperty("userName").GetString());
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("ui").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("metadata").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("dumpProgress").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("rootFolders").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("seriesLookup").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("customRails").ValueKind);
        }

        var readerBootRes = await readerClient.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, readerBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerBootRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("bundle-reader", root.GetProperty("me").GetProperty("userName").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("pendingRequests").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("dumpProgress").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("rootFolders").ValueKind);
        }

        // Home bundle returns core rails (shortlistIds is null when no local MangaBaka dump is installed).
        var homeRes = await adminClient.GetAsync("/api/v1/home/bundle");
        Assert.Equal(HttpStatusCode.OK, homeRes.StatusCode);
        using (var doc = JsonDocument.Parse(await homeRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, root.GetProperty("reading").GetProperty("continueReading").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("recentlyAdded").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("shortlistIds").ValueKind);
        }

        // Library bundle respects root-folder grants.
        var libraryRes = await adminClient.GetAsync("/api/v1/library/bundle");
        Assert.Equal(HttpStatusCode.OK, libraryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await libraryRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("series").GetArrayLength());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("filters").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("tags").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("ratings").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("sources").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("upgradeProfiles").ValueKind);
        }

        var restrictedLibraryRes = await restrictedClient.GetAsync("/api/v1/library/bundle");
        Assert.Equal(HttpStatusCode.OK, restrictedLibraryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await restrictedLibraryRes.Content.ReadAsStringAsync()))
        {
            var series = doc.RootElement.GetProperty("series");
            Assert.Equal(1, series.GetArrayLength());
            Assert.Equal(seriesAId, series[0].GetProperty("id").GetInt32());
        }

        // The bundle reads the new-chapter counts on its second lane; the list has to stay what GET /series answers.
        foreach (var client in new[] { adminClient, restrictedClient })
        {
            using var bundle = JsonDocument.Parse(await client.GetStringAsync("/api/v1/library/bundle"));
            Assert.Equal(await client.GetStringAsync("/api/v1/series"), bundle.RootElement.GetProperty("series").GetRawText());
            Assert.Contains(bundle.RootElement.GetProperty("series").EnumerateArray(), s => s.GetProperty("newChapterCount").GetInt32() > 0);
        }

        // Discover browse bundle rejects cleanly when no local MangaBaka dump is installed.
        var discoverRes = await adminClient.GetAsync("/api/v1/recommendations/discover/browse");
        Assert.Equal(HttpStatusCode.BadRequest, discoverRes.StatusCode);

        // Series page bundle and chapter-summary enforce data scope and permission boundaries.
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync("/api/v1/series/999999/page")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restrictedClient.GetAsync($"/api/v1/series/{seriesBId}/page")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restrictedClient.GetAsync($"/api/v1/series/{seriesBId}/chapter-summary")).StatusCode);

        var seriesRes = await adminClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Assert.Equal(HttpStatusCode.OK, seriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await seriesRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(seriesAId, root.GetProperty("series").GetProperty("id").GetInt32());
            var summary = root.GetProperty("chapterSummary");
            Assert.Equal(1, summary.GetProperty("missingWanted").GetInt32());
            Assert.Equal(2, summary.GetProperty("totalMissingWanted").GetInt32());
            Assert.Equal(4, summary.GetProperty("wantedCount").GetInt32());
            Assert.Equal(5m, summary.GetProperty("lastChapterNumber").GetDecimal());
            Assert.Equal(1m, summary.GetProperty("highestReadChapter").GetDecimal());
            Assert.Equal(ch2Id, summary.GetProperty("nextChapter").GetProperty("id").GetInt32());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("sourceMappings").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }

        var summaryRes = await adminClient.GetAsync($"/api/v1/series/{seriesAId}/chapter-summary");
        Assert.Equal(HttpStatusCode.OK, summaryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await summaryRes.Content.ReadAsStringAsync()))
        {
            var summary = doc.RootElement;
            Assert.Equal(1, summary.GetProperty("missingWanted").GetInt32());
            Assert.Equal(1m, summary.GetProperty("highestReadChapter").GetDecimal());
            Assert.Equal(ch2Id, summary.GetProperty("nextChapter").GetProperty("id").GetInt32());
        }

        // ManageSources without Admin receives sourceMappings but not admin-only sourcePriority.
        var sourceMgrRes = await sourceMgrClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Assert.Equal(HttpStatusCode.OK, sourceMgrRes.StatusCode);
        using (var doc = JsonDocument.Parse(await sourceMgrRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, root.GetProperty("sourceMappings").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }

        var readerSeriesRes = await readerClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Assert.Equal(HttpStatusCode.OK, readerSeriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerSeriesRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sourceMappings").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }
    }
}
