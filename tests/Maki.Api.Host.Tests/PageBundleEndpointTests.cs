namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class PageBundleEndpointTests : IDisposable {
    private readonly ConfigDirCollection.SharedHostFixture _shared;
    private readonly string _configDir;
    public PageBundleEndpointTests(ConfigDirCollection.SharedHostFixture shared) { _shared = shared; _shared.ResetDatabase(); _configDir = Combine(_shared.ConfigDir, "bundles-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_configDir); }
    public void Dispose() {
        try { Directory.Delete(_configDir, recursive: true); }
        catch (IOException) {
        }
    }
    [Fact] public async Task Bundle_endpoints_enforce_permissions_data_scope_and_return_aggregated_payloads() {
        var factory = _shared.Factory;
        using var anon = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var readerClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var sourceMgrClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var restrictedClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        int seriesAId;
        int seriesBId;
        int ch2Id;
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var admin = new MakiUser { UserName = "bundle-admin", NormalizedUserName = "BUNDLE-ADMIN", Permissions = MakiPermission.Admin, AllRootFolders = true, };
            var reader = new MakiUser { UserName = "bundle-reader", NormalizedUserName = "BUNDLE-READER", Permissions = MakiPermission.None, AllRootFolders = true, };
            var sourceMgr = new MakiUser { UserName = "bundle-sourcemgr", NormalizedUserName = "BUNDLE-SOURCEMGR", Permissions = MakiPermission.ManageSources, AllRootFolders = true, };
            var restricted = new MakiUser { UserName = "bundle-restricted", NormalizedUserName = "BUNDLE-RESTRICTED", Permissions = MakiPermission.None, AllRootFolders = false, };
            db.Users.AddRange(admin, reader, sourceMgr, restricted);
            await db.SaveChangesAsync();
            var rootA = new RootFolder { Path = Combine(_configDir, "library-a") };
            var rootB = new RootFolder { Path = Combine(_configDir, "library-b") };
            Directory.CreateDirectory(rootA.Path);
            Directory.CreateDirectory(rootB.Path);
            db.RootFolders.AddRange(rootA, rootB);
            await db.SaveChangesAsync();
            db.UserRootFolders.Add(new UserRootFolder { UserId = restricted.Id, RootFolderId = rootA.Id });
            const string adminKey = "bundle-admin-test-key";
            const string readerKey = "bundle-reader-test-key";
            const string sourceMgrKey = "bundle-sourcemgr-test-key";
            const string restrictedKey = "bundle-restricted-test-key";
            db.UserApiKeys.AddRange(new UserApiKey { UserId = admin.Id, Name = "admin", KeyHash = ApiKeyCrypto.Hash(adminKey), Prefix = "adm", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow, }, new UserApiKey { UserId = reader.Id, Name = "reader", KeyHash = ApiKeyCrypto.Hash(readerKey), Prefix = "rdr", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow, }, new UserApiKey {
                    UserId = sourceMgr.Id,
                    Name = "sourcemgr",
                    KeyHash = ApiKeyCrypto.Hash(sourceMgrKey),
                    Prefix = "src",
                    Scope = UserApiKeyScope.Full,
                    CreatedAt = DateTime.UtcNow,
                },
                new UserApiKey { UserId = restricted.Id, Name = "restricted", KeyHash = ApiKeyCrypto.Hash(restrictedKey), Prefix = "rst", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow, });
            var seriesA = new Series { Title = "Bundle Test Manga A", FolderName = "Bundle Test Manga A", RootFolderId = rootA.Id, Added = DateTime.UtcNow, };
            var seriesB = new Series { Title = "Bundle Test Manga B", FolderName = "Bundle Test Manga B", RootFolderId = rootB.Id, Added = DateTime.UtcNow, };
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
            db.Chapters.AddRange(ch1, ch2, ch3, ch4);
            await db.SaveChangesAsync();
            ch2Id = ch2.Id;
            db.ChapterProgress.Add(new ChapterProgress { UserId = admin.Id, SeriesId = seriesA.Id, ChapterId = ch1.Id, PageIndex = 19, PageCount = 20, Completed = true, UpdatedAt = DateTime.UtcNow, });
            await db.SaveChangesAsync();
            adminClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, adminKey);
            readerClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, readerKey);
            sourceMgrClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, sourceMgrKey);
            restrictedClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, restrictedKey);
        }
        foreach (var path in new[] { "/api/v1/bootstrap", "/api/v1/home/bundle", "/api/v1/library/bundle", "/api/v1/recommendations/discover/browse", $"/api/v1/series/{seriesAId}/page", $"/api/v1/series/{seriesAId}/chapter-summary", }) { Equal(Unauthorized, (await anon.GetAsync(path)).StatusCode); }
        var adminBootRes = await adminClient.GetAsync("/api/v1/bootstrap");
        Equal(OK, adminBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await adminBootRes.Content.ReadAsStringAsync())) {
            var root = doc.RootElement;
            Equal("bundle-admin", root.GetProperty("me").GetProperty("userName").GetString());
            NotEqual(JsonValueKind.Null, root.GetProperty("ui").ValueKind);
            NotEqual(JsonValueKind.Null, root.GetProperty("metadata").ValueKind);
            NotEqual(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            NotEqual(JsonValueKind.Null, root.GetProperty("dumpProgress").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("rootFolders").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("seriesLookup").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("customRails").ValueKind);
        }
        var readerBootRes = await readerClient.GetAsync("/api/v1/bootstrap");
        Equal(OK, readerBootRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerBootRes.Content.ReadAsStringAsync())) {
            var root = doc.RootElement;
            Equal("bundle-reader", root.GetProperty("me").GetProperty("userName").GetString());
            Equal(JsonValueKind.Null, root.GetProperty("health").ValueKind);
            Equal(JsonValueKind.Null, root.GetProperty("pendingRequests").ValueKind);
            Equal(JsonValueKind.Null, root.GetProperty("dumpProgress").ValueKind);
            Equal(JsonValueKind.Null, root.GetProperty("rootFolders").ValueKind);
        }
        var homeRes = await adminClient.GetAsync("/api/v1/home/bundle");
        Equal(OK, homeRes.StatusCode);
        using (var doc = JsonDocument.Parse(await homeRes.Content.ReadAsStringAsync())) {
            var root = doc.RootElement;
            Equal(JsonValueKind.Array, root.GetProperty("reading").GetProperty("continueReading").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("recentlyAdded").ValueKind);
            Equal(JsonValueKind.Null, root.GetProperty("shortlistIds").ValueKind);
        }
        var libraryRes = await adminClient.GetAsync("/api/v1/library/bundle");
        Equal(OK, libraryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await libraryRes.Content.ReadAsStringAsync())) {
            var root = doc.RootElement;
            Equal(2, root.GetProperty("series").GetArrayLength());
            Equal(JsonValueKind.Array, root.GetProperty("filters").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("tags").ValueKind);
            NotEqual(JsonValueKind.Null, root.GetProperty("ratings").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("sources").ValueKind);
            Equal(JsonValueKind.Array, root.GetProperty("upgradeProfiles").ValueKind);
        }
        var restrictedLibraryRes = await restrictedClient.GetAsync("/api/v1/library/bundle");
        Equal(OK, restrictedLibraryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await restrictedLibraryRes.Content.ReadAsStringAsync())) { var series = doc.RootElement.GetProperty("series"); Equal(1, series.GetArrayLength()); Equal(seriesAId, series[0].GetProperty("id").GetInt32()); }
        var discoverRes = await adminClient.GetAsync("/api/v1/recommendations/discover/browse");
        Equal(BadRequest, discoverRes.StatusCode);
        Equal(NotFound, (await adminClient.GetAsync("/api/v1/series/999999/page")).StatusCode);
        Equal(NotFound, (await restrictedClient.GetAsync($"/api/v1/series/{seriesBId}/page")).StatusCode);
        Equal(NotFound, (await restrictedClient.GetAsync($"/api/v1/series/{seriesBId}/chapter-summary")).StatusCode);
        var seriesRes = await adminClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Equal(OK, seriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await seriesRes.Content.ReadAsStringAsync())) {
            var root = doc.RootElement;
            Equal(seriesAId, root.GetProperty("series").GetProperty("id").GetInt32());
            var summary = root.GetProperty("chapterSummary");
            Equal(1, summary.GetProperty("missingWanted").GetInt32());
            Equal(1, summary.GetProperty("totalMissingWanted").GetInt32());
            Equal(3, summary.GetProperty("wantedCount").GetInt32());
            Equal(4m, summary.GetProperty("lastChapterNumber").GetDecimal());
            Equal(1m, summary.GetProperty("highestReadChapter").GetDecimal());
            Equal(ch2Id, summary.GetProperty("nextChapter").GetProperty("id").GetInt32());
            Equal(JsonValueKind.Array, root.GetProperty("sourceMappings").ValueKind);
            NotEqual(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind);
        }
        var summaryRes = await adminClient.GetAsync($"/api/v1/series/{seriesAId}/chapter-summary");
        Equal(OK, summaryRes.StatusCode);
        using (var doc = JsonDocument.Parse(await summaryRes.Content.ReadAsStringAsync())) { var summary = doc.RootElement; Equal(1, summary.GetProperty("missingWanted").GetInt32()); Equal(1m, summary.GetProperty("highestReadChapter").GetDecimal()); Equal(ch2Id, summary.GetProperty("nextChapter").GetProperty("id").GetInt32()); }
        var sourceMgrRes = await sourceMgrClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Equal(OK, sourceMgrRes.StatusCode);
        using (var doc = JsonDocument.Parse(await sourceMgrRes.Content.ReadAsStringAsync())) { var root = doc.RootElement; Equal(JsonValueKind.Array, root.GetProperty("sourceMappings").ValueKind); Equal(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind); }
        var readerSeriesRes = await readerClient.GetAsync($"/api/v1/series/{seriesAId}/page");
        Equal(OK, readerSeriesRes.StatusCode);
        using (var doc = JsonDocument.Parse(await readerSeriesRes.Content.ReadAsStringAsync())) { var root = doc.RootElement; Equal(JsonValueKind.Null, root.GetProperty("sourceMappings").ValueKind); Equal(JsonValueKind.Null, root.GetProperty("sourcePriority").ValueKind); }
    }
}
