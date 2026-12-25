using Jeffijoe.MessageFormat;
using Maki.Api;
using Maki.Api.Auth;
using Maki.Api.Configuration;
using Maki.Api.Http;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Logging;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Inbox;
using Maki.Core.Metadata;
using Maki.Core.Notifications;
using Maki.Core.Parsing;
using Maki.Core.Recommendations;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Taste;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.ReaderCohorts;
using Maki.Core.Configuration;
using Maki.Sources.Asura;
using Maki.Sources.BaoziManhua;
using Maki.Sources.Common;
using Maki.Sources.Atsumaru;
using Maki.Sources.FlameComics;
using Maki.Sources.MangaLivre;
using Maki.Sources.ManhwaWeb;
using Maki.Sources.Manhwa18Net;
using Maki.Sources.NaverWebtoon;
using Maki.Sources.SenManga;
using Maki.Sources.Shinigami;
using Maki.Sources.Suwayomi;
using Maki.Sources.MangaDex;
using Maki.Sources.MangaFire;
using Maki.Sources.MangaKatana;
using Maki.Sources.Mangakakalot;
using Maki.Sources.Manhuagui;
using Maki.Sources.Madokami;
using Maki.Sources.MangaPill;
using Maki.Sources.MangaPlus;
using Maki.Sources.TCBScans;
using Maki.Sources.Toonily;
using Maki.Sources.WeebCentral;
using Maki.Sources.Webtoons;
using Maki.Sources.GigaViewer;
using Maki.Sources.Olympus;
using Maki.Sources.Taiyo;
using System.Net;
using Maki.Sources.TopManhua;
using Maki.Sources.MangaLib;
using Maki.Sources.Dynasty;
using Maki.Sources.AnimeSama;
using Maki.Sources.CuuTruyen;
using Maki.Sources.Custom;
using Maki.Sources.MangaWorld;
using Maki.Sources.MangaTube;
using Maki.Sources.MangaDenizi;
using Maki.Sources.ComicWalker;
using Maki.Sources.Rawkuma;
using Maki.Sources.TeamX;
using Maki.Sources.MangaTaro;
using Maki.Sources.VoyceMe;
using Maki.Sources.Tapas;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Serilog;

// A child process the upscaler starts to try an engine configuration before the server loads it: no logging, no config.
if (args is [Maki.Api.Services.Upscaling.UpscaleProbe.Argument, var probeRequest])
{
    Environment.ExitCode = Maki.Api.Services.Upscaling.UpscaleProbe.RunChild(probeRequest);
    return;
}

// The GPU upscale worker the server starts while a page uses the GPU: no logging, no config. It exits with its standard input.
if (args is [Maki.Api.Services.Upscaling.UpscaleGpuWorker.Argument, var workerOptions])
{
    Environment.ExitCode = Maki.Api.Services.Upscaling.UpscaleGpuWorker.RunChild(workerOptions);
    return;
}

// Installs Intel's GPU runtime into a config dir by hand and prints what it did: files only, no GPU.
if (args is [Maki.Api.Services.Upscaling.UpscaleCheck.Argument, .. var checkArgs])
{
    Environment.ExitCode = Maki.Api.Services.Upscaling.UpscaleCheck.Run(checkArgs, Console.Out);
    return;
}

if (args.Contains("--selftest"))
{
    Environment.ExitCode = Maki.Api.SelfTest.Run(Console.Out);
    return;
}

AppPaths paths;
ConfigFileProvider configFile;
LoggingOptions loggingOptions;
LogRuntime logRuntime;
Microsoft.Extensions.Logging.ILogger startupLog;

try
{
    paths = new AppPaths();

    // Bring logging up on defaults first, so the restore below and anything else that runs before the
    // host lands in the log file rather than on the console alone. The configured options are not
    // knowable yet: a staged restore can replace config.json itself.
    MakiLogging.Bootstrap(paths);

    // Apply a restore staged by a previous run before anything reads config.json or opens the DB.
    RestoreBootstrap.ApplyPendingRestore(paths, MakiLogging.CreateLogger("Restore"));

    configFile = new ConfigFileProvider(paths);
    loggingOptions = LoggingOptions.From(configFile.Config);
    logRuntime = MakiLogging.Configure(paths, loggingOptions);

    startupLog = MakiLogging.CreateLogger("Startup");

    SqliteStartup.Prepare(paths, startupLog);
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Console.Error.WriteLine($"Maki could not start: {ex.Message}");
    try { MakiLogging.CreateLogger("Startup").LogCritical(ex, "Maki terminated unexpectedly"); } catch { }
    Log.CloseAndFlush();
    Environment.ExitCode = 1;
    return;
}

