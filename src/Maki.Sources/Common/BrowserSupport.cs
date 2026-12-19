using PuppeteerSharp;

namespace Maki.Sources.Common;

internal sealed record BrowserProfile(
    string UserAgent,
    int ViewportWidth,
    int ViewportHeight,
    IReadOnlyDictionary<string, string> ExtraHeaders,
    IReadOnlyList<string> InitScripts,
    Func<IRequest, bool> Abort);

internal static class BrowserSupport
{
    public static readonly string[] LaunchArgs =
    [
        "--disable-blink-features=AutomationControlled",
        "--disable-gpu",
        "--disable-software-rasterizer",
    ];

    private static readonly string[] DisabledFeatures =
    [
        "AvoidUnnecessaryBeforeUnloadCheckSync", "BoundaryEventDispatchTracksNodeRemoval",
        "DestroyProfileOnBrowserClose", "DialMediaRouteProvider", "GlobalMediaControls",
        "HttpsUpgrades", "LensOverlay", "MediaRouter", "PaintHolding",
        "ThirdPartyStoragePartitioning", "Translate", "AutoDeElevate",
        "RenderDocument", "OptimizationHints",
    ];

    // Playwright-aligned Chromium flags instead of Puppeteer defaults (avoids --enable-automation and startup tab).
    public static readonly string[] ChromiumArgs =
    [
        "--disable-field-trial-config", "--disable-background-networking",
        "--disable-background-timer-throttling", "--disable-backgrounding-occluded-windows",
        "--disable-back-forward-cache", "--disable-breakpad",
        "--disable-client-side-phishing-detection", "--disable-component-extensions-with-background-pages",
        "--disable-component-update", "--no-default-browser-check", "--disable-default-apps",
        "--disable-dev-shm-usage", "--disable-extensions",
        "--disable-features=" + string.Join(',', DisabledFeatures),
        "--allow-pre-commit-input", "--disable-hang-monitor", "--disable-ipc-flooding-protection",
        "--disable-popup-blocking", "--disable-prompt-on-repost", "--disable-renderer-backgrounding",
        "--force-color-profile=srgb", "--metrics-recording-only", "--no-first-run",
        "--password-store=basic", "--use-mock-keychain", "--no-service-autorun",
        "--export-tagged-pdf", "--disable-search-engine-choice-screen",
        "--unsafely-disable-devtools-self-xss-warnings", "--disable-infobars", "--disable-sync",
        "--enable-unsafe-swiftshader", "--headless", "--hide-scrollbars", "--mute-audio",
        "--blink-settings=primaryHoverType=2,availableHoverTypes=2,primaryPointerType=4,availablePointerTypes=4",
        "--no-sandbox", "--no-startup-window",
        // Prevent WebRTC UDP from bypassing a source proxy.
        "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
        .. LaunchArgs,
    ];

    public static string QuoteArgument(string argument) => QuoteArgument(argument, OperatingSystem.IsWindows());

