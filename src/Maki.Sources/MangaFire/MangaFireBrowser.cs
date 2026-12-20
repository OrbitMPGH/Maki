using System.Diagnostics;

namespace Maki.Sources.MangaFire;

public sealed partial class MangaFireBrowser(ChallengeAwareFetcher fetcher, IAppSettings settings, HeadlessBrowserLauncher launcher, ILogger<MangaFireBrowser> logger) : IAsyncDisposable, IIdleBrowser {
    private const string BaseUrl = "https://mangafire.to";
    private const string Host = "mangafire.to";
    private const string SourceName = "mangafire";
    private const int NavTimeoutMs = 45_000;
    private const int ResponseTimeoutMs = 30_000;
    private const int PageResponseTimeoutMs = 12_000;
    private const int KeyWaitMs = 3_000;
    private const string KeyProperty = "__makiMfKey";
    private readonly LeasedBrowserSession _session = new(
        "MangaFire",
        SourceName,
        Host,
        $"{BaseUrl}/home",
        fetcher,
        launcher,
        logger,
        async ct => {
            // The ~100 MB headless shell, not full Chromium: we never render headed, and it keeps the
            // Docker image far smaller. With no custom resolver rules, this shares one process with
            // TopManhua through isolated browser contexts.
            var args = new List<string>();
            var resolverRules = await settings.GetAsync(SettingKeys.MangaFireBrowserHostResolverRules, ct);
            if (!string.IsNullOrWhiteSpace(resolverRules)) args.Add($"--host-resolver-rules={resolverRules.Trim()}");
            return args;
        },
        ProfileFor);
    public string BrowserName => _session.BrowserName;
    public bool IsRunning => _session.IsRunning;
    public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) => _session.ReleaseIfIdleAsync(idleFor);
    public Task<bool> ReleaseIfEvictedAsync() => _session.ReleaseIfEvictedAsync();
    public Task<string> SearchAsync(string keyword, CancellationToken ct) =>
        CaptureAsync($"{BaseUrl}/browse?keyword={Uri.EscapeDataString(keyword)}&sort=relevance:desc", IsSearchUrl, ct);
    internal static bool IsSearchUrl(string url) =>
        ApiRoute(url) is { } route && (route == "titles" || url.Contains("keyword=", StringComparison.Ordinal));
    public Task<string> SeriesAsync(string seriesId, CancellationToken ct) {
        var hid = HidFrom(seriesId);
        return CaptureAsync($"{BaseUrl}/title/{seriesId}", url => IsDetailUrl(url, hid), ct);
    }

    public Task<string> PagesAsync(string seriesId, string chapterId, CancellationToken ct) =>
        CaptureAsync($"{BaseUrl}/title/{seriesId}/chapter/{chapterId}", url => IsPagesUrl(url, chapterId), ct);
    public const string AllLanguages = "all";
    public async Task<(IReadOnlyList<string> Items, bool LanguageMatched, bool Complete)> ChaptersAsync(string seriesId, string language, CancellationToken ct, Func<IReadOnlyList<string>, bool>? stopAt = null) {
        return await _session.RunAsync(async page => {
            var items = new Dictionary<string, string>();
            var pageItems = new List<string>();
            int? lastPage = null;
            string? listLanguage = null;
            async Task CollectAsync(IResponse response) {
                pageItems.Clear();
                if (!IsChaptersUrl(response.Url)) return;
                if (response.Status == HttpStatusCode.Forbidden) throw new ChallengeException();
                using var doc = JsonDocument.Parse(await ReadBodyAsync(page, response, ct));
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var arr) || root.TryGetProperty("items", out arr))
                    foreach (var item in arr.EnumerateArray())
                        if (item.TryGetProperty("id", out var id)) {
                            var text = item.GetRawText();
                            items[id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText()] = text;
                            pageItems.Add(text);
                        }
                if (root.TryGetProperty("meta", out var meta)) {
                    if (meta.TryGetProperty("last_page", out var lp) || meta.TryGetProperty("lastPage", out lp))
                        lastPage = lp.GetInt32();
                    listLanguage = meta.TryGetProperty("language", out var ml) && ml.ValueKind == JsonValueKind.String ? ml.GetString() : null;
                }
            }
            var firstWait = page.WaitForResponseAsync(r => IsChaptersUrl(r.Url), Wait(ResponseTimeoutMs, ct));
            var firstResponse = await NavigateAndCaptureAsync(page, firstWait, $"{BaseUrl}/title/{seriesId}", ct);
            await CollectAsync(firstResponse);
            // let the chapter list + toolbar paint and bring them on-screen before driving them
            await ScrollIntoViewAsync(page, "section.chapters, .title-detail__chapters", 8000, ct);
            await Task.Delay(500, ct);
            // The first request carries no language parameter; the list's meta block says which
            // language the site picked.
            var loadedLanguage = listLanguage ?? QueryParam(firstResponse.Url, "language") ?? string.Empty;
            var alreadyLoaded = language.Equals(loadedLanguage, StringComparison.OrdinalIgnoreCase);
            var languageMatched = alreadyLoaded;
            if (!string.IsNullOrWhiteSpace(language) && !alreadyLoaded) {
                var switched = await SwitchLanguageAsync(page, language, loadedLanguage, ct);
                if (switched == null)
                    logger.LogInformation(
                        "MangaFire {Series}: could not switch from '{Loaded}' to '{Wanted}'; keeping the loaded list",
                        seriesId, loadedLanguage, language);
                else {
                    // the list was replaced wholesale; the previous language's items don't belong
                    items.Clear();
                    lastPage = null;
                    await CollectAsync(switched);
                    languageMatched = true;
                }
            }
            var expected = lastPage ?? 1;
            for (var pageNo = 2; pageNo <= expected; pageNo++) {
                if (stopAt?.Invoke(pageItems) == true) {
                    logger.LogDebug("MangaFire {Series}: stopped at page {Page} of {Last}, nothing new past it",
                        seriesId, pageNo - 1, expected);
                    return ((IReadOnlyList<string>)items.Values.ToList(), languageMatched, false);
                }
                ct.ThrowIfCancellationRequested();
                var wait = page.WaitForResponseAsync(
                    r => IsChaptersUrl(r.Url) && r.Url.Contains($"page={pageNo}", StringComparison.Ordinal),
                    Wait(PageResponseTimeoutMs, ct));
                var advanced = await ClickNextPageAsync(page, pageNo, ct);
                if (!advanced)
                    logger.LogWarning("MangaFire pager stalled at page {Page}/{Last} for {Series}", pageNo, expected, seriesId);
                EnsurePagerAdvanced(advanced, pageNo, expected);
                await CollectAsync(await wait);
            }
            return ((IReadOnlyList<string>)items.Values.ToList(), languageMatched, true);
        }, ct);
    }

    internal static void EnsurePagerAdvanced(bool advanced, int pageNo, int expected) {
        if (!advanced) throw new InvalidOperationException($"mangafire: chapter pager stalled at page {pageNo} of {expected}");
    }

    private Task<string> CaptureAsync(string navUrl, Func<string, bool> matches, CancellationToken ct) =>
        _session.RunAsync(async page => {
            var wait = page.WaitForResponseAsync(r => matches(r.Url), Wait(ResponseTimeoutMs, ct));
            var response = await NavigateAndCaptureAsync(page, wait, navUrl, ct);
            return await ReadBodyAsync(page, response, ct);
        }, ct);
    private static BrowserProfile ProfileFor(ChallengeAwareFetcher.BrowserSession session) =>
        new(
            session.UserAgent,
            1280,
            900,
            // The headless shell advertises itself in the client hints ("HeadlessChrome") even though
            // the UA header is overridden, and the mismatch between the two is a decisive bot signal:
            // Cloudflare answers it with an outright "Access denied" block (not a solvable challenge)
            // wherever the egress IP's reputation is anything short of pristine. Restate the hints so
            // they agree with the UA FlareSolverr earned the clearance cookie with.
            BrowserSupport.ClientHintsFor(session.UserAgent),
            [
                BrowserSupport.HideWebDriver,
                CaptureKeyScript,
                // The site remembers the last chapter-list language/filter in web storage, and the
                // context is shared across every series we scrape, so a title would otherwise load
                // carrying the previous title's selection, which desynchronises the pager mid-walk.
                // Start every navigation clean.
                "try { localStorage.clear(); sessionStorage.clear(); } catch (e) { }",
            ],
            // only the JSON responses matter: skip images/media/fonts and the analytics and share
            // scripts to cut nav time, bandwidth and renderer work.
            request => BrowserSupport.IsImage(request) || request.ResourceType is ResourceType.Media or ResourceType.Font ||
                       BrowserSupport.IsUnneeded(request.Url));
    private static readonly Dictionary<string, string> LanguageLabels = new(StringComparer.OrdinalIgnoreCase) {
        ["en"] = "English", ["ja"] = "Japanese", ["fr"] = "French", ["de"] = "German", ["it"] = "Italian", ["es"] = "Spanish",
        ["es-la"] = "Spanish (LATAM)", ["pt"] = "Portuguese", ["pt-br"] = "Portuguese (Br)", ["zh"] = "Chinese",
        ["ko"] = "Korean", ["ru"] = "Russian", ["ar"] = "Arabic", ["id"] = "Indonesian", ["th"] = "Thai", ["vi"] = "Vietnamese",
        ["pl"] = "Polish", ["tr"] = "Turkish"};
    private static async Task<IResponse?> SwitchLanguageAsync(IPage page, string wanted, string loaded, CancellationToken ct) {
        try { if (!await page.EvaluateFunctionAsync<bool>(OpenLanguageMenuScript)) return null; } catch (PuppeteerException) { return null; }
        await Task.Delay(300, ct);
        var wait = page.WaitForResponseAsync(
            r => IsChaptersUrl(r.Url) && !string.Equals(QueryParam(r.Url, "language") ?? string.Empty, loaded, StringComparison.OrdinalIgnoreCase),
            Wait(PageResponseTimeoutMs, ct));
        var label = LanguageLabels.GetValueOrDefault(wanted);
        if ((label == null || !await ClickMenuItemAsync(page, label)) &&
            !await ClickMenuItemAsync(page, "All languages") &&
            !await ClickMenuItemAsync(page, "All"))
            return null;
        try { return await wait; } catch (TimeoutException) { return null; }
    }

    private static async Task<bool> ClickMenuItemAsync(IPage page, string label) =>
        await page.EvaluateFunctionAsync<bool>(ClickMenuItemScript, label);
    internal const string ClickMenuItemScript =
        """
        (label) => {
          const norm = s => (s || '').replace(/[^A-Za-z()\s-]/g, '').replace(/\s+/g, ' ').trim().toLowerCase();
          const items = [...document.querySelectorAll(
            '.dropdown__menu button, .dropdown__menu [role=menuitem], .dropdown__menu [role=option]')];
          const target = items.find(e => norm(e.textContent) === norm(label));
          if (!target) return false;
          const init = { bubbles: true, cancelable: true, composed: true, button: 0 };
          target.dispatchEvent(new PointerEvent('pointerdown', init));
          target.dispatchEvent(new MouseEvent('mousedown', init));
          target.dispatchEvent(new PointerEvent('pointerup', init));
          target.dispatchEvent(new MouseEvent('mouseup', init));
          target.dispatchEvent(new MouseEvent('click', init));
          return true;
        }
        """;
    internal const string OpenLanguageMenuScript =
        """
        () => {
          const menu =
            [...document.querySelectorAll('button[aria-label]')]
              .find(b => b.getAttribute('aria-label').trim().toLowerCase().startsWith('language')) ||
            [...document.querySelectorAll('button.select')]
              .find(b => (b.textContent || '').toLowerCase().includes('lang'));
          if (!menu) return false;
          if (menu.getAttribute('aria-expanded') === 'true') return true;
          menu.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true }));
          return true;
        }
        """;
    internal const string ClickPagerScript =
        """
        (pageNo) => {
          const text = el => (el.innerText ?? el.textContent ?? '').replace(/\s+/g, ' ').trim();
          const visible = el => {
            const box = el.getBoundingClientRect();
            return box.width > 0 && box.height > 0 && getComputedStyle(el).visibility === 'visible';
          };
          const disabled = el => {
            if (el.disabled) return true;
            const fieldset = el.closest('fieldset[disabled]');
            if (fieldset) {
              const legend = [...fieldset.children].find(c => c.tagName === 'LEGEND');
              if (!legend || !legend.contains(el)) return true;
            }
            for (let e = el; e; e = e.parentElement) {
              if (e.getAttribute('aria-disabled') === 'true') return true;
            }
            return false;
          };
          const usable = el => !!el && el.isConnected && visible(el) && !disabled(el);
          const hiddenFromAria = el =>
            !el.checkVisibility({ visibilityProperty: true }) || !!el.closest('[aria-hidden="true"], [inert]');
          const accessibleName = el => {
            const ids = (el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean);
            const labelled = ids.map(id => document.getElementById(id)).filter(Boolean).map(text).join(' ').trim();
            if (labelled) return labelled;
            const label = (el.getAttribute('aria-label') || '').trim();
            if (label) return label;
            const content = text(el);
            if (content) return content;
            return (el.getAttribute('title') || '').trim();
          };
          const roleButtons = [...document.querySelectorAll(
            'button:not([role]), [role=button], input[type=button]:not([role]), input[type=submit]:not([role]), input[type=reset]:not([role])')];
          const candidates = [
            document.querySelector(".pagination button[aria-label='Next page'], [class*=pager] button[aria-label='Next page']"),
            roleButtons.find(b => !hiddenFromAria(b) && accessibleName(b).replace(/\s+/g, ' ').toLowerCase().includes('next page')),
            [...document.querySelectorAll('.pagination button, [class*=pager] button')].find(b => text(b) === String(pageNo)),
          ];
          for (const target of candidates) {
            if (!usable(target)) continue;
            target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true }));
            return true;
          }
          return false;
        }
        """;
    private static async Task<bool> ClickNextPageAsync(IPage page, int pageNo, CancellationToken ct) {
        // The pager is briefly absent mid-re-render, so a single sweep of the candidates can find
        // nothing clickable on a page that is perfectly reachable a moment later; sweep again.
        for (var attempt = 0; attempt < 3; attempt++) {
            if (attempt > 0) await Task.Delay(400, ct);
            // pager may be mid-render (element unstable/absent); the candidate sweep below reports the real outcome
            await ScrollIntoViewAsync(page, ".pagination, [class*=pager]", 3000, ct);
            try { if (await page.EvaluateFunctionAsync<bool>(ClickPagerScript, pageNo)) return true; } catch (PuppeteerException) {
                // the page re-rendered under the script; sweep again
            }
        }
        return false;
    }

    private static async Task ScrollIntoViewAsync(IPage page, string selector, int timeoutMs, CancellationToken ct) {
        try {
            await using var element = await page.WaitForSelectorAsync(selector, new WaitForSelectorOptions { Visible = true, Timeout = timeoutMs });
            if (element is not null)
                await element.EvaluateFunctionAsync("e => e.scrollIntoView({ block: 'center', inline: 'center' })");
        } catch (Exception ex) when ((ex is PuppeteerException or TimeoutException) && !ct.IsCancellationRequested) { }
    }

    private static WaitForOptions Wait(int timeoutMs, CancellationToken ct) =>
        new() { Timeout = timeoutMs, CancellationToken = ct };
    private static NavigationOptions Navigation(CancellationToken ct) => new() { WaitUntil = [WaitUntilNavigation.DOMContentLoaded], Timeout = NavTimeoutMs, CancellationToken = ct, };
    internal static string? ApiRoute(string url) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var path = uri.AbsolutePath;
        var match = ApiPrefix().Match(path);
        return match.Success ? path[match.Length..].TrimEnd('/') : null;
    }

    [GeneratedRegex(@"^/api/(?:v\d+/)?")]
    private static partial Regex ApiPrefix();
    internal static bool IsChaptersUrl(string url) =>
        ApiRoute(url) is { } route && route.StartsWith("titles/", StringComparison.Ordinal) &&
        route.EndsWith("/chapters", StringComparison.Ordinal);
    internal static bool IsDetailUrl(string url, string hid) => ApiRoute(url) == $"titles/{hid}";
    internal static bool IsPagesUrl(string url, string chapterId) => ApiRoute(url) == $"chapters/{chapterId}";
    internal const string CaptureKeyScript =
        $$"""
        (() => {
          try {
            const proto = SubtleCrypto.prototype;
            proto.importKey = new Proxy(proto.importKey, {
              apply(target, self, args) {
                try {
                  const [format, data, algorithm] = args;
                  const name = typeof algorithm === 'string' ? algorithm : algorithm && algorithm.name;
                  if (format === 'raw' && String(name).toUpperCase() === 'AES-GCM') {
                    const bytes = ArrayBuffer.isView(data)
                      ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength)
                      : new Uint8Array(data);
                    let text = '';
                    for (const b of bytes) text += String.fromCharCode(b);
                    Object.defineProperty(window, '{{KeyProperty}}',
                      { value: btoa(text), configurable: true, writable: true, enumerable: false });
                  }
                } catch (e) { }
                return Reflect.apply(target, self, args);
              }
            });
          } catch (e) { }
        })();
        """;
    private static async Task<string> ReadBodyAsync(IPage page, IResponse response, CancellationToken ct) {
        var encrypted = response.Headers.Any(h => h.Key.Equals("x-enc", StringComparison.OrdinalIgnoreCase) && h.Value.Trim() == "1");
        if (!encrypted) return await BrowserSupport.ReadTextAsync(response, ct);
        var body = await BrowserSupport.ReadBytesAsync(response, ct);
        return MangaFireCipher.Decrypt(body, await ResponseKeyAsync(page, ct));
    }

    private static async Task<byte[]> ResponseKeyAsync(IPage page, CancellationToken ct) {
        var started = Stopwatch.GetTimestamp();
        while (true) {
            var key = await page.EvaluateExpressionAsync<string?>($"window.{KeyProperty} ?? null");
            if (!string.IsNullOrEmpty(key)) return Convert.FromBase64String(key);
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > KeyWaitMs)
                throw new InvalidOperationException("MangaFire: the response was encrypted but the page never imported a key Maki could read.");
            await Task.Delay(100, ct);
        }
    }

    private static string? QueryParam(string url, string key) {
        foreach (var pair in new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq] == key) return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private static string HidFrom(string seriesId) {
        var dash = seriesId.IndexOf('-');
        return dash > 0 ? seriesId[..dash] : seriesId;
    }

    public ValueTask DisposeAsync() => _session.DisposeAsync();
    private async Task<IResponse> NavigateAndCaptureAsync(IPage page, Task<IResponse> waitTask, string navUrl, CancellationToken ct) {
        // What the page *did* ask for is the only thing that separates the remaining failure modes:
        // the site renaming the endpoint (some other /api response arrives) from it never issuing the
        // call at all (results rendered server-side, or a boot the SPA never finished). Without the
        // list the timeout says the same thing for both and there is nothing to act on.
        var seen = new List<string>();
        var missing = new TaskCompletionSource<IResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Record(object? _, ResponseCreatedEventArgs e) {
            var r = e.Response;
            if (!r.Url.Contains("/api/", StringComparison.Ordinal)) return;
            if (IsMissingTitle(r)) missing.TrySetResult(r);
            lock (seen)
                if (seen.Count < 15 && !seen.Contains(r.Url)) seen.Add(r.Url);
        }
        page.Response += Record;
        try { return await NavigateAndCaptureCoreAsync(page, waitTask, missing.Task, navUrl, seen, ct); } finally { page.Response -= Record; }
    }

    private async Task<IResponse> NavigateAndCaptureCoreAsync(
        IPage page, Task<IResponse> waitTask, Task<IResponse> missingTask, string navUrl, List<string> seen, CancellationToken ct) {
        var started = Stopwatch.GetTimestamp();
        await page.GoToAsync(navUrl, Navigation(ct));
        var navMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        IResponse response;
        try {
            // A title or chapter the site no longer has answers 404 and the page stops there, so the
            // call being waited for never comes; that answer ends the wait instead of the timeout.
            if (await Task.WhenAny(waitTask, missingTask) == missingTask && !waitTask.IsCompletedSuccessfully) {
                _ = waitTask.ContinueWith(t => t.Exception, TaskScheduler.Default);
                throw NotFound(navUrl);
            }
            response = await waitTask;
        } catch (TimeoutException) {
            switch (await ClassifyAsync(page)) {
                case PageVerdict.Challenge:
                    throw new ChallengeException(
                        "MangaFire: the headless browser did not clear Cloudflare: the FlareSolverr clearance " + "cookie was rejected. This usually means Maki's network egress IP differs from " + "FlareSolverr's (the cookie is IP-bound); run both behind the same egress or proxy. A proxy " + "whose outgoing IP rotates between requests breaks it the same way.");
                case PageVerdict.Blocked:
                    throw new ChallengeException(
                        "MangaFire: Cloudflare served an 'Access denied' block page. This is a firewall/bot-score " + "rejection, not a solvable challenge, so re-solving won't help on its own. It's driven by the " + "egress IP's reputation (VPN/VPS ranges score badly) plus the headless browser's fingerprint; " + "route Maki's traffic through a residential-grade egress if it persists.");
            }
            var title = await SafeTitleAsync(page);
            string apiSeen;
            lock (seen) apiSeen = seen.Count == 0 ? "none" : string.Join(", ", seen);
            throw new InvalidOperationException(
                $"MangaFire: '{navUrl}' loaded but the expected API request never fired " + $"(page title '{title}', url {page.Url}, navigation {navMs} ms, /api responses seen: {apiSeen}).");
        }
        if (response.Status == HttpStatusCode.Forbidden) throw new ChallengeException();
        if (IsMissingTitle(response)) throw NotFound(navUrl);
        return response;
    }

    internal static bool IsMissingTitle(IResponse response) =>
        response.Status == HttpStatusCode.NotFound && IsEntityRoute(response.Url);
    internal static bool IsEntityRoute(string url) =>
        ApiRoute(url) is { } route && route.Split('/') is [("titles" or "chapters"), { Length: > 0 }];
    private static HttpRequestException NotFound(string navUrl) =>
        new($"MangaFire has nothing at '{navUrl}' (the site answers 404, title or chapter not found). " +
            "MangaFire gave some titles new ids when it moved to its new API; if Maki could not follow this one, match the series again.",
            null, HttpStatusCode.NotFound);
    private static readonly string[] BlockedTitleContains = ["Access denied", "Attention Required"];
    private static readonly string[] BlockedContentContains =
        ["used Cloudflare to restrict access", "Error code 1020", "error code: 1020"];
    private static Task<PageVerdict> ClassifyAsync(IPage page) =>
        CloudflareChallengeDetection.ClassifyAsync(page, BlockedTitleContains, BlockedContentContains);
    private static async Task<string> SafeTitleAsync(IPage page) {
        try { return await page.GetTitleAsync(); } catch (PuppeteerException) { return "(unavailable)"; }
    }
}
