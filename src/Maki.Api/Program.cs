using System.IO.Compression;
using System.Net;
using System.Threading.RateLimiting;
using Jeffijoe.MessageFormat;
using Maki.Api;
using Maki.Api.Http;
using Maki.Api.Komga;
using Maki.Api.Logging;
using Maki.Api.Services;
using Maki.Api.Services.Ocr;
using Maki.Api.Services.Upscaling;
using Maki.Api.Services.Watermarks;
using Maki.Core.Download;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Images.Upscaling;
using Maki.Core.Inbox;
using Maki.Core.Indexers;
using Maki.Core.Kavita;
using Maki.Core.Metadata;
using Maki.Core.Notifications;
using Maki.Core.Parsing;
using Maki.Core.Recommendations;
using Maki.Core.Scrobbling;
using Maki.Core.Sources;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Maki.Sources.AnimeSama;
using Maki.Sources.Asura;
using Maki.Sources.Atsumaru;
using Maki.Sources.BaoziManhua;
using Maki.Sources.ComicWalker;
using Maki.Sources.Common;
using Maki.Sources.CuuTruyen;
using Maki.Sources.Custom;
using Maki.Sources.Dynasty;
using Maki.Sources.FlameComics;
using Maki.Sources.GigaViewer;
using Maki.Sources.MangaDenizi;
using Maki.Sources.MangaDex;
using Maki.Sources.MangaFire;
using Maki.Sources.Mangakakalot;
using Maki.Sources.MangaKatana;
using Maki.Sources.MangaLib;
using Maki.Sources.MangaLivre;
using Maki.Sources.MangaPill;
using Maki.Sources.MangaPlus;
using Maki.Sources.MangaTaro;
using Maki.Sources.MangaTube;
using Maki.Sources.MangaWorld;
using Maki.Sources.Manhuagui;
using Maki.Sources.Manhwa18Net;
using Maki.Sources.ManhwaWeb;
using Maki.Sources.NaverWebtoon;
using Maki.Sources.Olympus;
using Maki.Sources.Rawkuma;
using Maki.Sources.SenManga;
using Maki.Sources.Shinigami;
using Maki.Sources.Suwayomi;
using Maki.Sources.Taiyo;
using Maki.Sources.Tapas;
using Maki.Sources.TCBScans;
using Maki.Sources.TeamX;
using Maki.Sources.Toonily;
using Maki.Sources.TopManhua;
using Maki.Sources.VoyceMe;
using Maki.Sources.Webtoons;
using Maki.Sources.WeebCentral;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Http;
using Serilog;

if (args is [UpscaleProbe.Argument, var probeRequest]) { Environment.ExitCode = UpscaleProbe.RunChild(probeRequest); return; }
if (args is [UpscaleGpuWorker.Argument, var workerOptions]) { Environment.ExitCode = UpscaleGpuWorker.RunChild(workerOptions); return; }
if (args is [UpscaleCheck.Argument, .. var checkArgs]) { Environment.ExitCode = UpscaleCheck.Run(checkArgs, Console.Out); return; }
if (args.Contains("--selftest")) { Environment.ExitCode = SelfTest.Run(Console.Out); return; }

AppPaths paths;
ConfigFileProvider configFile;
LoggingOptions loggingOptions;
LogRuntime logRuntime;
Microsoft.Extensions.Logging.ILogger startupLog;