    internal static string QuoteArgument(string argument, bool windows)
    {
        if (argument.Length > 0 && argument.All(c => char.IsAsciiLetterOrDigit(c) || "-_=.,:/@%+".Contains(c)))
            return argument;
        if (!windows)
            return "'" + argument.Replace("'", "'\\''") + "'";

        // CommandLineToArgvW: backslashes are literal except before a quote, where each one doubles.
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { backslashes++; continue; }
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    public const string HideWebDriver = "Object.defineProperty(navigator,'webdriver',{get:()=>undefined});";

    // Denylist rather than allowlist so a site moving CDNs does not break scraping.
    private static readonly string[] UnneededHosts =
    [
        "googletagmanager.com", "google-analytics.com", "sharethis.com",
        "amung.us", "fonts.googleapis.com", "fonts.gstatic.com",
    ];

    public static bool IsUnneeded(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        UnneededHosts.Any(h => uri.Host == h || uri.Host.EndsWith("." + h, StringComparison.Ordinal));

    public static bool IsImage(IRequest request) =>
        request.ResourceType is ResourceType.Image or ResourceType.Img or ResourceType.ImageSet;

    public static Dictionary<string, string> ClientHintsFor(string userAgent, bool brandSecond = false)
    {
        var major = Regex.Match(userAgent, @"Chrome/(\d+)").Groups[1].Value;
        var platform = userAgent.Contains("Windows", StringComparison.Ordinal) ? "Windows"
            : userAgent.Contains("Macintosh", StringComparison.Ordinal) ? "macOS"
            : userAgent.Contains("Android", StringComparison.Ordinal) ? "Android"
            : "Linux";

        var headers = new Dictionary<string, string>
        {
            ["sec-ch-ua-mobile"] = "?0",
            ["sec-ch-ua-platform"] = $"\"{platform}\"",
        };
        if (major.Length > 0)
        {
            headers["sec-ch-ua"] = brandSecond
                ? $"\"Chromium\";v=\"{major}\", \"Not_A Brand\";v=\"24\", \"Google Chrome\";v=\"{major}\""
                : $"\"Chromium\";v=\"{major}\", \"Google Chrome\";v=\"{major}\", \"Not=A?Brand\";v=\"24\"";
        }
        return headers;
    }

    public static Dictionary<string, object> UserAgentMetadataFor(string userAgent)
    {
        var (platform, platformVersion, architecture) = ("Windows", string.Empty, "x86");
        if (Regex.Match(userAgent, @"Android (\d+(\.\d+)?(\.\d+)?)") is { Success: true } android)
            (platform, platformVersion, architecture) = ("Android", android.Groups[1].Value, "arm");
        else if (Regex.Match(userAgent, @"iPhone OS (\d+(_\d+)?)") is { Success: true } iphone)
            (platform, platformVersion, architecture) = ("iOS", iphone.Groups[1].Value, "arm");
        else if (Regex.Match(userAgent, @"iPad; CPU OS (\d+(_\d+)?)") is { Success: true } ipad)
            (platform, platformVersion, architecture) = ("iOS", ipad.Groups[1].Value, "arm");
        else if (Regex.Match(userAgent, @"Mac OS X (\d+(_\d+)?(_\d+)?)") is { Success: true } mac)
            (platform, platformVersion, architecture) = ("macOS", mac.Groups[1].Value, userAgent.Contains("Intel", StringComparison.Ordinal) ? "x86" : "arm");
        else if (Regex.Match(userAgent, @"Windows\D+(\d+(\.\d+)?(\.\d+)?)") is { Success: true } windows)
            (platform, platformVersion) = ("Windows", windows.Groups[1].Value);
        else if (userAgent.Contains("linux", StringComparison.OrdinalIgnoreCase))
            platform = "Linux";

        if (userAgent.Contains("ARM", StringComparison.Ordinal))
            architecture = "arm";

        return new()
        {
            ["mobile"] = false,
            ["model"] = string.Empty,
            ["architecture"] = architecture,
            ["platform"] = platform,
            ["platformVersion"] = platformVersion,
        };
    }

    public static async Task PreparePageAsync(IPage page, BrowserProfile profile)
    {
        await page.Client.SendAsync("Emulation.setUserAgentOverride", new Dictionary<string, object>
        {
            ["userAgent"] = profile.UserAgent,
            ["userAgentMetadata"] = UserAgentMetadataFor(profile.UserAgent),
        });
        await page.Client.SendAsync("Emulation.setDeviceMetricsOverride", new Dictionary<string, object>
        {
            ["mobile"] = false,
            ["width"] = profile.ViewportWidth,
            ["height"] = profile.ViewportHeight,
            ["screenWidth"] = profile.ViewportWidth,
            ["screenHeight"] = profile.ViewportHeight,
            ["deviceScaleFactor"] = 1,
            ["screenOrientation"] = new Dictionary<string, object> { ["angle"] = 0, ["type"] = "landscapePrimary" },
        });
        // Match outer window bounds to viewport so outerWidth does not stay at 800x600.
        var window = await page.Client.SendAsync<JsonElement>("Browser.getWindowForTarget");
        await page.Client.SendAsync("Browser.setWindowBounds", new Dictionary<string, object>
        {
            ["windowId"] = window.GetProperty("windowId").GetInt32(),
            ["bounds"] = new Dictionary<string, object> { ["width"] = profile.ViewportWidth, ["height"] = profile.ViewportHeight },
        });
        await page.SetExtraHttpHeadersAsync(new Dictionary<string, string>(profile.ExtraHeaders));
        foreach (var script in profile.InitScripts)
            await page.EvaluateExpressionOnNewDocumentAsync(script);

        await page.SetCacheEnabledAsync(false);
        await page.SetRequestInterceptionAsync(true);
        page.Request += (_, e) => _ = RouteAsync(e.Request, profile.Abort);
    }

    private static async Task RouteAsync(IRequest request, Func<IRequest, bool> abort)
    {
        try
        {
            if (abort(request)) await request.AbortAsync();
            else await request.ContinueAsync();
        }
        catch (Exception) { }
    }

    public static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(30);

    public static Task<string> ReadTextAsync(IResponse response, CancellationToken ct) =>
        ReadTextAsync(response, BodyTimeout, ct);

    internal static Task<string> ReadTextAsync(IResponse response, TimeSpan timeout, CancellationToken ct) =>
        response.TextAsync().WaitAsync(timeout, ct);

    public static Task<byte[]> ReadBytesAsync(IResponse response, CancellationToken ct) =>
        response.BufferAsync().AsTask().WaitAsync(BodyTimeout, ct);

    // <-loopback> prevents Chromium from bypassing the proxy for loopback/link-local destinations.
    public static BrowserContextOptions? ContextOptions(ProxyRoute route) =>
        route.Proxy is { } proxy
            ? new BrowserContextOptions { ProxyServer = proxy.GetLeftPart(UriPartial.Authority), ProxyBypassList = ["<-loopback>"] }
            : null;

    public static SourceProxyException? ProxyFailure(NavigationException ex, ProxyRoute route, string sourceName) =>
        !route.IsDirect && SourceProxyException.FromChromiumError(ex.Message) is { } kind
            ? new SourceProxyException(sourceName, kind, ex, $"{sourceName}: the browser could not go through the proxy {route.Fingerprint}: {ex.Message}")
            : null;

    public static CookieData[] SessionCookies(IReadOnlyDictionary<string, string> cookies, string host) =>
        cookies.Select(c => new CookieData { Name = c.Key, Value = c.Value, Domain = $".{host}", Path = "/" }).ToArray();

    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(10);

    public static Task<bool> TryCloseAsync(IBrowserContext? context) =>
        TryCloseAsync(context is null ? null : () => context.CloseAsync().WaitAsync(CloseLimit));

    public static Task CloseQuietlyAsync(IBrowserContext? context) => TryCloseAsync(context);

    public static Task CloseQuietlyAsync(IPage? page) =>
        TryCloseAsync(page is null ? null : () => page.CloseAsync().WaitAsync(CloseLimit));

    private static async Task<bool> TryCloseAsync(Func<Task>? close)
    {
        if (close is null) return true;
        try { await close(); return true; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }
}
