namespace Maki.Sources.TopManhua;

public sealed class TopManhuaImageBrowser(
    ChallengeAwareFetcher fetcher, HeadlessBrowserLauncher launcher, ILogger<TopManhuaImageBrowser> logger,
    string? stagingRoot = null) : IAsyncDisposable, IIdleBrowser {
    const string BaseUrl = "https://www.topmanhua.fan";
    const string Host = "www.topmanhua.fan";
    const string SourceName = "topmanhua";
    const int NavTimeoutMs = 30_000;
    const int BatchTimeoutMs = 15_000;
    const int CaptureTimeoutMs = 45_000;
    const int MaxCaptureTimeoutMs = 180_000;
    const int ImageBatchSize = 4;
    const int MaxBodiesInFlight = 2;
    internal const int ViewportWidth = 1280;
    internal const int ViewportHeight = 900;
    static readonly TimeSpan StaleStagingAge = Hours(1);
    static readonly ConcurrentDictionary<string, byte> ActiveStagingDirs = new(OrdIgnoreCase);
    readonly string _stagingRoot = Blank(stagingRoot) ? Path.Combine(Path.GetTempPath(), "maki-topmanhua") : stagingRoot;
    public sealed class StagedImages : IDisposable {
        readonly string _directory;
        readonly string _fullPath;
        readonly IReadOnlyDictionary<string, string> _paths;
        int _disposed;
        public StagedImages(string directory, IReadOnlyDictionary<string, string> paths) {
            _directory = directory;
            _fullPath = Path.GetFullPath(directory);
            _paths = paths;
            ActiveStagingDirs[_fullPath] = 0;
        }
        public IReadOnlyDictionary<string, string> Paths => _paths;
        public bool TryGetPath(string url, out string path) => _paths.TryGetValue(url, out path!);
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            ActiveStagingDirs.TryRemove(_fullPath, out _);
            TryDeleteDirectory(_directory);
        }
    }

    readonly LeasedBrowserSession _session = new(
        "TopManhua", SourceName, Host, $"{BaseUrl}/", fetcher, launcher, logger, _ => Task.FromResult<IEnumerable<string>?>(null),
        ProfileFor);
    public string BrowserName => _session.BrowserName;
    public bool IsRunning => _session.IsRunning;
    public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) => _session.ReleaseIfIdleAsync(idleFor);
    public Task<bool> ReleaseIfEvictedAsync() => _session.ReleaseIfEvictedAsync();
    public Task<StagedImages> FetchImagesAsync(string chapterUrl, IReadOnlyList<string> imageUrls, CancellationToken ct) {
        SweepStaleStagingDirs(_stagingRoot);
        return _session.RunAsync(page => CaptureAsync(page, chapterUrl, imageUrls, ct), ct);
    }

    async Task<StagedImages> CaptureAsync(IPage page, string chapterUrl, IReadOnlyList<string> imageUrls, CancellationToken ct) {
        var wanted = new HashSet<string>(imageUrls, Ord);
        var stagingDir = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        var fullStagingDir = Path.GetFullPath(stagingDir);
        Directory.CreateDirectory(stagingDir);
        ActiveStagingDirs[fullStagingDir] = 0;
        var captured = new ConcurrentDictionary<string, string>(Ord);
        var claimed = new ConcurrentDictionary<string, byte>(Ord);
        var failed = new ConcurrentDictionary<string, byte>(Ord);
        var activeCaptures = new ConcurrentDictionary<Task, byte>(ReferenceEqualityComparer.Instance);
        var fileIndex = 0;
        var admitting = 1;
        StagedImages? staged = null;
        try {
        using var captureCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var inFlight = new SemaphoreSlim(MaxBodiesInFlight);
        async Task CaptureBodyAsync(IResponse response) {
            if (Volatile.Read(ref admitting) == 0 || !wanted.Contains(response.Url) || captured.ContainsKey(response.Url)) return;
            if (!response.Ok) {
                if (IsFailureStatus((int)response.Status) && !captured.ContainsKey(response.Url)) failed[response.Url] = 0;
                return;
            }
            if (!claimed.TryAdd(response.Url, 0)) return;
            var stored = false;
            try {
                await inFlight.WaitAsync(captureCts.Token);
                try {
                    if (Volatile.Read(ref admitting) == 0 || captured.ContainsKey(response.Url)) return;
                    var bytes = await BrowserSupport.ReadBytesAsync(response, captureCts.Token);
                    if (Volatile.Read(ref admitting) == 0) return;
                    var path = Path.Combine(stagingDir, $"{Interlocked.Increment(ref fileIndex):0000}.bin");
                    await File.WriteAllBytesAsync(path, bytes, captureCts.Token);
                    captured[response.Url] = path;
                    failed.TryRemove(response.Url, out _);
                    stored = true;
                } finally { inFlight.Release(); }
            } catch (Exception) {

                if (!captured.ContainsKey(response.Url)) failed[response.Url] = 0;
            } finally { if (!stored) claimed.TryRemove(response.Url, out _); }
        }
        void OnResponse(object? sender, ResponseCreatedEventArgs e) {
            if (Volatile.Read(ref admitting) == 0) return;
            var task = CaptureBodyAsync(e.Response);
            activeCaptures[task] = 0;
            _ = task.ContinueWith(
                static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
                activeCaptures, TaskScheduler.Default);
        }
        void OnRequestFailed(object? sender, RequestEventArgs e) {
            if (Volatile.Read(ref admitting) == 0) return;
            if (wanted.Contains(e.Request.Url) && !captured.ContainsKey(e.Request.Url)) failed[e.Request.Url] = 0;
        }
        page.Response += OnResponse;
        page.RequestFailed += OnRequestFailed;
        var succeeded = false;
        try {
            await NavigateAndCaptureAsync(page, chapterUrl, wanted, captured, failed, ct);
            succeeded = true;
        } finally {
            Volatile.Write(ref admitting, 0);
            page.Response -= OnResponse;
            page.RequestFailed -= OnRequestFailed;
            if (!succeeded) captureCts.Cancel();
            var pending = activeCaptures.Keys.ToArray();
            if (pending.Length > 0) try { await Task.WhenAll(pending).WaitAsync(Secs(5)); } catch (Exception) { }
            if (!succeeded) {
                ActiveStagingDirs.TryRemove(fullStagingDir, out _);
                TryDeleteDirectory(stagingDir);
            }
        }
        if (captured.Count < wanted.Count)
            logger.LogWarning(
                "TopManhua browser captured {Captured}/{Wanted} images for {Chapter}; missing ones will fall back to a plain fetch",
                captured.Count, wanted.Count, chapterUrl);
        staged = new StagedImages(stagingDir, captured.ToDictionary(kv => kv.Key, kv => kv.Value, Ord));
        return staged;
        } finally { if (staged is null) { ActiveStagingDirs.TryRemove(fullStagingDir, out _); TryDeleteDirectory(stagingDir); } }
    }

    internal static bool IsFailureStatus(int statusCode) => statusCode is < 200 or >= 400;
    internal record ActivationBatch(string[] Urls, int Remaining);
    internal const string ActivateImagesScript =
        """
        (needed) => {
            const imgs = document.querySelectorAll('.reading-content img[data-src]');
            const urls = [];
            for (const img of imgs) {
                if (urls.length >= needed) break;
                const url = (img.dataset.src || '').trim();
                img.removeAttribute('data-src');
                if (!url) continue;
                img.dataset.makiUrl = url;
                // Override native loading="lazy" so offscreen images fetch immediately even with a 900px viewport.
                img.removeAttribute('loading');
                img.loading = 'eager';
                img.src = url;
                urls.push(url);
            }
            const remaining = document.querySelectorAll('.reading-content img[data-src]').length;
            return { urls, remaining };
        }
        """;
    static async Task NavigateAndCaptureAsync(
        IPage page, string chapterUrl, HashSet<string> wanted, ConcurrentDictionary<string, string> captured,
        ConcurrentDictionary<string, byte> failed, CancellationToken ct) {
        await page.GoToAsync(chapterUrl, new NavigationOptions { WaitUntil = [WaitUntilNavigation.DOMContentLoaded], Timeout = NavTimeoutMs, CancellationToken = ct, });
        if (await ClassifyAsync(page) == PageVerdict.Challenge) throw new ChallengeException();
        var overallTimeout = Ms(Clamp(Max(CaptureTimeoutMs, wanted.Count * 2_000), CaptureTimeoutMs, MaxCaptureTimeoutMs));
        await DriveSlidingWindowAsync(
            wanted,
            captured,
            failed,
            async needed => {
                var result = await page.EvaluateFunctionAsync<ActivationBatch>(ActivateImagesScript, needed);
                return result ?? new ActivationBatch([], 0);
            },
            urls => page.EvaluateFunctionAsync(
                """
                (urls) => {
                    const set = new Set(urls);
                    for (const img of document.querySelectorAll('.reading-content img[data-maki-url]')) {
                        if (set.has(img.dataset.makiUrl)) {
                            img.removeAttribute('src');
                            img.removeAttribute('srcset');
                            img.remove();
                        }
                    }
                }
                """,
                urls),
            () => page.EvaluateExpressionAsync(
                """
                (() => {
                    for (const img of document.querySelectorAll('.reading-content img[data-maki-url]')) {
                        img.removeAttribute('src');
                        img.removeAttribute('srcset');
                        img.remove();
                    }
                })()
                """),
            Ms(BatchTimeoutMs),
            overallTimeout,
            Ms(50),
            TimeProvider.System,
            ct);
    }

    internal static async Task DriveSlidingWindowAsync(
        HashSet<string> wanted, ConcurrentDictionary<string, string> captured, ConcurrentDictionary<string, byte> failed,
        Func<int, Task<ActivationBatch>> activateNext, Func<IReadOnlyList<string>, Task> removeImages, Func<Task> removeAllImages,
        TimeSpan imageTimeout, TimeSpan overallTimeout, TimeSpan pollInterval, TimeProvider time, CancellationToken ct) {
        var overallDeadline = time.GetUtcNow() + overallTimeout;
        var inFlight = new Dictionary<string, DateTimeOffset>(Ord);
        var domExhausted = false;
        bool AllSettled() => wanted.All(u => captured.ContainsKey(u) || failed.ContainsKey(u));

        while (!AllSettled() && time.GetUtcNow() < overallDeadline) {
            ct.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            List<string>? settled = null;
            foreach (var (url, deadline) in inFlight)
                if (captured.ContainsKey(url) || failed.ContainsKey(url) || now >= deadline) (settled ??= []).Add(url);
            if (settled is not null) {
                foreach (var url in settled) inFlight.Remove(url);
                await removeImages(settled);
            }
            if (!domExhausted && inFlight.Count < ImageBatchSize) {
                var needed = ImageBatchSize - inFlight.Count;
                var batch = await activateNext(needed);
                if (batch.Remaining <= 0) domExhausted = true;
                List<string>? discard = null;
                var imageDeadline = now + imageTimeout;
                if (imageDeadline > overallDeadline) imageDeadline = overallDeadline;
                foreach (var url in batch.Urls) {
                    if (Blank(url)) continue;
                    if (!wanted.Contains(url) || captured.ContainsKey(url) || failed.ContainsKey(url)) {
                        (discard ??= []).Add(url);
                        continue;
                    }
                    inFlight.TryAdd(url, imageDeadline);
                }
                if (discard is not null) await removeImages(discard);
            }
            if (domExhausted && inFlight.Count == 0) break;
            await Task.Delay(pollInterval, time, ct);
        }
        await removeAllImages();

        var tailDeadline = time.GetUtcNow() + imageTimeout;
        if (tailDeadline > overallDeadline) tailDeadline = overallDeadline;
        while (!AllSettled() && time.GetUtcNow() < tailDeadline) {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(pollInterval, time, ct);
        }
    }

    internal static void SweepStaleStagingDirs(string root, DateTime? nowUtc = null) {
        if (!Directory.Exists(root)) return;
        var cutoff = (nowUtc ?? UtcNow) - StaleStagingAge;
        try {
            foreach (var dir in Directory.EnumerateDirectories(root)) {
                if (ActiveStagingDirs.ContainsKey(Path.GetFullPath(dir))) continue;
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff) TryDeleteDirectory(dir);
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void TryDeleteDirectory(string path) {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static BrowserProfile ProfileFor(ChallengeAwareFetcher.BrowserSession session) =>
        new(
            session.UserAgent,
            ViewportWidth,
            ViewportHeight,

            BrowserSupport.ClientHintsFor(session.UserAgent, brandSecond: true),
            [BrowserSupport.HideWebDriver],

            request => request.ResourceType is ResourceType.Font or ResourceType.Media ||
                       (request.IsNavigationRequest && request.Frame?.ParentFrame is not null) ||
                       BrowserSupport.IsUnneeded(request.Url));
    static readonly string[] BlockedTitleContains = ["Attention Required"];
    static readonly string[] BlockedContentContains = ["you have been blocked", "used Cloudflare to restrict access"];
    static Task<PageVerdict> ClassifyAsync(IPage page) =>
        CloudflareChallengeDetection.ClassifyAsync(page, BlockedTitleContains, BlockedContentContains);
    public ValueTask DisposeAsync() => _session.DisposeAsync();
}
