using Microsoft.AspNetCore.Routing;
namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public class HostStartupTests(ConfigDirCollection.SharedHostFixture shared) {
    [Fact] public async Task Health_endpoints_enforce_current_admin_permissions() {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/health")).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
        var user = new Maki.Data.Identity.MakiUser { UserName = "health-admin", NormalizedUserName = "HEALTH-ADMIN", Permissions = Maki.Core.Security.MakiPermission.Admin, AllRootFolders = true };
        db.Users.Add(user); await db.SaveChangesAsync();
        const string secret = "health-integration-test-key";
        db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey { UserId = user.Id, Name = "health test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash(secret), Prefix = "health", Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(); client.DefaultRequestHeaders.Add("X-Api-Key", secret); Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/health")).StatusCode);
        user.Permissions = Maki.Core.Security.MakiPermission.None; await db.SaveChangesAsync(); factory.Services.GetRequiredService<Maki.Api.Auth.IUserSnapshotCache>().Evict(user.Id);
        foreach (var path in new[] { "/api/v1/health", "/api/v1/system/health", "/api/v1/health/files/1/pages/0?version=x", "/api/v1/health/operations/1/candidates/1/pages/0" }) Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/health/refresh", null)).StatusCode);
    }
    [Fact] public async Task Credit_groups_are_admin_only() {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
        var user = new Maki.Data.Identity.MakiUser { UserName = "groups-admin", NormalizedUserName = "GROUPS-ADMIN", Permissions = Maki.Core.Security.MakiPermission.Admin, AllRootFolders = true, };
        db.Users.Add(user); await db.SaveChangesAsync();
        const string secret = "credit-groups-test-key";
        db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey { UserId = user.Id, Name = "groups test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash(secret), Prefix = "groups", Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow, });
        await db.SaveChangesAsync(); client.DefaultRequestHeaders.Add("X-Api-Key", secret); Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/creditgroups")).StatusCode);
        var ids = Enumerable.Range(1, 600).ToArray();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/creditgroups/notices", new { noticeIds = ids })).StatusCode);
        user.Permissions = ~Maki.Core.Security.MakiPermission.Admin; await db.SaveChangesAsync(); factory.Services.GetRequiredService<Maki.Api.Auth.IUserSnapshotCache>().Evict(user.Id);
        foreach (var path in new[] { "/api/v1/creditgroups", "/api/v1/creditgroups/notices/1/image" }) Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/creditgroups/notices", new { noticeIds = ids })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/v1/creditgroups/notices/1", new { @override = "Keep" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/creditgroups/apply", new { noticeIds = new[] { 1 } })).StatusCode);
    }
    [Fact] public async Task Metadata_settings_tell_anyone_signed_in_that_the_first_download_failed() {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
            var user = new Maki.Data.Identity.MakiUser { UserName = "gate-reader", NormalizedUserName = "GATE-READER", Permissions = Maki.Core.Security.MakiPermission.None };
            db.Users.Add(user); await db.SaveChangesAsync();
            db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey { UserId = user.Id, Name = "gate test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash("gate-reader-key"), Prefix = "gate", Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Api-Key", "gate-reader-key"); var status = factory.Services.GetRequiredService<Maki.Metadata.MangaBaka.MangaBakaDumpStatus>();
        async Task<bool> Failed() { var body = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/settings/metadata"); Assert.False(body.GetProperty("dumpPresent").GetBoolean()); return body.GetProperty("dumpDownloadFailed").GetBoolean(); }
        Assert.False(await Failed()); status.Begin(); status.End(false, "No space left on device"); Assert.True(await Failed()); status.Begin(); Assert.False(await Failed());
    }
    [Fact] public void Every_http_client_is_classified_for_source_proxies() {
        string[] callerTagged = ["pages", "covers", "challenge-fetcher", "custom-sources", "custom-source-pages"];
        string[] notSources =
        ["anilist-reviews", "coread-graph", "custom-source-repositories", "ease-table", "embedding-model", "feel-vectors", "flaresolverr", "github-release-page", "github-releases", "headless-browser", "indexer-download", "intel-gpu-runtime", "jackett", "kavita", "kitsu-reactions", "mal-web", "mangabaka-dump", "notifications", "page-share", "prebuilt-index", "prowlarr",
            "reader-cohorts", "reco-graph", "scrobble", "suwayomi", "suwayomi-pages", "taste-vectors", "upscale-models", "webpush",
        ];
        var factory = shared.Factory;
        var names = factory.Services.GetServices<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>().OfType<Microsoft.Extensions.Options.ConfigureNamedOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Select(o => o.Name).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct().Order().ToList();
        var handlers = factory.Services.GetRequiredService<System.Net.Http.IHttpMessageHandlerFactory>();
        var sources = factory.Services.GetServices<Maki.Core.Sources.ISource>().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase); var problems = new List<string>();
        foreach (var name in names) {
            var tags = new List<Maki.Core.Http.Proxy.SourceProxyTagHandler>(); HttpMessageHandler? handler = handlers.CreateHandler(name);
            while (handler is DelegatingHandler delegating) {
                if (delegating is Maki.Core.Http.Proxy.SourceProxyTagHandler tag) { tags.Add(tag); }
                handler = delegating.InnerHandler;
            }
            var routed = handler is Maki.Core.Http.Proxy.ProxyRoutingHandler;
            if (notSources.Contains(name)) {
                if (routed || tags.Count > 0) {
                    problems.Add($"{name}: listed as not a source but routes by proxy");
                }
            } else if (callerTagged.Contains(name)) {
                if (!routed || tags.Count > 0) {
                    problems.Add($"{name}: callers tag it, so it should route by proxy with no tag of its own");
                }
            } else if (!routed || tags.Count != 1 || !sources.Contains(tags[0].SourceName)) {
                problems.Add($"{name}: unclassified, or not tagged with one registered source (.ForSource)");
            }
        }
        Assert.Empty(problems); Assert.Empty(notSources.Concat(callerTagged).Except(names));
    }
    [Fact] public void Rate_limited_clients_time_the_request_not_the_wait_for_a_permit() {
        string[] exempt = ["suwayomi-pages", "mal-web", "anilist-reviews", "kitsu-reactions"]; var factory = shared.Factory;
        var names = factory.Services.GetServices<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>().OfType<Microsoft.Extensions.Options.ConfigureNamedOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Select(o => o.Name).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct().Order().ToList();
        var handlers = factory.Services.GetRequiredService<System.Net.Http.IHttpMessageHandlerFactory>(); var clients = factory.Services.GetRequiredService<System.Net.Http.IHttpClientFactory>(); var problems = new List<string>();
        var checkedCount = 0;
        foreach (var name in names.Except(exempt)) {
            var chain = new List<DelegatingHandler>();
            for (var handler = handlers.CreateHandler(name) as DelegatingHandler; handler is not null; handler = handler.InnerHandler as DelegatingHandler) { chain.Add(handler); }
            var limiter = chain.FindIndex(h => h is Maki.Core.Http.RateLimitingHandler or Maki.Sources.Common.PerHostRateLimitingHandler);
            if (limiter < 0) { continue; }
            checkedCount++; var detector = chain.FindLastIndex(h => h is Maki.Core.Http.RateLimitDetectingHandler); var inner = chain.FindLastIndex(h => h is Maki.Core.Http.RequestTimeoutHandler);
            var outer = chain.FindIndex(h => h is Maki.Core.Http.RequestTimeoutHandler);
            using var client = clients.CreateClient(name);
            if (client.Timeout != Timeout.InfiniteTimeSpan) {
                problems.Add($"{name}: client timeout {client.Timeout} also covers the wait for a permit");
            }
            if (inner < limiter) {
                problems.Add($"{name}: no RequestTimeoutHandler after the limiter");
            }
            if (detector >= 0 && inner > detector && ((Maki.Core.Http.RequestTimeoutHandler)chain[inner]).BuffersBody) {
                problems.Add($"{name}: RateLimitDetectingHandler sees a 429 only after its body is buffered");
            }
            if (outer < 0 || outer > limiter) {
                problems.Add($"{name}: no RequestTimeoutHandler capping the queue before the limiter");
            }
        }
        Assert.Empty(problems);
        Assert.True(checkedCount > 20, $"only {checkedCount} rate-limited clients found");
    }
    [Fact] public async Task Every_startup_sequence_trigger_is_registered() {
        var factory = shared.Factory; var scheduler = await factory.Services.GetRequiredService<Quartz.ISchedulerFactory>().GetScheduler();
        var names = Maki.Api.Jobs.StartupSequence.Chain.Concat(Maki.Api.Jobs.StartupSequence.Followers.Select(f => f.Trigger)).ToList(); Assert.Equal(names.Count, names.Distinct().Count()); var problems = new List<string>();
        foreach (var name in names) {
            var trigger = await scheduler.GetTrigger(new Quartz.TriggerKey(name));
            if (trigger is not Quartz.ISimpleTrigger) {
                problems.Add(trigger is null ? $"{name}: not registered" : $"{name}: not a simple trigger");
            }
        }
        Assert.Empty(problems); Assert.IsType<Maki.Api.Jobs.StartupRuns>(scheduler.ListenerManager.GetJobListener(Maki.Api.Jobs.StartupRuns.ListenerName));
    }
    private static void EnsureWebRoot() {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
            var api = Path.Combine(dir.FullName, "src", "Maki.Api");
            if (File.Exists(Path.Combine(api, "Maki.Api.csproj"))) { Directory.CreateDirectory(Path.Combine(api, "wwwroot")); return; }
        }
    }
    [Fact] public void Host_BuildsItsServiceGraph() {
        var factory = shared.Factory;
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider; Assert.NotNull(services.GetRequiredService<Maki.Api.Services.BehavioralTasteService>()); Assert.NotNull(services.GetRequiredService<Maki.Api.Services.RecommendationService>());
        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.RecentActivityRailService>()); Assert.NotNull(services.GetRequiredService<Maki.Api.Services.SimilarSeriesService>());
        var calibration = services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleCalibration>(); Assert.NotNull(services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleEngines>());
        Assert.Same(services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleProbe>(), services.GetRequiredService<Maki.Api.Services.Upscaling.IUpscaleProbe>()); Assert.Empty(calibration.Due); Assert.False(calibration.Running);
    }
    [Fact]
    public void Host_RegistersBothTuningRecords_AndNotOneTwice() { var factory = shared.Factory; using var scope = factory.Services.CreateScope(); var services = scope.ServiceProvider; Assert.NotNull(services.GetRequiredService<Maki.Core.Recommendations.TasteTuning>()); Assert.NotNull(services.GetRequiredService<Maki.Metadata.Taste.TasteVectorTuning>()); }
    [Theory] [InlineData("PUT", "api/v1/chapter/{id:int}/wanted")]
    [InlineData("PUT", "api/v1/chapter/wanted")]
    [InlineData("POST", "api/v1/chapter/download")]
    [InlineData("POST", "api/v1/series/{id:int}/download/next")]
    [InlineData("POST", "api/v1/series/{id:int}/searchmissing")]
    public void Host_MapsTheChapterWantedAndDownloadRoutes(string method, string template) {
        var factory = shared.Factory;
        var matches = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(e => e.RoutePattern.RawText == template && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true).ToList();
        Assert.Single(matches);
    }
}
