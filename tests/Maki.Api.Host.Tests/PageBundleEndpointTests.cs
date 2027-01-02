using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Core.Sources.Custom;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Sources.Custom;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class PageBundleEndpointTests : IDisposable
{
    private sealed class EfSqlCounter : IDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        private static readonly AsyncLocal<EfSqlCounter?> Active = new();
        private readonly TestServer _server;
        private readonly bool _previousPreserve;
        private readonly IDisposable _allSub;
        private readonly List<IDisposable> _subs = [];
        private readonly List<string> _sql = [];
        private int _count;

        public EfSqlCounter(TestServer server)
        {
            _server = server;
            _previousPreserve = server.PreserveExecutionContext;
            server.PreserveExecutionContext = true;
            Active.Value = this;
            _allSub = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public int Count => Volatile.Read(ref _count);

        public IReadOnlyList<string> Queries
        {
            get
            {
                lock (_sql)
                {
                    return [.. _sql];
                }
            }
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _count, 0);
            lock (_sql)
            {
                _sql.Clear();
            }
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
            {
                lock (_subs)
                {
                    _subs.Add(listener.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> evt)
        {
            if (evt.Key == "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting" &&
                ReferenceEquals(Active.Value, this))
            {
                Interlocked.Increment(ref _count);
                var cmd = evt.Value?.GetType().GetProperty("Command")?.GetValue(evt.Value) as System.Data.Common.DbCommand;
                var firstLine = (cmd?.CommandText ?? "").Replace('\n', ' ').Replace('\r', ' ');
                if (firstLine.Length > 120) firstLine = firstLine[..120];
                lock (_sql)
                {
                    _sql.Add(firstLine);
                }
            }
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }

        public void Dispose()
        {
            if (ReferenceEquals(Active.Value, this))
            {
                Active.Value = null;
            }

            _server.PreserveExecutionContext = _previousPreserve;
            _allSub.Dispose();
            lock (_subs)
            {
                foreach (var sub in _subs)
                {
                    sub.Dispose();
                }

                _subs.Clear();
            }
        }
    }
    private readonly ConfigDirCollection.SharedHostFixture _shared;
    private readonly string _configDir;

    public PageBundleEndpointTests(ConfigDirCollection.SharedHostFixture shared)
    {
        _shared = shared;
        _shared.ResetDatabase();
        SeriesPageSharedCache.InvalidateScopeDependent();
        SeriesPageSharedCache.InvalidateSourcePriority();
        SeriesPageSharedCache.InvalidateRatings();
        ReleaseOutlookService.Invalidate();
        ChapterFoldPreviewService.Invalidate();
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

    [Fact]
    public async Task Series_page_and_home_bundle_deduplicate_sql_and_match_standalone_endpoints()
    {
        var factory = _shared.Factory;
        // Construct before CreateClient so TestServer.ClientHandler captures PreserveExecutionContext = true.
        using var counter = new EfSqlCounter(factory.Server);
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesAId;
        int seriesBId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var admin = new MakiUser
            {
                UserName = "sql-admin",
                NormalizedUserName = "SQL-ADMIN",
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            const string adminKey = "sql-admin-test-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = admin.Id,
                Name = "admin",
                KeyHash = ApiKeyCrypto.Hash(adminKey),
                Prefix = "sql",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow,
            });

            var root = new RootFolder { Path = Path.Combine(_configDir, "sql-library") };
            Directory.CreateDirectory(root.Path);
            db.RootFolders.Add(root);
            await db.SaveChangesAsync();

            var seriesA = new Series
            {
                Title = "Overlap Series A",
                FolderName = "Overlap Series A",
                RootFolderId = root.Id,
                Added = DateTime.UtcNow,
            };
            var seriesB = new Series
            {
                Title = "Recent Only Series B",
                FolderName = "Recent Only Series B",
                RootFolderId = root.Id,
                Added = DateTime.UtcNow,
            };
            db.Series.AddRange(seriesA, seriesB);
            await db.SaveChangesAsync();
            seriesAId = seriesA.Id;
            seriesBId = seriesB.Id;

            var fileA1 = new ChapterFile { SeriesId = seriesAId, RelativePath = "a1.cbz", DateAdded = DateTime.UtcNow.AddMinutes(-2) };
            var fileA2 = new ChapterFile { SeriesId = seriesAId, RelativePath = "a2.cbz", DateAdded = DateTime.UtcNow.AddMinutes(-1) };
            var fileB1 = new ChapterFile { SeriesId = seriesBId, RelativePath = "b1.cbz", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(fileA1, fileA2, fileB1);
            await db.SaveChangesAsync();

            var chA1 = new Chapter { SeriesId = seriesAId, Number = 1, Wanted = true, ChapterFileId = fileA1.Id };
            var chA2 = new Chapter { SeriesId = seriesAId, Number = 2, Wanted = true, ChapterFileId = fileA2.Id };
            var chB1 = new Chapter { SeriesId = seriesBId, Number = 1, Wanted = true, ChapterFileId = fileB1.Id };
            db.Chapters.AddRange(chA1, chA2, chB1);
            await db.SaveChangesAsync();

            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = admin.Id,
                SeriesId = seriesAId,
                ChapterId = chA1.Id,
                PageIndex = 10,
                PageCount = 20,
                Completed = true,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, adminKey);
        }

        // Exact parity between /home/bundle and standalone /home/reading + /home/recently-added.
        var standaloneReading = await adminClient.GetStringAsync("/api/v1/home/reading");
        var standaloneRecent = await adminClient.GetStringAsync("/api/v1/home/recently-added");

        counter.Reset();
        var homeBundleJson = await adminClient.GetStringAsync("/api/v1/home/bundle");
        var homeSql = counter.Count;

        using (var bundleDoc = JsonDocument.Parse(homeBundleJson))
        {
            Assert.Equal(standaloneReading, bundleDoc.RootElement.GetProperty("reading").GetRawText());
            Assert.Equal(standaloneRecent, bundleDoc.RootElement.GetProperty("recentlyAdded").GetRawText());
        }

        // Batched UserSettings + merged UserSeriesStates + knownUnmonitored/knownRereads trims SQL while
        // keeping RecentlyAdded parallel with Reading/CatchUp/Rewind on WAL SQLite.
        Assert.InRange(homeSql, 1, 46);

        // Exact parity and warm shared-cache SQL drop on /series/{id}/page.
        var standaloneSummary = await adminClient.GetStringAsync($"/api/v1/series/{seriesAId}/chapter-summary");
        var standaloneContinue = await adminClient.GetStringAsync($"/api/v1/reader/series/{seriesAId}/continue");
        var standaloneFilesSummary = await adminClient.GetStringAsync($"/api/v1/series/{seriesAId}/files/summary");

        counter.Reset();
        var coldPageJson = await adminClient.GetStringAsync($"/api/v1/series/{seriesAId}/page");
        var coldPageSql = counter.Count;

        counter.Reset();
        var warmPageJson = await adminClient.GetStringAsync($"/api/v1/series/{seriesAId}/page");
        var warmPageSql = counter.Count;

        using (var pageDoc = JsonDocument.Parse(warmPageJson))
        {
            Assert.Equal(standaloneSummary, pageDoc.RootElement.GetProperty("chapterSummary").GetRawText());
            Assert.Equal(standaloneContinue, pageDoc.RootElement.GetProperty("continueAt").GetRawText());
            Assert.Equal(standaloneFilesSummary, pageDoc.RootElement.GetProperty("filesSummary").GetRawText());
        }

        // Warm series page skips cached shared lookups and stays well below the unoptimized fan-out.
        Assert.True(warmPageSql < coldPageSql, $"Expected warm SQL ({warmPageSql}) < cold SQL ({coldPageSql})");
        Assert.True(warmPageSql <= 60, $"Expected <= 60 SQL queries for warm /series/{{id}}/page, saw {warmPageSql}");

        // Creating a tag invalidates SeriesPageSharedCache.Tags immediately.
        var createTag = await adminClient.PostAsJsonAsync("/api/v1/tags", new { label = "Fresh Tag", color = "blue" });
        Assert.Equal(HttpStatusCode.OK, createTag.StatusCode);

        var afterTagJson = await adminClient.GetStringAsync($"/api/v1/series/{seriesAId}/page");
        using (var afterDoc = JsonDocument.Parse(afterTagJson))
        {
            Assert.Contains(
                afterDoc.RootElement.GetProperty("tags").EnumerateArray(),
                t => t.GetProperty("label").GetString() == "Fresh Tag");
        }
    }

    [Fact]
    public async Task Series_page_sources_invalidate_on_source_registry_reload_and_madokami_update()
    {
        var factory = _shared.Factory;
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var admin = new MakiUser
            {
                UserName = "src-admin",
                NormalizedUserName = "SRC-ADMIN",
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            const string key = "src-admin-test-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = admin.Id,
                Name = "admin",
                KeyHash = ApiKeyCrypto.Hash(key),
                Prefix = "src",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow,
            });

            var root = new RootFolder { Path = Path.Combine(_configDir, "src-library") };
            Directory.CreateDirectory(root.Path);
            db.RootFolders.Add(root);
            await db.SaveChangesAsync();

            var series = new Series { Title = "Source Reload Series", FolderName = "Source Reload Series", RootFolderId = root.Id, Added = DateTime.UtcNow };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            seriesId = series.Id;

            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, key);
        }

        const string customId = "reloadtestsource";
        const string customSourceName = CustomSourceDefinition.NamePrefix + customId;
        const string customJson = """
            {
              "schema": 1, "id": "reloadtestsource", "name": "ReloadTestSource", "baseUrl": "https://reloadtestsource.example",
              "search": { "url": "/search/?q={query}", "item": { "css": "a.block" }, "id": { "attr": "href", "regex": "^/series/([^/]+)/$" } },
              "series": { "url": "/series/{seriesId}/" },
              "chapters": { "item": { "css": "div.columns-1 a[href]" }, "id": { "attr": "href", "regex": "^/([^/]+)/$" }, "url": "/{chapterId}/" },
              "pages": { "list": { "regex": "/img/p/\\d+-[A-Za-z0-9_-]+" } },
              "sample": {
                "seriesUrl": "https://reloadtestsource.example/series/sample/",
                "chapterUrl": "https://reloadtestsource.example/sample-ch-1/",
                "query": "Sample"
              }
            }
            """;

        try
        {
            // Warm the series page bundle cache before the custom source exists.
            using (var beforeDoc = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
            {
                Assert.DoesNotContain(
                    beforeDoc.RootElement.GetProperty("sources").EnumerateArray(),
                    s => string.Equals(s.GetProperty("name").GetString(), customSourceName, StringComparison.OrdinalIgnoreCase));
            }

            // Persist the custom source and reload SourceRegistry: both Sources and SourcePriority must invalidate.
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<CustomSourceStore>();
                var def = CustomSourceDefinition.Parse(customJson);
                await store.UpdateAsync(entries =>
                {
                    entries.Add(CustomSourceStore.ToJson(def));
                    return (true, true);
                }, CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<SourceRegistry>().ReloadAsync(CancellationToken.None);
            }

            using (var afterDoc = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
            {
                Assert.Contains(
                    afterDoc.RootElement.GetProperty("sources").EnumerateArray(),
                    s => string.Equals(s.GetProperty("name").GetString(), customSourceName, StringComparison.OrdinalIgnoreCase));
                Assert.Contains(
                    afterDoc.RootElement.GetProperty("sourcePriority").GetProperty("order").EnumerateArray(),
                    s => string.Equals(s.GetString(), customSourceName, StringComparison.OrdinalIgnoreCase));
            }

            // Updating Madokami credentials invalidates cached sources so defaultEnabled/enabled reflects the login immediately.
            using (var beforeMado = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
            {
                var mado = beforeMado.RootElement.GetProperty("sources").EnumerateArray()
                    .Single(s => string.Equals(s.GetProperty("name").GetString(), Maki.Sources.Madokami.MadokamiSource.SourceName, StringComparison.OrdinalIgnoreCase));
                Assert.False(mado.GetProperty("defaultEnabled").GetBoolean());
            }

            var setMado = await adminClient.PutAsJsonAsync("/api/v1/settings/madokami", new { username = "user", password = "secret" });
            Assert.Equal(HttpStatusCode.OK, setMado.StatusCode);

            using (var afterMado = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
            {
                var mado = afterMado.RootElement.GetProperty("sources").EnumerateArray()
                    .Single(s => string.Equals(s.GetProperty("name").GetString(), Maki.Sources.Madokami.MadokamiSource.SourceName, StringComparison.OrdinalIgnoreCase));
                Assert.True(mado.GetProperty("defaultEnabled").GetBoolean());
            }
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<CustomSourceStore>();
            await store.UpdateAsync(entries =>
            {
                var removed = entries.RemoveAll(e => string.Equals(CustomSourceStore.IdOf(e), customId, StringComparison.OrdinalIgnoreCase));
                return (removed > 0, removed > 0);
            }, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<SourceRegistry>().ReloadAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Series_page_sources_isolate_full_access_and_restricted_admins_in_both_warm_orders()
    {
        var factory = _shared.Factory;
        using var fullAdminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var restrictedAdminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesAId;
        string sourceName;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            sourceName = scope.ServiceProvider.GetRequiredService<SourceRegistry>().All.First().Name;

            var fullAdmin = new MakiUser
            {
                UserName = "full-admin-iso",
                NormalizedUserName = "FULL-ADMIN-ISO",
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            var restrictedAdmin = new MakiUser
            {
                UserName = "restricted-admin-iso",
                NormalizedUserName = "RESTRICTED-ADMIN-ISO",
                Permissions = MakiPermission.Admin,
                AllRootFolders = false,
            };
            db.Users.AddRange(fullAdmin, restrictedAdmin);
            await db.SaveChangesAsync();

            var rootA = new RootFolder { Path = Path.Combine(_configDir, "iso-a") };
            var rootB = new RootFolder { Path = Path.Combine(_configDir, "iso-b") };
            Directory.CreateDirectory(rootA.Path);
            Directory.CreateDirectory(rootB.Path);
            db.RootFolders.AddRange(rootA, rootB);
            await db.SaveChangesAsync();

            db.UserRootFolders.Add(new UserRootFolder { UserId = restrictedAdmin.Id, RootFolderId = rootA.Id });

            const string fullKey = "full-admin-iso-key";
            const string restrictedKey = "restricted-admin-iso-key";
            db.UserApiKeys.AddRange(
                new UserApiKey { UserId = fullAdmin.Id, Name = "full", KeyHash = ApiKeyCrypto.Hash(fullKey), Prefix = "fai", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow },
                new UserApiKey { UserId = restrictedAdmin.Id, Name = "restricted", KeyHash = ApiKeyCrypto.Hash(restrictedKey), Prefix = "rai", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });

            var seriesA = new Series { Title = "Iso Series A", FolderName = "Iso Series A", RootFolderId = rootA.Id, Added = DateTime.UtcNow };
            var seriesB = new Series { Title = "Iso Series B", FolderName = "Iso Series B", RootFolderId = rootB.Id, Added = DateTime.UtcNow };
            db.Series.AddRange(seriesA, seriesB);
            await db.SaveChangesAsync();
            seriesAId = seriesA.Id;

            db.SourceMappings.AddRange(
                new SourceMapping { SeriesId = seriesA.Id, SourceName = sourceName, SourceSeriesId = "iso-a", Url = "https://example.test/a", Enabled = true, Priority = 1 },
                new SourceMapping { SeriesId = seriesB.Id, SourceName = sourceName, SourceSeriesId = "iso-b", Url = "https://example.test/b", Enabled = true, Priority = 1 });
            await db.SaveChangesAsync();

            fullAdminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, fullKey);
            restrictedAdminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, restrictedKey);
        }

        async Task<int> ReadSeriesCountAsync(HttpClient client)
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/series/{seriesAId}/page"));
            var entry = doc.RootElement.GetProperty("sources").EnumerateArray()
                .Single(s => string.Equals(s.GetProperty("name").GetString(), sourceName, StringComparison.OrdinalIgnoreCase));
            return entry.GetProperty("seriesCount").GetInt32();
        }

        // Order 1: full-access admin warms first, restricted admin must still see only 1 series.
        SeriesPageSharedCache.InvalidateSources();
        Assert.Equal(2, await ReadSeriesCountAsync(fullAdminClient));
        Assert.Equal(1, await ReadSeriesCountAsync(restrictedAdminClient));

        // Order 2: restricted admin warms first, full-access admin must still see all 2 series.
        SeriesPageSharedCache.InvalidateSources();
        Assert.Equal(1, await ReadSeriesCountAsync(restrictedAdminClient));
        Assert.Equal(2, await ReadSeriesCountAsync(fullAdminClient));
    }

    [Fact]
    public async Task Revoking_root_folder_invalidates_upcoming_and_series_page_bundle_immediately()
    {
        var factory = _shared.Factory;
        using var adminCookieClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var restrictedClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int restrictedUserId;
        int rootAId;
        int seriesAId;
        int seriesBId;
        int tagBId;
        string sourceName;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            sourceName = scope.ServiceProvider.GetRequiredService<SourceRegistry>().All
                .First(s => !string.Equals(s.Name, Maki.Sources.Madokami.MadokamiSource.SourceName, StringComparison.OrdinalIgnoreCase)).Name;

            var restricted = new MakiUser
            {
                UserName = "revoke-restricted",
                NormalizedUserName = "REVOKE-RESTRICTED",
                Permissions = MakiPermission.Admin,
                AllRootFolders = false,
            };
            db.Users.Add(restricted);
            await db.SaveChangesAsync();
            restrictedUserId = restricted.Id;

            var rootA = new RootFolder { Path = Path.Combine(_configDir, "revoke-a") };
            var rootB = new RootFolder { Path = Path.Combine(_configDir, "revoke-b") };
            Directory.CreateDirectory(rootA.Path);
            Directory.CreateDirectory(rootB.Path);
            db.RootFolders.AddRange(rootA, rootB);
            await db.SaveChangesAsync();
            rootAId = rootA.Id;

            db.UserRootFolders.AddRange(
                new UserRootFolder { UserId = restricted.Id, RootFolderId = rootA.Id },
                new UserRootFolder { UserId = restricted.Id, RootFolderId = rootB.Id });

            const string restrictedKey = "revoke-restricted-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = restricted.Id,
                Name = "restricted",
                KeyHash = ApiKeyCrypto.Hash(restrictedKey),
                Prefix = "rev",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow,
            });

            var tagA = new Tag { Label = "RootA Tag", Color = "blue" };
            var tagB = new Tag { Label = "RootB Tag", Color = "red" };
            db.Tags.AddRange(tagA, tagB);
            await db.SaveChangesAsync();
            tagBId = tagB.Id;

            var seriesA = new Series
            {
                Title = "Revoke Series A",
                FolderName = "Revoke Series A",
                RootFolderId = rootA.Id,
                Added = DateTime.UtcNow,
                MonitorNewItems = NewChapterMonitorMode.All,
                Status = SeriesStatus.Ongoing,
            };
            var seriesB = new Series
            {
                Title = "Revoke Series B",
                FolderName = "Revoke Series B",
                RootFolderId = rootB.Id,
                Added = DateTime.UtcNow,
                MonitorNewItems = NewChapterMonitorMode.All,
                Status = SeriesStatus.Ongoing,
            };
            seriesA.UserTags.Add(tagA);
            seriesB.UserTags.Add(tagB);
            db.Series.AddRange(seriesA, seriesB);
            await db.SaveChangesAsync();
            seriesAId = seriesA.Id;
            seriesBId = seriesB.Id;

            var soon = DateTime.UtcNow.AddDays(2);
            db.SourceMappings.AddRange(
                new SourceMapping { SeriesId = seriesA.Id, SourceName = sourceName, SourceSeriesId = "rev-a", Url = "https://example.test/ra", Enabled = true, Priority = 1, AnnouncedNextReleaseAt = soon },
                new SourceMapping { SeriesId = seriesB.Id, SourceName = sourceName, SourceSeriesId = "rev-b", Url = "https://example.test/rb", Enabled = true, Priority = 1, AnnouncedNextReleaseAt = soon });
            await db.SaveChangesAsync();

            restrictedClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, restrictedKey);
        }

        await CookieSession.SignInAsync(factory, adminCookieClient,
            new MakiUser { UserName = "revoke-cookie-admin", Permissions = MakiPermission.Admin, AllRootFolders = true },
            "revoke admin password");

        // Warm both /api/v1/upcoming and /api/v1/series/{id}/page while both folders are granted.
        using (var upcomingBefore = JsonDocument.Parse(await restrictedClient.GetStringAsync("/api/v1/upcoming")))
        {
            var ids = upcomingBefore.RootElement.EnumerateArray().Select(x => x.GetProperty("seriesId").GetInt32()).ToList();
            Assert.Contains(seriesAId, ids);
            Assert.Contains(seriesBId, ids);
        }

        using (var pageBefore = JsonDocument.Parse(await restrictedClient.GetStringAsync($"/api/v1/series/{seriesAId}/page")))
        {
            var tagBEntry = pageBefore.RootElement.GetProperty("tags").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == tagBId);
            Assert.Equal(1, tagBEntry.GetProperty("seriesCount").GetInt32());
            var srcEntry = pageBefore.RootElement.GetProperty("sources").EnumerateArray()
                .Single(s => string.Equals(s.GetProperty("name").GetString(), sourceName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(2, srcEntry.GetProperty("seriesCount").GetInt32());
        }

        // Revoke rootB from the restricted user.
        var revokeRes = await adminCookieClient.PutAsJsonAsync($"/api/v1/users/{restrictedUserId}", new
        {
            allRootFolders = false,
            rootFolderIds = new[] { rootAId },
        });
        Assert.Equal(HttpStatusCode.OK, revokeRes.StatusCode);

        // Next reads must immediately hide seriesB from /upcoming and from tags/sources counts in the series page bundle.
        using (var upcomingAfter = JsonDocument.Parse(await restrictedClient.GetStringAsync("/api/v1/upcoming")))
        {
            var ids = upcomingAfter.RootElement.EnumerateArray().Select(x => x.GetProperty("seriesId").GetInt32()).ToList();
            Assert.Contains(seriesAId, ids);
            Assert.DoesNotContain(seriesBId, ids);
        }

        using (var pageAfter = JsonDocument.Parse(await restrictedClient.GetStringAsync($"/api/v1/series/{seriesAId}/page")))
        {
            Assert.DoesNotContain(
                pageAfter.RootElement.GetProperty("tags").EnumerateArray(),
                t => t.GetProperty("id").GetInt32() == tagBId);
            var srcEntry = pageAfter.RootElement.GetProperty("sources").EnumerateArray()
                .Single(s => string.Equals(s.GetProperty("name").GetString(), sourceName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, srcEntry.GetProperty("seriesCount").GetInt32());
        }
    }

    [Fact]
    public async Task Chapter_renumber_and_series_set_tags_invalidate_caches_immediately()
    {
        var factory = _shared.Factory;
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        int seriesId;
        int tagId;
        int fracCh1Id;
        int fracCh2Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var sourceName = scope.ServiceProvider.GetRequiredService<SourceRegistry>().All
                .First(s => !string.Equals(s.Name, Maki.Sources.Madokami.MadokamiSource.SourceName, StringComparison.OrdinalIgnoreCase)).Name;

            var admin = new MakiUser
            {
                UserName = "mut-admin",
                NormalizedUserName = "MUT-ADMIN",
                Permissions = MakiPermission.Admin,
                AllRootFolders = true,
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            const string key = "mut-admin-test-key";
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = admin.Id,
                Name = "admin",
                KeyHash = ApiKeyCrypto.Hash(key),
                Prefix = "mut",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow,
            });

            var root = new RootFolder { Path = Path.Combine(_configDir, "mut-library") };
            Directory.CreateDirectory(root.Path);
            db.RootFolders.Add(root);
            await db.SaveChangesAsync();

            var tag = new Tag { Label = "Action Tag", Color = "green" };
            db.Tags.Add(tag);
            await db.SaveChangesAsync();
            tagId = tag.Id;

            var series = new Series { Title = "Mutation Invalidation Series", FolderName = "Mutation Invalidation Series", RootFolderId = root.Id, Added = DateTime.UtcNow };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            seriesId = series.Id;

            var mapping = new SourceMapping
            {
                SeriesId = series.Id,
                SourceName = sourceName,
                SourceSeriesId = "mut-1",
                Url = "https://example.test/mut-1",
                Enabled = true,
                Priority = 1,
            };
            db.SourceMappings.Add(mapping);
            await db.SaveChangesAsync();

            var ch11 = new Chapter { SeriesId = series.Id, Number = 1.1m, NumberRaw = "1.1", Language = "en" };
            var ch12 = new Chapter { SeriesId = series.Id, Number = 1.2m, NumberRaw = "1.2", Language = "en" };
            var ch2 = new Chapter { SeriesId = series.Id, Number = 2m, NumberRaw = "2", Language = "en" };
            db.Chapters.AddRange(ch11, ch12, ch2);
            await db.SaveChangesAsync();
            fracCh1Id = ch11.Id;
            fracCh2Id = ch12.Id;

            db.ChapterSourceLinks.AddRange(
                new ChapterSourceLink { ChapterId = ch11.Id, SourceMappingId = mapping.Id, SourceChapterId = "c-1.1", NumberRaw = "1.1", PageCount = 15 },
                new ChapterSourceLink { ChapterId = ch12.Id, SourceMappingId = mapping.Id, SourceChapterId = "c-1.2", NumberRaw = "1.2", PageCount = 15 },
                new ChapterSourceLink { ChapterId = ch2.Id, SourceMappingId = mapping.Id, SourceChapterId = "c-2", NumberRaw = "2", PageCount = 25 });
            await db.SaveChangesAsync();

            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, key);
        }

        // 1. Warm SeriesPageSharedCache.Tags and verify SetTags invalidates immediately.
        using (var beforeTags = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
        {
            var tagEntry = beforeTags.RootElement.GetProperty("tags").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == tagId);
            Assert.Equal(0, tagEntry.GetProperty("seriesCount").GetInt32());
        }

        var setTags = await adminClient.PutAsJsonAsync($"/api/v1/series/{seriesId}/tags", new { tagIds = new[] { tagId } });
        Assert.Equal(HttpStatusCode.OK, setTags.StatusCode);

        using (var afterTags = JsonDocument.Parse(await adminClient.GetStringAsync($"/api/v1/series/{seriesId}/page")))
        {
            var tagEntry = afterTags.RootElement.GetProperty("tags").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == tagId);
            Assert.Equal(1, tagEntry.GetProperty("seriesCount").GetInt32());
        }

        // 2. Warm ChapterFoldPreviewService via /api/v1/chapterfolds and verify chapter edit/renumber invalidates immediately.
        using (var beforeFolds = JsonDocument.Parse(await adminClient.GetStringAsync("/api/v1/chapterfolds")))
        {
            Assert.Equal(1, beforeFolds.RootElement.GetProperty("series").GetArrayLength());
        }

        // Edit both fractional chapters to whole integers so no fractional floors remain.
        var edit1 = await adminClient.PutAsJsonAsync($"/api/v1/chapter/{fracCh1Id}", new { number = 10m });
        Assert.Equal(HttpStatusCode.OK, edit1.StatusCode);
        var edit2 = await adminClient.PutAsJsonAsync($"/api/v1/chapter/{fracCh2Id}", new { number = 11m });
        Assert.Equal(HttpStatusCode.OK, edit2.StatusCode);

        using (var afterFolds = JsonDocument.Parse(await adminClient.GetStringAsync("/api/v1/chapterfolds")))
        {
            Assert.Equal(0, afterFolds.RootElement.GetProperty("series").GetArrayLength());
        }
    }
}
