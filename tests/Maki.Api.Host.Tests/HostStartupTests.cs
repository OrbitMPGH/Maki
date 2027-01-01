using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

/// <summary>
/// Boots the real host and asks it for the services the recommendation path is built from.
///
/// <para>
/// Every other test in this project constructs its services by hand, which is what makes them fast
/// and focused, and also what makes them blind to the whole class of failure this covers: a service
/// that is never registered, or registered as the wrong type. The host validates its container on
/// build in Development, so that failure is fatal at startup and invisible to `dotnet build` and
/// `dotnet test` alike. It shipped that way for five commits once - a rename moved
/// <c>TasteTuning</c> out of the way of <c>TasteVectorTuning</c> and took the registration with it,
/// and the only symptom was that the application would not start.
/// </para>
///
/// <para>
/// The config directory is a fresh temp one per run, so this creates its own SQLite database and
/// migrates it rather than touching a real install. Quartz triggers all fire minutes out, so
/// nothing scheduled runs inside the lifetime of the test.
/// </para>
/// </summary>
[Collection(ConfigDirCollection.Name)]
public class HostStartupTests(ConfigDirCollection.SharedHostFixture shared)
{
    [Fact]
    public async Task Health_endpoints_enforce_current_admin_permissions()
    {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/health")).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
        var user = new Maki.Data.Identity.MakiUser { UserName = "health-admin", NormalizedUserName = "HEALTH-ADMIN", Permissions = Maki.Core.Security.MakiPermission.Admin, AllRootFolders = true };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        const string secret = "health-integration-test-key";
        db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey { UserId = user.Id, Name = "health test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash(secret), Prefix = "health", Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Add("X-Api-Key", secret);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/health")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/health/files/series?state=open")).StatusCode);
        user.Permissions = Maki.Core.Security.MakiPermission.None;
        await db.SaveChangesAsync();
        factory.Services.GetRequiredService<Maki.Api.Auth.IUserSnapshotCache>().Evict(user.Id);
        foreach (var path in new[] { "/api/v1/health", "/api/v1/system/health", "/api/v1/health/areas", "/api/v1/health/fixed", "/api/v1/health/files/1/pages/0?version=x", "/api/v1/health/operations/1/candidates/1/pages/0" })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/health/refresh", null)).StatusCode);
        foreach (var path in new[] { "/api/v1/health/files/series", "/api/v1/health/files/series/1", "/api/v1/health/files/1/operation" })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/v1/health/files/series/1/repairs", new { groups = new[] { "missing" } })).StatusCode);
    }

    [Fact]
    public async Task Credit_groups_are_admin_only()
    {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
        var user = new Maki.Data.Identity.MakiUser
        {
            UserName = "groups-admin", NormalizedUserName = "GROUPS-ADMIN", Permissions = Maki.Core.Security.MakiPermission.Admin, AllRootFolders = true,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        const string secret = "credit-groups-test-key";
        db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey
        {
            UserId = user.Id, Name = "groups test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash(secret), Prefix = "groups",
            Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Add("X-Api-Key", secret);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/creditgroups")).StatusCode);
        var ids = Enumerable.Range(1, 600).ToArray();
        Assert.Equal(System.Net.HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/v1/creditgroups/notices", new { noticeIds = ids })).StatusCode);

        // Every permission but Admin, so nothing short of Admin opens it.
        user.Permissions = ~Maki.Core.Security.MakiPermission.Admin;
        await db.SaveChangesAsync();
        factory.Services.GetRequiredService<Maki.Api.Auth.IUserSnapshotCache>().Evict(user.Id);
        foreach (var path in new[] { "/api/v1/creditgroups", "/api/v1/creditgroups/notices/1/image" })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/v1/creditgroups/notices", new { noticeIds = ids })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync("/api/v1/creditgroups/notices/1", new { @override = "Keep" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/v1/creditgroups/apply", new { noticeIds = new[] { 1 } })).StatusCode);
    }

