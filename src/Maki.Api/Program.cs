using System.Threading.RateLimiting;
using Jeffijoe.MessageFormat;
using Maki.Api;
using Maki.Api.Http;
using Maki.Api.Komga;
using Maki.Api.Logging;
using Maki.Sources.AnimeSama;
using Maki.Sources.Asura;
using Maki.Sources.Atsumaru;
using Maki.Sources.BaoziManhua;
using Maki.Sources.ComicWalker;
using Maki.Sources.CuuTruyen;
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
try {
    paths = new AppPaths();
    MakiLogging.Bootstrap(paths);
    RestoreBootstrap.ApplyPendingRestore(paths, MakiLogging.CreateLogger("Restore"));
    configFile = new ConfigFileProvider(paths);
    loggingOptions = LoggingOptions.From(configFile.Config);
    logRuntime = MakiLogging.Configure(paths, loggingOptions);
    startupLog = MakiLogging.CreateLogger("Startup");
    SqliteStartup.Prepare(paths, startupLog);
} catch (Exception ex) when (ex is not HostAbortedException) {
    Console.Error.WriteLine($"Maki could not start: {ex.Message}");
    try { MakiLogging.CreateLogger("Startup").LogCritical(ex, "Maki terminated unexpectedly"); } catch { }
    Serilog.Log.CloseAndFlush();
    Environment.ExitCode = 1;
    return;
}