var hostAborted = false;
try
{
    // The content root decides where wwwroot is looked for, and the default is the current directory.
    // An installed build is started from anywhere (a Start menu shortcut, a shell in someone's home),
    // so prefer the folder the executable is in when the SPA is there. A development checkout keeps
    // the default: `dotnet run` starts in the project folder, which is where the Debug build puts it.
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
            ? AppContext.BaseDirectory
            : null,
    });

    builder.Host.UseSerilog();
    builder.WebHost.UseUrls(ConfigFileProvider.ListenUrl(configFile.Config));

    builder.Services.AddSingleton(paths);
    builder.Services.AddSingleton(configFile);
    builder.Services.AddSingleton(logRuntime);
    builder.Services.AddSingleton(LogBuffer.Shared);
    if (loggingOptions.AccessLog)
    {
        builder.Services.AddSingleton(_ => new AccessLogWriter(MakiLogging.BuildAccessLog(paths, loggingOptions)));
    }

    // No Cache=Shared. Shared-cache mode puts every pooled connection in this process behind one
    // cache with table-level locks and returns SQLITE_LOCKED, which Microsoft.Data.Sqlite retry-spins
    // on until the command timeout. A background job writing Chapters therefore stalled unrelated API
    // reads for seconds at a time - the exact contention WAL (enabled below) exists to avoid.
    builder.Services.AddDbContext<MakiDbContext>(options =>
        options.UseSqlite($"Data Source={paths.DatabasePath}"));

    builder.Services.AddScoped<BackupService>();

    // Every client asks for compressed bodies: chapter listings and JSON APIs shrink about 13x.
    // A client with its own primary handler sets the flag there (PublicAddressGuard does).
    builder.Services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }));

    builder.Services.AddHttpClient("covers", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
            client.Timeout = TimeSpan.FromSeconds(60);
        })
        // Redirects are not followed automatically. SearchController's cover proxy fetches a
        // caller-supplied URL and validates its host against the source's allowlist; an automatic
        // redirect would sidestep that check entirely, so the proxy follows hops itself and re-checks
        // each one. CoverService only ever fetches URLs a source produced, so losing auto-redirect
        // there is a non-event. The allowlist checks host names only, so connections are also held
        // to public addresses: a source domain that resolves to the LAN must not be readable.
        // A cover fetched for a proxied source carries that source's route (SearchController, CoverFetcher).
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler())
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    // Bulk dump downloads (~350 MB nightly snapshot) bypass the rate limiter — a single
    // long-running request, and the timeout must cover the full transfer on slow links.
    builder.Services.AddHttpClient(MangaBakaDumpService.HttpClientName, client =>
    {
        client.BaseAddress = new Uri("https://api.mangabaka.org/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });

    // MAL reviews for the Discover detail card, scraped from MAL's public reviews page. (Jikan,
    // the unofficial MAL API, has a chronically-broken /reviews endpoint — see MalReviewClient.)
    // Fetches are user-triggered and cached, so a gentle rate limit and a browser UA suffice.
    var malLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(MalReviewClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://myanimelist.net/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
            client.Timeout = TimeSpan.FromSeconds(20);
        })
        .AddHttpMessageHandler(() => new TransientRetryHandler())
        .AddHttpMessageHandler(() => new RateLimitingHandler(malLimiter));
    builder.Services.AddSingleton<MalReviewClient>();

    // AniList reviews and Kitsu reactions beside MAL's. AniList allows 30 requests a minute
    // (90 when not degraded) across the whole instance, so stay under the lower figure.
    var aniListReviewLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(2), burst: 3);
    builder.Services.AddHttpClient(AniListReviewClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://graphql.anilist.co/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
            client.Timeout = TimeSpan.FromSeconds(20);
        })
        .AddHttpMessageHandler(() => new TransientRetryHandler())
        .AddHttpMessageHandler(() => new RateLimitingHandler(aniListReviewLimiter));
    builder.Services.AddSingleton<AniListReviewClient>();

    var kitsuReactionLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(KitsuReactionClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://kitsu.app/api/edge/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.api+json");
            client.Timeout = TimeSpan.FromSeconds(20);
        })
        .AddHttpMessageHandler(() => new TransientRetryHandler())
        .AddHttpMessageHandler(() => new RateLimitingHandler(kitsuReactionLimiter));
    builder.Services.AddSingleton<KitsuReactionClient>();
    builder.Services.AddSingleton<SeriesReviewService>();

    builder.Services.AddSingleton(new MangaBakaDumpOptions(
        paths.MangaBakaDbPath, paths.CacheDir, paths.SharesMangaBakaDump, paths.ConfigDir));
    builder.Services.AddSingleton<MangaBakaDumpStatus>();
    builder.Services.AddSingleton<MangaBakaDumpService>();
    builder.Services.AddSingleton<Maki.Api.Jobs.MangaBakaDumpRetry>();
    builder.Services.AddSingleton<MangaBakaLocalStore>();
    builder.Services.AddSingleton(sp => new ScoreStandings(sp.GetRequiredService<MangaBakaDumpOptions>()));
    // Credits and the title-index term dictionary, both RAM-resident and both built lazily from the
    // dump. They are what answer "junji ito" and what let a misspelled title still find its series;
    // DiscoverCacheWarmJob builds them after a dump install so the cost never lands on a keystroke.
    builder.Services.AddSingleton<CatalogueIndexCache>();
    builder.Services.AddSingleton(SearchTuning.Default.Catalogue);
    builder.Services.AddSingleton<IMetadataProvider, MangaBakaProvider>();
    builder.Services.AddSingleton<CoverService>();
    builder.Services.AddSingleton<CoverFetcher>();
    builder.Services.AddSingleton<SignInMosaicService>();
    builder.Services.AddSingleton<CoverAccentCache>();
    // Seed weights derived from reading behaviour, for the seeds a user never rated. Same shape as
    // SearchTuning below: the constants live in one record so distribution/eval-reco.cs can sweep
    // them, and nothing changes them at runtime.
    //
    // TasteTuning, NOT TasteVectorTuning. They are unrelated - this one weights the seeds, the other
    // is the behavioural channel and registers with its artifact further down. Renaming the second
    // out of the way of the first once took this line with it, and nothing caught it: every test
    // constructs its services by hand, so the only symptom was that the host would not start.
    builder.Services.AddSingleton(TasteTuning.Default);
    builder.Services.AddSingleton<BehavioralTasteService>();
    // The co-recommendation graph: which series readers of a given series also read, aggregated
    // from AniList and MyAnimeList. Optional — with no artifact installed the cache hands back null
    // and the channel contributes nothing, which is the state every install starts in.
    builder.Services.AddSingleton(new RecoGraphOptions(paths.RecoGraphDbPath, paths.CacheDir));
    builder.Services.AddSingleton<RecoGraphCache>();
    builder.Services.AddSingleton(RecoGraphTuning.Default);

    // The recommender's two non-channel knobs. Registered next to the channel tunings and for the
    // same reason: distribution/eval-reco-labels.cs sweeps them, and a constant buried in the class
    // is a constant nobody measures.
    builder.Services.AddSingleton(RecommenderTuning.Default);

    // ~1 MB compressed, but on the same slow-line budget as the index download: the cost of a
    // generous timeout is a job that finishes late, the cost of a tight one is a channel that
    // never installs on a connection that would have managed it.
    builder.Services.AddHttpClient(RecoGraphInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(10);
    });
    builder.Services.AddSingleton<RecoGraphInstaller>();

    // Co-read graph: the same shape of artifact from a different crowd, installed independently.
    builder.Services.AddSingleton(new CoReadOptions(paths.CoReadDbPath, paths.CacheDir));
    builder.Services.AddSingleton<CoReadCache>();
    builder.Services.AddSingleton(CoReadTuning.Default);

    // Behavioural vectors. Registered before VectorIndexCache resolves, because the cache loads the
    // artifact as part of building the index rather than keeping a cache of its own.
    builder.Services.AddSingleton(new TasteVectorOptions(paths.TasteVectorsDbPath, paths.CacheDir));
    builder.Services.AddSingleton(TasteVectorTuning.Default);
    builder.Services.AddHttpClient(TasteVectorInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<TasteVectorInstaller>();

    // Recommendation-only feel vectors. Loaded into the vector index alongside taste vectors;
    // installing them invalidates VectorIndexCache, and absent files fall back to Arctic text.
    builder.Services.AddSingleton(new Maki.Metadata.Feel.FeelVectorOptions(paths.FeelVectorsDbPath, paths.CacheDir));
    builder.Services.AddHttpClient(Maki.Metadata.Feel.FeelVectorInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<Maki.Metadata.Feel.FeelVectorInstaller>();

    // Descriptive search profiles (search-profiles.db). Own cache so swapping never invalidates
    // VectorIndexCache; absent file degrades smoothly to synopsis + tag search.
    builder.Services.AddSingleton(
        new Maki.Metadata.SearchProfiles.SearchProfileOptions(paths.SearchProfilesDbPath, paths.CacheDir));
    builder.Services.AddHttpClient(Maki.Metadata.SearchProfiles.SearchProfileInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<Maki.Metadata.SearchProfiles.SearchProfileCache>();
    builder.Services.AddSingleton<Maki.Metadata.SearchProfiles.SearchProfileInstaller>();

    // ~16 MB compressed against the vote graph's ~1 MB, so the same generous timeout matters more
    // here: the cost of a long one is a job that finishes late, the cost of a tight one is a
    // channel that never installs on a connection that would have managed it.
    builder.Services.AddHttpClient(CoReadInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<CoReadInstaller>();

    // EASE weight table. Personal recommendations only; SemanticRecommender takes the cache and the
    // tuning as optional constructor arguments, and SimilarSeriesService passes `ease: false`.
    builder.Services.AddSingleton(new EaseOptions(paths.EaseDbPath, paths.CacheDir));
    builder.Services.AddSingleton<EaseCache>();
    builder.Services.AddSingleton(EaseTuning.Default);
    builder.Services.AddSingleton(KnownTitleTuning.Default);
    builder.Services.AddHttpClient(EaseInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<EaseInstaller>();

    // Page-share table, for the penalty on titles every reader's page gets. Personal recommendations
    // only; RecommendationService passes `common` from recommendations.pageshare.
    builder.Services.AddSingleton(new Maki.Metadata.PageShare.PageShareOptions(paths.PageShareDbPath, paths.CacheDir));
    builder.Services.AddSingleton<Maki.Metadata.PageShare.PageShareCache>();
    builder.Services.AddHttpClient(Maki.Metadata.PageShare.PageShareInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(5);
    });
    builder.Services.AddSingleton<Maki.Metadata.PageShare.PageShareInstaller>();
    // The feel engine's table, on its own tag so installs that predate feel vectors never take it.
    builder.Services.AddSingleton(sp =>
    {
        var feelOptions = new Maki.Metadata.PageShare.PageShareOptions(paths.PageShareFeelDbPath, paths.CacheDir, Feel: true);
        var feelCache = new Maki.Metadata.PageShare.PageShareCache(
            feelOptions, sp.GetRequiredService<ILogger<Maki.Metadata.PageShare.PageShareCache>>());
        return new Maki.Metadata.PageShare.FeelPageShare(
            feelCache,
            new Maki.Metadata.PageShare.PageShareInstaller(
                sp.GetRequiredService<IHttpClientFactory>(), feelOptions, feelCache,
                sp.GetRequiredService<IAppSettings>(),
                sp.GetRequiredService<ILogger<Maki.Metadata.PageShare.PageShareInstaller>>()));
    });

    // Personal-shelf ranker: a small tree model and the page-share table built from its pages, in one
    // file so they always arrive together. Whole-shelf requests only; without it they keep the blend.
    builder.Services.AddSingleton(new Maki.Metadata.Ranking.RankerOptions(paths.RankerDbPath, paths.CacheDir));
    builder.Services.AddSingleton<Maki.Metadata.Ranking.RankerCache>();
    builder.Services.AddHttpClient(Maki.Metadata.Ranking.RankerInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(5);
    });
    builder.Services.AddSingleton<Maki.Metadata.Ranking.RankerInstaller>();

    // Reader cohorts. Its own cache rather than a layer inside VectorIndexCache, because nothing
    // here is scanned per catalogue row: placement is one lookup per series the reader finished.
    // That is what lets the file be swapped under a running process without invalidating the index.
    builder.Services.AddSingleton(new ReaderCohortOptions(paths.ReaderCohortsDbPath, paths.CacheDir));
    builder.Services.AddSingleton(ReaderCohortTuning.Default);
    builder.Services.AddSingleton<ReaderCohortCache>();
    builder.Services.AddHttpClient(ReaderCohortInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<ReaderCohortInstaller>();

    builder.Services.AddSingleton<SeedWeightService>();
    builder.Services.AddScoped<RecommendationFeedbackService>();
    builder.Services.AddHostedService<RecommendationFeedbackPruneService>();
    builder.Services.AddSingleton<RecommendationService>();
    builder.Services.AddSingleton<RecentActivityRailService>();
    builder.Services.AddSingleton<SideInterestRailService>();
    builder.Services.AddSingleton<DiscoverWeeklyService>();
    builder.Services.AddSingleton<ReaderCohortService>();
    builder.Services.AddSingleton<ReaderCohortRailService>();
    builder.Services.AddSingleton<TasteProfileService>();
    builder.Services.AddSingleton<TasteInsightsService>();
    builder.Services.AddSingleton<TasteAvoidanceService>();
    builder.Services.AddSingleton<ReadingBehaviourService>();
    builder.Services.AddSingleton<SimilarSeriesService>();
    builder.Services.AddSingleton<RabbitHoleService>();
    builder.Services.AddSingleton<DiscoverService>();
    builder.Services.AddSingleton<SemanticSearchState>();
    builder.Services.AddScoped<HiddenContentService>();
    builder.Services.AddScoped<ShortlistService>();
    builder.Services.AddSingleton<ShortlistMergeService>();
    builder.Services.AddScoped<CustomRailService>();

    // Semantic recommendations: a local ONNX embedding model (~110 MB, downloaded on first
    // use) turns each series' description into a vector so Discover can match on "feel", not
    // just shared genre labels. The one-time index pass runs as a background job.
    builder.Services.AddHttpClient(EmbeddingModelStore.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    // The model is a user setting (base default, or "off"). Resolved lazily so the setting is read
    // after the DB is migrated; EmbeddingModelSwitcher then mutates it live.
    builder.Services.AddSingleton(sp =>
    {
        var settings = sp.GetRequiredService<Maki.Core.Configuration.IAppSettings>();
        var kind = settings.GetAsync(SettingKeys.RecommendationsEmbeddingModel).GetAwaiter().GetResult();
        // "large" was retired as a selectable model; migrate any account still on it to base.
        if (string.Equals(kind, "large", StringComparison.OrdinalIgnoreCase))
        {
            kind = "base";
            settings.SetAsync(SettingKeys.RecommendationsEmbeddingModel, kind).GetAwaiter().GetResult();
        }
        return new EmbeddingOptions(
            paths.ModelsDir, paths.EmbeddingsDbPath, paths.CacheDir, EmbeddingModelProfile.Resolve(kind))
        {
            Enabled = !EmbeddingModelProfile.IsOff(kind),
        };
    });
    builder.Services.AddSingleton<EmbeddingModelStore>();
    builder.Services.AddSingleton<TextEmbedder>();
    builder.Services.AddSingleton<EmbeddingStore>();
    builder.Services.AddSingleton<EmbeddingIndexStatus>();
    builder.Services.AddSingleton<SeriesEmbeddingIndexer>();
    builder.Services.AddSingleton<SemanticRecommender>();

    // Natural-language Discover search reads the same vectors, but per keystroke rather than per
    // background job, so it holds the index in memory (int8-quantized) instead of re-reading the
    // BLOBs. Built lazily on the first search; dropped after each indexing pass.
    builder.Services.AddSingleton<VectorIndexCache>();
    // Reads the GC, the process and the kernel's cgroup accounting for GET system/memory. Holds
    // no state of its own; a singleton only because everything it inspects is one.
    builder.Services.AddSingleton<MemoryDiagnostics>();
    builder.Services.AddSingleton<AppIdleActivity>();
    builder.Services.AddSingleton<BackgroundWorkProbe>();
    builder.Services.AddSingleton<CoreIdleCleanup>();
    builder.Services.AddHostedService<StartupIdleTrimService>();
    builder.Services.AddSingleton<ProcessCpuSampler>();
    builder.Services.AddScoped<HealthRunningWork>();
    builder.Services.AddSingleton<Maki.Api.Jobs.ArtifactBuildGate>();
    // Channel weights and floors live in one record so distribution/eval-search.cs can sweep them
    // against the labelled query set; nothing changes them at runtime.
    builder.Services.AddSingleton(SearchTuning.Default);
    builder.Services.AddSingleton<SemanticSearcher>();
    builder.Services.AddSingleton(new Maki.Metadata.SearchProfiles.RerankerOptions(paths.ModelsDir));
    builder.Services.AddHttpClient(Maki.Metadata.SearchProfiles.CrossEncoderReranker.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(15);
    });
    builder.Services.AddSingleton<Maki.Metadata.SearchProfiles.CrossEncoderReranker>();
    builder.Services.AddSingleton<Maki.Metadata.SearchProfiles.SynopsisIndex>();
    builder.Services.AddSingleton<ISimilarSeries>(sp => sp.GetRequiredService<SimilarSeriesService>());
    builder.Services.AddSingleton<DescriptiveSearcher>();

    // The published index is ~70 MB compressed; give it room to arrive on a slow line.
    builder.Services.AddHttpClient(PrebuiltIndexInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<PrebuiltIndexInstaller>();

    // Models are 1 to 20 MB each, but the line may be slow.
    builder.Services.AddHttpClient(Maki.Api.Services.Upscaling.UpscaleModelStore.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });

    // Intel's GPU runtime: four packages from Intel's GitHub releases, about 112 MB. Not a source.
    builder.Services.AddHttpClient(Maki.Api.Services.Upscaling.GpuRuntime.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });

    // Live model switching: swaps the active model (and downloads its files + index) without a
    // restart, mutating the shared EmbeddingOptions.Model the services above read.
    builder.Services.AddSingleton<EmbeddingModelSwitcher>();

    // MangaDex API: global limit is ~5 req/s per IP. Page image hosts
    // (at-home CDN nodes) are separate and get their own client below.
    var mangaDexLimiter = RateLimitingHandler.TokenBucket(4, TimeSpan.FromSeconds(1), burst: 4);
    builder.Services.AddHttpClient(MangaDexSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.mangadex.org/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
        })
        .ForSource("mangadex")
        .RateLimited(mangaDexLimiter, TimeSpan.FromSeconds(30));

    // Page and image clients fetch URLs the scraped site chose, so they may only reach public
    // addresses (SSRF). Never give this handler to FlareSolverr, Kavita, the download client or the indexer.
    builder.Services.AddHttpClient(PageDownloader.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
            client.Timeout = TimeSpan.FromMinutes(2);
        })
        // Shared by every source: PageDownloader tags each chapter's requests with that source's route.
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        // One 5xx or reset on a page of a 200-page chapter should cost a second try, not the chapter.
        // It leaves 429 and 503 alone, which PageDownloader turns into the source's cooldown.
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    // Scraped sites get a conservative 1 req/s each; a real browser UA avoids
    // trivial bot filtering on plain-HTML sites.
    const string browserUa = BrowserUserAgent.Value;
    foreach (var (name, baseUrl, source) in new[]
             {
                 (MangaPillSource.HttpClientName, "https://mangapill.com/", "mangapill"),
                 // MangaKatana — SSR-rendered, no Cloudflare.
                 (MangaKatanaSource.HttpClientName, "https://mangakatana.com/", "mangakatana"),
                 // GigaViewer sites (Hatena's white-label viewer, plain nginx/CloudFront, no
                 // challenge). Page images go through their own client below.
                 ($"source-{GigaViewerSites.ShonenJumpPlus.Name}", $"{GigaViewerSites.ShonenJumpPlus.BaseUrl}/", GigaViewerSites.ShonenJumpPlus.Name),
                 ($"source-{GigaViewerSites.ComicDays.Name}", $"{GigaViewerSites.ComicDays.BaseUrl}/", GigaViewerSites.ComicDays.Name),
                 ($"source-{GigaViewerSites.SundayWebry.Name}", $"{GigaViewerSites.SundayWebry.BaseUrl}/", GigaViewerSites.SundayWebry.Name),
                 ($"source-{GigaViewerSites.Magcomi.Name}", $"{GigaViewerSites.Magcomi.BaseUrl}/", GigaViewerSites.Magcomi.Name),
                 ($"source-{GigaViewerSites.TonarinoYj.Name}", $"{GigaViewerSites.TonarinoYj.BaseUrl}/", GigaViewerSites.TonarinoYj.Name),
                 ($"source-{GigaViewerSites.ComicZenon.Name}", $"{GigaViewerSites.ComicZenon.BaseUrl}/", GigaViewerSites.ComicZenon.Name),
                 ($"source-{GigaViewerSites.KurageBunch.Name}", $"{GigaViewerSites.KurageBunch.BaseUrl}/", GigaViewerSites.KurageBunch.Name),
                 // Dynasty Scans — plain nginx, no Cloudflare.
                 (DynastySource.HttpClientName, "https://dynasty-scans.com/", "dynasty"),
                 // ManhwaWeb: separate JSON API host, no Cloudflare in front of it.
                 (ManhwaWebSource.HttpClientName, ManhwaWebSource.ApiUrl + "/", "manhwaweb"),
                 (MangaDeniziSource.HttpClientName, "https://mangadenizi.net", "mangadenizi"),
                 (ComicWalkerSource.HttpClientName, "https://comic-walker.com/", "comicwalker")
             })
    {
        var limiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
        builder.Services.AddHttpClient(name, client =>
            {
                client.BaseAddress = new Uri(baseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            })
            .ForSource(source)
            .RateLimited(limiter, TimeSpan.FromSeconds(30));
    }

    // Madokami: HTML pages through the usual 1 req/s client; archives through a second client on the
    // same limiter that streams the body (RateLimited buffers it under a 30 s deadline), bounded by
    // a headers deadline here and an idle deadline in the source.
    var madokamiLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(MadokamiSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://manga.madokami.al/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource(MadokamiSource.SourceName)
        .RateLimited(madokamiLimiter, TimeSpan.FromSeconds(30));
    builder.Services.AddHttpClient(MadokamiSource.ArchiveHttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://manga.madokami.al/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        .ForSource(MadokamiSource.SourceName)
        .AddHttpMessageHandler(() => new RequestTimeoutHandler(RateLimitedHttpClientExtensions.QueueTimeout))
        .AddHttpMessageHandler(() => new RateLimitingHandler(madokamiLimiter))
        .AddHttpMessageHandler(() => new RequestTimeoutHandler(TimeSpan.FromSeconds(60)))
        .AddHttpMessageHandler(() => new RateLimitDetectingHandler());
    builder.Services.AddHttpClient(MadokamiSource.ReaderHttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://manga.madokami.al/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource(MadokamiSource.SourceName, proxy =>
        {
            var handler = PublicAddressGuard.CreateManualRedirectHandler(proxy);
            handler.UseCookies = false;
            return handler;
        })
        .RateLimited(madokamiLimiter, TimeSpan.FromSeconds(30));

    // MangaDenizi fetches its scrambled page images through this client (absolute URLs, so no
    // BaseAddress), at the same 1 req/s as its API client.
    var mangaDeniziImageLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(MangaDeniziSource.ImageHttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource("mangadenizi", PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .RateLimited(mangaDeniziImageLimiter, TimeSpan.FromSeconds(30));

    // GigaViewer page images: fetched and descrambled one at a time inside GetPagesAsync
    // (Data hatch), so a slightly higher rate than the 1 req/s HTML clients is fine. One client per
    // site so each carries its site's proxy route; the limiter is still shared by all of them.
    var gigaViewerImageLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 4);
    foreach (var site in GigaViewerSites.All)
    {
        builder.Services.AddHttpClient(GigaViewerSource.ImageClientNameFor(site), client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            })
            .ForSource(site.Name, PublicAddressGuard.CreateManualRedirectHandler)
            .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
            .RateLimited(gigaViewerImageLimiter, TimeSpan.FromSeconds(30));
    }

    // Shinigami: the website (numbered subdomain) is Cloudflare-challenged, but its JSON API
    // (api.shngm.io) answers plain HTTP with no challenge, so this client's base address is the
    // API host, not BaseUrl. Both are separately env-overridable since the site's leading number
    // rotates independently of the API host.
    var shinigamiApiUrl = Environment.GetEnvironmentVariable("MAKI_SOURCE_SHINIGAMI_APIURL")?.TrimEnd('/')
        ?? "https://api.shngm.io";
    var shinigamiLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(ShinigamiSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri($"{shinigamiApiUrl}/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        })
        .ForSource("shinigami")
        .RateLimited(shinigamiLimiter, TimeSpan.FromSeconds(30));

    var topManhuaLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(TopManhuaSource.HttpClientName, client =>
    {
        client.BaseAddress = new Uri("https://www.topmanhua.fan/");
        client.DefaultRequestHeaders.Referrer = new Uri("https://www.topmanhua.fan/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
    })
    .ForSource("topmanhua")
    .RateLimited(topManhuaLimiter, TimeSpan.FromSeconds(30));

    // WEBTOON — plain HTML. Episode lists page 10 at a time with no bulk endpoint, so a
    // long series is dozens of requests; 2/s keeps a full chapter sync tolerable. The
    // consent/age cookies are what the site's own gate sets, and without them mature
    // titles serve an interstitial instead of the episode list.
    var webtoonsLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 4);
    builder.Services.AddHttpClient(WebtoonsSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://www.webtoons.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://www.webtoons.com/");
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Cookie", "needGDPR=false; needCCPA=false; needCOPPA=false; ageGatePass=true");
        })
        .ForSource("webtoons")
        .RateLimited(webtoonsLimiter, TimeSpan.FromSeconds(30));

    // TCB Scans — plain HTML, English-only; wants a Referer on every request.
    // The domain rotates on DMCA takedowns, so MAKI_SOURCE_TCBSCANS_BASEURL overrides it.
    var tcbLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    var tcbBaseUrl = TCBScansSource.DefaultBaseUrl(Environment.GetEnvironmentVariable("MAKI_SOURCE_TCBSCANS_BASEURL")) + "/";
    builder.Services.AddHttpClient(TCBScansSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(tcbBaseUrl);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri(tcbBaseUrl);
        })
        .ForSource("tcbscans")
        .RateLimited(tcbLimiter, TimeSpan.FromSeconds(30));

    // Asura Scans — JSON API; the API checks Origin/Referer against the site.
    var asuraLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(AsuraSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.asurascans.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://asurascans.com");
            client.DefaultRequestHeaders.Referrer = new Uri("https://asurascans.com/");
        })
        .ForSource("asura")
        .RateLimited(asuraLimiter, TimeSpan.FromSeconds(30));

    // MangaTaro: WordPress with its own JSON endpoints; they answer XHR-style requests from the site.
    var mangaTaroLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(MangaTaroSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://mangataro.org/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://mangataro.org");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            client.DefaultRequestHeaders.Referrer = new Uri("https://mangataro.org/");
        })
        .ForSource("mangataro")
        .RateLimited(mangaTaroLimiter, TimeSpan.FromSeconds(30));

    // Voyce.me: official webcomics over a public Hasura GraphQL endpoint (POST only).
    var voyceMeLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(VoyceMeSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://hasura.voyce.me/v1/graphql");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.voyce.me");
            client.DefaultRequestHeaders.Referrer = new Uri("https://www.voyce.me/");
        })
        .ForSource("voyceme")
        .RateLimited(voyceMeLimiter, TimeSpan.FromSeconds(30));

    // Tapas: HTML pages plus a JSON episodes endpoint. The birth date cookies pass the age gate
    // on mature episodes, as Webtoons' ageGatePass does. Redirects are followed by the guard hop by
    // hop and only within tapas.io, so the cookie never leaves the site or reaches a private address.
    var tapasLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(TapasSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://tapas.io/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://tapas.io/");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "birthDate=1990-01-01; adjustedBirthDate=1990-01-01");
        })
        .ForSource("tapas", PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new SameSiteRedirectHandler())
        .RateLimited(tapasLimiter, TimeSpan.FromSeconds(30));

    // Sen Manga — Japanese raw scans; a client-rendered SPA whose own JSON API is called directly.
    var senMangaLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(SenMangaSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://raw.senmanga.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://raw.senmanga.com/");
        })
        .ForSource("senmanga")
        .RateLimited(senMangaLimiter, TimeSpan.FromSeconds(30));

    // Baozi Manhua — Simplified Chinese manhua, plain SSR/AMP HTML, no Cloudflare.
    var baoziLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(BaoziManhuaSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://cn.baozimh.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://cn.baozimh.com/");
        })
        .ForSource("baozimanhua")
        .RateLimited(baoziLimiter, TimeSpan.FromSeconds(30));

    // Manga Livre, Brazilian Portuguese, WordPress/Madara search with a customised chapter markup, no Cloudflare.
    var mangaLivreLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(MangaLivreSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://mangalivre.to/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://mangalivre.to/");
        })
        .ForSource("mangalivre")
        .RateLimited(mangaLivreLimiter, TimeSpan.FromSeconds(30));

    // Naver Webtoon — official Korean platform, plain JSON API for search/detail/chapters,
    // plain HTML for pages. The chapter list pages 20 at a time, so a long-running title costs
    // dozens of requests; matches the Webtoons numbers.
    var naverWebtoonLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 4);
    builder.Services.AddHttpClient(NaverWebtoonSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://comic.naver.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource("naverwebtoon")
        .RateLimited(naverWebtoonLimiter, TimeSpan.FromSeconds(30));

    // Atsumaru — JSON API behind the site's own origin (/api), no challenge to solve. Its
    // search index is Typesense and answers straight from this client too.
    var atsumaruLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(AtsumaruSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://atsu.moe/api/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://atsu.moe/");
        })
        .ForSource("atsumaru")
        .RateLimited(atsumaruLimiter, TimeSpan.FromSeconds(30));

    // MANGA Plus — the protobuf API the site's own SPA calls (?format=json now 403s at the
    // edge). Without a SESSION-TOKEN header it answers 200 with an "Account Banned" popup; the
    // site generates a UUID client-side and keeps it in localStorage, so one random per-process
    // value is enough. Bans datacenter IPs.
    var mangaPlusToken = Guid.NewGuid().ToString();
    var mangaPlusLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 3);
    builder.Services.AddHttpClient(MangaPlusSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://jumpg-webapi.tokyo-cdn.com/api/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.TryAddWithoutValidation("SESSION-TOKEN", mangaPlusToken);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://mangaplus.shueisha.co.jp");
            client.DefaultRequestHeaders.Referrer = new Uri("https://mangaplus.shueisha.co.jp/");
        })
        .ForSource("mangaplus")
        .RateLimited(mangaPlusLimiter, TimeSpan.FromSeconds(60));

    // MangaLib (LibGroup): JSON API behind DDoS-Guard, not Cloudflare; answers a plain client
    // 200 as long as every request carries a mangalib Referer (403 without it). The API host
    // rotates (Keiyoushi exposes a picker), so MAKI_SOURCE_MANGALIB_APIURL overrides the default.
    var mangaLibApiUrl = (Environment.GetEnvironmentVariable("MAKI_SOURCE_MANGALIB_APIURL") ?? "https://api.cdnlibs.org").TrimEnd('/');
    var mangaLibLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(MangaLibSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri($"{mangaLibApiUrl}/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri("https://mangalib.me/");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Site-Id", "1");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        })
        .ForSource("mangalib")
        .RateLimited(mangaLibLimiter, TimeSpan.FromSeconds(30));

    // Manhuagui — Simplified Chinese manhua/manga aggregator, plain HTTP, no Cloudflare. Bans IPs
    // on bulk reads, hence a standalone, stricter-than-usual limiter (1 req/2s) rather than a slot
    // in the standard batch. Every response is gzip-compressed regardless of what Accept-Encoding
    // asked for, which the default primary handler's AutomaticDecompression covers. isAdult=1 is the
    // cookie Keiyoushi sends for audited/R18 titles; harmless on everything else, unverified whether
    // it's load-bearing here.
    var manhuaguiBaseUrl = (Environment.GetEnvironmentVariable("MAKI_SOURCE_MANHUAGUI_BASEURL")?.TrimEnd('/')
        ?? "https://www.manhuagui.com") + "/";
    var manhuaguiLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(2), burst: 1);
    builder.Services.AddHttpClient(ManhuaguiSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(manhuaguiBaseUrl);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.DefaultRequestHeaders.Referrer = new Uri(manhuaguiBaseUrl);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "isAdult=1");
        })
        .ForSource("manhuagui")
        .RateLimited(manhuaguiLimiter, TimeSpan.FromSeconds(30));

    // Manga-Tube, plain JSON API, but every request (API included) is first answered with a
    // home-grown arithmetic challenge unless it carries a valid __mtbpass cookie, and that pass
    // is bound to the User-Agent that solved it. UseCookies is off so the manual Cookie header
    // MangaTubeSession attaches is the only one sent; the framework's own CookieContainer would
    // otherwise merge with it unpredictably across the handler rotations IHttpClientFactory does.
    var mangaTubeLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(MangaTubeSource.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://manga-tube.me/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource("mangatube", proxy => new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            Proxy = proxy is null ? null : new WebProxy(proxy),
            UseProxy = true,
        })
        .RateLimited(mangaTubeLimiter, TimeSpan.FromSeconds(30));

    var challengeLimiters = new HostRateLimiters(() => RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2));
    builder.Services.AddHttpClient(ChallengeAwareFetcher.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        // The source-bound fetchers put their source's route on every request (IHtmlFetcher.For).
        .RoutesByProxy()
        // 429 only: Cloudflare answers challenges with 503, and ChallengeAwareFetcher must still
        // see that itself to hand off to FlareSolverr.
        .RateLimited(() => new PerHostRateLimitingHandler(challengeLimiters), TimeSpan.FromSeconds(30), treat503AsRateLimit: false);

    // Custom sources fetch hosts an admin typed, so unlike the shared challenge client above these
    // two only connect to public addresses (checked at connect time, redirects included). Spacing is
    // per source (CustomSourceThrottle), not per host here, and covers page images too.
    builder.Services.AddHttpClient(CustomSourceFetcher.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes;
        })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new SameSiteRedirectHandler())
        .AddHttpMessageHandler(() => new RateLimitDetectingHandler(treat503AsRateLimit: false));
    builder.Services.AddHttpClient(CustomSourceFetcher.RepositoryHttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes;
        })
        .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true));
    builder.Services.AddHttpClient(CustomSource.PagesHttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
            client.Timeout = TimeSpan.FromMinutes(2);
            client.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    builder.Services.AddHttpClient(FlareSolverrClient.HttpClientName, client =>
        client.Timeout = TimeSpan.FromSeconds(90)); // FS solves can take a while

    // CuuTruyen: the API side goes through IHtmlFetcher, but page bytes are
    // binary and need unscrambling before they reach the downloader, so this client fetches raw
    // images only. No BaseAddress: URLs already point at whichever storage-* host the page rewrite
    // picked. ~1 MB pages, so a longer timeout than the plain-HTML sources above.
    var cuuTruyenLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 4);
    builder.Services.AddHttpClient(CuuTruyenSource.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource("cuutruyen", PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .RateLimited(cuuTruyenLimiter, TimeSpan.FromSeconds(60));

    // Taiyo: no BaseAddress, since the source calls three hosts with absolute URLs
    // (taiyo.moe for tRPC, meilisearch.taiyo.moe for search, cdn.taiyo.moe for images).
    var taiyoLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    builder.Services.AddHttpClient(TaiyoSource.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(browserUa);
        })
        .ForSource("taiyo", PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .RateLimited(taiyoLimiter, TimeSpan.FromSeconds(30));

    builder.Services.AddSingleton<SettingsService>();
    builder.Services.AddSingleton<IAppSettings>(sp => sp.GetRequiredService<SettingsService>());

    // Per-user settings come in two shapes: scoped "mine" for controllers, and a singleton
    // "anybody's" for the background paths that walk several users (the scrobble tick) and for the
    // trackers, which need one user's Kitsu credentials or MangaBaka token.
    builder.Services.AddScoped<IUserSettings, UserSettingsService>();
    builder.Services.AddSingleton<IUserSettingsStore, UserSettingsStoreService>();

    // Localization. Catalogs and the ICU formatter are immutable and shared; only the per-request
    // language and the localizer that reads it are scoped.
    //
    // Note what is NOT here: UseRequestLocalization, and any call that sets CurrentUICulture or
    // CurrentCulture. That middleware sets both, and about thirty places in this codebase parse
    // chapter numbers, file sizes and dates with InvariantCulture on purpose. An ambient German or
    // Turkish culture reinterpreting "12.5" would not fail a build and would reach the filesystem.
    // The language travels as ordinary scoped state that only the localizer reads. See IRequestLocale.
    builder.Services.AddSingleton<ServerCatalogs>();
    builder.Services.AddSingleton<IMessageFormatter>(_ => new MessageFormatter(useCache: true));
    builder.Services.AddSingleton<IUserLocaleResolver, UserLocaleResolver>();
    builder.Services.AddScoped<RequestLocaleContext>();
    builder.Services.AddScoped<IRequestLocale>(sp => sp.GetRequiredService<RequestLocaleContext>());
    builder.Services.AddSingleton<IMessageCatalog, MessageCatalog>();
    builder.Services.AddScoped<ILocalizer, Localizer>();
    // Scoped rather than singleton because it renders through the scoped ILocalizer. Both the read
    // path and the raise path resolve it from whatever scope they are already holding.
    builder.Services.AddScoped<InboxRenderer>();

    builder.Services.AddSingleton<KavitaUserResolver>();
    builder.Services.AddSingleton<SourceProxyResolver>();
    builder.Services.AddSingleton<ISourceProxyResolver>(sp => sp.GetRequiredService<SourceProxyResolver>());
    builder.Services.AddSingleton<FlareSolverrClient>();
    builder.Services.AddSingleton<ChallengeAwareFetcher>();
    // Sources that only need "fetch this URL past Cloudflare" take the interface, so their parsers
    // stay testable without FlareSolverr and settings in the way.
    builder.Services.AddSingleton<IHtmlFetcher>(sp => sp.GetRequiredService<ChallengeAwareFetcher>());

    // The headless shell is a ~110 MB zip; give it room to arrive on a slow line.
    builder.Services.AddHttpClient(BrowserInstaller.HttpClientName, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromMinutes(30);
    });
    builder.Services.AddSingleton<BrowserInstaller>();
    builder.Services.AddSingleton(sp => new HeadlessBrowserLauncher(sp.GetRequiredService<BrowserInstaller>())
    {
        ReleaseOthersIdleFor = Maki.Api.Jobs.BrowserIdleShutdownJob.Resolve(
            Environment.GetEnvironmentVariable(Maki.Api.Jobs.BrowserIdleShutdownJob.IdleMinutesVariable)) > 0
            ? HeadlessBrowserLauncher.DefaultReleaseOthersIdleFor
            : null,
    });
    builder.Services.AddSingleton<MangaFireBrowser>();
    builder.Services.AddSingleton(sp => new TopManhuaImageBrowser(
        sp.GetRequiredService<ChallengeAwareFetcher>(),
        sp.GetRequiredService<HeadlessBrowserLauncher>(),
        sp.GetRequiredService<ILogger<TopManhuaImageBrowser>>(),
        Path.Combine(sp.GetRequiredService<AppPaths>().DownloadCacheDir, "topmanhua")));
    // Both of the above, again, as the seam BrowserIdleShutdownJob closes them through. Resolved
    // from the concrete singletons rather than registered twice, or the job would be shutting down
    // a second browser nobody scrapes with.
    builder.Services.AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<MangaFireBrowser>());
    builder.Services.AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<TopManhuaImageBrowser>());
    builder.Services.AddSingleton<ISource, MangaDexSource>();
    builder.Services.AddSingleton<ISource, TCBScansSource>();
    builder.Services.AddSingleton<ISource, AsuraSource>();
    builder.Services.AddSingleton<ISource, WebtoonsSource>();
    builder.Services.AddSingleton<ISource, FlameComicsSource>();
    builder.Services.AddSingleton<ISource, MangaPlusSource>();
    builder.Services.AddSingleton<ISource, MangaFireSource>();
    builder.Services.AddSingleton<ISource, MangaPillSource>();
    builder.Services.AddSingleton<ISource, WeebCentralSource>();
    builder.Services.AddSingleton<MadokamiSource>(sp => new MadokamiSource(
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<IAppSettings>(),
        sp.GetRequiredService<ILogger<MadokamiSource>>(),
        Path.Combine(sp.GetRequiredService<AppPaths>().DownloadCacheDir, "madokami")));
    builder.Services.AddSingleton<ISource>(sp => sp.GetRequiredService<MadokamiSource>());
    builder.Services.AddSingleton<ISource, MangaKatanaSource>();
    builder.Services.AddSingleton<ISource, MangakakalotSource>();
    builder.Services.AddSingleton<ISource, TopManhuaSource>();
    builder.Services.AddSingleton<ISource, AtsumaruSource>();
    builder.Services.AddSingleton<ISource, SenMangaSource>();
    builder.Services.AddSingleton<ISource, BaoziManhuaSource>();
    builder.Services.AddSingleton<ISource, MangaLivreSource>();
    builder.Services.AddSingleton<ISource, ShonenJumpPlusSource>();
    builder.Services.AddSingleton<ISource, ComicDaysSource>();
    builder.Services.AddSingleton<ISource, SundayWebrySource>();
    builder.Services.AddSingleton<ISource, MagcomiSource>();
    builder.Services.AddSingleton<ISource, TonarinoYjSource>();
    builder.Services.AddSingleton<ISource, ComicZenonSource>();
    builder.Services.AddSingleton<ISource, KurageBunchSource>();
    builder.Services.AddSingleton<ISource, ToonilySource>();
    builder.Services.AddSingleton<ISource, MangaLibSource>();
    builder.Services.AddSingleton<ISource, DynastySource>();
    builder.Services.AddSingleton<ISource, AnimeSamaSource>();
    builder.Services.AddSingleton<ISource, ManhwaWebSource>();
    builder.Services.AddSingleton<ISource, OlympusSource>();
    builder.Services.AddSingleton<ISource, ShinigamiSource>();
    builder.Services.AddSingleton<ISource, Manhwa18NetSource>();
    builder.Services.AddSingleton<ISource, CuuTruyenSource>();
    builder.Services.AddSingleton<ISource, MangaWorldSource>();
    builder.Services.AddSingleton<ISource, NaverWebtoonSource>();
    builder.Services.AddSingleton<ISource, ManhuaguiSource>();
    builder.Services.AddSingleton<ISource, MangaTubeSource>();
    builder.Services.AddSingleton<ISource, MangaDeniziSource>();
    builder.Services.AddSingleton<ISource, TaiyoSource>();
    builder.Services.AddSingleton<ISource, ComicWalkerSource>();
    builder.Services.AddSingleton<ISource, RawkumaSource>();
    builder.Services.AddSingleton<ISource, TeamXSource>();
    builder.Services.AddSingleton<ISource, MangaTaroSource>();
    builder.Services.AddSingleton<ISource, VoyceMeSource>();
    builder.Services.AddSingleton<ISource, TapasSource>();

    // Suwayomi: optional, inert until a URL is set. Its clients skip PublicAddressGuard because the
    // server is on the LAN; SuwayomiOriginHandler pins them to the configured origin instead, and
    // redirects are refused rather than followed so that check holds past the first hop. API and
    // images get separate limits so a chapter download never queues a search or the health probe.
    builder.Services.AddSingleton<SuwayomiSettings>();
    builder.Services.AddSingleton<SuwayomiTokenStore>();
    builder.Services.AddSingleton<SuwayomiClient>();
    builder.Services.AddSingleton<SuwayomiMangaIdCache>();
    builder.Services.AddSingleton(_ => new SuwayomiConnectionTester());
    builder.Services.AddSingleton<ISourceProvider, SuwayomiSourceProvider>();

    builder.Services.AddSingleton<CustomSourceFetcher>();
    builder.Services.AddSingleton<CustomSourceThrottle>();
    builder.Services.AddSingleton<CustomSourceStore>();
    builder.Services.AddSingleton<CustomSourceFactory>();
    builder.Services.AddSingleton<ISourceProvider, CustomSourceProvider>();
    builder.Services.AddScoped<CustomSourceService>();
    builder.Services.AddSingleton<CustomSourceProbe>();
    builder.Services.AddSingleton<SourceProxyTester>();
    builder.Services.AddSingleton<CustomRepositoryStore>();
    builder.Services.AddSingleton<CustomRepositoryClient>();
    builder.Services.AddScoped<CustomRepositoryService>();
    AddSuwayomiClient(SuwayomiClient.HttpClientName, TimeSpan.FromSeconds(60), perRequest: true);
    AddSuwayomiClient(SuwayomiClient.PagesHttpClientName, TimeSpan.FromMinutes(2), perRequest: false);

    // The API client times the request itself, not its wait in the concurrency queue: a bulk refresh
    // queues dozens of calls behind four permits, and the client-wide timeout would fail the tail of
    // them as "Search failed" without Suwayomi ever being slow. The outer bound only caps the queue.
    void AddSuwayomiClient(string name, TimeSpan timeout, bool perRequest)
    {
        var limiter = new System.Threading.RateLimiting.ConcurrencyLimiter(
            new System.Threading.RateLimiting.ConcurrencyLimiterOptions
            {
                PermitLimit = 4,
                QueueLimit = int.MaxValue,
                QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst
            });
        var http = builder.Services.AddHttpClient(name, client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
                client.Timeout = perRequest ? Timeout.InfiniteTimeSpan : timeout;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        if (perRequest)
        {
            http.AddHttpMessageHandler(() => new RequestTimeoutHandler(TimeSpan.FromMinutes(10)));
        }

        http.AddHttpMessageHandler(sp => new SuwayomiOriginHandler(sp.GetRequiredService<SuwayomiSettings>()))
            .AddHttpMessageHandler(sp => new SuwayomiAuthHandler(sp.GetRequiredService<SuwayomiTokenStore>()))
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler())
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
        if (perRequest)
        {
            http.AddHttpMessageHandler(() => new RequestTimeoutHandler(timeout));
        }
    }

    builder.Services.AddSingleton<SourceRegistry>();
    builder.Services.AddSingleton<SourceAvailability>();
    builder.Services.AddSingleton<PageDownloader>();
    builder.Services.AddSingleton<EventBroadcaster>();

    // Outbound notifications ("Connect"): user-defined connections fire on events. Providers
    // share one named HttpClient with a transient retry; new provider types are additive.
    builder.Services.AddHttpClient(DiscordNotificationProvider.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(15))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    // Lets Discord embeds upload the series poster with the message — a mediacover URL would be
    // unreachable from Discord's CDN on a self-hosted instance.
    builder.Services.AddSingleton<INotificationCoverStore>(sp => sp.GetRequiredService<CoverService>());
    builder.Services.AddSingleton<INotificationProvider, DiscordNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, WebhookNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, TelegramNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, NotifiarrNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, NtfyNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, GotifyNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, PushoverNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, AppriseNotificationProvider>();
    builder.Services.AddSingleton<INotificationProvider, SlackWebhookNotificationProvider>();
    builder.Services.AddSingleton<NotificationService>();

    // In-app notifications: a separate, per-user pipeline. Singletons for the same reason
    // NotificationService is one — the raise sites are jobs, hosted services and other singletons.
    builder.Services.AddSingleton<InboxAudienceResolver>();
    builder.Services.AddSingleton<InboxService>();

    // Web Push rides the inbox: one bounded queue and one consumer, so a raise never waits on a push
    // service. The endpoint is a URL a browser supplied, so connections are held to public addresses.
    builder.Services.AddSingleton<WebPushKeys>();
    builder.Services.AddSingleton<WebPushSender>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WebPushSender>());
    builder.Services.AddHttpClient(WebPushSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler);
    builder.Services.AddSingleton<AccountSecurityAlerts>();
    builder.Services.AddSingleton<FollowedCreatorReleaseService>();
    builder.Services.AddSingleton<RelatedWorkWatchService>();
    builder.Services.AddSingleton<ReadingStatusAutoService>();

    builder.Services.AddHttpClient(UpdateCheckService.HttpClientName, client =>
    {
        client.BaseAddress = new Uri("https://api.github.com/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.Timeout = TimeSpan.FromSeconds(15);
    });
    builder.Services.AddHttpClient(UpdateCheckService.ReleasePageClientName, client =>
    {
        client.BaseAddress = new Uri("https://github.com/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/OrbitMPGH/Maki)");
        client.Timeout = TimeSpan.FromSeconds(15);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<UpdateCheckService>();
    builder.Services.AddSingleton<HostRestarter>();
    if (DesktopParentWatcher.Applies)
        builder.Services.AddHostedService<DesktopParentWatcher>();
    builder.Services.AddSingleton<HealthState>();
    builder.Services.AddScoped<HealthCheckService>();
    builder.Services.AddScoped<HealthMonitor>();
    builder.Services.AddScoped<ConnectionTestStore>();
    builder.Services.AddSingleton<HealthSourceRecovery>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<HealthSourceRecovery>());
    builder.Services.AddScoped<HealthScanService>();
    builder.Services.AddScoped<HealthMatchService>();
    builder.Services.AddScoped<HealthOperationService>();
    builder.Services.AddScoped<ChapterFileDeletion>();
    builder.Services.AddScoped<RecycleBinService>();
    builder.Services.AddSingleton<RecycleBinMover>();
    builder.Services.AddScoped<ReadFileCleanupService>();
    builder.Services.AddHostedService<HealthWorker>();

    builder.Services.AddSingleton(TimeProvider.System);
    // Singleton on purpose: the point is that every concurrent resolve for one series shares a
    // single chapter listing. A scoped one would be per-request and cache nothing across a batch.
    builder.Services.AddSingleton<SourceChapterListCache>();
    builder.Services.AddSingleton<SourceExternalIdCache>();
    builder.Services.AddSingleton<SourceMatchSearchCache>();
    builder.Services.AddSingleton<SourceOrderService>();
    builder.Services.AddSingleton<SourceScoutService>();
    builder.Services.AddSingleton<UpgradeScanTracker>();
    builder.Services.AddSingleton<ChapterSourceResolver>();
    builder.Services.AddSingleton<DownloadPauseService>();
    builder.Services.AddSingleton(sp => new DownloadDiskHold(
        sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<DownloadDiskHold>>()));
    builder.Services.AddSingleton<DownloadQueueEta>();
    builder.Services.AddSingleton<DownloadQueueService>();
    builder.Services.AddSingleton<IDownloadQueueLiveness, DownloadQueueLiveness>();
    builder.Services.AddSingleton<DownloadBatchNotifier>();
    builder.Services.AddSingleton<RemovedQueueRows>();
    builder.Services.AddSingleton<IDownloadCooldown>(sp => sp.GetRequiredService<DownloadQueueService>());
    builder.Services.AddSingleton<ChapterListingSchedule>();
    builder.Services.AddScoped<ChapterSyncService>();
    builder.Services.AddScoped<ReleaseOutlookService>();
    builder.Services.AddScoped<ChapterFoldPreviewService>();
    builder.Services.AddScoped<ChapterPageCountService>();
    builder.Services.AddScoped<IChapterPageHasher, ChapterPageHasher>();
    builder.Services.AddScoped<ChapterPageHashService>();
    builder.Services.AddScoped<ChapterFoldService>();
    builder.Services.AddSingleton<ChapterFoldChecks>();
    builder.Services.AddSingleton<PageCountFailures>();
    builder.Services.AddScoped<SourceMappingRemovalService>();
    builder.Services.AddScoped<SeriesArchiveService>();
    builder.Services.AddSingleton<RivalTitleProvider>();
    builder.Services.AddScoped<SourceMatchService>();
    builder.Services.AddSingleton<SourceMatchQueue>();
    builder.Services.AddSingleton<SourceDiscoveryGovernor>();
    // Singleton because it owns detached jobs the request that started them no longer waits on.
    builder.Services.AddSingleton<SourceComparePreviewService>();
    builder.Services.AddSingleton<SeriesPreviewService>();
    builder.Services.AddHostedService<SourceMatchWorkerHostedService>();
    builder.Services.AddScoped<ChapterDownloadProcessor>();
    builder.Services.AddScoped<LibraryImportService>();
    builder.Services.AddScoped<LibraryImportResolver>();
    builder.Services.AddScoped<ManualImportService>();
    builder.Services.AddScoped<DropFolderImportService>();
    builder.Services.AddSingleton<DropFolderState>();
    builder.Services.AddScoped<LibraryImportUndoService>();
    builder.Services.AddScoped<CbzLinkService>();
    builder.Services.AddScoped<ChapterFromFilesService>();
    builder.Services.AddScoped<FileRelinkPlanner>();
    builder.Services.AddSingleton<ChapterFileQualityService>();
    builder.Services.AddScoped<ChapterFileMeasureService>();
    builder.Services.AddScoped<PageConversionService>();
    builder.Services.AddScoped<PageConversionPlanService>();
    builder.Services.AddScoped<PageConversionPreviewService>();
    builder.Services.AddScoped<PageConversionUndoService>();
    builder.Services.AddSingleton<PageConversionEstimateService>();
    builder.Services.AddSingleton<PageConversionWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PageConversionWorker>());
    builder.Services.AddSingleton<CreditScanWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CreditScanWorker>());
    builder.Services.AddSingleton<Maki.Api.Services.Watermarks.WatermarkPages>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Maki.Api.Services.Watermarks.WatermarkPages>());
    builder.Services.AddSingleton<Maki.Api.Services.Watermarks.WatermarkScanWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Maki.Api.Services.Watermarks.WatermarkScanWorker>());
    builder.Services.AddScoped<UpgradeEvaluationService>();
    builder.Services.AddScoped<UpgradeProfileSeeder>();
    builder.Services.AddScoped<SourceQualitySeeder>();
    builder.Services.AddSingleton<SourceProbeService>();
    builder.Services.AddScoped<UpgradeScanService>();
    builder.Services.AddScoped<UpgradeRevertService>();
    builder.Services.AddScoped<UpgradeTrashService>();
    builder.Services.AddScoped<TorrentUpgradeService>();
    builder.Services.AddSingleton<VolumeFirstSearches>();
    builder.Services.AddSingleton<VolumeFirstDeferrals>();
    builder.Services.AddScoped<VolumeFirstGate>();
    builder.Services.AddScoped<SeriesCreationService>();
    builder.Services.AddScoped<TagService>();
    builder.Services.AddScoped<AutoTagRuleService>();
    builder.Services.AddScoped<RootFolderRoutingService>();
    builder.Services.AddScoped<NamingService>();
    builder.Services.AddScoped<SeriesRenameService>();
    builder.Services.AddSingleton<SeriesBulkOperations>();
    builder.Services.AddScoped<RootFolderPathService>();
    builder.Services.AddHostedService<SeriesBulkWorker>();
    builder.Services.AddScoped(sp => new SeriesMoveService(sp.GetRequiredService<MakiDbContext>(),
        sp.GetRequiredService<Maki.Core.Security.ICurrentUser>(), sp.GetRequiredService<KavitaScanService>(),
        sp.GetRequiredService<ILogger<SeriesMoveService>>(), sp.GetRequiredService<ReaderArchiveCache>()));
    builder.Services.AddScoped<TorrentImportService>();
    builder.Services.AddScoped<SeriesMetadataRefreshService>();
    builder.Services.AddScoped<SeriesMetadataChangeLog>();
    builder.Services.AddScoped<ImageCacheRebuildService>();
    // Singleton: it is the single-flight claim and the live progress a rebuild reports through,
    // so it has to outlive both the request that starts one and the job scope that runs it.
    builder.Services.AddSingleton<ImageCacheRebuildStatus>();
    builder.Services.AddScoped<ReleaseService>();
    builder.Services.AddSingleton<TorrentPollState>();
    builder.Services.AddSingleton<IStalledDownloadResearch, StalledDownloadResearch>();
    builder.Services.AddSingleton<ReleaseSearchCache>();
    builder.Services.AddScoped<StatsEventService>();
    builder.Services.AddScoped<StatsBackfillService>();
    builder.Services.AddScoped<SeriesIdentityService>();
    builder.Services.AddScoped<SeriesIdentityRepairService>();
    builder.Services.AddScoped<ImportPathRepairService>();
    builder.Services.AddScoped<ChapterFileDuplicateRepairService>();
    builder.Services.AddScoped<BaoziChapterRenumberRepairService>();
    builder.Services.AddScoped<ActivityStatsService>();
    builder.Services.AddScoped<UserViewResolver>();
    builder.Services.AddScoped<LibraryCompositionService>();
    builder.Services.AddScoped<StatsInsightsService>();
    builder.Services.AddScoped<StatsStandingService>();
    builder.Services.AddScoped<ReadingSessionService>();
    builder.Services.AddScoped<ReadingSessionBackfillService>();
    builder.Services.AddScoped<SeriesCompletionBackfillService>();
    // Backs UserMetricsService's short-lived snapshot cache. The metrics are recomputed from the
    // event log rather than incremented, so an entry going stale costs a badge appearing a minute
    // late and nothing else.
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<IUserSnapshotCache, UserSnapshotCache>();
    builder.Services.AddScoped<UserMetricsService>();
    builder.Services.AddScoped<AchievementService>();
    builder.Services.AddSingleton<AchievementEvaluationQueue>()
        .AddHostedService(sp => sp.GetRequiredService<AchievementEvaluationQueue>());
    builder.Services.AddSingleton<ReadingProgressGate>();
    builder.Services.AddScoped<ReadingProgressService>();
    builder.Services.AddSingleton<ReaderArchiveCache>();
    builder.Services.AddSingleton<ReaderPageSizes>();
    builder.Services.AddSingleton<KavitaProgressPusher>();
    // Singleton like the two Kavita services that use it: it opens its own scope per call, so it
    // can be reached from both the import's background task and the scrobble job.
    builder.Services.AddSingleton<ExternalReadSyncService>();
    builder.Services.AddSingleton<VolumeBoundaryService>();
    builder.Services.AddSingleton<KavitaReadImportService>();
    builder.Services.AddSingleton<KavitaLiveCoverage>();
    builder.Services.AddSingleton<KavitaLiveReadSync>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<KavitaLiveReadSync>());
    builder.Services.AddSingleton<ReadingAwareQueueBump>();
    builder.Services.AddScoped<ReaderService>();
    builder.Services.AddScoped<ReaderThumbnailCache>();
    builder.Services.AddSingleton<ReaderRecapCache>();
    builder.Services.AddSingleton<ReaderCreditsCache>();
    builder.Services.AddSingleton<CreditStore>();
    builder.Services.AddSingleton<CreditStrips>();
    builder.Services.AddSingleton<CreditBank>();
    builder.Services.AddSingleton<CreditNoticeStore>();
    builder.Services.AddScoped<CreditGroupsService>();
    builder.Services.AddSingleton(sp => new Maki.Api.Services.Ocr.PageTextReader(
        sp.GetRequiredService<ILogger<Maki.Api.Services.Ocr.PageTextReader>>()));
    builder.Services.AddSingleton<Maki.Api.Services.Ocr.IPageTextReader>(sp =>
        sp.GetRequiredService<Maki.Api.Services.Ocr.PageTextReader>());
    builder.Services.AddScoped<ContinueReadingService>();
    builder.Services.AddScoped<ReadingTrailService>();
    builder.Services.AddScoped<ReadingStatusService>();
    builder.Services.AddScoped<ReadingProfileService>();
    builder.Services.AddScoped<Maki.Api.Services.Upscaling.EnhanceAvailability>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleModelCatalog>();
    builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Maki.Api.Services.Upscaling.UpscaleModelStore>(
        sp, Path.Combine(AppContext.BaseDirectory, Maki.Api.Services.Upscaling.UpscaleModelStore.BundledFolder)));
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.OpenVinoRuntime>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.GpuRuntime>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleProbe>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.IUpscaleProbe>(sp =>
        sp.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleProbe>());
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleEngineState>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleCalibration>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleGpu>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleEngines>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.OnnxPageUpscaler>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleSetup>();
    builder.Services.AddSingleton<Maki.Core.Images.Upscaling.IPageUpscaler>(sp =>
        sp.GetRequiredService<Maki.Api.Services.Upscaling.OnnxPageUpscaler>());
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleCache>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleQueue>();
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscaleWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Maki.Api.Services.Upscaling.UpscaleWorker>());
    builder.Services.AddSingleton<Maki.Api.Services.Upscaling.UpscalePrepareService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Maki.Api.Services.Upscaling.UpscalePrepareService>());
    builder.Services.AddScoped<ReadingTimeEstimateService>();
    builder.Services.AddScoped<SeriesReadingStatsService>();
    builder.Services.AddScoped<OpdsCatalogService>();
    builder.Services.AddScoped<OpdsAccessService>();
    builder.Services.AddScoped<Maki.Api.Komga.KomgaAuthenticator>();
    builder.Services.AddScoped<Maki.Api.Komga.KomgaAuthFilter>();
    builder.Services.AddScoped<Maki.Api.Komga.KomgaCatalogService>();
    builder.Services.AddSingleton<OpdsProgressWriter>().AddHostedService(sp => sp.GetRequiredService<OpdsProgressWriter>());
    builder.Services.AddScoped<KoreaderDocumentIndexer>();
    builder.Services.AddScoped<KoreaderSyncService>();
    builder.Services.AddSingleton<KoreaderPushWriter>().AddHostedService(sp => sp.GetRequiredService<KoreaderPushWriter>());

    // Aggregated searches fan out to every indexer, hence the long timeout. Both are LAN services, so
    // neither gets PublicAddressGuard.
    foreach (var indexerClient in new[] { Maki.Core.Indexers.ProwlarrClient.HttpClientName, Maki.Core.Indexers.JackettClient.HttpClientName })
    {
        builder.Services.AddHttpClient(indexerClient, client => client.Timeout = TimeSpan.FromSeconds(100))
            .AddHttpMessageHandler(() => new TransientRetryHandler());
    }

    builder.Services.AddHttpClient(Maki.Core.Indexers.ReleaseIndexerBase.DownloadHttpClientName)
        .ConfigurePrimaryHttpMessageHandler(Maki.Core.Indexers.ReleaseIndexerBase.CreateDownloadLinkHandler)
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    builder.Services.AddSingleton<Maki.Core.Indexers.IReleaseIndexer, Maki.Core.Indexers.ProwlarrClient>();
    builder.Services.AddSingleton<Maki.Core.Indexers.IReleaseIndexer, Maki.Core.Indexers.JackettClient>();
    builder.Services.AddSingleton<Maki.Core.Indexers.IndexerRegistry>();
    builder.Services.AddSingleton<Maki.Core.Download.ITorrentClient, Maki.Core.Download.QBittorrentClient>();
    builder.Services.AddSingleton<Maki.Core.Download.ITorrentClient, Maki.Core.Download.TransmissionClient>();
    builder.Services.AddSingleton<Maki.Core.Download.ITorrentClient, Maki.Core.Download.DelugeClient>();
    builder.Services.AddSingleton<Maki.Core.Download.TorrentClientRegistry>();
    builder.Services.AddHostedService<DownloadWorkerHostedService>();

    builder.Services.AddHttpClient(Maki.Core.Kavita.KavitaClient.HttpClientName,
            client => client.Timeout = TimeSpan.FromSeconds(30))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    builder.Services.AddSingleton<Maki.Core.Kavita.KavitaClient>();
    builder.Services.AddSingleton<KavitaScanService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<KavitaScanService>());

    // Scrobbling: Kavita reading progress → AniList / MyAnimeList / MangaBaka.
    // Tracker endpoints are env-overridable so E2E tests can point at mocks.
    builder.Services.AddHttpClient(Maki.Core.Scrobbling.AniListTracker.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Maki/1.0 (+https://github.com/Maki)");
            client.Timeout = TimeSpan.FromSeconds(30);
        })
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    builder.Services.AddSingleton(new Maki.Core.Scrobbling.ScrobbleTrackerOptions(
        AniListApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_ANILIST_API") ?? "https://graphql.anilist.co",
        AniListOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_ANILIST_OAUTH") ?? "https://anilist.co/api/v2/oauth",
        MalApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MAL_API") ?? "https://api.myanimelist.net/v2",
        MalOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MAL_OAUTH") ?? "https://myanimelist.net/v1/oauth2",
        MangaBakaApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MANGABAKA_API") ?? "https://api.mangabaka.org",
        KitsuApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_KITSU_API") ?? "https://kitsu.app/api/edge",
        KitsuOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_KITSU_OAUTH") ?? "https://kitsu.app/api/oauth",
        MangaUpdatesApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MANGAUPDATES_API") ?? "https://api.mangaupdates.com/v1"));
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTokenStore, ScrobbleTokenStore>();
    builder.Services.AddSingleton<Maki.Core.Scrobbling.AniListTracker>();
    builder.Services.AddSingleton<Maki.Core.Scrobbling.MalTracker>();
    builder.Services.AddSingleton<Maki.Core.Scrobbling.MangaBakaTracker>();
    builder.Services.AddSingleton<Maki.Core.Scrobbling.KitsuTracker>();
    builder.Services.AddSingleton<Maki.Core.Scrobbling.MangaUpdatesTracker>();
    builder.Services.AddSingleton<ScrobbleService>();
    // The same five instances, in ScrobbleService's order, for consumers that only need the interface.
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTracker>(sp => sp.GetRequiredService<Maki.Core.Scrobbling.AniListTracker>());
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTracker>(sp => sp.GetRequiredService<Maki.Core.Scrobbling.MalTracker>());
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTracker>(sp => sp.GetRequiredService<Maki.Core.Scrobbling.MangaBakaTracker>());
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTracker>(sp => sp.GetRequiredService<Maki.Core.Scrobbling.KitsuTracker>());
    builder.Services.AddSingleton<Maki.Core.Scrobbling.IScrobbleTracker>(sp => sp.GetRequiredService<Maki.Core.Scrobbling.MangaUpdatesTracker>());
    builder.Services.AddSingleton<ImportListService>();
    builder.Services.AddScoped<SeriesRequestSubmitter>();
    builder.Services.AddSingleton<AnimeSignalSources>();
    builder.Services.AddSingleton<AnimeSignalSyncService>();
    builder.Services.AddScoped<AnimeResumeService>();
    builder.Services.AddSingleton<AnimeResumePendingService>();
    builder.Services.AddSingleton<PendingReadImportService>();
    builder.Services.AddScoped<MihonImportService>();

    // Read before the host is built, unlike the rest of auth.*, because whether the OpenID Connect
    // scheme is registered at all is decided here. See OidcRuntimeOptions.Load.
    var oidcOptions = new OidcRuntimeOptions();
    oidcOptions.Load(paths.DatabasePath);

    builder.Services.AddMakiAuth(paths, oidcOptions);

    builder.Services.AddControllers(o =>
        {
            // CSRF for cookie-authenticated mutations. A global filter rather than an attribute per
            // action: forgetting it on one new endpoint is the whole vulnerability. Requests
            // authenticated by an API key are skipped inside the filter — a header credential is
            // never sent ambiently by a browser, so there is nothing to forge.
            o.Filters.Add<AntiforgeryCookieFilter>();

            // By default a null ObjectResult value is rewritten to a bare 204 No Content,
            // collapsing "null" into "no body" — e.g. the MAL reviews endpoint returns null to
            // mean "fetch failed" (distinct from []), and the 204 rewrite lost that signal.
            var noContentFormatter = o.OutputFormatters.OfType<HttpNoContentOutputFormatter>().FirstOrDefault();
            if (noContentFormatter is not null)
            {
                noContentFormatter.TreatNullValueAsNoContent = false;
            }
        })
        .AddJsonOptions(o => Maki.Api.Json.MakiJson.ApplyConverters(o.JsonSerializerOptions));
    builder.Services.AddSignalR()
        .AddJsonProtocol(o => Maki.Api.Json.MakiJson.ApplyConverters(o.PayloadSerializerOptions));
    builder.Services.AddExceptionHandler<UnhandledExceptionHandler>();
    builder.Services.AddHttpContextAccessor();
    if (builder.Environment.IsDevelopment())
    {
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
    }
    builder.Services.AddQuartz(q =>
    {
        // Well above the default ten. The artifact builds serialise on ArtifactBuildGate rather
        // than on the pool, so a queue of them waiting their turn each occupies a slot, and the
        // download workers and the fifteen-second completed-download poll must not be behind them.
        q.UseDefaultThreadPool(tp => tp.MaxConcurrency = 20);
        q.AddJobListener<HealthJobListener>();
        q.AddJobListener<Maki.Api.Jobs.StartupRuns>();
        // Start offsets are fixed at registration, before migrations run. Triggers of an hour or
        // more fire once on a late start (FireNow) instead of skipping a whole interval; the short
        // polls keep the default so a long stall cannot cause a catch-up burst.
        // StartupSequence pulls the artifact jobs and the jobs in its Followers list forward, so for
        // those the offsets below are only the latest a first run can start.
        // The first source sync waits for the artifact builds (StartupSequence.Followers), or +20 at
        // the latest. It launches a headless browser (MangaFire), and doing that while the indexes
        // were building added ~120 MB of native memory at exactly the builds' peak.
        q.ScheduleJob<Maki.Api.Jobs.RefreshMonitoredSeriesJob>(t => t
            .WithIdentity("refresh-monitored")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(20))
            .WithSimpleSchedule(s => s.WithInterval(Maki.Api.Jobs.RefreshMonitoredSeriesJob.Tick).RepeatForever()));

        // Source discovery starts after the first monitored refresh has had its turn, and skips any run
        // that would overlap the refresh or an artifact build (SourceDiscoveryJob.Execute).
        q.ScheduleJob<Maki.Api.Jobs.SourceDiscoveryJob>(t => t
            .WithIdentity("source-discovery")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(30))
            .WithSimpleSchedule(s => s.WithInterval(Maki.Api.Jobs.SourceDiscoveryJob.Tick).RepeatForever()));

        q.ScheduleJob<Maki.Api.Jobs.MetadataRefreshJob>(t => t
            .WithIdentity("metadata-refresh")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(15))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        q.ScheduleJob<Maki.Api.Jobs.HousekeepingJob>(t => t
            .WithIdentity("housekeeping")
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Off unless an admin or a series opts in; the job finds nothing to do until then.
        q.ScheduleJob<Maki.Api.Jobs.ReadFileCleanupJob>(t => t
            .WithIdentity("read-file-cleanup")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(30))
            .WithSimpleSchedule(s => s.WithIntervalInHours(6).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Hourly tick; each custom source is probed at most every six hours (CustomSourceHealthJob.Every).
        q.ScheduleJob<Maki.Api.Jobs.CustomSourceHealthJob>(t => t
            .WithIdentity("custom-source-health")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(10))
            .WithSimpleSchedule(s => s.WithIntervalInHours(1).RepeatForever()));

        q.ScheduleJob<Maki.Api.Jobs.CustomSourceRepositoryJob>(t => t
            .WithIdentity("custom-source-repositories")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(20))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever()));

        // Stable job key so a failed Suwayomi search can run it early (HealthCheckJob.RequestSoonAsync).
        q.AddJob<Maki.Api.Jobs.HealthCheckJob>(j => j.WithIdentity(Maki.Api.Jobs.HealthCheckJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.HealthCheckJob.Key)
            .WithIdentity("health-check")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(10))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(15).RepeatForever()));

        q.ScheduleJob<Maki.Api.Jobs.CompletedDownloadJob>(t => t
            .WithIdentity("completed-downloads")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(15))
            .WithSimpleSchedule(s => s.WithIntervalInSeconds(15).RepeatForever()));

        q.ScheduleJob<Maki.Api.Jobs.TorrentRemovalJob>(t => t
            .WithIdentity("torrent-removal")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(1))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(2).RepeatForever()));

        q.ScheduleJob<Maki.Api.Jobs.RetryFailedDownloadsJob>(t => t
            .WithIdentity("retry-failed-downloads")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(5).RepeatForever()));

        // Five-minute tick, independent of the scrobble sync so this works with the built-in
        // reader alone (no Kavita, no tracker configured). Topping up a queue of chapters somebody
        // is still reading through has no use for minute precision, and the job itself early-outs
        // when nothing is Smart-monitored.
        q.AddJob<Maki.Api.Jobs.SmartDownloadJob>(t => t
            .WithIdentity(Maki.Api.Jobs.SmartDownloadJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.SmartDownloadJob.Key)
            .WithIdentity("smart-download-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(1))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(5).RepeatForever()));

        // Every-minute tick; ScrobbleService decides whether the configured interval
        // has elapsed, so interval changes apply without a restart. Stable key so the
        // sync-now endpoint can trigger it with force=true.
        q.AddJob<Maki.Api.Jobs.ScrobbleJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ScrobbleJob.Key)
            .SetJobData(new JobDataMap { { Maki.Api.Jobs.ScrobbleJob.ForceKey, false } }));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ScrobbleJob.Key)
            .WithIdentity("scrobble-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(3))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // Every-minute tick; DropFolderImportService decides whether the configured interval has elapsed.
        q.AddJob<Maki.Api.Jobs.DropFolderImportJob>(j => j.WithIdentity(Maki.Api.Jobs.DropFolderImportJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.DropFolderImportJob.Key)
            .WithIdentity("drop-folder-import-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // Every-minute tick; ImportListService decides whether the configured interval has elapsed.
        // Starts well after the scrobble tick so the first passes don't hit the trackers together.
        q.AddJob<Maki.Api.Jobs.ImportListJob>(j => j.WithIdentity(Maki.Api.Jobs.ImportListJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ImportListJob.Key)
            .WithIdentity("import-lists-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(10))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // Hourly tick; AnimeSignalSyncService decides whether its own (much longer) interval has
        // elapsed. Stable key so the opt-in endpoint can trigger it with force=true.
        q.AddJob<Maki.Api.Jobs.AnimeSignalJob>(j => j
            .WithIdentity(Maki.Api.Jobs.AnimeSignalJob.Key)
            .SetJobData(new JobDataMap { { Maki.Api.Jobs.AnimeSignalJob.ForceKey, false } }));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.AnimeSignalJob.Key)
            .WithIdentity("anime-signal-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(5))
            .WithSimpleSchedule(s => s.WithIntervalInHours(1).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Stable job key so the settings endpoint can trigger a refresh on demand. Without a dump
        // the SPA is gated, so a missing one starts downloading right away instead of at +2 minutes.
        // MAKI_DUMP_BOOT_DOWNLOAD=0 keeps the +2 minutes, so test hosts on an empty config dir
        // never start a 350 MB transfer. A failure while no dump is installed retries sooner than
        // the 6 h interval through MangaBakaDumpRetry.
        var downloadAtBoot = !File.Exists(paths.MangaBakaDbPath) && !paths.SharesMangaBakaDump &&
                             Environment.GetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD") != "0";
        q.AddJob<Maki.Api.Jobs.MangaBakaDumpRefreshJob>(j => j
            .WithIdentity(Maki.Api.Jobs.MangaBakaDumpRefreshJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.MangaBakaDumpRefreshJob.Key)
            .WithIdentity(Maki.Api.Jobs.MangaBakaDumpRetry.ScheduleTriggerKey)
            .StartAt(downloadAtBoot ? DateTimeOffset.UtcNow.AddSeconds(5) : DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(s => s.WithIntervalInHours(6).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Once at startup, ahead of the refresh's first run: an installed dump from before the
        // browse and franchise tables gets them in seconds instead of after the refresh's delay.
        q.AddJob<Maki.Api.Jobs.MangaBakaTableBackfillJob>(j => j
            .WithIdentity(Maki.Api.Jobs.MangaBakaTableBackfillJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.MangaBakaTableBackfillJob.Key)
            .WithIdentity("mangabaka-table-backfill-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(10)));

        // Once at startup, after the backfill; MangaBakaDumpRefreshJob triggers it after an install.
        // Durable, or Quartz deletes it once the one-shot trigger has fired and that TriggerJob throws.
        q.AddJob<Maki.Api.Jobs.ScoreStandingsWarmJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ScoreStandingsWarmJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ScoreStandingsWarmJob.Key)
            .WithIdentity("score-standings-warm-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(15)));

        // The artifact jobs below run back to back in StartupSequence.Chain's order; their offsets
        // only apply when the sequence is off or stuck.
        // Prebuilt embedding index. Runs before the local indexer's trigger so a fresh install
        // downloads the vectors instead of spending an hour deriving them; no-ops when the
        // artifact is absent, incompatible, or older than what's installed.
        q.AddJob<Maki.Api.Jobs.PrebuiltIndexJob>(j => j
            .WithIdentity(Maki.Api.Jobs.PrebuiltIndexJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.PrebuiltIndexJob.Key)
            .WithIdentity("prebuilt-index-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(3))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Co-recommendation graph. Last of the three staggered artifact downloads so it is not
        // competing with the dump or the index for bandwidth on a fresh install - it is the
        // smallest and the least urgent, since recommendations work without it.
        q.AddJob<Maki.Api.Jobs.RecoGraphJob>(j => j
            .WithIdentity(Maki.Api.Jobs.RecoGraphJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.RecoGraphJob.Key)
            .WithIdentity("reco-graph-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(4))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Co-read graph, last of the staggered artifact downloads: it is by far the largest of them
        // and the one recommendations least need, so it goes behind the dump, the index and the
        // vote graph rather than competing with them on a fresh install.
        q.AddJob<Maki.Api.Jobs.CoReadJob>(j => j
            .WithIdentity(Maki.Api.Jobs.CoReadJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.CoReadJob.Key)
            .WithIdentity("coread-graph-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(5))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Behavioural vectors, behind every other artifact. Installing them invalidates the vector
        // index rather than swapping a file in, so running this while the index is still building
        // for the first time would throw that work away and start it again.
        q.AddJob<Maki.Api.Jobs.TasteVectorJob>(j => j
            .WithIdentity(Maki.Api.Jobs.TasteVectorJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.TasteVectorJob.Key)
            .WithIdentity("taste-vectors-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(6))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Recommendation-only feel vectors, right behind the taste vectors since both invalidate
        // VectorIndexCache on install and share ArtifactBuildGate.
        q.AddJob<Maki.Api.Jobs.FeelVectorJob>(j => j
            .WithIdentity(Maki.Api.Jobs.FeelVectorJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.FeelVectorJob.Key)
            .WithIdentity("feel-vectors-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(6.5))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Descriptive search profiles: swapped in place without invalidating VectorIndexCache.
        q.AddJob<Maki.Api.Jobs.SearchProfileJob>(j => j
            .WithIdentity(Maki.Api.Jobs.SearchProfileJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.SearchProfileJob.Key)
            .WithIdentity("search-profiles-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(8))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // EASE table, a swapped file like co-read. After the taste vectors, so the index rebuild
        // that install triggers is not competing with a download on a fresh install.
        q.AddJob<Maki.Api.Jobs.EaseJob>(j => j
            .WithIdentity(Maki.Api.Jobs.EaseJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.EaseJob.Key)
            .WithIdentity("ease-table-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(7))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Page-share table, a small swapped file like the EASE table and right behind it.
        q.AddJob<Maki.Api.Jobs.PageShareJob>(j => j
            .WithIdentity(Maki.Api.Jobs.PageShareJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.PageShareJob.Key)
            .WithIdentity("page-share-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(7.5))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Ranker bundle, right behind the page-share tables: the same small swapped file.
        q.AddJob<Maki.Api.Jobs.RankerJob>(j => j
            .WithIdentity(Maki.Api.Jobs.RankerJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.RankerJob.Key)
            .WithIdentity("ranker-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(7.75))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Reader cohorts, behind everything else. Unlike the behavioural vectors this one swaps a
        // file in rather than invalidating the index, so it is last for bandwidth rather than for
        // correctness: the surfaces reading it are a hint and a rail.
        q.AddJob<Maki.Api.Jobs.ReaderCohortJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ReaderCohortJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ReaderCohortJob.Key)
            .WithIdentity("reader-cohorts-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(8))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // New series from followed creators. Triggered after a dump install too; this daily run only
        // covers an install whose trigger a restart swallowed.
        q.AddJob<Maki.Api.Jobs.FollowedCreatorReleaseJob>(j => j
            .WithIdentity(Maki.Api.Jobs.FollowedCreatorReleaseJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.FollowedCreatorReleaseJob.Key)
            .WithIdentity("followed-creator-releases-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(20))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Discover Weekly. A due check every half hour reaches each reader soon after their local
        // Monday midnight; the first run after startup recovers a week missed while the server was down.
        q.AddJob<Maki.Api.Jobs.DiscoverWeeklyJob>(j => j
            .WithIdentity(Maki.Api.Jobs.DiscoverWeeklyJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.DiscoverWeeklyJob.Key)
            .WithIdentity("discover-weekly-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(12))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(30).RepeatForever().WithMisfireHandlingInstructionNextWithRemainingCount()));

        // New sequels and spin-offs of library series, same schedule as the follow check.
        q.AddJob<Maki.Api.Jobs.RelatedWorkWatchJob>(j => j
            .WithIdentity(Maki.Api.Jobs.RelatedWorkWatchJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.RelatedWorkWatchJob.Key)
            .WithIdentity("related-work-watch-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(22))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Reading status auto rules (put on hold / drop after N idle days), opt-in per reader.
        q.AddJob<Maki.Api.Jobs.ReadingStatusAutoJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ReadingStatusAutoJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ReadingStatusAutoJob.Key)
            .WithIdentity("reading-status-rules-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(25))
            .WithSimpleSchedule(s => s.WithIntervalInHours(6).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Warms Discover's rail caches so the first visit after boot doesn't pay for the scan.
        // Also triggered on demand right after a MangaBaka dump install (see MangaBakaDumpRefreshJob).
        q.AddJob<Maki.Api.Jobs.DiscoverCacheWarmJob>(j => j
            .WithIdentity(Maki.Api.Jobs.DiscoverCacheWarmJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.DiscoverCacheWarmJob.Key)
            .WithIdentity(Maki.Api.Jobs.DiscoverCacheWarmJob.ScheduledTriggerName)
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(5))
            // Twelve hours, matching DiscoverService's rail cache rather than doubling it. At
            // twenty-four one of every two expiries landed on whoever opened Discover next, and
            // they paid for a cold rebuild of every rail. It is gated behind ArtifactBuildGate, so
            // a second one cannot overlap an index build.
            .WithSimpleSchedule(s => s.WithIntervalInHours(12).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Frees the embedding session when nothing has used it. One minute is the tick, not the
        // idle window - the job reads that itself - so the window can change without rescheduling.
        // The job only compares a timestamp, and a five-minute tick held the session up to five
        // minutes past its window.
        q.AddJob<Maki.Api.Jobs.EmbedderIdleUnloadJob>(j => j
            .WithIdentity(Maki.Api.Jobs.EmbedderIdleUnloadJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.EmbedderIdleUnloadJob.Key)
            .WithIdentity("embedder-idle-unload-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        q.AddJob<Maki.Api.Jobs.UpscalerIdleUnloadJob>(j => j
            .WithIdentity(Maki.Api.Jobs.UpscalerIdleUnloadJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.UpscalerIdleUnloadJob.Key)
            .WithIdentity("upscaler-idle-unload-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(1))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // The same for the discovery artifacts, ticking every minute for the same reason as the
        // embedder's. It used to start after the warm-up job, from when the window was 30 minutes
        // and a reload a 9 s heap build; reloads now come from snapshots, and an unload never
        // touches a build in progress, so a visit right after boot is released like any other.
        q.AddJob<Maki.Api.Jobs.ArtifactIdleUnloadJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ArtifactIdleUnloadJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ArtifactIdleUnloadJob.Key)
            .WithIdentity("artifact-idle-unload-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // And the headless browsers, whose processes are native memory the heap work never sees.
        // Nothing launches one at startup, so this can start early; it does nothing until a scrape
        // has actually happened. Every minute, since the idle window is one: a browser goes one to
        // two minutes after its last call. The check is in memory.
        q.AddJob<Maki.Api.Jobs.BrowserIdleShutdownJob>(j => j
            .WithIdentity(Maki.Api.Jobs.BrowserIdleShutdownJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.BrowserIdleShutdownJob.Key)
            .WithIdentity("browser-idle-shutdown-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(6))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(1).RepeatForever()));

        // Opt-in scheduled backup (backup.scheduled). The job itself decides whether the newest
        // backup is stale, so the hourly tick is cheap when nothing is due.
        q.AddJob<Maki.Api.Jobs.ScheduledBackupJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ScheduledBackupJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ScheduledBackupJob.Key)
            .WithIdentity("scheduled-backup-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(25))
            .WithSimpleSchedule(s => s.WithIntervalInHours(1).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Image cache rebuild. Registered with no trigger at all: it re-downloads a poster per
        // series, so it only ever runs when an admin asks for it from System settings.
        q.AddJob<Maki.Api.Jobs.ImageCacheRebuildJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ImageCacheRebuildJob.Key)
            .StoreDurably());

        // Same shape: only the Build button in recommendation settings runs it.
        q.AddJob<Maki.Api.Jobs.EmbeddingIndexJob>(j => j
            .WithIdentity(Maki.Api.Jobs.EmbeddingIndexJob.Key)
            .StoreDurably());

        // Measures chapter files nothing has opened yet. Also fired after library and torrent
        // imports; the timer catches anything those triggers missed. First run once the artifact
        // builds are done (StartupSequence.Followers), +15 at the latest.
        q.AddJob<Maki.Api.Jobs.ChapterFileMeasureJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ChapterFileMeasureJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ChapterFileMeasureJob.Key)
            .WithIdentity("chapter-file-measure-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(15))
            .WithSimpleSchedule(s => s.WithIntervalInHours(6).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Fetches the page counts pending chapter folds wait on, a budget of page lists per run. First
        // run after the first monitored sync has had its turn at the sources (StartupSequence.Followers).
        q.AddJob<Maki.Api.Jobs.ChapterPageCountJob>(j => j
            .WithIdentity(Maki.Api.Jobs.ChapterPageCountJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.ChapterPageCountJob.Key)
            .WithIdentity("chapter-page-count-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(30))
            .WithSimpleSchedule(s => s.WithIntervalInHours(2).RepeatForever().WithMisfireHandlingInstructionNextWithRemainingCount()));

        // Digests chapter files so KOReader's progress sync can name them. Does nothing while no user
        // has the OPDS catalogue on; a sync for an unknown document also fires it. Daily, because a
        // pass stats every file in the library: new files are caught by that early trigger and OPDS
        // downloads record their own ids, so the sweep only finds files rewritten or copied by hand.
        q.AddJob<Maki.Api.Jobs.KoreaderDocumentIndexJob>(j => j
            .WithIdentity(Maki.Api.Jobs.KoreaderDocumentIndexJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.KoreaderDocumentIndexJob.Key)
            .WithIdentity("koreader-document-index-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(18))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        // Daily upgrade scan. Polls every 15 minutes and runs once per local day after the configured
        // hour (UpgradeScanJob checks the marker), so changing the hour needs no reschedule. A scan
        // probes sources, some of which launch a browser, so its first poll waits for the artifact
        // builds and the first monitored sync (StartupSequence.Followers), +25 at the latest.
        q.AddJob<Maki.Api.Jobs.UpgradeScanJob>(j => j
            .WithIdentity(Maki.Api.Jobs.UpgradeScanJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.UpgradeScanJob.Key)
            .WithIdentity("upgrade-scan-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(25))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(15).RepeatForever()));

        // Torrent volume search, same marker shape as the upgrade scan, an hour after it.
        q.AddJob<Maki.Api.Jobs.UpgradeVolumeSearchJob>(j => j
            .WithIdentity(Maki.Api.Jobs.UpgradeVolumeSearchJob.Key)
            .StoreDurably());
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.UpgradeVolumeSearchJob.Key)
            .WithIdentity("upgrade-volume-search-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(40))
            .WithSimpleSchedule(s => s.WithIntervalInMinutes(30).RepeatForever()));

        // GitHub releases poll, daily. Stable key so settings can trigger a check on demand.
        q.AddJob<Maki.Api.Jobs.CheckForUpdatesJob>(j => j
            .WithIdentity(Maki.Api.Jobs.CheckForUpdatesJob.Key));
        q.AddTrigger(t => t
            .ForJob(Maki.Api.Jobs.CheckForUpdatesJob.Key)
            .WithIdentity("check-for-updates-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddMinutes(1))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()));
    });
    // WaitForJobsToComplete so an in-flight download finishes rather than being torn in half.
    // QuartzShutdownInterrupter is what keeps that from meaning "wait forever" - see its remarks.
    builder.Services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);
    builder.Services.AddHostedService<QuartzShutdownInterrupter>();
    builder.Services.AddSingleton<Maki.Api.Jobs.StartupSequence>();
    builder.Services.AddHostedService<Maki.Api.Jobs.StartupSequenceService>();

    // Outbound request logging, added to every named client at once rather than to each of the
    // thirty registrations above, where one would eventually be forgotten. This replaces the four
    // Information lines per call that Microsoft.Extensions.Http writes; MakiLogging floors those
    // categories at Warning.
    //
    // Registered last on purpose. Configure actions run in registration order and each appends to
    // AdditionalHandlers, whose first entry is the outermost handler, so arriving last puts this
    // innermost: below the rate limiter, and inside the retry handler, where it sees each attempt
    // separately. A DelegatingHandler cannot be shared between two chains (its InnerHandler is set
    // once), hence the transient registration and a fresh instance per builder.
    builder.Services.AddTransient<OutboundHttpLoggingHandler>();
    builder.Services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
        options.HttpMessageHandlerBuilderActions.Add(handlerBuilder =>
            handlerBuilder.AdditionalHandlers.Add(
                handlerBuilder.Services.GetRequiredService<OutboundHttpLoggingHandler>())));

    // Images, archives and the SignalR event stream are not in the default MIME list, so they pass
    // through untouched. MVC writes JSON in flushes of about 4 KB, and Brotli at Fastest (quality 1)
    // compresses each flushed block on its own, which left large lists at about half their size.
    // Optimal (quality 4) keeps the window across flushes: /series went 242 to 113 KB for about the
    // same CPU. Gzip keeps its window across flushes at any level; it is at Optimal for its size,
    // since browsers only send br over HTTPS and a LAN install on plain HTTP gets gzip. Fastest
    // takes about half the CPU for 17 to 27 percent more bytes on list payloads.
    builder.Services.AddResponseCompression(o =>
    {
        o.EnableForHttps = true;
        o.Providers.Add<BrotliCompressionProvider>();
        o.Providers.Add<GzipCompressionProvider>();
        o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/atom+xml"]);
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
    builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);

    builder.Services.Configure<HostOptions>(o => o.ServicesStartConcurrently = true);
    var app = builder.Build();
    DataDiagnostics.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Maki.Data");
    app.Lifetime.ApplicationStopped.Register(() => SqliteStartup.Release(paths));

    // Apply migrations + enable WAL on startup. Migrations are forward-only with no down path, so
    // snapshot the current DB *before* applying any pending migration — the recovery net for a bad
    // upgrade (by the time breakage shows, the migration has already run).
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // A fresh install has nothing to protect yet, and the backup would query tables that no
        // migration has created, logging an error on every first boot.
        var applied = db.Database.GetAppliedMigrations().ToList();
        var allMigrations = db.Database.GetMigrations().ToList();
        var pending = allMigrations.Except(applied, StringComparer.OrdinalIgnoreCase).ToList();
        BackupInfo? preMigrationBackup = null;
        var freshDatabase = applied.Count == 0;
        var newerThanBuild = applied.Except(allMigrations, StringComparer.OrdinalIgnoreCase).ToList();
        if (newerThanBuild.Count > 0)
        {
            startupLog.LogError(
                "The database has {Count} migration(s) this build does not know (latest {Latest}). It was written by a newer version, "
                + "and running this older one against it can corrupt data. Restore the pre-upgrade backup from the backups folder, or upgrade again",
                newerThanBuild.Count, newerThanBuild[^1]);
        }
        if (pending.Count > 0 && !freshDatabase)
        {
            startupLog.LogInformation("{Count} pending migration(s); taking pre-migration backup", pending.Count);
            preMigrationBackup = scope.ServiceProvider.GetRequiredService<BackupService>()
                .CreateAsync("auto", CancellationToken.None).GetAwaiter().GetResult();
        }
        // One process per config: with nothing else attached, a lock row older than this process can
        // only be a dead run's. Run even when no migrations are pending, because EF commits migration
        // history before releasing __EFMigrationsLock and a kill in that window leaves a stale lock.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var migrationLock = SqliteStartup.AloneAtStart(paths)
            ? MigrationLock.ClearAbandoned(db.Database, new DateTimeOffset(self.StartTime))
            : MigrationLockState.None;
        if (migrationLock == MigrationLockState.Cleared)
        {
            startupLog.LogWarning("Cleared the migration lock a previous start left when it stopped during a database upgrade");
        }
        else if (migrationLock == MigrationLockState.KeptNewer)
        {
            startupLog.LogInformation("Left the migration lock in place: it was taken after this process started, so another start may hold it");
        }
        // Enable WAL before applying pending migrations so a fresh install or multi-migration
        // upgrade avoids per-migration rollback-journal fsyncs while staying crash-safe.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

        // Only invoke Migrate() when migrations are pending or the DB is fresh. On a normal start
        // where every migration is already applied, Migrate() is a schema no-op that still builds
        // EF Core's full design-time model and snapshot (~10+ MB of Gen2 and hundreds of ms at boot).
        if (pending.Count > 0 || freshDatabase)
        {
            try { db.Database.Migrate(); }
            catch (Exception ex)
            {
                MigrationErrorMarker.Write(scope.ServiceProvider.GetRequiredService<AppPaths>().ConfigDir, ex);
                throw;
            }
        }
        // Recovery handles each operation on its own; this catch is for anything else (a locked
        // database, a bad row), so an interrupted health operation never stops the start.
        try { scope.ServiceProvider.GetRequiredService<HealthOperationService>().RecoverAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { startupLog.LogError(ex, "Recovering interrupted health operations failed; continuing startup"); }
        SqliteStartup.KeepAttached(paths);

        VersionHistory.RecordAsync(scope.ServiceProvider.GetRequiredService<IAppSettings>(), VersionInfo.Version, freshDatabase)
            .GetAwaiter().GetResult();

        // Told after the migration, never before: the UserNotifications table is itself created by a
        // migration, so on the upgrade that introduces it there is nowhere to write this yet. Awaited
        // rather than fire-and-forget because the host is still starting and a detached task would
        // race the scope this borrows. Nobody is connected yet, so the SignalR push is a no-op and the
        // row is read at next sign-in — which is the point: it says what the safety net is called.
        if (preMigrationBackup is { } backup)
        {
            scope.ServiceProvider.GetRequiredService<InboxService>()
                .RaiseAsync(InboxEventType.BackupFinished, new InboxMessage(
                        Key: "inbox.backup.preUpgrade",
                        Params: InboxMessage.Args(new { name = backup.Name, count = pending.Count }),
                        Url: "/settings?tab=system&s=backup"),
                    InboxAudience.Admins)
                .GetAwaiter().GetResult();
        }

        // Seed the activity log from pre-existing data (once, marker-gated). Runs
        // before Kestrel/Quartz so live event hooks can't overlap the backfill window.
        scope.ServiceProvider.GetRequiredService<StatsBackfillService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        scope.ServiceProvider.GetRequiredService<UpgradeProfileSeeder>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        scope.ServiceProvider.GetRequiredService<SourceQualitySeeder>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Stitches historical ReadingTime events into ReadingSessions once, so sittings exist
        // on the stats page from the first release rather than only for reads after upgrade.
        scope.ServiceProvider.GetRequiredService<ReadingSessionBackfillService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Series finished before the Completed reading status existed get it, so the trackers hear.
        scope.ServiceProvider.GetRequiredService<SeriesCompletionBackfillService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // After the backfill, so rows it just seeded are already keyed and this pass has nothing
        // left to do for them.
        scope.ServiceProvider.GetRequiredService<SeriesIdentityRepairService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        scope.ServiceProvider.GetRequiredService<ImportPathRepairService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Entries saved under a MangaBaka id that a dump installed while Maki was down merged away.
        // Skipped while neither the dump nor the shortlist changed since the last clean pass.
        try
        {
            scope.ServiceProvider.GetRequiredService<ShortlistMergeService>()
                .RekeyIfChangedAsync(scope.ServiceProvider.GetRequiredService<IAppSettings>(), CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            scope.ServiceProvider.GetRequiredService<ILogger<ShortlistMergeService>>()
                .LogWarning(ex, "Could not move shortlist entries onto merged MangaBaka ids at startup");
        }

        // Rewrites any pre-existing bare-sub AspNetUserLogins rows for the oidc provider to the
        // issuer-scoped key format. See OidcLoginIssuerRepairService.
        scope.ServiceProvider.GetRequiredService<OidcLoginIssuerRepairService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Folds ChapterFile rows that name one file twice (re-run torrent imports). Before Quartz
        // so the completed-download poll cannot be inserting while this reads.
        scope.ServiceProvider.GetRequiredService<ChapterFileDuplicateRepairService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Renumbers Baozi Manhua chapters synced before chapter numbers came from the site's label
        // instead of the zero-based chapter_slot. Same ordering reason as the duplicate repair above.
        scope.ServiceProvider.GetRequiredService<BaoziChapterRenumberRepairService>()
            .RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        // The auth.* settings configure things built exactly once — the cookie's Secure policy, HSTS,
        // which proxies are trusted, the lockout thresholds — so they are read here, before the
        // pipeline below is assembled and before the options system first materializes the cookie
        // options on the first request.
        app.Services.GetRequiredService<AuthRuntimeOptions>()
            .LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult();

        // Anything read before the migration and the marker-gated repairs above may have changed
        // under the settings cache.
        app.Services.GetRequiredService<SettingsService>().Invalidate();

        // Providers build their sources from settings, so after the invalidate, and before Kestrel and
        // Quartz so a sync or a priority save never asks for one of them by name before it exists.
        app.Services.GetRequiredService<SourceRegistry>()
            .ReloadAsync(CancellationToken.None).GetAwaiter().GetResult();

        // Left alone when nothing is stored, so a test host booting beside another test does not
        // reset a profile that test set.
        var parsingProfile = NameParsingProfile.FromSetting(app.Services.GetRequiredService<SettingsService>()
            .GetAsync(SettingKeys.ParsingLanguages, CancellationToken.None).GetAwaiter().GetResult());
        if (parsingProfile.Languages.Count > 0)
        {
            NameParsingProfile.Current = parsingProfile;
        }
    }

    // EF Core caches the mutable design-time model alongside the finalized runtime model the first
    // time any context builds its model. Evict it now so only the slim runtime model stays pinned,
    // and purge dirty native allocator pages before serving while keeping the warm SQLite handle.
    EfQueryCache.Shared.EvictDesignTimeModels();
    Maki.Core.Io.NativeHeap.Trim();
    var idleActivity = app.Services.GetRequiredService<AppIdleActivity>();

    var authOptions = app.Services.GetRequiredService<AuthRuntimeOptions>();

    if (oidcOptions.Enabled)
    {
        startupLog.LogInformation("Single sign-on enabled against {Authority}{Only}{Provision}",
            oidcOptions.Authority,
            oidcOptions.OidcOnly ? "; local password login is admin-only" : string.Empty,
            oidcOptions.AutoProvision ? "; auto-provisioning is on" : string.Empty);

        if (!oidcOptions.AuthorityIsHttps)
        {
            startupLog.LogWarning("The single sign-on issuer is plain HTTP. The id_token is signed either way, "
                + "but the discovery document and signing keys are fetched in the clear — anyone who "
                + "can rewrite them chooses the key that signs your users' identities");
        }

        if (OidcRuntimeOptions.BreakGlassSet)
        {
            // Worth a line of its own: the operator has switched a security control off, and the
            // only record that they did is an environment variable nobody will think to check.
            startupLog.LogWarning("{Variable} is set — local password login is available to every account",
                OidcRuntimeOptions.BreakGlassVariable);
        }
    }

    // Only honour X-Forwarded-* from proxies the operator has named. Trusting them unconditionally
    // would let any client claim any source address, which forges the audit log's ClientIp and
    // defeats the per-address rate limiter and account lockout. Without this configured, the app
    // sees the proxy's own address — wrong, but wrong in a way that cannot be attacker-controlled.
    if (authOptions.TrustedProxies.Count > 0)
    {
        var forwarded = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };
        forwarded.KnownProxies.Clear();
        forwarded.KnownIPNetworks.Clear();
        foreach (var entry in authOptions.TrustedProxies)
        {
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out var proxy, out var network))
            {
                startupLog.LogWarning("Ignoring trusted proxy entry {Entry}: not an address or CIDR network", entry);
            }
            else if (network is { } known)
            {
                forwarded.KnownIPNetworks.Add(known);
            }
            else
            {
                forwarded.KnownProxies.Add(proxy!);
            }
        }

        // With both lists empty the middleware skips its source check and trusts every client.
        if (forwarded.KnownProxies.Count > 0 || forwarded.KnownIPNetworks.Count > 0)
        {
            app.UseForwardedHeaders(forwarded);
        }
        else
        {
            startupLog.LogWarning("No usable trusted proxy entry; forwarded headers are ignored");
        }
    }

    app.UseMiddleware<UntrustedForwardedForWarning>();

    // After the forwarded headers so each line carries the client's address. A ban tool reading it
    // behind a proxy that is not in auth.trustedproxies would ban the proxy.
    if (loggingOptions.AccessLog)
    {
        app.UseMiddleware<AccessLogMiddleware>();
    }

    // What each request is worth a line for lives in HttpRequestLogPolicy, including the rule that
    // keeps OPDS out of the log entirely: its authentication token is in the path, and request
    // logging writes paths.
    app.UseSerilogRequestLogging(o =>
    {
        o.GetLevel = HttpRequestLogPolicy.For(() => logRuntime.Options);

        // The default template opens with a literal "HTTP" (the line is already labelled Http) and
        // renders the duration to four decimal places, which is four more than anyone reads.
        o.MessageTemplate = "{RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0} ms";
    });

    if (authOptions.RequireHttps)
    {
        // No UseHttpsRedirection: Kestrel binds plain http only and TLS is the proxy's job, so the
        // middleware could never find an https port to redirect to.
        app.UseHsts();
    }

    app.UseMiddleware<SecurityHeadersMiddleware>();

    // ExceptionHandlerMiddleware clears the response headers when it handles an exception, which would
    // take Strict-Transport-Security and the security headers set above with it. Restored on the way out.
    app.Use(async (context, next) =>
    {
        var kept = context.Response.Headers.ToList();
        context.Response.OnStarting(() =>
        {
            foreach (var (name, value) in kept)
                context.Response.Headers.TryAdd(name, value);
            return Task.CompletedTask;
        });
        await next();
    });

    // Inside request logging so the 500 line still carries the status, and the handler leaves the
    // exception handled so neither the logger nor Kestrel reports it a second time.
    app.UseExceptionHandler(errorApp => errorApp.Run(context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return Task.CompletedTask;
    }));

    // A browser that navigates away mid-request cancels RequestAborted, and the query awaiting it
    // throws. Left alone that reaches request logging and Kestrel as an unhandled 500.
    app.Use(async (context, next) =>
    {
        try { await next(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
    });

    // Before authentication, and that ordering is load-bearing.
    //
    // wwwroot holds only the built SPA — its JavaScript, CSS and icons. None of it is library data;
    // the covers and pages come from controllers. Served after UseAuthorization it would be behind
    // the fail-closed fallback policy, and *not* because a matched endpoint demanded it: a request
    // for /assets/index-*.js matches no endpoint at all (MapFallbackToFile's route pattern is
    // {*path:nonfile}, which excludes anything with a file extension), and the authorization
    // middleware applies the fallback policy to endpoint-less requests too. Every script and
    // stylesheet then answers 401 to a signed-out browser, so the login page loads its shell and
    // renders nothing at all — a blank screen with no way to sign in and nothing in the log but a
    // row of 401s. Only a deployment serving the SPA from wwwroot sees it; behind the Vite dev
    // server, which serves its own assets, everything looks fine.
    //
    // Vite fingerprints everything under /assets, so those never change under a URL. index.html
    // must be revalidated every time, or a browser keeps the old shell after an upgrade and its
    // lazy chunks point at hashes that no longer exist.
    var spaFiles = new StaticFileOptions
    {
        FileProvider = new PrecompressedFileProvider(
            app.Environment.WebRootFileProvider, app.Services.GetRequiredService<IHttpContextAccessor>()),
        OnPrepareResponse = c =>
        {
            c.Context.Response.Headers.CacheControl =
                c.Context.Request.Path.StartsWithSegments("/assets")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            PrecompressedFileProvider.Apply(c);
        }
    };
    app.UseDefaultFiles();
    app.UseStaticFiles(spaFiles);
    app.Use(next => context =>
    {
        var mode = AppIdleActivity.ClassifyPath(context.Request.Path);
        return mode switch
        {
            RequestTrackingMode.Bypass => next(context),
            RequestTrackingMode.InFlightOnly => TrackInFlightAsync(context, next, idleActivity),
            _ => TrackActivityAsync(context, next, idleActivity),
        };
    });
    // After the static files on purpose: they answer from the Vite build's precompressed siblings and
    // never reach it, so runtime compression is left to API responses.
    app.UseResponseCompression();

    app.UseMiddleware<LoginRateLimitMiddleware>();
    app.UseAuthentication();
    // Before CurrentUserMiddleware, so the 401 that middleware answers with is localized too. It
    // reads nothing but the request itself (a query parameter, two headers), and the stored
    // preference that does need a user is resolved lazily on first read, by which point
    // CurrentUserMiddleware has run for every request that gets that far.
    app.UseMiddleware<RequestLocaleMiddleware>();
    // Between authentication and authorization on purpose: this resolves the principal into the
    // database-backed CurrentUserContext that the permission handler reads, and rejects a session
    // whose account has since been disabled or deleted.
    app.UseMiddleware<CurrentUserMiddleware>();
    app.UseAuthorization();
    // After authorization so a signed-out caller still gets its 401, and before antiforgery so a
    // refused cross-origin hub request is never handed an XSRF cookie.
    app.UseMiddleware<HubOriginMiddleware>();
    app.UseMiddleware<AntiforgeryTokenMiddleware>();
    app.UseMiddleware<ApiETagMiddleware>();

    // Swagger documents every endpoint in the app including the ones that replace config.json and
    // the database. It stays available in Development and is otherwise off — it is not /api-prefixed,
    // so it was never covered by the old key check and was reachable anonymously on every instance.
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    app.MapControllers();
    app.MapHub<EventsHub>(HubOriginMiddleware.HubPath);

    // Pre-authentication bootstrap for the SPA. Carries no secret: it used to hand the instance API
    // key to any anonymous caller, which made the key check decorative — anyone who could reach the
    // page could read the credential that guarded it.
    app.MapGet("/initialize.json", async (MakiDbContext db, IAppSettings settings, CancellationToken ct) => Results.Json(new
    {
        apiRoot = "/api/v1",
        // Whether to ask for the blurred cover mosaic behind the sign-in card. The image itself
        // decides the rest: it 404s when too few Safe-rated covers exist.
        signInCovers = await settings.GetAsync(SettingKeys.SignInCoverMosaic, ct) == "true",
        // True while the placeholder account the migration created is unclaimed, which is what sends
        // both a fresh install and an upgraded single-user one through first-run setup.
        setupNeeded = await db.Users.AnyAsync(u => u.PendingSetup, ct),
        // Enough for the login page to draw itself and no more: whether to offer the button, what to
        // write on it, and whether the password form is admin-only. The authority, client id and
        // secret stay behind the admin settings endpoint.
        oidc = new
        {
            enabled = oidcOptions.Enabled,
            // Empty when no admin ever typed a label, rather than the English default: an admin's
            // own words go out verbatim, but "Single sign-on" itself has to go through the request's
            // own language, and the client already carries its own translated copy for this blank case.
            displayName = oidcOptions.DisplayNameIsCustom ? oidcOptions.DisplayName : string.Empty,
            localLoginRestricted = oidcOptions.OidcOnly
        }
    })).AllowAnonymous();

    // The SPA shell itself must stay anonymous, or the login page can never load — MapFallbackToFile
    // registers a real endpoint, so the authorization fallback policy would otherwise 401 every deep
    // link (/library, /login) on a fresh browser. index.html carries no data; the app fetches
    // /auth/me and routes itself to the login screen on a 401.
    app.MapFallbackToFile("index.html", spaFiles).AllowAnonymous();

    app.Run();
}
catch (HostAbortedException)
{
    // WebApplicationFactory and EF design-time tools abort Program.Main right after building the
    // host; keep the logger open because the caller is about to run that host.
    hostAborted = true;
    throw;
}
catch (Exception ex)
{
    startupLog.LogCritical(ex, "Maki terminated unexpectedly");
    Environment.ExitCode = 1;
}
finally
{
    if (!hostAborted)
    {
        Log.CloseAndFlush();
    }
}

static async Task TrackInFlightAsync(HttpContext context, RequestDelegate next, AppIdleActivity activity)
{
    activity.BeginInFlight();
    try
    {
        await next(context);
    }
    finally
    {
        activity.EndInFlight();
    }
}

static async Task TrackActivityAsync(HttpContext context, RequestDelegate next, AppIdleActivity activity)
{
    activity.BeginRequest();
    try
    {
        await next(context);
    }
    finally
    {
        activity.EndRequest();
    }
}

public partial class Program;