try
{
    paths = new AppPaths();
    MakiLogging.Bootstrap(paths);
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
    const string MakiRepoUa = "Maki/1.0 (+https://github.com/OrbitMPGH/Maki)";
    const string MakiUa = "Maki/1.0 (+https://github.com/Maki)";
    const string BrowserUa = BrowserUserAgent.Value;

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
    });
    var s = builder.Services;

    builder.Host.UseSerilog();
    builder.WebHost.UseUrls(ConfigFileProvider.ListenUrl(configFile.Config));

    void AddHostedSingleton<T>() where T : class, IHostedService =>
        s.AddSingleton<T>().AddHostedService(sp => sp.GetRequiredService<T>());

    void AddArtifactHttp(string name, int timeoutMinutes = 30) =>
        s.AddHttpClient(name, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa); c.Timeout = TimeSpan.FromMinutes(timeoutMinutes); });

    void AddReviewHttp(string name, string baseUrl, string ua, int periodSeconds, string? accept = null)
    {
        var limiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(periodSeconds), burst: 3);
        s.AddHttpClient(name, c =>
            {
                c.BaseAddress = new Uri(baseUrl);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
                if (accept is not null) c.DefaultRequestHeaders.Accept.ParseAdd(accept);
                c.Timeout = TimeSpan.FromSeconds(20);
            })
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
    }

    void AddSourceHttp(string name, string? baseUrl, string source, int rps = 1, int burst = 2, int timeoutSeconds = 30,
        string? referrer = null, string ua = BrowserUa, int periodSeconds = 1, bool publicGuard = false, bool sameSite = false,
        Action<HttpClient>? configure = null)
    {
        var limiter = RateLimitingHandler.TokenBucket(rps, TimeSpan.FromSeconds(periodSeconds), burst: burst);
        var http = s.AddHttpClient(name, c =>
        {
            if (baseUrl is not null) c.BaseAddress = new Uri(baseUrl);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
            if (referrer is not null) c.DefaultRequestHeaders.Referrer = new Uri(referrer);
            configure?.Invoke(c);
        });
        if (publicGuard)
        {
            http.ForSource(source, PublicAddressGuard.CreateManualRedirectHandler)
                .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true));
            if (sameSite) http.AddHttpMessageHandler(() => new SameSiteRedirectHandler());
        }
        else
        {
            http.ForSource(source);
        }
        http.RateLimited(limiter, TimeSpan.FromSeconds(timeoutSeconds));
    }

    s.AddSingleton(paths).AddSingleton(configFile).AddSingleton(logRuntime).AddSingleton(LogBuffer.Shared);
    if (loggingOptions.AccessLog)
        s.AddSingleton(_ => new AccessLogWriter(MakiLogging.BuildAccessLog(paths, loggingOptions)));

    // No Cache=Shared: shared-cache table locks cause SQLITE_LOCKED stalls against WAL.
    s.AddDbContext<MakiDbContext>(o => o.UseSqlite($"Data Source={paths.DatabasePath}"));
    s.AddScoped<BackupService>();

    s.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }));

    // Manual redirects so SearchController's cover proxy validates every hop against its allowlist + public IP guard.
    s.AddHttpClient("covers", c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa); c.Timeout = TimeSpan.FromSeconds(60); })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler())
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    s.AddHttpClient(MangaBakaDumpService.HttpClientName, c =>
    {
        c.BaseAddress = new Uri("https://api.mangabaka.org/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa);
        c.Timeout = TimeSpan.FromMinutes(30);
    });

    AddReviewHttp(MalReviewClient.HttpClientName, "https://myanimelist.net/",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36", 1);
    AddReviewHttp(AniListReviewClient.HttpClientName, "https://graphql.anilist.co/", MakiUa, 2);
    AddReviewHttp(KitsuReactionClient.HttpClientName, "https://kitsu.app/api/edge/", MakiUa, 1, "application/vnd.api+json");
    s.AddSingleton<MalReviewClient>().AddSingleton<AniListReviewClient>()
        .AddSingleton<KitsuReactionClient>().AddSingleton<SeriesReviewService>();

    s.AddSingleton(new MangaBakaDumpOptions(paths.MangaBakaDbPath, paths.CacheDir, paths.SharesMangaBakaDump, paths.ConfigDir))
        .AddSingleton<MangaBakaDumpStatus>().AddSingleton<MangaBakaDumpService>()
        .AddSingleton<MangaBakaDumpRetry>().AddSingleton<MangaBakaLocalStore>()
        .AddSingleton(sp => new ScoreStandings(sp.GetRequiredService<MangaBakaDumpOptions>()))
        .AddSingleton<CatalogueIndexCache>().AddSingleton(SearchTuning.Default.Catalogue)
        .AddSingleton<IMetadataProvider, MangaBakaProvider>()
        .AddSingleton<CoverService>().AddSingleton<CoverFetcher>()
        .AddSingleton<SignInMosaicService>().AddSingleton<CoverAccentCache>()
        .AddSingleton(TasteTuning.Default).AddSingleton<BehavioralTasteService>()
        .AddSingleton(new RecoGraphOptions(paths.RecoGraphDbPath, paths.CacheDir))
        .AddSingleton<RecoGraphCache>().AddSingleton(RecoGraphTuning.Default)
        .AddSingleton(RecommenderTuning.Default);

    AddArtifactHttp(RecoGraphInstaller.HttpClientName, 10);
    s.AddSingleton<RecoGraphInstaller>();

    s.AddSingleton(new CoReadOptions(paths.CoReadDbPath, paths.CacheDir))
        .AddSingleton<CoReadCache>().AddSingleton(CoReadTuning.Default)
        .AddSingleton(new TasteVectorOptions(paths.TasteVectorsDbPath, paths.CacheDir))
        .AddSingleton(TasteVectorTuning.Default);
    AddArtifactHttp(TasteVectorInstaller.HttpClientName);
    s.AddSingleton<TasteVectorInstaller>();

    s.AddSingleton(new FeelVectorOptions(paths.FeelVectorsDbPath, paths.CacheDir));
    AddArtifactHttp(FeelVectorInstaller.HttpClientName);
    s.AddSingleton<FeelVectorInstaller>();

    AddArtifactHttp(CoReadInstaller.HttpClientName);
    s.AddSingleton<CoReadInstaller>();

    s.AddSingleton(new EaseOptions(paths.EaseDbPath, paths.CacheDir))
        .AddSingleton<EaseCache>().AddSingleton(EaseTuning.Default).AddSingleton(KnownTitleTuning.Default);
    AddArtifactHttp(EaseInstaller.HttpClientName);
    s.AddSingleton<EaseInstaller>();

    s.AddSingleton(new PageShareOptions(paths.PageShareDbPath, paths.CacheDir)).AddSingleton<PageShareCache>();
    AddArtifactHttp(PageShareInstaller.HttpClientName, 5);
    s.AddSingleton<PageShareInstaller>();
    s.AddSingleton(sp =>
    {
        var feelOptions = new PageShareOptions(paths.PageShareFeelDbPath, paths.CacheDir, Feel: true);
        var feelCache = new PageShareCache(feelOptions, sp.GetRequiredService<ILogger<PageShareCache>>());
        return new FeelPageShare(feelCache, new PageShareInstaller(
            sp.GetRequiredService<IHttpClientFactory>(), feelOptions, feelCache,
            sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<ILogger<PageShareInstaller>>()));
    });

    s.AddSingleton(new ReaderCohortOptions(paths.ReaderCohortsDbPath, paths.CacheDir))
        .AddSingleton(ReaderCohortTuning.Default).AddSingleton<ReaderCohortCache>();
    AddArtifactHttp(ReaderCohortInstaller.HttpClientName);
    s.AddSingleton<ReaderCohortInstaller>();

    s.AddSingleton<SeedWeightService>().AddScoped<RecommendationFeedbackService>()
        .AddHostedService<RecommendationFeedbackPruneService>()
        .AddSingleton<RecommendationService>().AddSingleton<RecentActivityRailService>()
        .AddSingleton<SideInterestRailService>().AddSingleton<DiscoverWeeklyService>()
        .AddSingleton<ReaderCohortService>().AddSingleton<ReaderCohortRailService>()
        .AddSingleton<TasteProfileService>().AddSingleton<TasteInsightsService>()
        .AddSingleton<TasteAvoidanceService>().AddSingleton<ReadingBehaviourService>()
        .AddSingleton<SimilarSeriesService>().AddSingleton<RabbitHoleService>()
        .AddSingleton<DiscoverService>().AddSingleton<SemanticSearchState>()
        .AddScoped<HiddenContentService>().AddScoped<ShortlistService>()
        .AddSingleton<ShortlistMergeService>().AddScoped<CustomRailService>();

    AddArtifactHttp(EmbeddingModelStore.HttpClientName);
    s.AddSingleton(sp =>
    {
        var settings = sp.GetRequiredService<IAppSettings>();
        var kind = settings.GetAsync(SettingKeys.RecommendationsEmbeddingModel).GetAwaiter().GetResult();
        if (string.Equals(kind, "large", StringComparison.OrdinalIgnoreCase))
        {
            kind = "base";
            settings.SetAsync(SettingKeys.RecommendationsEmbeddingModel, kind).GetAwaiter().GetResult();
        }
        return new EmbeddingOptions(paths.ModelsDir, paths.EmbeddingsDbPath, paths.CacheDir, EmbeddingModelProfile.Resolve(kind))
        {
            Enabled = !EmbeddingModelProfile.IsOff(kind),
        };
    });
    s.AddSingleton<EmbeddingModelStore>().AddSingleton<TextEmbedder>().AddSingleton<EmbeddingStore>()
        .AddSingleton<EmbeddingIndexStatus>().AddSingleton<SeriesEmbeddingIndexer>().AddSingleton<SemanticRecommender>()
        .AddSingleton<VectorIndexCache>().AddSingleton<MemoryDiagnostics>().AddSingleton<AppIdleActivity>()
        .AddSingleton<BackgroundWorkProbe>().AddSingleton<CoreIdleCleanup>().AddHostedService<StartupIdleTrimService>()
        .AddSingleton<ProcessCpuSampler>().AddScoped<HealthRunningWork>().AddSingleton<ArtifactBuildGate>()
        .AddSingleton(SearchTuning.Default).AddSingleton<SemanticSearcher>();

    AddArtifactHttp(PrebuiltIndexInstaller.HttpClientName);
    s.AddSingleton<PrebuiltIndexInstaller>();
    AddArtifactHttp(UpscaleModelStore.HttpClientName);
    AddArtifactHttp(GpuRuntime.HttpClientName);
    s.AddSingleton<EmbeddingModelSwitcher>();

    // Source HTTP clients. Rate-limited clients keep Timeout.InfiniteTimeSpan via RateLimited().
    AddSourceHttp(MangaDexSource.HttpClientName, "https://api.mangadex.org/", "mangadex", rps: 4, burst: 4, ua: MakiUa);

    s.AddHttpClient(PageDownloader.HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa);
            c.Timeout = TimeSpan.FromMinutes(2);
        })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    foreach (var (name, baseUrl, source) in new[]
             {
                 (MangaPillSource.HttpClientName, "https://mangapill.com/", "mangapill"),
                 (MangaKatanaSource.HttpClientName, "https://mangakatana.com/", "mangakatana"),
                 ($"source-{GigaViewerSites.ShonenJumpPlus.Name}", $"{GigaViewerSites.ShonenJumpPlus.BaseUrl}/", GigaViewerSites.ShonenJumpPlus.Name),
                 ($"source-{GigaViewerSites.ComicDays.Name}", $"{GigaViewerSites.ComicDays.BaseUrl}/", GigaViewerSites.ComicDays.Name),
                 ($"source-{GigaViewerSites.SundayWebry.Name}", $"{GigaViewerSites.SundayWebry.BaseUrl}/", GigaViewerSites.SundayWebry.Name),
                 ($"source-{GigaViewerSites.Magcomi.Name}", $"{GigaViewerSites.Magcomi.BaseUrl}/", GigaViewerSites.Magcomi.Name),
                 ($"source-{GigaViewerSites.TonarinoYj.Name}", $"{GigaViewerSites.TonarinoYj.BaseUrl}/", GigaViewerSites.TonarinoYj.Name),
                 ($"source-{GigaViewerSites.ComicZenon.Name}", $"{GigaViewerSites.ComicZenon.BaseUrl}/", GigaViewerSites.ComicZenon.Name),
                 ($"source-{GigaViewerSites.KurageBunch.Name}", $"{GigaViewerSites.KurageBunch.BaseUrl}/", GigaViewerSites.KurageBunch.Name),
                 (DynastySource.HttpClientName, "https://dynasty-scans.com/", "dynasty"),
                 (ManhwaWebSource.HttpClientName, ManhwaWebSource.ApiUrl + "/", "manhwaweb"),
                 (MangaDeniziSource.HttpClientName, "https://mangadenizi.net", "mangadenizi"),
                 (ComicWalkerSource.HttpClientName, "https://comic-walker.com/", "comicwalker"),
             })
        AddSourceHttp(name, baseUrl, source);

    AddSourceHttp(MangaDeniziSource.ImageHttpClientName, null, "mangadenizi", publicGuard: true);

    var gigaViewerImageLimiter = RateLimitingHandler.TokenBucket(2, TimeSpan.FromSeconds(1), burst: 4);
    foreach (var site in GigaViewerSites.All)
    {
        s.AddHttpClient(GigaViewerSource.ImageClientNameFor(site), c => c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa))
            .ForSource(site.Name, PublicAddressGuard.CreateManualRedirectHandler)
            .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
            .RateLimited(gigaViewerImageLimiter, TimeSpan.FromSeconds(30));
    }

    var shinigamiApiUrl = Environment.GetEnvironmentVariable("MAKI_SOURCE_SHINIGAMI_APIURL")?.TrimEnd('/') ?? "https://api.shngm.io";
    AddSourceHttp(ShinigamiSource.HttpClientName, $"{shinigamiApiUrl}/", "shinigami",
        configure: c => c.DefaultRequestHeaders.Accept.ParseAdd("application/json"));
    AddSourceHttp(TopManhuaSource.HttpClientName, "https://www.topmanhua.fan/", "topmanhua", referrer: "https://www.topmanhua.fan/");
    AddSourceHttp(WebtoonsSource.HttpClientName, "https://www.webtoons.com/", "webtoons", rps: 2, burst: 4, referrer: "https://www.webtoons.com/",
        configure: c => c.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "needGDPR=false; needCCPA=false; needCOPPA=false; ageGatePass=true"));

    var tcbBaseUrl = TCBScansSource.DefaultBaseUrl(Environment.GetEnvironmentVariable("MAKI_SOURCE_TCBSCANS_BASEURL")) + "/";
    AddSourceHttp(TCBScansSource.HttpClientName, tcbBaseUrl, "tcbscans", referrer: tcbBaseUrl);
    AddSourceHttp(AsuraSource.HttpClientName, "https://api.asurascans.com/", "asura", rps: 2, burst: 3, referrer: "https://asurascans.com/",
        configure: c => c.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://asurascans.com"));
    AddSourceHttp(MangaTaroSource.HttpClientName, "https://mangataro.org/", "mangataro", rps: 2, burst: 3, referrer: "https://mangataro.org/",
        configure: c =>
        {
            c.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://mangataro.org");
            c.DefaultRequestHeaders.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        });
    AddSourceHttp(VoyceMeSource.HttpClientName, "https://hasura.voyce.me/v1/graphql", "voyceme", referrer: "https://www.voyce.me/",
        configure: c => c.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.voyce.me"));
    AddSourceHttp(TapasSource.HttpClientName, "https://tapas.io/", "tapas", rps: 2, burst: 3, referrer: "https://tapas.io/",
        publicGuard: true, sameSite: true,
        configure: c =>
        {
            c.DefaultRequestHeaders.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "birthDate=1990-01-01; adjustedBirthDate=1990-01-01");
        });
    AddSourceHttp(SenMangaSource.HttpClientName, "https://raw.senmanga.com/", "senmanga", rps: 2, burst: 3, referrer: "https://raw.senmanga.com/");
    AddSourceHttp(BaoziManhuaSource.HttpClientName, "https://cn.baozimh.com/", "baozimanhua", rps: 2, burst: 3, referrer: "https://cn.baozimh.com/");
    AddSourceHttp(MangaLivreSource.HttpClientName, "https://mangalivre.to/", "mangalivre", rps: 2, burst: 3, referrer: "https://mangalivre.to/");
    AddSourceHttp(NaverWebtoonSource.HttpClientName, "https://comic.naver.com/", "naverwebtoon", rps: 2, burst: 4);
    AddSourceHttp(AtsumaruSource.HttpClientName, "https://atsu.moe/api/", "atsumaru", rps: 2, burst: 3, referrer: "https://atsu.moe/");

    var mangaPlusToken = Guid.NewGuid().ToString();
    AddSourceHttp(MangaPlusSource.HttpClientName, "https://jumpg-webapi.tokyo-cdn.com/api/", "mangaplus", rps: 2, burst: 3, timeoutSeconds: 60,
        referrer: "https://mangaplus.shueisha.co.jp/",
        configure: c =>
        {
            c.DefaultRequestHeaders.TryAddWithoutValidation("SESSION-TOKEN", mangaPlusToken);
            c.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://mangaplus.shueisha.co.jp");
        });

    var mangaLibApiUrl = (Environment.GetEnvironmentVariable("MAKI_SOURCE_MANGALIB_APIURL") ?? "https://api.cdnlibs.org").TrimEnd('/');
    AddSourceHttp(MangaLibSource.HttpClientName, $"{mangaLibApiUrl}/", "mangalib", referrer: "https://mangalib.me/",
        configure: c =>
        {
            c.DefaultRequestHeaders.TryAddWithoutValidation("Site-Id", "1");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

    var manhuaguiBaseUrl = (Environment.GetEnvironmentVariable("MAKI_SOURCE_MANHUAGUI_BASEURL")?.TrimEnd('/') ?? "https://www.manhuagui.com") + "/";
    AddSourceHttp(ManhuaguiSource.HttpClientName, manhuaguiBaseUrl, "manhuagui", rps: 1, burst: 1, periodSeconds: 2, referrer: manhuaguiBaseUrl,
        configure: c =>
        {
            c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "isAdult=1");
        });

    // UseCookies=false so MangaTubeSession's manual __mtbpass Cookie header is not merged by CookieContainer.
    var mangaTubeLimiter = RateLimitingHandler.TokenBucket(1, TimeSpan.FromSeconds(1), burst: 2);
    s.AddHttpClient(MangaTubeSource.HttpClientName, c =>
        {
            c.BaseAddress = new Uri("https://manga-tube.me/");
            c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa);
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
    s.AddHttpClient(ChallengeAwareFetcher.HttpClientName, c => c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa))
        .RoutesByProxy()
        .RateLimited(() => new PerHostRateLimitingHandler(challengeLimiters), TimeSpan.FromSeconds(30), treat503AsRateLimit: false);

    s.AddHttpClient(CustomSourceFetcher.HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa);
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes;
        })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new SameSiteRedirectHandler())
        .AddHttpMessageHandler(() => new RateLimitDetectingHandler(treat503AsRateLimit: false));
    s.AddHttpClient(CustomSourceFetcher.RepositoryHttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa);
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes;
        })
        .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true));
    s.AddHttpClient(CustomSource.PagesHttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa);
            c.Timeout = TimeSpan.FromMinutes(2);
            c.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    s.AddHttpClient(FlareSolverrClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(90));
    AddSourceHttp(CuuTruyenSource.HttpClientName, null, "cuutruyen", rps: 2, burst: 4, timeoutSeconds: 60, publicGuard: true);
    AddSourceHttp(TaiyoSource.HttpClientName, null, "taiyo", publicGuard: true);

    s.AddSingleton<SettingsService>().AddSingleton<IAppSettings>(sp => sp.GetRequiredService<SettingsService>())
        .AddScoped<IUserSettings, UserSettingsService>().AddSingleton<IUserSettingsStore, UserSettingsStoreService>()
        // No UseRequestLocalization: keep ambient culture invariant for chapter/size/date parsing; locale is scoped state.
        .AddSingleton<ServerCatalogs>().AddSingleton<IMessageFormatter>(_ => new MessageFormatter(useCache: true))
        .AddSingleton<IUserLocaleResolver, UserLocaleResolver>()
        .AddScoped<RequestLocaleContext>().AddScoped<IRequestLocale>(sp => sp.GetRequiredService<RequestLocaleContext>())
        .AddSingleton<IMessageCatalog, MessageCatalog>().AddScoped<ILocalizer, Localizer>().AddScoped<InboxRenderer>()
        .AddSingleton<KavitaUserResolver>()
        .AddSingleton<SourceProxyResolver>().AddSingleton<ISourceProxyResolver>(sp => sp.GetRequiredService<SourceProxyResolver>())
        .AddSingleton<FlareSolverrClient>()
        .AddSingleton<ChallengeAwareFetcher>().AddSingleton<IHtmlFetcher>(sp => sp.GetRequiredService<ChallengeAwareFetcher>());

    AddArtifactHttp(BrowserInstaller.HttpClientName);
    s.AddSingleton<BrowserInstaller>()
        .AddSingleton(sp => new HeadlessBrowserLauncher(sp.GetRequiredService<BrowserInstaller>())
        {
            ReleaseOthersIdleFor = BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable)) > 0
                ? HeadlessBrowserLauncher.DefaultReleaseOthersIdleFor
                : null,
        })
        .AddSingleton<MangaFireBrowser>()
        .AddSingleton(sp => new TopManhuaImageBrowser(
            sp.GetRequiredService<ChallengeAwareFetcher>(), sp.GetRequiredService<HeadlessBrowserLauncher>(),
            sp.GetRequiredService<ILogger<TopManhuaImageBrowser>>(),
            Path.Combine(sp.GetRequiredService<AppPaths>().DownloadCacheDir, "topmanhua")))
        .AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<MangaFireBrowser>())
        .AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<TopManhuaImageBrowser>());

    foreach (var sourceType in new[]
             {
                 typeof(MangaDexSource), typeof(TCBScansSource), typeof(AsuraSource), typeof(WebtoonsSource),
                 typeof(FlameComicsSource), typeof(MangaPlusSource), typeof(MangaFireSource), typeof(MangaPillSource),
                 typeof(WeebCentralSource), typeof(MangaKatanaSource), typeof(MangakakalotSource), typeof(TopManhuaSource),
                 typeof(AtsumaruSource), typeof(SenMangaSource), typeof(BaoziManhuaSource), typeof(MangaLivreSource),
                 typeof(ShonenJumpPlusSource), typeof(ComicDaysSource), typeof(SundayWebrySource), typeof(MagcomiSource),
                 typeof(TonarinoYjSource), typeof(ComicZenonSource), typeof(KurageBunchSource), typeof(ToonilySource),
                 typeof(MangaLibSource), typeof(DynastySource), typeof(AnimeSamaSource), typeof(ManhwaWebSource),
                 typeof(OlympusSource), typeof(ShinigamiSource), typeof(Manhwa18NetSource), typeof(CuuTruyenSource),
                 typeof(MangaWorldSource), typeof(NaverWebtoonSource), typeof(ManhuaguiSource), typeof(MangaTubeSource),
                 typeof(MangaDeniziSource), typeof(TaiyoSource), typeof(ComicWalkerSource), typeof(RawkumaSource),
                 typeof(TeamXSource), typeof(MangaTaroSource), typeof(VoyceMeSource), typeof(TapasSource),
             })
        s.AddSingleton(typeof(ISource), sourceType);

    s.AddSingleton<SuwayomiSettings>().AddSingleton<SuwayomiTokenStore>().AddSingleton<SuwayomiClient>()
        .AddSingleton<SuwayomiMangaIdCache>().AddSingleton(_ => new SuwayomiConnectionTester())
        .AddSingleton<ISourceProvider, SuwayomiSourceProvider>()
        .AddSingleton<CustomSourceFetcher>().AddSingleton<CustomSourceThrottle>().AddSingleton<CustomSourceStore>()
        .AddSingleton<CustomSourceFactory>().AddSingleton<ISourceProvider, CustomSourceProvider>()
        .AddScoped<CustomSourceService>().AddSingleton<CustomSourceProbe>().AddSingleton<SourceProxyTester>()
        .AddSingleton<CustomRepositoryStore>().AddSingleton<CustomRepositoryClient>().AddScoped<CustomRepositoryService>();

    AddSuwayomiClient(SuwayomiClient.HttpClientName, TimeSpan.FromSeconds(60), perRequest: true);
    AddSuwayomiClient(SuwayomiClient.PagesHttpClientName, TimeSpan.FromMinutes(2), perRequest: false);

    void AddSuwayomiClient(string name, TimeSpan timeout, bool perRequest)
    {
        var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = 4, QueueLimit = int.MaxValue, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
        var http = s.AddHttpClient(name, c =>
            {
                c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa);
                c.Timeout = perRequest ? Timeout.InfiniteTimeSpan : timeout;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        if (perRequest) http.AddHttpMessageHandler(() => new RequestTimeoutHandler(TimeSpan.FromMinutes(10)));
        http.AddHttpMessageHandler(sp => new SuwayomiOriginHandler(sp.GetRequiredService<SuwayomiSettings>()))
            .AddHttpMessageHandler(sp => new SuwayomiAuthHandler(sp.GetRequiredService<SuwayomiTokenStore>()))
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler())
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
        if (perRequest) http.AddHttpMessageHandler(() => new RequestTimeoutHandler(timeout));
    }

    s.AddSingleton<SourceRegistry>().AddSingleton<SourceAvailability>()
        .AddSingleton<PageDownloader>().AddSingleton<EventBroadcaster>();

    s.AddHttpClient(DiscordNotificationProvider.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddSingleton<INotificationCoverStore>(sp => sp.GetRequiredService<CoverService>());
    foreach (var providerType in new[]
             {
                 typeof(DiscordNotificationProvider), typeof(WebhookNotificationProvider), typeof(TelegramNotificationProvider),
                 typeof(NotifiarrNotificationProvider), typeof(NtfyNotificationProvider), typeof(GotifyNotificationProvider),
                 typeof(PushoverNotificationProvider), typeof(AppriseNotificationProvider), typeof(SlackWebhookNotificationProvider),
             })
        s.AddSingleton(typeof(INotificationProvider), providerType);
    s.AddSingleton<NotificationService>().AddSingleton<InboxAudienceResolver>().AddSingleton<InboxService>()
        .AddSingleton<WebPushKeys>();
    AddHostedSingleton<WebPushSender>();
    s.AddHttpClient(WebPushSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler);
    s.AddSingleton<AccountSecurityAlerts>().AddSingleton<FollowedCreatorReleaseService>()
        .AddSingleton<RelatedWorkWatchService>().AddSingleton<ReadingStatusAutoService>();

    s.AddHttpClient(UpdateCheckService.HttpClientName, c =>
    {
        c.BaseAddress = new Uri("https://api.github.com/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        c.Timeout = TimeSpan.FromSeconds(15);
    });
    s.AddHttpClient(UpdateCheckService.ReleasePageClientName, c =>
    {
        c.BaseAddress = new Uri("https://github.com/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa);
        c.Timeout = TimeSpan.FromSeconds(15);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    s.AddSingleton<UpdateCheckService>().AddSingleton<HostRestarter>();
    if (DesktopParentWatcher.Applies) s.AddHostedService<DesktopParentWatcher>();

    s.AddSingleton<HealthState>().AddScoped<HealthCheckService>().AddScoped<HealthMonitor>().AddScoped<ConnectionTestStore>();
    AddHostedSingleton<HealthSourceRecovery>();
    s.AddScoped<HealthScanService>().AddScoped<HealthMatchService>().AddScoped<HealthOperationService>()
        .AddScoped<ChapterFileDeletion>().AddScoped<RecycleBinService>().AddSingleton<RecycleBinMover>()
        .AddScoped<ReadFileCleanupService>().AddHostedService<HealthWorker>()
        .AddSingleton(TimeProvider.System)
        .AddSingleton<SourceChapterListCache>().AddSingleton<SourceExternalIdCache>().AddSingleton<SourceMatchSearchCache>()
        .AddSingleton<SourceOrderService>().AddSingleton<SourceScoutService>().AddSingleton<UpgradeScanTracker>()
        .AddSingleton<ChapterSourceResolver>().AddSingleton<DownloadPauseService>()
        .AddSingleton(sp => new DownloadDiskHold(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DownloadDiskHold>>()))
        .AddSingleton<DownloadQueueEta>().AddSingleton<DownloadQueueService>()
        .AddSingleton<IDownloadQueueLiveness, DownloadQueueLiveness>().AddSingleton<DownloadBatchNotifier>()
        .AddSingleton<RemovedQueueRows>().AddSingleton<IDownloadCooldown>(sp => sp.GetRequiredService<DownloadQueueService>())
        .AddSingleton<ChapterListingSchedule>().AddScoped<ChapterSyncService>().AddScoped<ReleaseOutlookService>()
        .AddScoped<ChapterFoldPreviewService>().AddScoped<ChapterPageCountService>()
        .AddScoped<IChapterPageHasher, ChapterPageHasher>().AddScoped<ChapterPageHashService>()
        .AddScoped<ChapterFoldService>().AddSingleton<ChapterFoldChecks>().AddSingleton<PageCountFailures>()
        .AddScoped<SourceMappingRemovalService>().AddScoped<SeriesArchiveService>().AddSingleton<RivalTitleProvider>()
        .AddScoped<SourceMatchService>().AddSingleton<SourceMatchQueue>()
        .AddSingleton<SourceComparePreviewService>().AddSingleton<SeriesPreviewService>()
        .AddHostedService<SourceMatchWorkerHostedService>()
        .AddScoped<ChapterDownloadProcessor>().AddScoped<LibraryImportService>().AddScoped<LibraryImportResolver>()
        .AddScoped<ManualImportService>().AddScoped<DropFolderImportService>().AddSingleton<DropFolderState>()
        .AddScoped<LibraryImportUndoService>().AddScoped<CbzLinkService>().AddScoped<ChapterFromFilesService>()
        .AddScoped<FileRelinkPlanner>().AddSingleton<ChapterFileQualityService>().AddScoped<ChapterFileMeasureService>()
        .AddScoped<PageConversionService>().AddScoped<PageConversionPlanService>().AddScoped<PageConversionPreviewService>()
        .AddScoped<PageConversionUndoService>().AddSingleton<PageConversionEstimateService>();
    AddHostedSingleton<PageConversionWorker>();
    AddHostedSingleton<CreditScanWorker>();
    AddHostedSingleton<WatermarkPages>();
    AddHostedSingleton<WatermarkScanWorker>();

    s.AddScoped<UpgradeEvaluationService>().AddScoped<UpgradeProfileSeeder>().AddScoped<SourceQualitySeeder>()
        .AddSingleton<SourceProbeService>().AddScoped<UpgradeScanService>().AddScoped<UpgradeRevertService>()
        .AddScoped<UpgradeTrashService>().AddScoped<TorrentUpgradeService>()
        .AddSingleton<VolumeFirstSearches>().AddSingleton<VolumeFirstDeferrals>().AddScoped<VolumeFirstGate>()
        .AddScoped<SeriesCreationService>().AddScoped<TagService>().AddScoped<AutoTagRuleService>()
        .AddScoped<RootFolderRoutingService>().AddScoped<NamingService>().AddScoped<SeriesRenameService>()
        .AddSingleton<SeriesBulkOperations>().AddScoped<RootFolderPathService>().AddHostedService<SeriesBulkWorker>()
        .AddScoped(sp => new SeriesMoveService(sp.GetRequiredService<MakiDbContext>(),
            sp.GetRequiredService<ICurrentUser>(), sp.GetRequiredService<KavitaScanService>(),
            sp.GetRequiredService<ILogger<SeriesMoveService>>(), sp.GetRequiredService<ReaderArchiveCache>()))
        .AddScoped<TorrentImportService>().AddScoped<SeriesMetadataRefreshService>().AddScoped<SeriesMetadataChangeLog>()
        .AddScoped<ImageCacheRebuildService>().AddSingleton<ImageCacheRebuildStatus>()
        .AddScoped<ReleaseService>().AddSingleton<TorrentPollState>()
        .AddSingleton<IStalledDownloadResearch, StalledDownloadResearch>().AddSingleton<ReleaseSearchCache>()
        .AddScoped<StatsEventService>().AddScoped<StatsBackfillService>().AddScoped<SeriesIdentityService>()
        .AddScoped<SeriesIdentityRepairService>().AddScoped<ImportPathRepairService>()
        .AddScoped<ChapterFileDuplicateRepairService>().AddScoped<BaoziChapterRenumberRepairService>()
        .AddScoped<ActivityStatsService>().AddScoped<UserViewResolver>().AddScoped<LibraryCompositionService>()
        .AddScoped<StatsInsightsService>().AddScoped<StatsStandingService>().AddScoped<ReadingSessionService>()
        .AddScoped<ReadingSessionBackfillService>().AddScoped<SeriesCompletionBackfillService>()
        .AddMemoryCache().AddSingleton<IUserSnapshotCache, UserSnapshotCache>()
        .AddScoped<UserMetricsService>().AddScoped<AchievementService>();
    AddHostedSingleton<AchievementEvaluationQueue>();

    s.AddSingleton<ReadingProgressGate>().AddScoped<ReadingProgressService>()
        .AddSingleton<ReaderArchiveCache>().AddSingleton<ReaderPageSizes>()
        .AddSingleton<KavitaProgressPusher>().AddSingleton<ExternalReadSyncService>()
        .AddSingleton<VolumeBoundaryService>().AddSingleton<KavitaReadImportService>().AddSingleton<KavitaLiveCoverage>();
    AddHostedSingleton<KavitaLiveReadSync>();

    s.AddSingleton<ReadingAwareQueueBump>().AddScoped<ReaderService>().AddScoped<ReaderThumbnailCache>()
        .AddSingleton<ReaderRecapCache>().AddSingleton<ReaderCreditsCache>().AddSingleton<CreditStore>()
        .AddSingleton<CreditStrips>().AddSingleton<CreditBank>().AddSingleton<CreditNoticeStore>()
        .AddScoped<CreditGroupsService>()
        .AddSingleton(sp => new PageTextReader(sp.GetRequiredService<ILogger<PageTextReader>>()))
        .AddSingleton<IPageTextReader>(sp => sp.GetRequiredService<PageTextReader>())
        .AddScoped<ContinueReadingService>().AddScoped<ReadingTrailService>().AddScoped<ReadingStatusService>()
        .AddScoped<ReadingProfileService>()
        .AddScoped<EnhanceAvailability>().AddSingleton<UpscaleModelCatalog>()
        .AddSingleton(sp => ActivatorUtilities.CreateInstance<UpscaleModelStore>(
            sp, Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder)))
        .AddSingleton<OpenVinoRuntime>().AddSingleton<GpuRuntime>()
        .AddSingleton<UpscaleProbe>().AddSingleton<IUpscaleProbe>(sp => sp.GetRequiredService<UpscaleProbe>())
        .AddSingleton<UpscaleEngineState>().AddSingleton<UpscaleCalibration>().AddSingleton<UpscaleGpu>()
        .AddSingleton<UpscaleEngines>().AddSingleton<OnnxPageUpscaler>().AddSingleton<UpscaleSetup>()
        .AddSingleton<IPageUpscaler>(sp => sp.GetRequiredService<OnnxPageUpscaler>())
        .AddSingleton<UpscaleCache>().AddSingleton<UpscaleQueue>();
    AddHostedSingleton<UpscaleWorker>();
    AddHostedSingleton<UpscalePrepareService>();

    s.AddScoped<ReadingTimeEstimateService>().AddScoped<SeriesReadingStatsService>()
        .AddScoped<OpdsCatalogService>().AddScoped<OpdsAccessService>()
        .AddScoped<KomgaAuthenticator>().AddScoped<KomgaAuthFilter>().AddScoped<KomgaCatalogService>();
    AddHostedSingleton<OpdsProgressWriter>();
    s.AddScoped<KoreaderDocumentIndexer>().AddScoped<KoreaderSyncService>();
    AddHostedSingleton<KoreaderPushWriter>();

    foreach (var indexerClient in new[] { ProwlarrClient.HttpClientName, JackettClient.HttpClientName })
        s.AddHttpClient(indexerClient, c => c.Timeout = TimeSpan.FromSeconds(100))
            .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(ReleaseIndexerBase.DownloadHttpClientName)
        .ConfigurePrimaryHttpMessageHandler(ReleaseIndexerBase.CreateDownloadLinkHandler)
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    s.AddSingleton<IReleaseIndexer, ProwlarrClient>().AddSingleton<IReleaseIndexer, JackettClient>()
        .AddSingleton<IndexerRegistry>()
        .AddSingleton<ITorrentClient, QBittorrentClient>().AddSingleton<ITorrentClient, TransmissionClient>()
        .AddSingleton<ITorrentClient, DelugeClient>().AddSingleton<TorrentClientRegistry>()
        .AddHostedService<DownloadWorkerHostedService>();

    s.AddHttpClient(KavitaClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddSingleton<KavitaClient>();
    AddHostedSingleton<KavitaScanService>();

    s.AddHttpClient(AniListTracker.HttpClientName, c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa);
            c.Timeout = TimeSpan.FromSeconds(30);
        })
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddSingleton(new ScrobbleTrackerOptions(
        AniListApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_ANILIST_API") ?? "https://graphql.anilist.co",
        AniListOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_ANILIST_OAUTH") ?? "https://anilist.co/api/v2/oauth",
        MalApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MAL_API") ?? "https://api.myanimelist.net/v2",
        MalOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MAL_OAUTH") ?? "https://myanimelist.net/v1/oauth2",
        MangaBakaApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MANGABAKA_API") ?? "https://api.mangabaka.org",
        KitsuApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_KITSU_API") ?? "https://kitsu.app/api/edge",
        KitsuOAuthUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_KITSU_OAUTH") ?? "https://kitsu.app/api/oauth",
        MangaUpdatesApiUrl: Environment.GetEnvironmentVariable("MAKI_SCROBBLE_MANGAUPDATES_API") ?? "https://api.mangaupdates.com/v1"));
    s.AddSingleton<IScrobbleTokenStore, ScrobbleTokenStore>()
        .AddSingleton<AniListTracker>().AddSingleton<MalTracker>().AddSingleton<MangaBakaTracker>()
        .AddSingleton<KitsuTracker>().AddSingleton<MangaUpdatesTracker>().AddSingleton<ScrobbleService>()
        .AddSingleton<IScrobbleTracker>(sp => sp.GetRequiredService<AniListTracker>())
        .AddSingleton<IScrobbleTracker>(sp => sp.GetRequiredService<MalTracker>())
        .AddSingleton<IScrobbleTracker>(sp => sp.GetRequiredService<MangaBakaTracker>())
        .AddSingleton<IScrobbleTracker>(sp => sp.GetRequiredService<KitsuTracker>())
        .AddSingleton<IScrobbleTracker>(sp => sp.GetRequiredService<MangaUpdatesTracker>())
        .AddSingleton<ImportListService>().AddScoped<SeriesRequestSubmitter>()
        .AddSingleton<AnimeSignalSources>().AddSingleton<AnimeSignalSyncService>()
        .AddScoped<AnimeResumeService>().AddSingleton<AnimeResumePendingService>()
        .AddSingleton<PendingReadImportService>().AddScoped<MihonImportService>();

    var oidcOptions = new OidcRuntimeOptions();
    oidcOptions.Load(paths.DatabasePath);
    s.AddMakiAuth(paths, oidcOptions);

    s.AddControllers(o =>
        {
            o.Filters.Add<AntiforgeryCookieFilter>();
            if (o.OutputFormatters.OfType<HttpNoContentOutputFormatter>().FirstOrDefault() is { } f)
                f.TreatNullValueAsNoContent = false;
        })
        .AddJsonOptions(o => Maki.Api.Json.MakiJson.ApplyConverters(o.JsonSerializerOptions));
    s.AddSignalR().AddJsonProtocol(o => Maki.Api.Json.MakiJson.ApplyConverters(o.PayloadSerializerOptions));
    s.AddExceptionHandler<UnhandledExceptionHandler>().AddHttpContextAccessor();
    if (builder.Environment.IsDevelopment()) s.AddEndpointsApiExplorer().AddSwaggerGen();

    s.AddQuartz(q =>
    {
        q.UseDefaultThreadPool(tp => tp.MaxConcurrency = 20);
        q.AddJobListener<HealthJobListener>();
        q.AddJobListener<StartupRuns>();

        void Simple<TJob>(string id, TimeSpan delay, TimeSpan interval, bool fireNow = false) where TJob : IJob =>
            q.ScheduleJob<TJob>(t => t.WithIdentity(id).StartAt(DateTimeOffset.UtcNow + delay).WithSimpleSchedule(sc =>
            {
                sc.WithInterval(interval).RepeatForever();
                if (fireNow) sc.WithMisfireHandlingInstructionFireNow();
            }));

        void Keyed<TJob>(JobKey key, string triggerId, TimeSpan delay, TimeSpan interval,
            bool fireNow = false, bool nextRemaining = false, bool durable = false, Action<IJobConfigurator>? cfg = null) where TJob : IJob
        {
            q.AddJob<TJob>(j =>
            {
                j.WithIdentity(key);
                if (durable) j.StoreDurably();
                cfg?.Invoke(j);
            });
            q.AddTrigger(t => t.ForJob(key).WithIdentity(triggerId).StartAt(DateTimeOffset.UtcNow + delay).WithSimpleSchedule(sc =>
            {
                sc.WithInterval(interval).RepeatForever();
                if (fireNow) sc.WithMisfireHandlingInstructionFireNow();
                else if (nextRemaining) sc.WithMisfireHandlingInstructionNextWithRemainingCount();
            }));
        }

        Simple<RefreshMonitoredSeriesJob>("refresh-monitored", TimeSpan.FromMinutes(20), RefreshMonitoredSeriesJob.Tick);
        Simple<MetadataRefreshJob>("metadata-refresh", TimeSpan.FromMinutes(15), TimeSpan.FromHours(24), fireNow: true);
        Simple<HousekeepingJob>("housekeeping", TimeSpan.FromHours(1), TimeSpan.FromHours(24), fireNow: true);
        Simple<ReadFileCleanupJob>("read-file-cleanup", TimeSpan.FromMinutes(30), TimeSpan.FromHours(6), fireNow: true);
        Simple<CustomSourceHealthJob>("custom-source-health", TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));
        Simple<CustomSourceRepositoryJob>("custom-source-repositories", TimeSpan.FromMinutes(20), TimeSpan.FromHours(24));
        Keyed<HealthCheckJob>(HealthCheckJob.Key, "health-check", TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(15));
        Simple<CompletedDownloadJob>("completed-downloads", TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        Simple<TorrentRemovalJob>("torrent-removal", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));
        Simple<RetryFailedDownloadsJob>("retry-failed-downloads", TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
        Keyed<SmartDownloadJob>(SmartDownloadJob.Key, "smart-download-trigger", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), durable: true);
        Keyed<ScrobbleJob>(ScrobbleJob.Key, "scrobble-trigger", TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1),
            cfg: j => j.SetJobData(new JobDataMap { { ScrobbleJob.ForceKey, false } }));
        Keyed<DropFolderImportJob>(DropFolderImportJob.Key, "drop-folder-import-trigger", TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        Keyed<ImportListJob>(ImportListJob.Key, "import-lists-trigger", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1));
        Keyed<AnimeSignalJob>(AnimeSignalJob.Key, "anime-signal-trigger", TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), fireNow: true,
            cfg: j => j.SetJobData(new JobDataMap { { AnimeSignalJob.ForceKey, false } }));

        var downloadAtBoot = !File.Exists(paths.MangaBakaDbPath) && !paths.SharesMangaBakaDump &&
                             Environment.GetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD") != "0";
        q.AddJob<MangaBakaDumpRefreshJob>(j => j.WithIdentity(MangaBakaDumpRefreshJob.Key));
        q.AddTrigger(t => t.ForJob(MangaBakaDumpRefreshJob.Key).WithIdentity(MangaBakaDumpRetry.ScheduleTriggerKey)
            .StartAt(downloadAtBoot ? DateTimeOffset.UtcNow.AddSeconds(5) : DateTimeOffset.UtcNow.AddMinutes(2))
            .WithSimpleSchedule(sc => sc.WithIntervalInHours(6).RepeatForever().WithMisfireHandlingInstructionFireNow()));

        q.AddJob<MangaBakaTableBackfillJob>(j => j.WithIdentity(MangaBakaTableBackfillJob.Key));
        q.AddTrigger(t => t.ForJob(MangaBakaTableBackfillJob.Key).WithIdentity("mangabaka-table-backfill-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(10)));

        q.AddJob<ScoreStandingsWarmJob>(j => j.WithIdentity(ScoreStandingsWarmJob.Key).StoreDurably());
        q.AddTrigger(t => t.ForJob(ScoreStandingsWarmJob.Key).WithIdentity("score-standings-warm-trigger")
            .StartAt(DateTimeOffset.UtcNow.AddSeconds(15)));

        Keyed<PrebuiltIndexJob>(PrebuiltIndexJob.Key, "prebuilt-index-trigger", TimeSpan.FromMinutes(3), TimeSpan.FromHours(24), fireNow: true);
        Keyed<RecoGraphJob>(RecoGraphJob.Key, "reco-graph-trigger", TimeSpan.FromMinutes(4), TimeSpan.FromHours(24), fireNow: true);
        Keyed<CoReadJob>(CoReadJob.Key, "coread-graph-trigger", TimeSpan.FromMinutes(5), TimeSpan.FromHours(24), fireNow: true);
        Keyed<TasteVectorJob>(TasteVectorJob.Key, "taste-vectors-trigger", TimeSpan.FromMinutes(6), TimeSpan.FromHours(24), fireNow: true);
        Keyed<FeelVectorJob>(FeelVectorJob.Key, "feel-vectors-trigger", TimeSpan.FromMinutes(6.5), TimeSpan.FromHours(24), fireNow: true);
        Keyed<EaseJob>(EaseJob.Key, "ease-table-trigger", TimeSpan.FromMinutes(7), TimeSpan.FromHours(24), fireNow: true);
        Keyed<PageShareJob>(PageShareJob.Key, "page-share-trigger", TimeSpan.FromMinutes(7.5), TimeSpan.FromHours(24), fireNow: true);
        Keyed<ReaderCohortJob>(ReaderCohortJob.Key, "reader-cohorts-trigger", TimeSpan.FromMinutes(8), TimeSpan.FromHours(24), fireNow: true);
        Keyed<FollowedCreatorReleaseJob>(FollowedCreatorReleaseJob.Key, "followed-creator-releases-trigger", TimeSpan.FromMinutes(20), TimeSpan.FromHours(24), fireNow: true);
        Keyed<DiscoverWeeklyJob>(DiscoverWeeklyJob.Key, "discover-weekly-trigger", TimeSpan.FromMinutes(12), TimeSpan.FromMinutes(30), nextRemaining: true);
        Keyed<RelatedWorkWatchJob>(RelatedWorkWatchJob.Key, "related-work-watch-trigger", TimeSpan.FromMinutes(22), TimeSpan.FromHours(24), fireNow: true);
        Keyed<ReadingStatusAutoJob>(ReadingStatusAutoJob.Key, "reading-status-rules-trigger", TimeSpan.FromMinutes(25), TimeSpan.FromHours(6), fireNow: true);
        Keyed<DiscoverCacheWarmJob>(DiscoverCacheWarmJob.Key, DiscoverCacheWarmJob.ScheduledTriggerName, TimeSpan.FromMinutes(5), TimeSpan.FromHours(12), fireNow: true);
        Keyed<EmbedderIdleUnloadJob>(EmbedderIdleUnloadJob.Key, "embedder-idle-unload-trigger", TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        Keyed<UpscalerIdleUnloadJob>(UpscalerIdleUnloadJob.Key, "upscaler-idle-unload-trigger", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        Keyed<ArtifactIdleUnloadJob>(ArtifactIdleUnloadJob.Key, "artifact-idle-unload-trigger", TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        Keyed<BrowserIdleShutdownJob>(BrowserIdleShutdownJob.Key, "browser-idle-shutdown-trigger", TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(1));
        Keyed<ScheduledBackupJob>(ScheduledBackupJob.Key, "scheduled-backup-trigger", TimeSpan.FromMinutes(25), TimeSpan.FromHours(1), fireNow: true);
        q.AddJob<ImageCacheRebuildJob>(j => j.WithIdentity(ImageCacheRebuildJob.Key).StoreDurably());
        q.AddJob<EmbeddingIndexJob>(j => j.WithIdentity(EmbeddingIndexJob.Key).StoreDurably());
        Keyed<ChapterFileMeasureJob>(ChapterFileMeasureJob.Key, "chapter-file-measure-trigger", TimeSpan.FromMinutes(15), TimeSpan.FromHours(6), fireNow: true, durable: true);
        Keyed<ChapterPageCountJob>(ChapterPageCountJob.Key, "chapter-page-count-trigger", TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), nextRemaining: true, durable: true);
        Keyed<KoreaderDocumentIndexJob>(KoreaderDocumentIndexJob.Key, "koreader-document-index-trigger", TimeSpan.FromMinutes(18), TimeSpan.FromHours(24), fireNow: true, durable: true);
        Keyed<UpgradeScanJob>(UpgradeScanJob.Key, "upgrade-scan-trigger", TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(15), durable: true);
        Keyed<UpgradeVolumeSearchJob>(UpgradeVolumeSearchJob.Key, "upgrade-volume-search-trigger", TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(30), durable: true);
        Keyed<CheckForUpdatesJob>(CheckForUpdatesJob.Key, "check-for-updates-trigger", TimeSpan.FromMinutes(1), TimeSpan.FromHours(24), fireNow: true);
    });
    s.AddQuartzHostedService(o => o.WaitForJobsToComplete = true)
        .AddHostedService<QuartzShutdownInterrupter>()
        .AddSingleton<StartupSequence>().AddHostedService<StartupSequenceService>();

    // Registered last so OutboundHttpLoggingHandler sits innermost (inside retries and below rate limiters).
    s.AddTransient<OutboundHttpLoggingHandler>();
    s.ConfigureAll<HttpClientFactoryOptions>(options =>
        options.HttpMessageHandlerBuilderActions.Add(hb =>
            hb.AdditionalHandlers.Add(hb.Services.GetRequiredService<OutboundHttpLoggingHandler>())));

    s.AddResponseCompression(o =>
    {
        o.EnableForHttps = true;
        o.Providers.Add<BrotliCompressionProvider>();
        o.Providers.Add<GzipCompressionProvider>();
        o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/atom+xml"]);
    });
    s.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
    s.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
    s.Configure<HostOptions>(o => o.ServicesStartConcurrently = true);

    var app = builder.Build();
    DataDiagnostics.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Maki.Data");
    app.Lifetime.ApplicationStopped.Register(() => SqliteStartup.Release(paths));

    using (var scope = app.Services.CreateScope())
    {
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<MakiDbContext>();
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
            preMigrationBackup = sp.GetRequiredService<BackupService>().CreateAsync("auto", CancellationToken.None).GetAwaiter().GetResult();
        }

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var migrationLock = SqliteStartup.AloneAtStart(paths)
            ? MigrationLock.ClearAbandoned(db.Database, new DateTimeOffset(self.StartTime))
            : MigrationLockState.None;
        if (migrationLock == MigrationLockState.Cleared)
            startupLog.LogWarning("Cleared the migration lock a previous start left when it stopped during a database upgrade");
        else if (migrationLock == MigrationLockState.KeptNewer)
            startupLog.LogInformation("Left the migration lock in place: it was taken after this process started, so another start may hold it");

        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        if (pending.Count > 0 || freshDatabase)
        {
            try { db.Database.Migrate(); }
            catch (Exception ex) { MigrationErrorMarker.Write(sp.GetRequiredService<AppPaths>().ConfigDir, ex); throw; }
        }
        try { sp.GetRequiredService<HealthOperationService>().RecoverAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { startupLog.LogError(ex, "Recovering interrupted health operations failed; continuing startup"); }
        SqliteStartup.KeepAttached(paths);

        VersionHistory.RecordAsync(sp.GetRequiredService<IAppSettings>(), VersionInfo.Version, freshDatabase).GetAwaiter().GetResult();

        if (preMigrationBackup is { } backup)
        {
            sp.GetRequiredService<InboxService>().RaiseAsync(InboxEventType.BackupFinished,
                new InboxMessage("inbox.backup.preUpgrade", InboxMessage.Args(new { name = backup.Name, count = pending.Count }), "/settings?tab=system&s=backup"),
                InboxAudience.Admins).GetAwaiter().GetResult();
        }

        sp.GetRequiredService<StatsBackfillService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<UpgradeProfileSeeder>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<SourceQualitySeeder>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<ReadingSessionBackfillService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<SeriesCompletionBackfillService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<SeriesIdentityRepairService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<ImportPathRepairService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            sp.GetRequiredService<ShortlistMergeService>()
                .RekeyIfChangedAsync(sp.GetRequiredService<IAppSettings>(), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            sp.GetRequiredService<ILogger<ShortlistMergeService>>()
                .LogWarning(ex, "Could not move shortlist entries onto merged MangaBaka ids at startup");
        }
        sp.GetRequiredService<OidcLoginIssuerRepairService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<ChapterFileDuplicateRepairService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        sp.GetRequiredService<BaoziChapterRenumberRepairService>().RunOnceAsync(CancellationToken.None).GetAwaiter().GetResult();

        app.Services.GetRequiredService<AuthRuntimeOptions>().LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult();
        app.Services.GetRequiredService<SettingsService>().Invalidate();
        app.Services.GetRequiredService<SourceRegistry>().ReloadAsync(CancellationToken.None).GetAwaiter().GetResult();

        var parsingProfile = NameParsingProfile.FromSetting(app.Services.GetRequiredService<SettingsService>()
            .GetAsync(SettingKeys.ParsingLanguages, CancellationToken.None).GetAwaiter().GetResult());
        if (parsingProfile.Languages.Count > 0) NameParsingProfile.Current = parsingProfile;
    }

    EfQueryCache.Shared.EvictDesignTimeModels();
    NativeHeap.Trim();
    var idleActivity = app.Services.GetRequiredService<AppIdleActivity>();
    var authOptions = app.Services.GetRequiredService<AuthRuntimeOptions>();

    if (oidcOptions.Enabled)
    {
        startupLog.LogInformation("Single sign-on enabled against {Authority}{Only}{Provision}",
            oidcOptions.Authority,
            oidcOptions.OidcOnly ? "; local password login is admin-only" : string.Empty,
            oidcOptions.AutoProvision ? "; auto-provisioning is on" : string.Empty);
        if (!oidcOptions.AuthorityIsHttps)
            startupLog.LogWarning("The single sign-on issuer is plain HTTP. The id_token is signed either way, "
                + "but the discovery document and signing keys are fetched in the clear; anyone who "
                + "can rewrite them chooses the key that signs your users' identities");
        if (OidcRuntimeOptions.BreakGlassSet)
            startupLog.LogWarning("{Variable} is set; local password login is available to every account", OidcRuntimeOptions.BreakGlassVariable);
    }

    if (authOptions.TrustedProxies.Count > 0)
    {
        var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        forwarded.KnownProxies.Clear();
        forwarded.KnownIPNetworks.Clear();
        foreach (var entry in authOptions.TrustedProxies)
        {
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out var proxy, out var network))
                startupLog.LogWarning("Ignoring trusted proxy entry {Entry}: not an address or CIDR network", entry);
            else if (network is { } known) forwarded.KnownIPNetworks.Add(known);
            else forwarded.KnownProxies.Add(proxy!);
        }
        if (forwarded.KnownProxies.Count > 0 || forwarded.KnownIPNetworks.Count > 0) app.UseForwardedHeaders(forwarded);
        else startupLog.LogWarning("No usable trusted proxy entry; forwarded headers are ignored");
    }

    app.UseMiddleware<UntrustedForwardedForWarning>();
    if (loggingOptions.AccessLog) app.UseMiddleware<AccessLogMiddleware>();

    app.UseSerilogRequestLogging(o =>
    {
        o.GetLevel = HttpRequestLogPolicy.For(() => logRuntime.Options);
        o.MessageTemplate = "{RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0} ms";
    });

    if (authOptions.RequireHttps) app.UseHsts();
    app.UseMiddleware<SecurityHeadersMiddleware>();

    // Restore HSTS and security headers cleared by ExceptionHandlerMiddleware.
    app.Use(async (context, next) =>
    {
        var kept = context.Response.Headers.ToList();
        context.Response.OnStarting(() =>
        {
            foreach (var (name, value) in kept) context.Response.Headers.TryAdd(name, value);
            return Task.CompletedTask;
        });
        await next();
    });
    app.UseExceptionHandler(errorApp => errorApp.Run(context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return Task.CompletedTask;
    }));
    app.Use(async (context, next) =>
    {
        try { await next(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
    });

    // Static SPA assets must precede auth so the fail-closed fallback policy does not 401 /assets/*.
    var spaFiles = new StaticFileOptions
    {
        FileProvider = new PrecompressedFileProvider(app.Environment.WebRootFileProvider, app.Services.GetRequiredService<IHttpContextAccessor>()),
        OnPrepareResponse = c =>
        {
            c.Context.Response.Headers.CacheControl = c.Context.Request.Path.StartsWithSegments("/assets")
                ? "public, max-age=31536000, immutable" : "no-cache";
            PrecompressedFileProvider.Apply(c);
        }
    };
    app.UseDefaultFiles();
    app.UseStaticFiles(spaFiles);
    app.Use(next => context => AppIdleActivity.ClassifyPath(context.Request.Path) switch
    {
        RequestTrackingMode.Bypass => next(context),
        RequestTrackingMode.InFlightOnly => TrackInFlightAsync(context, next, idleActivity),
        _ => TrackActivityAsync(context, next, idleActivity),
    });
    app.UseResponseCompression();

    app.UseMiddleware<LoginRateLimitMiddleware>();
    app.UseAuthentication();
    app.UseMiddleware<RequestLocaleMiddleware>();
    app.UseMiddleware<CurrentUserMiddleware>();
    app.UseAuthorization();
    app.UseMiddleware<HubOriginMiddleware>();
    app.UseMiddleware<AntiforgeryTokenMiddleware>();
    app.UseMiddleware<ApiETagMiddleware>();

    if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }

    app.MapControllers();
    app.MapHub<EventsHub>(HubOriginMiddleware.HubPath);

    app.MapGet("/initialize.json", async (MakiDbContext db, IAppSettings settings, CancellationToken ct) => Results.Json(new
    {
        apiRoot = "/api/v1",
        signInCovers = await settings.GetAsync(SettingKeys.SignInCoverMosaic, ct) == "true",
        setupNeeded = await db.Users.AnyAsync(u => u.PendingSetup, ct),
        oidc = new
        {
            enabled = oidcOptions.Enabled,
            displayName = oidcOptions.DisplayNameIsCustom ? oidcOptions.DisplayName : string.Empty,
            localLoginRestricted = oidcOptions.OidcOnly
        }
    })).AllowAnonymous();

    app.MapFallbackToFile("index.html", spaFiles).AllowAnonymous();
    app.Run();
}
catch (HostAbortedException)
{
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
    if (!hostAborted) Log.CloseAndFlush();
}

static async Task TrackInFlightAsync(HttpContext context, RequestDelegate next, AppIdleActivity activity)
{
    activity.BeginInFlight();
    try { await next(context); } finally { activity.EndInFlight(); }
}

static async Task TrackActivityAsync(HttpContext context, RequestDelegate next, AppIdleActivity activity)
{
    activity.BeginRequest();
    try { await next(context); } finally { activity.EndRequest(); }
}

public partial class Program;