var hostAborted = false;
try {
    const string MakiRepoUa = "Maki/1.0 (+https://github.com/OrbitMPGH/Maki)", MakiUa = "Maki/1.0 (+https://github.com/Maki)";
    const string BrowserUa = BrowserUserAgent.Value;
    static TimeSpan Sec(double v) => Secs(v);
    static TimeSpan Min(double v) => Mins(v);
    static TimeSpan Hr(double v) => Hours(v);
    static string Env(string key, string fallback) => Environment.GetEnvironmentVariable(key) ?? fallback;

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
        Args = args,
        ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null
    });
    var s = builder.Services;
    builder.Host.UseSerilog();
    builder.WebHost.UseUrls(ConfigFileProvider.ListenUrl(configFile.Config));

    void Singletons(params Type[] types) { foreach (var t in types) s.AddSingleton(t); }
    void Scoped(params Type[] types) { foreach (var t in types) s.AddScoped(t); }
    void HostedSingleton<T>() where T : class, IHostedService => s.AddSingleton<T>().AddHostedService(sp => sp.GetRequiredService<T>());
    void ArtifactHttp(string name, int mins = 30) =>
        s.AddHttpClient(name, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa); c.Timeout = Min(mins); });
    void ArtifactInstaller<T>(string clientName, int mins = 30) where T : class { ArtifactHttp(clientName, mins); s.AddSingleton<T>(); }
    void ReviewHttp(string name, string baseUrl, string ua, int periodSeconds, string? accept = null) {
        var limiter = RateLimitingHandler.TokenBucket(1, Sec(periodSeconds), burst: 3);
        s.AddHttpClient(name, c => {
            c.BaseAddress = new Uri(baseUrl);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
            if (accept is not null) c.DefaultRequestHeaders.Accept.ParseAdd(accept);
            c.Timeout = Sec(20);
        }).AddHttpMessageHandler(() => new TransientRetryHandler()).AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
    }
    void SourceHttp(string name, string? baseUrl, string source, int rps = 1, int burst = 2, int timeoutSeconds = 30,
        string? referrer = null, string ua = BrowserUa, int periodSeconds = 1, bool publicGuard = false, bool sameSite = false,
        Action<HttpClient>? configure = null) {
        var limiter = RateLimitingHandler.TokenBucket(rps, Sec(periodSeconds), burst: burst);
        var http = s.AddHttpClient(name, c => {
            if (baseUrl is not null) c.BaseAddress = new Uri(baseUrl);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
            if (referrer is not null) c.DefaultRequestHeaders.Referrer = new Uri(referrer);
            configure?.Invoke(c);
        });
        if (publicGuard) {
            http.ForSource(source, PublicAddressGuard.CreateManualRedirectHandler)
                .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true));
            if (sameSite) http.AddHttpMessageHandler(() => new SameSiteRedirectHandler());
        } else http.ForSource(source);
        http.RateLimited(limiter, Sec(timeoutSeconds));
    }
    void Header(HttpClient c, string k, string v) => c.DefaultRequestHeaders.TryAddWithoutValidation(k, v);

    s.AddSingleton(paths).AddSingleton(configFile).AddSingleton(logRuntime).AddSingleton(LogBuffer.Shared);
    if (loggingOptions.AccessLog) s.AddSingleton(_ => new AccessLogWriter(MakiLogging.BuildAccessLog(paths, loggingOptions)));
    s.AddDbContext<MakiDbContext>(o => o.UseSqlite($"Data Source={paths.DatabasePath}"));
    s.ConfigureHttpClientDefaults(h => h.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }));

    s.AddHttpClient("covers", c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa); c.Timeout = Sec(60); })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler())
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(MangaBakaDumpService.HttpClientName, c => {
        c.BaseAddress = new Uri("https://api.mangabaka.org/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa);
        c.Timeout = Min(30);
    });
    ReviewHttp(MalReviewClient.HttpClientName, "https://myanimelist.net/",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36", 1);
    ReviewHttp(AniListReviewClient.HttpClientName, "https://graphql.anilist.co/", MakiUa, 2);
    ReviewHttp(KitsuReactionClient.HttpClientName, "https://kitsu.app/api/edge/", MakiUa, 1, "application/vnd.api+json");

    s.AddSingleton(new MangaBakaDumpOptions(paths.MangaBakaDbPath, paths.CacheDir, paths.SharesMangaBakaDump, paths.ConfigDir))
        .AddSingleton(sp => new ScoreStandings(sp.GetRequiredService<MangaBakaDumpOptions>()))
        .AddSingleton(SearchTuning.Default.Catalogue).AddSingleton<IMetadataProvider, MangaBakaProvider>()
        .AddSingleton(TasteTuning.Default).AddSingleton(new RecoGraphOptions(paths.RecoGraphDbPath, paths.CacheDir))
        .AddSingleton(RecoGraphTuning.Default).AddSingleton(RecommenderTuning.Default)
        .AddSingleton(new CoReadOptions(paths.CoReadDbPath, paths.CacheDir)).AddSingleton(CoReadTuning.Default)
        .AddSingleton(new TasteVectorOptions(paths.TasteVectorsDbPath, paths.CacheDir)).AddSingleton(TasteVectorTuning.Default)
        .AddSingleton(new FeelVectorOptions(paths.FeelVectorsDbPath, paths.CacheDir))
        .AddSingleton(new EaseOptions(paths.EaseDbPath, paths.CacheDir)).AddSingleton(EaseTuning.Default).AddSingleton(KnownTitleTuning.Default)
        .AddSingleton(new PageShareOptions(paths.PageShareDbPath, paths.CacheDir))
        .AddSingleton(new ReaderCohortOptions(paths.ReaderCohortsDbPath, paths.CacheDir)).AddSingleton(ReaderCohortTuning.Default)
        .AddSingleton(SearchTuning.Default)
        .AddSingleton(sp => {
            var feelOptions = new PageShareOptions(paths.PageShareFeelDbPath, paths.CacheDir, Feel: true);
            var feelCache = new PageShareCache(feelOptions, sp.GetRequiredService<ILogger<PageShareCache>>());
            return new FeelPageShare(feelCache, new PageShareInstaller(sp.GetRequiredService<IHttpClientFactory>(), feelOptions, feelCache,
                sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<ILogger<PageShareInstaller>>()));
        })
        .AddSingleton(sp => {
            var settings = sp.GetRequiredService<IAppSettings>();
            var kind = settings.GetAsync(RecommendationsEmbeddingModel).GetAwaiter().GetResult();
            if (EqI(kind, "large")) { kind = "base"; settings.SetAsync(RecommendationsEmbeddingModel, kind).GetAwaiter().GetResult(); }
            return new EmbeddingOptions(paths.ModelsDir, paths.EmbeddingsDbPath, paths.CacheDir, EmbeddingModelProfile.Resolve(kind)) {
                Enabled = !EmbeddingModelProfile.IsOff(kind)
            };
        });

    ArtifactInstaller<RecoGraphInstaller>(RecoGraphInstaller.HttpClientName, 10);
    ArtifactInstaller<TasteVectorInstaller>(TasteVectorInstaller.HttpClientName);
    ArtifactInstaller<FeelVectorInstaller>(FeelVectorInstaller.HttpClientName);
    ArtifactInstaller<CoReadInstaller>(CoReadInstaller.HttpClientName);
    ArtifactInstaller<EaseInstaller>(EaseInstaller.HttpClientName);
    ArtifactInstaller<PageShareInstaller>(PageShareInstaller.HttpClientName, 5);
    ArtifactInstaller<ReaderCohortInstaller>(ReaderCohortInstaller.HttpClientName);
    ArtifactInstaller<PrebuiltIndexInstaller>(PrebuiltIndexInstaller.HttpClientName);
    ArtifactHttp(EmbeddingModelStore.HttpClientName);
    ArtifactHttp(UpscaleModelStore.HttpClientName);
    ArtifactHttp(GpuRuntime.HttpClientName);
    ArtifactHttp(BrowserInstaller.HttpClientName);

    SourceHttp(MangaDexSource.HttpClientName, "https://api.mangadex.org/", "mangadex", rps: 4, burst: 4, ua: MakiUa);
    s.AddHttpClient(PageDownloader.HttpClientName, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa); c.Timeout = Min(2); })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    foreach (var (name, baseUrl, source) in new[] {
        (MangaPillSource.HttpClientName, "https://mangapill.com/", "mangapill"),
        (MangaKatanaSource.HttpClientName, "https://mangakatana.com/", "mangakatana"),
        (DynastySource.HttpClientName, "https://dynasty-scans.com/", "dynasty"),
        (ManhwaWebSource.HttpClientName, ManhwaWebSource.ApiUrl + "/", "manhwaweb"),
        (MangaDeniziSource.HttpClientName, "https://mangadenizi.net", "mangadenizi"),
        (ComicWalkerSource.HttpClientName, "https://comic-walker.com/", "comicwalker")
    }) SourceHttp(name, baseUrl, source);
    var gigaViewerImageLimiter = RateLimitingHandler.TokenBucket(2, Sec(1), burst: 4);
    foreach (var site in GigaViewerSites.All) {
        SourceHttp($"source-{site.Name}", $"{site.BaseUrl}/", site.Name);
        s.AddHttpClient(GigaViewerSource.ImageClientNameFor(site), c => c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa))
            .ForSource(site.Name, PublicAddressGuard.CreateManualRedirectHandler)
            .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
            .RateLimited(gigaViewerImageLimiter, Sec(30));
    }
    SourceHttp(MangaDeniziSource.ImageHttpClientName, null, "mangadenizi", publicGuard: true);
    SourceHttp(ShinigamiSource.HttpClientName, $"{Env("MAKI_SOURCE_SHINIGAMI_APIURL", "https://api.shngm.io").TrimEnd('/')}/", "shinigami",
        configure: c => c.DefaultRequestHeaders.Accept.ParseAdd("application/json"));
    SourceHttp(TopManhuaSource.HttpClientName, "https://www.topmanhua.fan/", "topmanhua", referrer: "https://www.topmanhua.fan/");
    SourceHttp(WebtoonsSource.HttpClientName, "https://www.webtoons.com/", "webtoons", rps: 2, burst: 4, referrer: "https://www.webtoons.com/",
        configure: c => Header(c, "Cookie", "needGDPR=false; needCCPA=false; needCOPPA=false; ageGatePass=true"));
    var tcbBaseUrl = TCBScansSource.DefaultBaseUrl(Environment.GetEnvironmentVariable("MAKI_SOURCE_TCBSCANS_BASEURL")) + "/";
    SourceHttp(TCBScansSource.HttpClientName, tcbBaseUrl, "tcbscans", referrer: tcbBaseUrl);
    SourceHttp(AsuraSource.HttpClientName, "https://api.asurascans.com/", "asura", rps: 2, burst: 3, referrer: "https://asurascans.com/",
        configure: c => Header(c, "Origin", "https://asurascans.com"));
    SourceHttp(MangaTaroSource.HttpClientName, "https://mangataro.org/", "mangataro", rps: 2, burst: 3, referrer: "https://mangataro.org/",
        configure: c => { Header(c, "Origin", "https://mangataro.org"); Header(c, "X-Requested-With", "XMLHttpRequest"); });
    SourceHttp(VoyceMeSource.HttpClientName, "https://hasura.voyce.me/v1/graphql", "voyceme", referrer: "https://www.voyce.me/",
        configure: c => Header(c, "Origin", "https://www.voyce.me"));
    SourceHttp(TapasSource.HttpClientName, "https://tapas.io/", "tapas", rps: 2, burst: 3, referrer: "https://tapas.io/", publicGuard: true, sameSite: true,
        configure: c => { Header(c, "X-Requested-With", "XMLHttpRequest"); Header(c, "Cookie", "birthDate=1990-01-01; adjustedBirthDate=1990-01-01"); });
    SourceHttp(SenMangaSource.HttpClientName, "https://raw.senmanga.com/", "senmanga", rps: 2, burst: 3, referrer: "https://raw.senmanga.com/");
    SourceHttp(BaoziManhuaSource.HttpClientName, "https://cn.baozimh.com/", "baozimanhua", rps: 2, burst: 3, referrer: "https://cn.baozimh.com/");
    SourceHttp(MangaLivreSource.HttpClientName, "https://mangalivre.to/", "mangalivre", rps: 2, burst: 3, referrer: "https://mangalivre.to/");
    SourceHttp(NaverWebtoonSource.HttpClientName, "https://comic.naver.com/", "naverwebtoon", rps: 2, burst: 4);
    SourceHttp(AtsumaruSource.HttpClientName, "https://atsu.moe/api/", "atsumaru", rps: 2, burst: 3, referrer: "https://atsu.moe/");
    var mangaPlusToken = Guid.NewGuid().ToString();
    SourceHttp(MangaPlusSource.HttpClientName, "https://jumpg-webapi.tokyo-cdn.com/api/", "mangaplus", rps: 2, burst: 3, timeoutSeconds: 60,
        referrer: "https://mangaplus.shueisha.co.jp/",
        configure: c => { Header(c, "SESSION-TOKEN", mangaPlusToken); Header(c, "Origin", "https://mangaplus.shueisha.co.jp"); });
    SourceHttp(MangaLibSource.HttpClientName, $"{Env("MAKI_SOURCE_MANGALIB_APIURL", "https://api.cdnlibs.org").TrimEnd('/')}/", "mangalib",
        referrer: "https://mangalib.me/", configure: c => { Header(c, "Site-Id", "1"); c.DefaultRequestHeaders.Accept.ParseAdd("application/json"); });
    var manhuaguiBaseUrl = Env("MAKI_SOURCE_MANHUAGUI_BASEURL", "https://www.manhuagui.com").TrimEnd('/') + "/";
    SourceHttp(ManhuaguiSource.HttpClientName, manhuaguiBaseUrl, "manhuagui", rps: 1, burst: 1, periodSeconds: 2, referrer: manhuaguiBaseUrl,
        configure: c => { c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9"); Header(c, "Cookie", "isAdult=1"); });
    SourceHttp(CuuTruyenSource.HttpClientName, null, "cuutruyen", rps: 2, burst: 4, timeoutSeconds: 60, publicGuard: true);
    SourceHttp(TaiyoSource.HttpClientName, null, "taiyo", publicGuard: true);

    var mangaTubeLimiter = RateLimitingHandler.TokenBucket(1, Sec(1), burst: 2);
    s.AddHttpClient(MangaTubeSource.HttpClientName, c => { c.BaseAddress = new Uri("https://manga-tube.me/"); c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa); })
        .ForSource("mangatube", proxy => new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.All, Proxy = proxy is null ? null : new WebProxy(proxy), UseProxy = true })
        .RateLimited(mangaTubeLimiter, Sec(30));
    var challengeLimiters = new HostRateLimiters(() => RateLimitingHandler.TokenBucket(1, Sec(1), burst: 2));
    s.AddHttpClient(ChallengeAwareFetcher.HttpClientName, c => c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa))
        .RoutesByProxy().RateLimited(() => new PerHostRateLimitingHandler(challengeLimiters), Sec(30), treat503AsRateLimit: false);
    s.AddHttpClient(CustomSourceFetcher.HttpClientName, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa); c.Timeout = Sec(30); c.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes; })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new SameSiteRedirectHandler())
        .AddHttpMessageHandler(() => new RateLimitDetectingHandler(treat503AsRateLimit: false));
    s.AddHttpClient(CustomSourceFetcher.RepositoryHttpClientName, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa); c.Timeout = Sec(30); c.MaxResponseContentBufferSize = CustomSourceFetcher.MaxDocumentBytes; })
        .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true));
    s.AddHttpClient(CustomSource.PagesHttpClientName, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa); c.Timeout = Min(2); c.MaxResponseContentBufferSize = 64 * 1024 * 1024; })
        .RoutesByProxy(PublicAddressGuard.CreateManualRedirectHandler)
        .AddHttpMessageHandler(() => new ProxiedTargetGuardHandler(followRedirects: true))
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(FlareSolverrClient.HttpClientName, c => c.Timeout = Sec(90));

    void AddSuwayomiClient(string name, TimeSpan timeout, bool perRequest) {
        var limiter = new ConcurrencyLimiter(new() { PermitLimit = 4, QueueLimit = int.MaxValue, QueueProcessingOrder = QueueProcessingOrder.OldestFirst });
        var http = s.AddHttpClient(name, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa); c.Timeout = perRequest ? Timeout.InfiniteTimeSpan : timeout; })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        if (perRequest) http.AddHttpMessageHandler(() => new RequestTimeoutHandler(Min(10)));
        http.AddHttpMessageHandler(sp => new SuwayomiOriginHandler(sp.GetRequiredService<SuwayomiSettings>()))
            .AddHttpMessageHandler(sp => new SuwayomiAuthHandler(sp.GetRequiredService<SuwayomiTokenStore>()))
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddHttpMessageHandler(() => new RateLimitDetectingHandler())
            .AddHttpMessageHandler(() => new RateLimitingHandler(limiter));
        if (perRequest) http.AddHttpMessageHandler(() => new RequestTimeoutHandler(timeout));
    }
    AddSuwayomiClient(SuwayomiClient.HttpClientName, Sec(60), true);
    AddSuwayomiClient(SuwayomiClient.PagesHttpClientName, Min(2), false);

    s.AddHttpClient(DiscordNotificationProvider.HttpClientName, c => c.Timeout = Sec(15)).AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(WebPushSender.HttpClientName, c => c.Timeout = Sec(30)).ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateManualRedirectHandler);
    s.AddHttpClient(UpdateCheckService.HttpClientName, c => {
        c.BaseAddress = new Uri("https://api.github.com/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        c.Timeout = Sec(15);
    });
    s.AddHttpClient(UpdateCheckService.ReleasePageClientName, c => {
        c.BaseAddress = new Uri("https://github.com/");
        c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiRepoUa);
        c.Timeout = Sec(15);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    foreach (var ic in new[] { ProwlarrClient.HttpClientName, JackettClient.HttpClientName })
        s.AddHttpClient(ic, c => c.Timeout = Sec(100)).AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(ReleaseIndexerBase.DownloadHttpClientName)
        .ConfigurePrimaryHttpMessageHandler(ReleaseIndexerBase.CreateDownloadLinkHandler)
        .AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(KavitaClient.HttpClientName, c => c.Timeout = Sec(30)).AddHttpMessageHandler(() => new TransientRetryHandler());
    s.AddHttpClient(AniListTracker.HttpClientName, c => { c.DefaultRequestHeaders.UserAgent.ParseAdd(MakiUa); c.Timeout = Sec(30); })
        .AddHttpMessageHandler(() => new TransientRetryHandler());

    Singletons(
        typeof(MalReviewClient), typeof(AniListReviewClient), typeof(KitsuReactionClient), typeof(SeriesReviewService),
        typeof(MangaBakaDumpStatus), typeof(MangaBakaDumpService), typeof(MangaBakaDumpRetry), typeof(MangaBakaLocalStore),
        typeof(CatalogueIndexCache), typeof(CoverService), typeof(CoverFetcher), typeof(SignInMosaicService), typeof(CoverAccentCache),
        typeof(BehavioralTasteService), typeof(RecoGraphCache), typeof(CoReadCache), typeof(EaseCache), typeof(PageShareCache),
        typeof(ReaderCohortCache), typeof(SeedWeightService), typeof(RecommendationService), typeof(RecentActivityRailService),
        typeof(SideInterestRailService), typeof(DiscoverWeeklyService), typeof(ReaderCohortService), typeof(ReaderCohortRailService),
        typeof(TasteProfileService), typeof(TasteInsightsService), typeof(TasteAvoidanceService), typeof(ReadingBehaviourService),
        typeof(SimilarSeriesService), typeof(RabbitHoleService), typeof(DiscoverService), typeof(SemanticSearchState),
        typeof(ShortlistMergeService), typeof(EmbeddingModelStore), typeof(TextEmbedder), typeof(EmbeddingStore),
        typeof(EmbeddingIndexStatus), typeof(SeriesEmbeddingIndexer), typeof(SemanticRecommender), typeof(VectorIndexCache),
        typeof(MemoryDiagnostics), typeof(AppIdleActivity), typeof(BackgroundWorkProbe), typeof(CoreIdleCleanup),
        typeof(ProcessCpuSampler), typeof(ArtifactBuildGate), typeof(SemanticSearcher), typeof(EmbeddingModelSwitcher),
        typeof(SettingsService), typeof(ServerCatalogs), typeof(KavitaUserResolver), typeof(SourceProxyResolver),
        typeof(FlareSolverrClient), typeof(ChallengeAwareFetcher), typeof(BrowserInstaller), typeof(MangaFireBrowser),
        typeof(SuwayomiSettings), typeof(SuwayomiTokenStore), typeof(SuwayomiClient), typeof(SuwayomiMangaIdCache),
        typeof(CustomSourceFetcher), typeof(CustomSourceThrottle), typeof(CustomSourceStore), typeof(CustomSourceFactory),
        typeof(CustomSourceProbe), typeof(SourceProxyTester), typeof(CustomRepositoryStore), typeof(CustomRepositoryClient),
        typeof(SourceRegistry), typeof(SourceAvailability), typeof(PageDownloader), typeof(EventBroadcaster),
        typeof(NotificationService), typeof(InboxAudienceResolver), typeof(InboxService), typeof(WebPushKeys),
        typeof(AccountSecurityAlerts), typeof(FollowedCreatorReleaseService), typeof(RelatedWorkWatchService),
        typeof(ReadingStatusAutoService), typeof(UpdateCheckService), typeof(HostRestarter), typeof(HealthState),
        typeof(RecycleBinMover), typeof(SourceChapterListCache), typeof(SourceExternalIdCache), typeof(SourceMatchSearchCache),
        typeof(SourceOrderService), typeof(SourceScoutService), typeof(UpgradeScanTracker), typeof(ChapterSourceResolver),
        typeof(DownloadPauseService), typeof(DownloadQueueEta), typeof(DownloadQueueService), typeof(DownloadBatchNotifier),
        typeof(RemovedQueueRows), typeof(ChapterListingSchedule), typeof(ChapterFoldChecks), typeof(PageCountFailures),
        typeof(RivalTitleProvider), typeof(SourceMatchQueue), typeof(SourceComparePreviewService), typeof(SeriesPreviewService),
        typeof(DropFolderState), typeof(ChapterFileQualityService), typeof(PageConversionEstimateService), typeof(SourceProbeService),
        typeof(VolumeFirstSearches), typeof(VolumeFirstDeferrals), typeof(SeriesBulkOperations), typeof(ImageCacheRebuildStatus),
        typeof(TorrentPollState), typeof(ReleaseSearchCache), typeof(ReadingProgressGate), typeof(ReaderArchiveCache),
        typeof(ReaderPageSizes), typeof(KavitaProgressPusher), typeof(ExternalReadSyncService), typeof(VolumeBoundaryService),
        typeof(KavitaReadImportService), typeof(KavitaLiveCoverage), typeof(ReadingAwareQueueBump),
        typeof(ReaderRecapCache), typeof(ReaderCreditsCache), typeof(CreditStore), typeof(CreditStrips), typeof(CreditBank),
        typeof(CreditNoticeStore), typeof(UpscaleModelCatalog), typeof(OpenVinoRuntime), typeof(GpuRuntime), typeof(UpscaleProbe),
        typeof(UpscaleEngineState), typeof(UpscaleCalibration), typeof(UpscaleGpu), typeof(UpscaleEngines),
        typeof(OnnxPageUpscaler), typeof(UpscaleSetup), typeof(UpscaleCache), typeof(UpscaleQueue), typeof(IndexerRegistry),
        typeof(TorrentClientRegistry), typeof(KavitaClient), typeof(AniListTracker), typeof(MalTracker), typeof(MangaBakaTracker),
        typeof(KitsuTracker), typeof(MangaUpdatesTracker), typeof(ScrobbleService), typeof(ImportListService),
        typeof(AnimeSignalSources), typeof(AnimeSignalSyncService), typeof(AnimeResumePendingService),
        typeof(PendingReadImportService), typeof(StartupSequence));

    Scoped(
        typeof(BackupService), typeof(RecommendationFeedbackService), typeof(HiddenContentService), typeof(ShortlistService),
        typeof(CustomRailService), typeof(HealthRunningWork), typeof(RequestLocaleContext), typeof(InboxRenderer),
        typeof(CustomSourceService), typeof(CustomRepositoryService), typeof(HealthCheckService), typeof(HealthMonitor),
        typeof(ConnectionTestStore), typeof(HealthScanService), typeof(HealthMatchService), typeof(HealthOperationService),
        typeof(ChapterFileDeletion), typeof(RecycleBinService), typeof(ReadFileCleanupService), typeof(ChapterSyncService),
        typeof(ReleaseOutlookService), typeof(ChapterFoldPreviewService), typeof(ChapterPageCountService), typeof(ChapterPageHashService),
        typeof(ChapterFoldService), typeof(SourceMappingRemovalService), typeof(SeriesArchiveService), typeof(SourceMatchService),
        typeof(ChapterDownloadProcessor), typeof(LibraryImportService), typeof(LibraryImportResolver), typeof(ManualImportService),
        typeof(DropFolderImportService), typeof(LibraryImportUndoService), typeof(CbzLinkService), typeof(ChapterFromFilesService),
        typeof(FileRelinkPlanner), typeof(ChapterFileMeasureService), typeof(PageConversionService), typeof(PageConversionPlanService),
        typeof(PageConversionPreviewService), typeof(PageConversionUndoService), typeof(UpgradeEvaluationService),
        typeof(UpgradeProfileSeeder), typeof(SourceQualitySeeder), typeof(UpgradeScanService), typeof(UpgradeRevertService),
        typeof(UpgradeTrashService), typeof(TorrentUpgradeService), typeof(VolumeFirstGate), typeof(SeriesCreationService),
        typeof(TagService), typeof(AutoTagRuleService), typeof(RootFolderRoutingService), typeof(NamingService),
        typeof(SeriesRenameService), typeof(RootFolderPathService), typeof(TorrentImportService), typeof(SeriesMetadataRefreshService),
        typeof(SeriesMetadataChangeLog), typeof(ImageCacheRebuildService), typeof(ReleaseService), typeof(StatsEventService),
        typeof(StatsBackfillService), typeof(SeriesIdentityService), typeof(SeriesIdentityRepairService),
        typeof(ImportPathRepairService), typeof(ChapterFileDuplicateRepairService), typeof(BaoziChapterRenumberRepairService),
        typeof(ActivityStatsService), typeof(UserViewResolver), typeof(LibraryCompositionService), typeof(StatsInsightsService),
        typeof(StatsStandingService), typeof(ReadingSessionService), typeof(ReadingSessionBackfillService),
        typeof(SeriesCompletionBackfillService), typeof(UserMetricsService), typeof(AchievementService), typeof(ReadingProgressService),
        typeof(ReaderService), typeof(ReaderThumbnailCache), typeof(CreditGroupsService), typeof(ContinueReadingService), typeof(ReadingTrailService),
        typeof(ReadingStatusService), typeof(ReadingProfileService), typeof(EnhanceAvailability), typeof(ReadingTimeEstimateService),
        typeof(SeriesReadingStatsService), typeof(OpdsCatalogService), typeof(OpdsAccessService), typeof(KomgaAuthenticator),
        typeof(KomgaAuthFilter), typeof(KomgaCatalogService), typeof(KoreaderDocumentIndexer), typeof(KoreaderSyncService),
        typeof(SeriesRequestSubmitter), typeof(AnimeResumeService), typeof(MihonImportService));

    s.AddMemoryCache().AddSingleton(TimeProvider.System)
        .AddSingleton<IAppSettings>(sp => sp.GetRequiredService<SettingsService>())
        .AddScoped<IUserSettings, UserSettingsService>().AddSingleton<IUserSettingsStore, UserSettingsStoreService>()
        .AddSingleton<IMessageFormatter>(_ => new MessageFormatter(useCache: true))
        .AddSingleton<IUserLocaleResolver, UserLocaleResolver>()
        .AddScoped<IRequestLocale>(sp => sp.GetRequiredService<RequestLocaleContext>())
        .AddSingleton<IMessageCatalog, MessageCatalog>().AddScoped<ILocalizer, Localizer>()
        .AddSingleton<ISourceProxyResolver>(sp => sp.GetRequiredService<SourceProxyResolver>())
        .AddSingleton<IHtmlFetcher>(sp => sp.GetRequiredService<ChallengeAwareFetcher>())
        .AddSingleton(sp => new HeadlessBrowserLauncher(sp.GetRequiredService<BrowserInstaller>()) {
            ReleaseOthersIdleFor = BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable)) > 0
                ? HeadlessBrowserLauncher.DefaultReleaseOthersIdleFor : null
        })
        .AddSingleton(sp => new TopManhuaImageBrowser(sp.GetRequiredService<ChallengeAwareFetcher>(),
            sp.GetRequiredService<HeadlessBrowserLauncher>(), sp.GetRequiredService<ILogger<TopManhuaImageBrowser>>(),
            Path.Combine(sp.GetRequiredService<AppPaths>().DownloadCacheDir, "topmanhua")))
        .AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<MangaFireBrowser>())
        .AddSingleton<IIdleBrowser>(sp => sp.GetRequiredService<TopManhuaImageBrowser>())
        .AddSingleton(_ => new SuwayomiConnectionTester())
        .AddSingleton<ISourceProvider, SuwayomiSourceProvider>().AddSingleton<ISourceProvider, CustomSourceProvider>()
        .AddSingleton<INotificationCoverStore>(sp => sp.GetRequiredService<CoverService>())
        .AddSingleton(sp => new DownloadDiskHold(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<DownloadDiskHold>>()))
        .AddSingleton<IDownloadQueueLiveness, DownloadQueueLiveness>()
        .AddSingleton<IDownloadCooldown>(sp => sp.GetRequiredService<DownloadQueueService>())
        .AddScoped<IChapterPageHasher, ChapterPageHasher>()
        .AddScoped(sp => new SeriesMoveService(sp.GetRequiredService<MakiDbContext>(), sp.GetRequiredService<ICurrentUser>(),
            sp.GetRequiredService<KavitaScanService>(), sp.GetRequiredService<ILogger<SeriesMoveService>>(), sp.GetRequiredService<ReaderArchiveCache>()))
        .AddSingleton<IStalledDownloadResearch, StalledDownloadResearch>()
        .AddSingleton<IUserSnapshotCache, UserSnapshotCache>()
        .AddSingleton(sp => new PageTextReader(sp.GetRequiredService<ILogger<PageTextReader>>()))
        .AddSingleton<IPageTextReader>(sp => sp.GetRequiredService<PageTextReader>())
        .AddSingleton(sp => ActivatorUtilities.CreateInstance<UpscaleModelStore>(sp, Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder)))
        .AddSingleton<IUpscaleProbe>(sp => sp.GetRequiredService<UpscaleProbe>())
        .AddSingleton<IPageUpscaler>(sp => sp.GetRequiredService<OnnxPageUpscaler>())
        .AddSingleton<IReleaseIndexer, ProwlarrClient>().AddSingleton<IReleaseIndexer, JackettClient>()
        .AddSingleton<ITorrentClient, QBittorrentClient>().AddSingleton<ITorrentClient, TransmissionClient>().AddSingleton<ITorrentClient, DelugeClient>()
        .AddSingleton<IScrobbleTokenStore, ScrobbleTokenStore>()
        .AddSingleton(new ScrobbleTrackerOptions(
            Env("MAKI_SCROBBLE_ANILIST_API", "https://graphql.anilist.co"),
            Env("MAKI_SCROBBLE_ANILIST_OAUTH", "https://anilist.co/api/v2/oauth"),
            Env("MAKI_SCROBBLE_MAL_API", "https://api.myanimelist.net/v2"),
            Env("MAKI_SCROBBLE_MAL_OAUTH", "https://myanimelist.net/v1/oauth2"),
            Env("MAKI_SCROBBLE_MANGABAKA_API", "https://api.mangabaka.org"),
            Env("MAKI_SCROBBLE_KITSU_API", "https://kitsu.app/api/edge"),
            Env("MAKI_SCROBBLE_KITSU_OAUTH", "https://kitsu.app/api/oauth"),
            Env("MAKI_SCROBBLE_MANGAUPDATES_API", "https://api.mangaupdates.com/v1")));

    foreach (var t in new[] { typeof(AniListTracker), typeof(MalTracker), typeof(MangaBakaTracker), typeof(KitsuTracker), typeof(MangaUpdatesTracker) })
        s.AddSingleton(typeof(IScrobbleTracker), sp => sp.GetRequiredService(t));
    foreach (var t in new[] {
        typeof(MangaDexSource), typeof(TCBScansSource), typeof(AsuraSource), typeof(WebtoonsSource), typeof(FlameComicsSource),
        typeof(MangaPlusSource), typeof(MangaFireSource), typeof(MangaPillSource), typeof(WeebCentralSource), typeof(MangaKatanaSource),
        typeof(MangakakalotSource), typeof(TopManhuaSource), typeof(AtsumaruSource), typeof(SenMangaSource), typeof(BaoziManhuaSource),
        typeof(MangaLivreSource), typeof(ShonenJumpPlusSource), typeof(ComicDaysSource), typeof(SundayWebrySource), typeof(MagcomiSource),
        typeof(TonarinoYjSource), typeof(ComicZenonSource), typeof(KurageBunchSource), typeof(ToonilySource), typeof(MangaLibSource),
        typeof(DynastySource), typeof(AnimeSamaSource), typeof(ManhwaWebSource), typeof(OlympusSource), typeof(ShinigamiSource),
        typeof(Manhwa18NetSource), typeof(CuuTruyenSource), typeof(MangaWorldSource), typeof(NaverWebtoonSource), typeof(ManhuaguiSource),
        typeof(MangaTubeSource), typeof(MangaDeniziSource), typeof(TaiyoSource), typeof(ComicWalkerSource), typeof(RawkumaSource),
        typeof(TeamXSource), typeof(MangaTaroSource), typeof(VoyceMeSource), typeof(TapasSource)
    }) s.AddSingleton(typeof(ISource), t);
    foreach (var t in new[] {
        typeof(DiscordNotificationProvider), typeof(WebhookNotificationProvider), typeof(TelegramNotificationProvider),
        typeof(NotifiarrNotificationProvider), typeof(NtfyNotificationProvider), typeof(GotifyNotificationProvider),
        typeof(PushoverNotificationProvider), typeof(AppriseNotificationProvider), typeof(SlackWebhookNotificationProvider)
    }) s.AddSingleton(typeof(INotificationProvider), t);

    s.AddHostedService<RecommendationFeedbackPruneService>().AddHostedService<StartupIdleTrimService>()
        .AddHostedService<HealthWorker>().AddHostedService<SourceMatchWorkerHostedService>().AddHostedService<SeriesBulkWorker>()
        .AddHostedService<DownloadWorkerHostedService>();
    if (DesktopParentWatcher.Applies) s.AddHostedService<DesktopParentWatcher>();
    HostedSingleton<WebPushSender>();
    HostedSingleton<HealthSourceRecovery>();
    HostedSingleton<PageConversionWorker>();
    HostedSingleton<CreditScanWorker>();
    HostedSingleton<WatermarkPages>();
    HostedSingleton<WatermarkScanWorker>();
    HostedSingleton<AchievementEvaluationQueue>();
    HostedSingleton<KavitaLiveReadSync>();
    HostedSingleton<UpscaleWorker>();
    HostedSingleton<UpscalePrepareService>();
    HostedSingleton<OpdsProgressWriter>();
    HostedSingleton<KoreaderPushWriter>();
    HostedSingleton<KavitaScanService>();

    var oidcOptions = new OidcRuntimeOptions();
    oidcOptions.Load(paths.DatabasePath);
    s.AddMakiAuth(paths, oidcOptions);
    s.AddControllers(o => {
        o.Filters.Add<AntiforgeryCookieFilter>();
        if (o.OutputFormatters.OfType<HttpNoContentOutputFormatter>().FirstOrDefault() is { } f) f.TreatNullValueAsNoContent = false;
    }).AddJsonOptions(o => Maki.Api.Json.MakiJson.ApplyConverters(o.JsonSerializerOptions));
    s.AddSignalR().AddJsonProtocol(o => Maki.Api.Json.MakiJson.ApplyConverters(o.PayloadSerializerOptions));
    s.AddExceptionHandler<UnhandledExceptionHandler>().AddHttpContextAccessor();
    if (builder.Environment.IsDevelopment()) s.AddEndpointsApiExplorer().AddSwaggerGen();

    s.AddQuartz(q => {
        q.UseDefaultThreadPool(tp => tp.MaxConcurrency = 20);
        q.AddJobListener<HealthJobListener>();
        q.AddJobListener<StartupRuns>();
        void Simple<TJob>(string id, TimeSpan delay, TimeSpan interval, bool fireNow = false) where TJob : IJob =>
            q.ScheduleJob<TJob>(t => t.WithIdentity(id).StartAt(DateTimeOffset.UtcNow + delay).WithSimpleSchedule(sc => {
                sc.WithInterval(interval).RepeatForever();
                if (fireNow) sc.WithMisfireHandlingInstructionFireNow();
            }));
        void Keyed<TJob>(JobKey key, string triggerId, TimeSpan delay, TimeSpan interval,
            bool fireNow = false, bool nextRemaining = false, bool durable = false, Action<IJobConfigurator>? cfg = null) where TJob : IJob {
            q.AddJob<TJob>(j => { j.WithIdentity(key); if (durable) j.StoreDurably(); cfg?.Invoke(j); });
            q.AddTrigger(t => t.ForJob(key).WithIdentity(triggerId).StartAt(DateTimeOffset.UtcNow + delay).WithSimpleSchedule(sc => {
                sc.WithInterval(interval).RepeatForever();
                if (fireNow) sc.WithMisfireHandlingInstructionFireNow();
                else if (nextRemaining) sc.WithMisfireHandlingInstructionNextWithRemainingCount();
            }));
        }
        void Once<TJob>(JobKey key, string triggerId, TimeSpan delay, bool durable = false) where TJob : IJob {
            q.AddJob<TJob>(j => { j.WithIdentity(key); if (durable) j.StoreDurably(); });
            q.AddTrigger(t => t.ForJob(key).WithIdentity(triggerId).StartAt(DateTimeOffset.UtcNow + delay));
        }
        Simple<RefreshMonitoredSeriesJob>("refresh-monitored", Min(20), RefreshMonitoredSeriesJob.Tick);
        Simple<MetadataRefreshJob>("metadata-refresh", Min(15), Hr(24), true);
        Simple<HousekeepingJob>("housekeeping", Hr(1), Hr(24), true);
        Simple<ReadFileCleanupJob>("read-file-cleanup", Min(30), Hr(6), true);
        Simple<CustomSourceHealthJob>("custom-source-health", Min(10), Hr(1));
        Simple<CustomSourceRepositoryJob>("custom-source-repositories", Min(20), Hr(24));
        Keyed<HealthCheckJob>(HealthCheckJob.Key, "health-check", Sec(10), Min(15));
        Simple<CompletedDownloadJob>("completed-downloads", Sec(15), Sec(15));
        Simple<TorrentRemovalJob>("torrent-removal", Min(1), Min(2));
        Simple<RetryFailedDownloadsJob>("retry-failed-downloads", Min(2), Min(5));
        Keyed<SmartDownloadJob>(SmartDownloadJob.Key, "smart-download-trigger", Min(1), Min(5), durable: true);
        Keyed<ScrobbleJob>(ScrobbleJob.Key, "scrobble-trigger", Min(3), Min(1), cfg: j => j.SetJobData(new JobDataMap { { ScrobbleJob.ForceKey, false } }));
        Keyed<DropFolderImportJob>(DropFolderImportJob.Key, "drop-folder-import-trigger", Min(2), Min(1));
        Keyed<ImportListJob>(ImportListJob.Key, "import-lists-trigger", Min(10), Min(1));
        Keyed<AnimeSignalJob>(AnimeSignalJob.Key, "anime-signal-trigger", Min(5), Hr(1), true, cfg: j => j.SetJobData(new JobDataMap { { AnimeSignalJob.ForceKey, false } }));
        var downloadAtBoot = !File.Exists(paths.MangaBakaDbPath) && !paths.SharesMangaBakaDump && Environment.GetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD") != "0";
        Keyed<MangaBakaDumpRefreshJob>(MangaBakaDumpRefreshJob.Key, MangaBakaDumpRetry.ScheduleTriggerKey.Name, downloadAtBoot ? Sec(5) : Min(2), Hr(6), true);
        Once<MangaBakaTableBackfillJob>(MangaBakaTableBackfillJob.Key, "mangabaka-table-backfill-trigger", Sec(10));
        Once<ScoreStandingsWarmJob>(ScoreStandingsWarmJob.Key, "score-standings-warm-trigger", Sec(15), true);
        Keyed<PrebuiltIndexJob>(PrebuiltIndexJob.Key, "prebuilt-index-trigger", Min(3), Hr(24), true);
        Keyed<RecoGraphJob>(RecoGraphJob.Key, "reco-graph-trigger", Min(4), Hr(24), true);
        Keyed<CoReadJob>(CoReadJob.Key, "coread-graph-trigger", Min(5), Hr(24), true);
        Keyed<TasteVectorJob>(TasteVectorJob.Key, "taste-vectors-trigger", Min(6), Hr(24), true);
        Keyed<FeelVectorJob>(FeelVectorJob.Key, "feel-vectors-trigger", Min(6.5), Hr(24), true);
        Keyed<EaseJob>(EaseJob.Key, "ease-table-trigger", Min(7), Hr(24), true);
        Keyed<PageShareJob>(PageShareJob.Key, "page-share-trigger", Min(7.5), Hr(24), true);
        Keyed<ReaderCohortJob>(ReaderCohortJob.Key, "reader-cohorts-trigger", Min(8), Hr(24), true);
        Keyed<FollowedCreatorReleaseJob>(FollowedCreatorReleaseJob.Key, "followed-creator-releases-trigger", Min(20), Hr(24), true);
        Keyed<DiscoverWeeklyJob>(DiscoverWeeklyJob.Key, "discover-weekly-trigger", Min(12), Min(30), nextRemaining: true);
        Keyed<RelatedWorkWatchJob>(RelatedWorkWatchJob.Key, "related-work-watch-trigger", Min(22), Hr(24), true);
        Keyed<ReadingStatusAutoJob>(ReadingStatusAutoJob.Key, "reading-status-rules-trigger", Min(25), Hr(6), true);
        Keyed<DiscoverCacheWarmJob>(DiscoverCacheWarmJob.Key, DiscoverCacheWarmJob.ScheduledTriggerName, Min(5), Hr(12), true);
        Keyed<EmbedderIdleUnloadJob>(EmbedderIdleUnloadJob.Key, "embedder-idle-unload-trigger", Min(2), Min(1));
        Keyed<UpscalerIdleUnloadJob>(UpscalerIdleUnloadJob.Key, "upscaler-idle-unload-trigger", Min(1), Min(1));
        Keyed<ArtifactIdleUnloadJob>(ArtifactIdleUnloadJob.Key, "artifact-idle-unload-trigger", Min(2), Min(1));
        Keyed<BrowserIdleShutdownJob>(BrowserIdleShutdownJob.Key, "browser-idle-shutdown-trigger", Min(6), Min(1));
        Keyed<ScheduledBackupJob>(ScheduledBackupJob.Key, "scheduled-backup-trigger", Min(25), Hr(1), true);
        q.AddJob<ImageCacheRebuildJob>(j => j.WithIdentity(ImageCacheRebuildJob.Key).StoreDurably());
        q.AddJob<EmbeddingIndexJob>(j => j.WithIdentity(EmbeddingIndexJob.Key).StoreDurably());
        Keyed<ChapterFileMeasureJob>(ChapterFileMeasureJob.Key, "chapter-file-measure-trigger", Min(15), Hr(6), true, durable: true);
        Keyed<ChapterPageCountJob>(ChapterPageCountJob.Key, "chapter-page-count-trigger", Min(30), Hr(2), nextRemaining: true, durable: true);
        Keyed<KoreaderDocumentIndexJob>(KoreaderDocumentIndexJob.Key, "koreader-document-index-trigger", Min(18), Hr(24), true, durable: true);
        Keyed<UpgradeScanJob>(UpgradeScanJob.Key, "upgrade-scan-trigger", Min(25), Min(15), durable: true);
        Keyed<UpgradeVolumeSearchJob>(UpgradeVolumeSearchJob.Key, "upgrade-volume-search-trigger", Min(40), Min(30), durable: true);
        Keyed<CheckForUpdatesJob>(CheckForUpdatesJob.Key, "check-for-updates-trigger", Min(1), Hr(24), true);
    });
    s.AddQuartzHostedService(o => o.WaitForJobsToComplete = true).AddHostedService<QuartzShutdownInterrupter>()
        .AddHostedService<StartupSequenceService>().AddTransient<OutboundHttpLoggingHandler>();
    s.ConfigureAll<HttpClientFactoryOptions>(o =>
        o.HttpMessageHandlerBuilderActions.Add(hb => hb.AdditionalHandlers.Add(hb.Services.GetRequiredService<OutboundHttpLoggingHandler>())));
    s.AddResponseCompression(o => {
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
    using (var scope = app.Services.CreateScope()) {
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<MakiDbContext>();
        var applied = db.Database.GetAppliedMigrations().ToList();
        var allMigrations = db.Database.GetMigrations().ToList();
        var pending = allMigrations.Except(applied, OrdIgnoreCase).ToList();
        BackupInfo? preMigrationBackup = null;
        var freshDatabase = applied.Count == 0;
        var newerThanBuild = applied.Except(allMigrations, OrdIgnoreCase).ToList();
        if (newerThanBuild.Count > 0)
            startupLog.LogError(
                "The database has {Count} migration(s) this build does not know (latest {Latest}). It was written by a newer version, " +
                "and running this older one against it can corrupt data. Restore the pre-upgrade backup from the backups folder, or upgrade again",
                newerThanBuild.Count, newerThanBuild[^1]);
        if (pending.Count > 0 && !freshDatabase) {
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
            try { db.Database.Migrate(); } catch (Exception ex) { MigrationErrorMarker.Write(sp.GetRequiredService<AppPaths>().ConfigDir, ex); throw; }
        try { sp.GetRequiredService<HealthOperationService>().RecoverAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { startupLog.LogError(ex, "Recovering interrupted health operations failed; continuing startup"); }
        SqliteStartup.KeepAttached(paths);
        VersionHistory.RecordAsync(sp.GetRequiredService<IAppSettings>(), VersionInfo.Version, freshDatabase).GetAwaiter().GetResult();
        if (preMigrationBackup is { } backup)
            sp.GetRequiredService<InboxService>().RaiseAsync(InboxEventType.BackupFinished,
                new InboxMessage("inbox.backup.preUpgrade", InboxMessage.Args(new { name = backup.Name, count = pending.Count }), Url: "/settings?tab=system&s=backup"),
                InboxAudience.Admins).GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        var ct = CancellationToken.None;
        Run(sp.GetRequiredService<StatsBackfillService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<UpgradeProfileSeeder>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<SourceQualitySeeder>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<ReadingSessionBackfillService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<SeriesCompletionBackfillService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<SeriesIdentityRepairService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<ImportPathRepairService>().RunOnceAsync(ct));
        try { Run(sp.GetRequiredService<ShortlistMergeService>().RekeyIfChangedAsync(sp.GetRequiredService<IAppSettings>(), ct)); }
        catch (Exception ex) { sp.GetRequiredService<ILogger<ShortlistMergeService>>().LogWarning(ex, "Could not move shortlist entries onto merged MangaBaka ids at startup"); }
        Run(sp.GetRequiredService<OidcLoginIssuerRepairService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<ChapterFileDuplicateRepairService>().RunOnceAsync(ct));
        Run(sp.GetRequiredService<BaoziChapterRenumberRepairService>().RunOnceAsync(ct));
        Run(app.Services.GetRequiredService<AuthRuntimeOptions>().LoadAsync(db, ct));
        app.Services.GetRequiredService<SettingsService>().Invalidate();
        Run(app.Services.GetRequiredService<SourceRegistry>().ReloadAsync(ct));
        var parsingProfile = NameParsingProfile.FromSetting(app.Services.GetRequiredService<SettingsService>().GetAsync(ParsingLanguages, ct).GetAwaiter().GetResult());
        if (parsingProfile.Languages.Count > 0) NameParsingProfile.Current = parsingProfile;
    }

    EfQueryCache.Shared.EvictDesignTimeModels();
    NativeHeap.Trim();
    var idleActivity = app.Services.GetRequiredService<AppIdleActivity>();
    var authOptions = app.Services.GetRequiredService<AuthRuntimeOptions>();
    if (oidcOptions.Enabled) {
        startupLog.LogInformation("Single sign-on enabled against {Authority}{Only}{Provision}", oidcOptions.Authority,
            oidcOptions.OidcOnly ? "; local password login is admin-only" : "", oidcOptions.AutoProvision ? "; auto-provisioning is on" : "");
        if (!oidcOptions.AuthorityIsHttps)
            startupLog.LogWarning("The single sign-on issuer is plain HTTP. The id_token is signed either way, but the discovery document and signing keys are fetched in the clear; anyone who can rewrite them chooses the key that signs your users' identities");
        if (OidcRuntimeOptions.BreakGlassSet)
            startupLog.LogWarning("{Variable} is set; local password login is available to every account", OidcRuntimeOptions.BreakGlassVariable);
    }
    if (authOptions.TrustedProxies.Count > 0) {
        var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        forwarded.KnownProxies.Clear();
        forwarded.KnownIPNetworks.Clear();
        foreach (var entry in authOptions.TrustedProxies)
            if (!AuthRuntimeOptions.TryParseTrustedProxy(entry, out var proxy, out var network))
                startupLog.LogWarning("Ignoring trusted proxy entry {Entry}: not an address or CIDR network", entry);
            else if (network is { } known) forwarded.KnownIPNetworks.Add(known);
            else forwarded.KnownProxies.Add(proxy!);
        if (forwarded.KnownProxies.Count > 0 || forwarded.KnownIPNetworks.Count > 0) app.UseForwardedHeaders(forwarded);
        else startupLog.LogWarning("No usable trusted proxy entry; forwarded headers are ignored");
    }

    app.UseMiddleware<UntrustedForwardedForWarning>();
    if (loggingOptions.AccessLog) app.UseMiddleware<AccessLogMiddleware>();
    app.UseSerilogRequestLogging(o => {
        o.GetLevel = HttpRequestLogPolicy.For(() => logRuntime.Options);
        o.MessageTemplate = "{RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0} ms";
    });
    if (authOptions.RequireHttps) app.UseHsts();
    app.UseMiddleware<SecurityHeadersMiddleware>();
    app.Use(async (context, next) => {
        var kept = context.Response.Headers.ToList();
        context.Response.OnStarting(() => {
            foreach (var (name, value) in kept) context.Response.Headers.TryAdd(name, value);
            return Task.CompletedTask;
        });
        await next();
    });
    app.UseExceptionHandler(errorApp => errorApp.Run(context => {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return Task.CompletedTask;
    }));
    app.Use(async (context, next) => {
        try { await next(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
    });

    var spaFiles = new StaticFileOptions {
        FileProvider = new PrecompressedFileProvider(app.Environment.WebRootFileProvider, app.Services.GetRequiredService<IHttpContextAccessor>()),
        OnPrepareResponse = c => {
            c.Context.Response.Headers.CacheControl = c.Context.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-cache";
            PrecompressedFileProvider.Apply(c);
        }
    };
    app.UseDefaultFiles();
    app.UseStaticFiles(spaFiles);
    app.Use(next => context => AppIdleActivity.ClassifyPath(context.Request.Path) switch {
        RequestTrackingMode.Bypass => next(context),
        RequestTrackingMode.InFlightOnly => TrackAsync(context, next, idleActivity, false),
        _ => TrackAsync(context, next, idleActivity, true)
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
    app.MapGet("/initialize.json", async (MakiDbContext db, IAppSettings settings, CancellationToken ct) => Results.Json(new {
        apiRoot = "/api/v1",
        signInCovers = await settings.GetAsync(SignInCoverMosaic, ct) == "true",
        setupNeeded = await db.Users.AnyAsync(u => u.PendingSetup, ct),
        oidc = new { enabled = oidcOptions.Enabled, displayName = oidcOptions.DisplayNameIsCustom ? oidcOptions.DisplayName : "", localLoginRestricted = oidcOptions.OidcOnly }
    })).AllowAnonymous();
    app.MapFallbackToFile("index.html", spaFiles).AllowAnonymous();
    app.Run();
} catch (HostAbortedException) { hostAborted = true; throw; }
catch (Exception ex) { startupLog.LogCritical(ex, "Maki terminated unexpectedly"); Environment.ExitCode = 1; }
finally { if (!hostAborted) Serilog.Log.CloseAndFlush(); }

static async Task TrackAsync(HttpContext context, RequestDelegate next, AppIdleActivity activity, bool full) {
    if (full) activity.BeginRequest(); else activity.BeginInFlight();
    try { await next(context); } finally { if (full) activity.EndRequest(); else activity.EndInFlight(); }
}

public partial class Program;
