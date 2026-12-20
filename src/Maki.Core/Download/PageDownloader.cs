namespace Maki.Core.Download;

public class PageDownloader(
    IHttpClientFactory httpClientFactory, IDownloadCooldown cooldown, TimeProvider time, ILogger<PageDownloader> logger,
    ISourceProxyResolver? proxies = null, GhostProbeBudget? probeBudget = null) {
    public const string HttpClientName = "pages";
    const int MaxParallelPerChapter = 4;
    const int CopyBufferSize = 65536;

    static readonly TimeSpan StallTimeout = Secs(60);
    const int MaxErrorBodyBytes = 256 * 1024;
    static readonly TimeSpan ErrorBodyTimeout = Secs(5);
    readonly GhostProbeBudget _probeBudget = probeBudget ?? new GhostProbeBudget(time);
    public async Task<List<string>> DownloadAsync(
        ChapterPages pages, string sourceName, string workingDir, Func<int, int, Task>? onProgress = null,
        CancellationToken ct = default, IPageClientSource? pageClient = null, GhostChapterCheck? ghostCheck = null) {
        Directory.CreateDirectory(workingDir);
        var client = httpClientFactory.CreateClient(pageClient?.PageHttpClientName ?? HttpClientName);

        var route = await (proxies ?? NoSourceProxies.Instance).ResolveAsync(sourceName, ct);
        var results = new string[pages.Pages.Count];
        var done = 0;

        var failures = ghostCheck is not null && pages.Pages.Count >= GhostChapter.MinPagesFor(ghostCheck.SoleSource)
            ? new ConcurrentDictionary<int, PageFailure>()
            : null;
        try {
            await Parallel.ForAsync(0, pages.Pages.Count,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelPerChapter, CancellationToken = ct },
                async (i, token) => {
                    var page = pages.Pages[i];
                    var target = Path.Combine(workingDir, $"{i:000}{ExtensionFor(page.Url)}");
                    results[i] = target;
                    if (!File.Exists(target))
                        await DownloadPageAsync(client, pageClient, page, sourceName, route, target, token, Recorder(failures, i));
                    var current = Interlocked.Increment(ref done);
                    if (onProgress != null) await onProgress(current, pages.Pages.Count);
                });
        } catch (HttpRequestException first) when (ghostCheck is not null && failures is not null && MayBeGhost(first, Volatile.Read(ref done), failures)) {

            if (AnyPageOnDisk(pages, workingDir)) throw;
            await GatherGhostEvidenceAsync(client, pageClient, pages, sourceName, route, workingDir, failures, ct);
            var signature = failures.Values.First();
            if (!AnyPageOnDisk(pages, workingDir) &&
                GhostChapter.Matches(Volatile.Read(ref done), pages.Pages.Count, [.. failures.Values], ghostCheck.SoleSource)) {
                logger.LogInformation(
                    "Every page of a {Source} chapter tried answered HTTP {Status} with {Size} bytes: a placeholder",
                    sourceName, signature.Status, signature.BodySize);
                throw new GhostChapterException(signature, failures.Count, pages.Pages.Count, first);
            }
            throw;
        }
        return [.. results];
    }

    static Action<PageFailure>? Recorder(ConcurrentDictionary<int, PageFailure>? failures, int index) =>
        failures is null ? null : failure => failures[index] = failure;
    static bool MayBeGhost(HttpRequestException first, int done, ConcurrentDictionary<int, PageFailure> failures) {
        if (first.StatusCode is not { } status || !GhostChapter.IsEligibleStatus((int)status) || done != 0 || failures.IsEmpty)
            return false;
        var signature = failures.Values.First();
        return GhostChapter.IsCandidate(signature) && failures.Values.All(f => f == signature);
    }

    static bool AnyPageOnDisk(ChapterPages pages, string workingDir) =>
        Enumerable.Range(0, pages.Pages.Count)
            .Any(i => File.Exists(Path.Combine(workingDir, $"{i:000}{ExtensionFor(pages.Pages[i].Url)}")));
    async Task GatherGhostEvidenceAsync(
        HttpClient client, IPageClientSource? pageClient, ChapterPages pages, string sourceName, ProxyRoute route,
        string workingDir, ConcurrentDictionary<int, PageFailure> failures, CancellationToken ct) {
        var signature = failures.Values.First();
        var needed = GhostChapter.FailuresNeeded(pages.Pages.Count);
        var probes = 0;
        for (var i = pages.Pages.Count - 1; i >= 0 && failures.Count < needed && probes < GhostChapter.MaxFailures; i--) {
            if (failures.ContainsKey(i)) continue;
            var page = pages.Pages[i];
            var target = Path.Combine(workingDir, $"{i:000}{ExtensionFor(page.Url)}");
            if (File.Exists(target)) return;
            if (!_probeBudget.TryTake(sourceName)) {
                logger.LogDebug("Ghost chapter check for {Source} skipped: its probe budget is spent for now", sourceName);
                return;
            }
            probes++;
            try {
                await DownloadPageAsync(client, pageClient, page, sourceName, route, target, ct, Recorder(failures, i));
                return;
            } catch (HttpRequestException) when (failures.TryGetValue(i, out var failure) && failure == signature) { }

            catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested) && ex is not RateLimitException) {
                return;
            }
        }
    }

    async Task DownloadPageAsync(
        HttpClient client, IPageClientSource? pageClient, PageRequest page, string sourceName, ProxyRoute route, string target,
        CancellationToken ct, Action<PageFailure>? onFailure = null) {
        var temp = target + ".tmp";
        var xorKey = Empty(page.XorKeyHex) ? null : Convert.FromHexString(page.XorKeyHex);
        if (xorKey is { Length: 0 }) xorKey = null;
        var moved = false;
        try {
            if (page.Data != null) {

                if (xorKey is null) await File.WriteAllBytesAsync(temp, page.Data, ct);
                else {
                    await WriteXorBytesAsync(temp, page.Data, xorKey, ct);
                    logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
                }
            } else if (page.Fetch != null) {
                if (!page.SkipCooldown) await cooldown.WaitAsync(sourceName, ct);
                var fetched = await page.Fetch(ct);
                if (xorKey is null) await File.WriteAllBytesAsync(temp, fetched, ct);
                else {
                    await WriteXorBytesAsync(temp, fetched, xorKey, ct);
                    logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
                }
            } else {

                await cooldown.WaitAsync(sourceName, ct);
                EnsureAllowed(pageClient, page.Url);
                using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
                route.ApplyTo(request);
                if (page.Headers != null)
                    foreach (var (key, value) in page.Headers)
                        request.Headers.TryAddWithoutValidation(key, value);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) {
                    var retryAfter = response.Headers.RetryAfter?.Delta;
                    if (retryAfter is null && response.Headers.RetryAfter?.Date is { } date)
                        retryAfter = TimeSpan.FromTicks(Max(0, (date - time.GetUtcNow()).Ticks));
                    throw new RateLimitException($"Rate limited by {request.RequestUri?.Host} (HTTP {(int)response.StatusCode})", retryAfter);
                }
                if (!response.IsSuccessStatusCode && onFailure is not null) {

                    var status = (int)response.StatusCode;
                    var size = GhostChapter.IsEligibleStatus(status) ? await ErrorBodySizeAsync(response.Content, ct) : null;

                    if (!ct.IsCancellationRequested) onFailure(new PageFailure(status, size));
                }
                response.EnsureSuccessStatusCode();
                await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                 bufferSize: CopyBufferSize, FileOptions.Asynchronous))
                    await CopyWithStallTimeoutAsync(response.Content, file, page.Url, StallTimeout, time, ct, xorKey);
                if (xorKey is not null) logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
            }
            File.Move(temp, target, overwrite: true);
            moved = true;
            logger.LogDebug("Downloaded page {Target}", Path.GetFileName(target));
        } finally {
            if (!moved)
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static async Task<long?> ErrorBodySizeAsync(HttpContent content, CancellationToken ct) {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ErrorBodyTimeout);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try {
            await using var body = await content.ReadAsStreamAsync(limit.Token);
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), limit.Token)) > 0) {
                total += read;
                if (total > MaxErrorBodyBytes) return null;
            }
            return total;
        } catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException) {
            return null;
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task CopyWithStallTimeoutAsync(
        HttpContent content, Stream destination, string url, TimeSpan stallTimeout, TimeProvider time, CancellationToken ct,
        byte[]? xorKey = null) {
        await using var body = await content.ReadAsStreamAsync(ct);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stallTimer = time.CreateTimer(static s => ((CancellationTokenSource)s!).Cancel(), stall, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        var keyOffset = 0;
        try {
            while (true) {
                stallTimer.Change(stallTimeout, Timeout.InfiniteTimeSpan);
                var read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), stall.Token);

                stallTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (read == 0) return;
                if (xorKey is not null) keyOffset = XorTransform(buffer.AsSpan(0, read), xorKey, keyOffset);
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new TimeoutException($"No data from {new Uri(url).Host} for {stallTimeout.TotalSeconds:0}s while downloading a page");
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static async Task WriteXorBytesAsync(string path, byte[] source, byte[] key, CancellationToken ct) {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try {
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: CopyBufferSize, FileOptions.Asynchronous);
            var keyOffset = 0;
            for (var pos = 0; pos < source.Length; pos += CopyBufferSize) {
                var count = Min(CopyBufferSize, source.Length - pos);
                source.AsSpan(pos, count).CopyTo(buffer);
                keyOffset = XorTransform(buffer.AsSpan(0, count), key, keyOffset);
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static int XorTransform(Span<byte> data, byte[] key, int keyOffset) {
        var keyLen = key.Length;
        var k = keyOffset;
        for (var i = 0; i < data.Length; i++) {
            data[i] ^= key[k];
            if (++k == keyLen) k = 0;
        }
        return k;
    }

    static void EnsureAllowed(IPageClientSource? pageClient, string url) {
        if (pageClient is null) {
            PublicAddressGuard.EnsureAllowed(url);
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !pageClient.IsPageUrlAllowed(uri))
            throw new BlockedDestinationException($"Refusing to fetch '{url}': outside the source's configured origin");
    }

    internal static string ExtensionFor(string url) {
        var extension = Path.GetExtension(new Uri(url).AbsolutePath);
        return CbzReader.IsImage("page" + extension) ? extension : ".jpg";
    }
}
