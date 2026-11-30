using System.Collections.Concurrent;
using System.Net;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging;

namespace Maki.Core.Download;

/// <summary>
/// Fetches chapter page images into a working directory with bounded parallelism.
/// Existing files are kept, so a retry only fetches what is missing.
/// </summary>
public class PageDownloader(
    IHttpClientFactory httpClientFactory,
    IDownloadCooldown cooldown,
    TimeProvider time,
    ILogger<PageDownloader> logger,
    ISourceProxyResolver? proxies = null)
{
    public const string HttpClientName = "pages";
    private const int MaxParallelPerChapter = 4;
    private const int CopyBufferSize = 81920;

    // HttpClient.Timeout stops applying once the headers are in, so a body that stops arriving would
    // otherwise hold the page, and the worker, until the per-item deadline.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private const int MaxErrorBodyBytes = 256 * 1024;
    private static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(15);

    /// <param name="sourceName">The cooldown key.</param>
    /// <param name="pageClient">
    /// The source, when it fetches pages from an admin-configured origin (see
    /// <see cref="IPageClientSource"/>). Callers pass <c>source as IPageClientSource</c>.
    /// </param>
    /// <returns>Ordered list of downloaded page file paths.</returns>
    public async Task<List<string>> DownloadAsync(
        ChapterPages pages,
        string sourceName,
        string workingDir,
        Func<int, int, Task>? onProgress = null,
        CancellationToken ct = default,
        IPageClientSource? pageClient = null,
        GhostChapterCheck? ghostCheck = null)
    {
        Directory.CreateDirectory(workingDir);
        var client = httpClientFactory.CreateClient(pageClient?.PageHttpClientName ?? HttpClientName);
        // One route for the chapter, so every page leaves through the same egress.
        var route = await (proxies ?? NoSourceProxies.Instance).ResolveAsync(sourceName, ct);

        var results = new string[pages.Pages.Count];
        var done = 0;
        var failures = ghostCheck is null ? null : new ConcurrentDictionary<int, PageFailure>();

        try
        {
            await Parallel.ForAsync(0, pages.Pages.Count,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelPerChapter, CancellationToken = ct },
                async (i, token) =>
                {
                    var page = pages.Pages[i];
                    var target = Path.Combine(workingDir, $"{i:000}{ExtensionFor(page.Url)}");
                    results[i] = target;

                    if (!File.Exists(target))
                    {
                        await DownloadPageAsync(client, pageClient, page, sourceName, route, target, token, Recorder(failures, i));
                    }

                    var current = Interlocked.Increment(ref done);
                    if (onProgress != null)
                    {
                        await onProgress(current, pages.Pages.Count);
                    }
                });
        }
        catch (HttpRequestException first) when (ghostCheck is not null && failures is not null &&
                                                 MayBeGhost(first, Volatile.Read(ref done), pages.Pages.Count, failures, ghostCheck))
        {
            await GatherGhostEvidenceAsync(client, pageClient, pages, sourceName, route, workingDir, failures, ct);
            var signature = failures.Values.First();
            if (GhostChapter.Matches(Volatile.Read(ref done), pages.Pages.Count, [.. failures.Values], ghostCheck.SoleSource))
            {
                logger.LogInformation(
                    "Every page of a {Source} chapter tried answered HTTP {Status} with {Size} bytes: a placeholder",
                    sourceName, signature.Status, signature.BodySize);
                throw new GhostChapterException(signature, failures.Count, pages.Pages.Count, first);
            }

            throw;
        }

        return [.. results];
    }

    private static Action<PageFailure>? Recorder(ConcurrentDictionary<int, PageFailure>? failures, int index) =>
        failures is null ? null : failure => failures[index] = failure;

    /// <summary>
    /// Whether a chapter that just failed could be a ghost: nothing arrived, the chapter is big enough, and
    /// every error so far is the same 4xx page. A 404 already fails over at once, so it is left to that path.
    /// </summary>
    private static bool MayBeGhost(
        HttpRequestException first, int done, int pageCount, ConcurrentDictionary<int, PageFailure> failures, GhostChapterCheck check)
    {
        if (first.StatusCode is not { } status || status == HttpStatusCode.NotFound || (int)status is < 400 or >= 500 ||
            done != 0 || pageCount < GhostChapter.MinPagesFor(check.SoleSource) || failures.IsEmpty)
        {
            return false;
        }

        var signature = failures.Values.First();
        return GhostChapter.IsCandidate(signature) && failures.Values.All(f => f == signature);
    }

    /// <summary>
    /// The parallel pass stops at the first failed page, so it seldom sees enough of them to tell. Further
    /// pages are asked for one at a time, from the end of the chapter and through the source's cooldown,
    /// until there are enough identical failures or a page breaks the pattern. A real chapter with one bad
    /// page costs one extra request; a placeholder costs at most half its pages in small error answers.
    /// </summary>
    private async Task GatherGhostEvidenceAsync(
        HttpClient client, IPageClientSource? pageClient, ChapterPages pages, string sourceName, ProxyRoute route,
        string workingDir, ConcurrentDictionary<int, PageFailure> failures, CancellationToken ct)
    {
        var signature = failures.Values.First();
        var needed = GhostChapter.FailuresNeeded(pages.Pages.Count);
        for (var i = pages.Pages.Count - 1; i >= 0 && failures.Count < needed; i--)
        {
            if (failures.ContainsKey(i))
            {
                continue;
            }

            var page = pages.Pages[i];
            var target = Path.Combine(workingDir, $"{i:000}{ExtensionFor(page.Url)}");
            if (File.Exists(target))
            {
                return;
            }

            try
            {
                await DownloadPageAsync(client, pageClient, page, sourceName, route, target, ct, Recorder(failures, i));
                return;
            }
            catch (HttpRequestException) when (failures.TryGetValue(i, out var failure) && failure == signature)
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not RateLimitException)
            {
                return;
            }
        }
    }

    private async Task DownloadPageAsync(
        HttpClient client, IPageClientSource? pageClient, PageRequest page, string sourceName, ProxyRoute route, string target,
        CancellationToken ct, Action<PageFailure>? onFailure = null)
    {
        var temp = target + ".tmp";

        if (page.Data != null)
        {
            // Already fetched inside a real browser session (see PageRequest.Data) — re-requesting
            // this URL from here would hit the same block that made the browser fetch necessary.
            await File.WriteAllBytesAsync(temp, page.Data, ct);
        }
        else if (page.Fetch != null)
        {
            if (!page.SkipCooldown)
            {
                await cooldown.WaitAsync(sourceName, ct);
            }

            await File.WriteAllBytesAsync(temp, await page.Fetch(ct), ct);
        }
        else
        {
            // Another download from the same source may have tripped its backoff after this chapter
            // started. A chapter already in flight is exactly what keeps hammering the source through
            // the cooldown, so honor it per page — not only when a worker picks up its next item.
            await cooldown.WaitAsync(sourceName, ct);

            EnsureAllowed(pageClient, page.Url);
            using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
            route.ApplyTo(request);
            if (page.Headers != null)
            {
                foreach (var (key, value) in page.Headers)
                {
                    request.Headers.TryAddWithoutValidation(key, value);
                }
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter is null && response.Headers.RetryAfter?.Date is { } date)
                {
                    retryAfter = TimeSpan.FromTicks(Math.Max(0, (date - time.GetUtcNow()).Ticks));
                }

                throw new RateLimitException(
                    $"Rate limited by {request.RequestUri?.Host} (HTTP {(int)response.StatusCode})", retryAfter);
            }

            if (!response.IsSuccessStatusCode && onFailure is not null)
            {
                onFailure(new PageFailure((int)response.StatusCode, await ErrorBodySizeAsync(response.Content, ct)));
            }

            response.EnsureSuccessStatusCode();

            await using (var file = File.Create(temp))
            {
                await CopyWithStallTimeoutAsync(response.Content, file, page.Url, StallTimeout, time, ct);
            }
        }

        if (!string.IsNullOrEmpty(page.XorKeyHex))
        {
            await XorDecryptFileAsync(temp, page.XorKeyHex, ct);
            logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
        }

        File.Move(temp, target, overwrite: true);
        logger.LogDebug("Downloaded page {Target}", Path.GetFileName(target));
    }

    /// <summary>The length of an error page, or null when it is too long to be a template or does not arrive.</summary>
    private static async Task<long?> ErrorBodySizeAsync(HttpContent content, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ErrorBodyTimeout);
        try
        {
            await using var body = await content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[CopyBufferSize];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, limit.Token)) > 0)
            {
                total += read;
                if (total > MaxErrorBodyBytes)
                {
                    return null;
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the body, failing when no bytes arrive for <paramref name="stallTimeout"/>. The stall
    /// clock runs on <paramref name="time"/> rather than <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/>
    /// so tests can drive it without depending on wall-clock scheduling.
    /// </summary>
    internal static async Task CopyWithStallTimeoutAsync(
        HttpContent content, Stream destination, string url, TimeSpan stallTimeout, TimeProvider time, CancellationToken ct)
    {
        await using var body = await content.ReadAsStreamAsync(ct);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stallTimer = time.CreateTimer(
            static s => ((CancellationTokenSource)s!).Cancel(), stall, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var buffer = new byte[CopyBufferSize];
        try
        {
            while (true)
            {
                stallTimer.Change(stallTimeout, Timeout.InfiniteTimeSpan);
                var read = await body.ReadAsync(buffer, stall.Token);
                // Only the read side can stall: a slow disk under the write is not the source's fault.
                stallTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (read == 0)
                {
                    return;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No data from {new Uri(url).Host} for {stallTimeout.TotalSeconds:0}s while downloading a page");
        }
    }

    /// <summary>
    /// XOR-decrypts a file in place with a hex-encoded repeating key. MangaPlus serves
    /// page images this way, handing back the key alongside each page.
    /// </summary>
    private static async Task XorDecryptFileAsync(string path, string hexKey, CancellationToken ct)
    {
        var key = Convert.FromHexString(hexKey);
        if (key.Length == 0)
        {
            return;
        }

        var data = await File.ReadAllBytesAsync(path, ct);
        for (var i = 0; i < data.Length; i++)
        {
            data[i] ^= key[i % key.Length];
        }

        await File.WriteAllBytesAsync(path, data, ct);
    }

    private static void EnsureAllowed(IPageClientSource? pageClient, string url)
    {
        if (pageClient is null)
        {
            PublicAddressGuard.EnsureAllowed(url);
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !pageClient.IsPageUrlAllowed(uri))
        {
            throw new BlockedDestinationException($"Refusing to fetch '{url}': outside the source's configured origin");
        }
    }

    // An image proxy URL like "/image.php?id=1" would otherwise name the page "001.php", which readers
    // that filter entries by image extension then skip.
    internal static string ExtensionFor(string url)
    {
        var extension = Path.GetExtension(new Uri(url).AbsolutePath);
        return CbzReader.IsImage("page" + extension) ? extension : ".jpg";
    }
}