    [Fact]
    public async Task How_far_the_trackers_are_takes_the_permission_to_use_them()
    {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
        var user = new Maki.Data.Identity.MakiUser
        {
            UserName = "standing-reader", NormalizedUserName = "STANDING-READER", Permissions = Maki.Core.Security.MakiPermission.UseTrackers,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        const string secret = "scrobble-standing-test-key";
        db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey
        {
            UserId = user.Id, Name = "standing test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash(secret), Prefix = "standing",
            Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/inbox/unread-count")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Api-Key", secret);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/scrobble/standing")).StatusCode);

        // MyAnimeList turned the sign-in down: the card still says whose account it was.
        db.ScrobbleTokens.Add(new Maki.Core.Entities.ScrobbleToken { UserId = user.Id, Service = "mal", AccessToken = "", Username = "reader" });
        await db.SaveChangesAsync();
        using var status = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/v1/scrobble/status"));
        var mal = status.RootElement.GetProperty("connections").EnumerateArray().Single(c => c.GetProperty("service").GetString() == "mal");
        Assert.False(mal.GetProperty("connected").GetBoolean());
        Assert.Equal("reader", mal.GetProperty("username").GetString());

        user.Permissions = Maki.Core.Security.MakiPermission.None;
        await db.SaveChangesAsync();
        factory.Services.GetRequiredService<Maki.Api.Auth.IUserSnapshotCache>().Evict(user.Id);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/scrobble/standing")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/v1/inbox/unread-count")).StatusCode);
    }

    [Fact]
    public async Task Metadata_settings_tell_anyone_signed_in_that_the_first_download_failed()
    {
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
            var user = new Maki.Data.Identity.MakiUser { UserName = "gate-reader", NormalizedUserName = "GATE-READER", Permissions = Maki.Core.Security.MakiPermission.None };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.UserApiKeys.Add(new Maki.Data.Identity.UserApiKey { UserId = user.Id, Name = "gate test", KeyHash = Maki.Api.Auth.ApiKeyCrypto.Hash("gate-reader-key"), Prefix = "gate", Scope = Maki.Data.Identity.UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        client.DefaultRequestHeaders.Add("X-Api-Key", "gate-reader-key");
        var status = factory.Services.GetRequiredService<Maki.Metadata.MangaBaka.MangaBakaDumpStatus>();

        async Task<bool> Failed()
        {
            var body = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/settings/metadata");
            Assert.False(body.GetProperty("dumpPresent").GetBoolean());
            return body.GetProperty("dumpDownloadFailed").GetBoolean();
        }

        Assert.False(await Failed());
        status.Begin();
        status.End(false, "No space left on device");
        Assert.True(await Failed());
        status.Begin();
        Assert.False(await Failed());
    }

    /// <summary>
    /// A source's traffic goes through its proxy only on clients that route by proxy. A client only
    /// one source uses is tagged with that source; a shared one is tagged by its callers; anything
    /// else must stay off the router. A new client fails here until somebody decides which it is.
    /// </summary>
    [Fact]
    public void Every_http_client_is_classified_for_source_proxies()
    {
        string[] callerTagged = ["pages", "covers", "challenge-fetcher", "custom-sources", "custom-source-pages"];
        string[] notSources =
        [
            "anilist-reviews", "coread-graph", "custom-source-repositories", "ease-table", "embedding-model", "feel-vectors", "flaresolverr",
            "github-release-page", "github-releases", "headless-browser", "indexer-download", "intel-gpu-runtime", "jackett", "kavita",
            "kitsu-reactions", "mal-web", "mangabaka-covers", "mangabaka-dump", "notifications", "page-share", "prebuilt-index", "prowlarr", "ranker",
            "reader-cohorts", "reco-graph", "reranker-model", "scrobble", "search-profiles", "suwayomi", "suwayomi-pages", "taste-vectors", "upscale-models", "webpush",
        ];

        var factory = shared.Factory;
        var names = factory.Services.GetServices<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .OfType<Microsoft.Extensions.Options.ConfigureNamedOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Select(o => o.Name).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct().Order().ToList();
        var handlers = factory.Services.GetRequiredService<System.Net.Http.IHttpMessageHandlerFactory>();
        var sources = factory.Services.GetServices<Maki.Core.Sources.ISource>().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var problems = new List<string>();
        foreach (var name in names)
        {
            var tags = new List<Maki.Core.Http.Proxy.SourceProxyTagHandler>();
            HttpMessageHandler? handler = handlers.CreateHandler(name);
            while (handler is DelegatingHandler delegating)
            {
                if (delegating is Maki.Core.Http.Proxy.SourceProxyTagHandler tag)
                {
                    tags.Add(tag);
                }

                handler = delegating.InnerHandler;
            }

            var routed = handler is Maki.Core.Http.Proxy.ProxyRoutingHandler;
            if (notSources.Contains(name))
            {
                if (routed || tags.Count > 0)
                {
                    problems.Add($"{name}: listed as not a source but routes by proxy");
                }
            }
            else if (callerTagged.Contains(name))
            {
                if (!routed || tags.Count > 0)
                {
                    problems.Add($"{name}: callers tag it, so it should route by proxy with no tag of its own");
                }
            }
            else if (!routed || tags.Count != 1 || !sources.Contains(tags[0].SourceName))
            {
                problems.Add($"{name}: unclassified, or not tagged with one registered source (.ForSource)");
            }
        }

        Assert.Empty(problems);
        Assert.Empty(notSources.Concat(callerTagged).Except(names));
    }

    [Fact]
    public void Rate_limited_clients_time_the_request_not_the_wait_for_a_permit()
    {
        string[] exempt = ["suwayomi-pages", "mal-web", "anilist-reviews", "kitsu-reactions"];

        var factory = shared.Factory;
        var names = factory.Services.GetServices<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .OfType<Microsoft.Extensions.Options.ConfigureNamedOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Select(o => o.Name).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct().Order().ToList();
        var handlers = factory.Services.GetRequiredService<System.Net.Http.IHttpMessageHandlerFactory>();
        var clients = factory.Services.GetRequiredService<System.Net.Http.IHttpClientFactory>();

        var problems = new List<string>();
        var checkedCount = 0;
        foreach (var name in names.Except(exempt))
        {
            var chain = new List<DelegatingHandler>();
            for (var handler = handlers.CreateHandler(name) as DelegatingHandler; handler is not null; handler = handler.InnerHandler as DelegatingHandler)
            {
                chain.Add(handler);
            }

            var limiter = chain.FindIndex(h => h is Maki.Core.Http.RateLimitingHandler or Maki.Sources.Common.PerHostRateLimitingHandler);
            if (limiter < 0)
            {
                continue;
            }

            checkedCount++;
            var detector = chain.FindLastIndex(h => h is Maki.Core.Http.RateLimitDetectingHandler);
            var inner = chain.FindLastIndex(h => h is Maki.Core.Http.RequestTimeoutHandler);
            var outer = chain.FindIndex(h => h is Maki.Core.Http.RequestTimeoutHandler);
            using var client = clients.CreateClient(name);
            if (client.Timeout != Timeout.InfiniteTimeSpan)
            {
                problems.Add($"{name}: client timeout {client.Timeout} also covers the wait for a permit");
            }

            if (inner < limiter)
            {
                problems.Add($"{name}: no RequestTimeoutHandler after the limiter");
            }

            if (detector >= 0 && inner > detector && ((Maki.Core.Http.RequestTimeoutHandler)chain[inner]).BuffersBody)
            {
                problems.Add($"{name}: RateLimitDetectingHandler sees a 429 only after its body is buffered");
            }

            if (outer < 0 || outer > limiter)
            {
                problems.Add($"{name}: no RequestTimeoutHandler capping the queue before the limiter");
            }
        }

        Assert.Empty(problems);
        Assert.True(checkedCount > 20, $"only {checkedCount} rate-limited clients found");
    }

    [Fact]
    public async Task Every_startup_sequence_trigger_is_registered()
    {
        // SharedHostFixture keeps Quartz in standby (StartDelay = 1 hour), so one-shot triggers
        // cannot fire and vanish before the assertions.
        var factory = shared.Factory;
        var scheduler = await factory.Services.GetRequiredService<Quartz.ISchedulerFactory>().GetScheduler();

        var names = Maki.Api.Jobs.StartupSequence.Chain
            .Concat(Maki.Api.Jobs.StartupSequence.Followers.Select(f => f.Trigger))
            .ToList();
        Assert.Equal(names.Count, names.Distinct().Count());

        // PullForwardAsync moves StartAt, which only a simple trigger fires from.
        var problems = new List<string>();
        foreach (var name in names)
        {
            var trigger = await scheduler.GetTrigger(new Quartz.TriggerKey(name));
            if (trigger is not Quartz.ISimpleTrigger)
            {
                problems.Add(trigger is null ? $"{name}: not registered" : $"{name}: not a simple trigger");
            }
        }

        Assert.Empty(problems);

        // A job that waits on the build gate takes its turn in the chain, not at its own offset behind it.
        foreach (var key in await scheduler.GetJobKeys(Quartz.Impl.Matchers.GroupMatcher<Quartz.JobKey>.AnyGroup()))
        {
            var job = (await scheduler.GetJobDetail(key))!.JobType;
            var takes = job.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).ToList();
            Assert.True(
                !takes.Any(t => t.Namespace?.StartsWith("Maki.Metadata") == true && t.Name.EndsWith("Installer"))
                || takes.Contains(typeof(Maki.Api.Jobs.ArtifactBuildGate)),
                $"{job.Name} installs an artifact without waiting on the build gate");
            if (job.GetConstructors().Any(c => c.GetParameters().Any(p =>
                    p.ParameterType == typeof(Maki.Api.Jobs.ArtifactBuildGate) && !p.HasDefaultValue)))
            {
                var triggers = (await scheduler.GetTriggersOfJob(key)).Select(t => t.Key.Name);
                Assert.True(triggers.Intersect(Maki.Api.Jobs.StartupSequence.Chain).Any(), $"{job.Name} is not in the startup chain");
            }
        }

        // The sequence finds its run listener on the scheduler.
        Assert.IsType<Maki.Api.Jobs.StartupRuns>(
            scheduler.ListenerManager.GetJobListener(Maki.Api.Jobs.StartupRuns.ListenerName));
    }

    [Fact]
    public async Task Staggered_repeating_triggers_do_not_share_a_second()
    {
        var scheduler = await shared.Factory.Services.GetRequiredService<Quartz.ISchedulerFactory>().GetScheduler();
        var completed = await scheduler.GetTrigger(new Quartz.TriggerKey("completed-downloads"));
        Assert.NotNull(completed);
        var anchor = completed!.StartTimeUtc.AddSeconds(-15);

        string[] staggered =
        [
            "torrent-removal",
            "upscaler-idle-unload-trigger",
            "smart-download-trigger",
            "health-check",
            "artifact-idle-unload-trigger",
            "retry-failed-downloads",
            "embedder-idle-unload-trigger",
            "source-discovery",
            "browser-idle-shutdown-trigger",
            "discover-weekly-trigger",
            "scrobble-trigger",
            "upgrade-volume-search-trigger",
            "drop-folder-import-trigger",
            "scheduled-backup-trigger",
            "import-lists-trigger",
            "read-file-cleanup",
            "anime-signal-trigger",
            "manga-list-signal-trigger",
        ];

        var seenSeconds = new Dictionary<int, string>();
        foreach (var name in staggered)
        {
            var trigger = await scheduler.GetTrigger(new Quartz.TriggerKey(name));
            Assert.NotNull(trigger);
            var secondInMinute = ((int)Math.Round((trigger!.StartTimeUtc - anchor).TotalSeconds) % 60 + 60) % 60;
            Assert.True(secondInMinute % 15 != 0, $"{name} lands on a 15s completed-downloads mark (offset {secondInMinute}s)");
            Assert.False(seenSeconds.TryGetValue(secondInMinute, out var other),
                $"{name} shares second offset {secondInMinute}s with {other}");
            seenSeconds[secondInMinute] = name;
        }
    }

    /// <summary>
    /// wwwroot is gitignored and holds the built SPA, so a checkout that never built the frontend
    /// (CI's backend job) has none, and the host warns about it on every boot. An empty one is
    /// enough.
    /// </summary>
    private static void EnsureWebRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var api = Path.Combine(dir.FullName, "src", "Maki.Api");
            if (File.Exists(Path.Combine(api, "Maki.Api.csproj")))
            {
                Directory.CreateDirectory(Path.Combine(api, "wwwroot"));
                return;
            }
        }
    }

    [Fact]
    public void Host_BuildsItsServiceGraph()
    {
        var factory = shared.Factory;

        // Resolving anything forces the host to build, which is where container validation happens.
        // The recommendation services are named explicitly rather than left to a blanket sweep
        // because they are the ones with a tuning record per channel, and a tuning record is exactly
        // the kind of registration a rename can quietly redirect.
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.BehavioralTasteService>());
        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.RecommendationService>());
        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.RecentActivityRailService>());
        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.SimilarSeriesService>());

        // The engine services build without probing, measuring or reading their state file.
        var calibration = services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleCalibration>();
        Assert.NotNull(services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleEngines>());
        Assert.Same(services.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleProbe>(),
            services.GetRequiredService<Maki.Api.Services.Upscaling.IUpscaleProbe>());
        Assert.Empty(calibration.Due);
        Assert.False(calibration.Running);
    }

    /// <summary>
    /// The two tuning records whose names differ by one word and whose meanings do not overlap at
    /// all: <c>TasteTuning</c> weights a reader's own series as recommendation seeds,
    /// <c>TasteVectorTuning</c> is the behavioural channel. Both are registered; asserting on the
    /// type rather than on the value is the point, since the failure was one standing in for the
    /// other and a value check would have passed.
    /// </summary>
    [Fact]
    public void Host_RegistersBothTuningRecords_AndNotOneTwice()
    {
        var factory = shared.Factory;
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        Assert.NotNull(services.GetRequiredService<Maki.Core.Recommendations.TasteTuning>());
        Assert.NotNull(services.GetRequiredService<Maki.Metadata.Taste.TasteVectorTuning>());
    }

    /// <summary>
    /// The chapter "wanted" and download routes, read off the host's own endpoint table.
    /// <para>
    /// The controller tests call these actions as methods, so a wrong or duplicated
    /// <c>[HttpPost]</c> template is invisible to them; the frontend calls these by URL string and
    /// would just get a 404. Two of these are new and two were renamed away from "monitor", which is
    /// exactly when a template typo is easiest to ship.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("PUT", "api/v1/chapter/{id:int}/wanted")]
    [InlineData("PUT", "api/v1/chapter/wanted")]
    [InlineData("POST", "api/v1/chapter/download")]
    [InlineData("POST", "api/v1/series/{id:int}/download/next")]
    [InlineData("POST", "api/v1/series/{id:int}/searchmissing")]
    public void Host_MapsTheChapterWantedAndDownloadRoutes(string method, string template)
    {
        var factory = shared.Factory;

        var matches = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText == template &&
                        e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true)
            .ToList();

        Assert.Single(matches);
    }
}

