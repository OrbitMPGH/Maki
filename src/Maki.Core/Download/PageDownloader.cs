using System.Buffers;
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
    ISourceProxyResolver? proxies = null,
    GhostProbeBudget? probeBudget = null)
{
    public const string HttpClientName = "pages";
    private const int MaxParallelPerChapter = 4;
    private const int CopyBufferSize = 65536;

    // HttpClient.Timeout stops applying once the headers are in, so a body that stops arriving would
    // otherwise hold the page, and the worker, until the per-item deadline.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private const int MaxErrorBodyBytes = 256 * 1024;
    private static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(5);

    private readonly GhostProbeBudget _probeBudget = probeBudget ?? new GhostProbeBudget(time);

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
        // Only a chapter big enough to qualify records its failures, so no other error body is ever read.
        var failures = ghostCheck is not null && pages.Pages.Count >= GhostChapter.MinPagesFor(ghostCheck.SoleSource)
            ? new ConcurrentDictionary<int, PageFailure>()
            : null;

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
                                                 MayBeGhost(first, Volatile.Read(ref done), failures))
        {
            // The parallel pass stops before the later pages, so a page an earlier attempt saved is only
            // seen here. Any page that arrived means the chapter is real, and failing over would delete it.
            if (AnyPageOnDisk(pages, workingDir))
            {
                throw;
            }

            await GatherGhostEvidenceAsync(client, pageClient, pages, sourceName, route, workingDir, failures, ct);
            var signature = failures.Values.First();
            if (!AnyPageOnDisk(pages, workingDir) &&
                GhostChapter.Matches(Volatile.Read(ref done), pages.Pages.Count, [.. failures.Values], ghostCheck.SoleSource))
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
    /// Whether a chapter that just failed could be a ghost: nothing arrived in this pass, and every error so
    /// far is the same page with a status a placeholder answers with (<see cref="GhostChapter.IsEligibleStatus"/>).
    /// </summary>
    private static bool MayBeGhost(HttpRequestException first, int done, ConcurrentDictionary<int, PageFailure> failures)
    {
        if (first.StatusCode is not { } status || !GhostChapter.IsEligibleStatus((int)status) || done != 0 || failures.IsEmpty)
        {
            return false;
        }

        var signature = failures.Values.First();
        return GhostChapter.IsCandidate(signature) && failures.Values.All(f => f == signature);
    }

    private static bool AnyPageOnDisk(ChapterPages pages, string workingDir) =>
        Enumerable.Range(0, pages.Pages.Count)
            .Any(i => File.Exists(Path.Combine(workingDir, $"{i:000}{ExtensionFor(pages.Pages[i].Url)}")));

    /// <summary>
    /// The parallel pass stops at the first failed page, so it seldom sees enough of them to tell. Further
    /// pages are asked for one at a time, from the end of the chapter and through the source's cooldown,
    /// until there are enough identical failures or a page breaks the pattern. A real chapter with one bad
    /// page costs one extra request; a placeholder at most <see cref="GhostChapter.MaxFailures"/>, and each
    /// request comes out of the source's <see cref="GhostProbeBudget"/>.
    /// </summary>
    private async Task GatherGhostEvidenceAsync(
        HttpClient client, IPageClientSource? pageClient, ChapterPages pages, string sourceName, ProxyRoute route,
        string workingDir, ConcurrentDictionary<int, PageFailure> failures, CancellationToken ct)
    {
        var signature = failures.Values.First();
        var needed = GhostChapter.FailuresNeeded(pages.Pages.Count);
        var probes = 0;
        for (var i = pages.Pages.Count - 1; i >= 0 && failures.Count < needed && probes < GhostChapter.MaxFailures; i--)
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

            if (!_probeBudget.TryTake(sourceName))
            {
                logger.LogDebug("Ghost chapter check for {Source} skipped: its probe budget is spent for now", sourceName);
                return;
            }

            probes++;
            try
            {
                await DownloadPageAsync(client, pageClient, page, sourceName, route, target, ct, Recorder(failures, i));
                return;
            }
            catch (HttpRequestException) when (failures.TryGetValue(i, out var failure) && failure == signature)
            {
            }
            // HttpClient.Timeout surfaces as a TaskCanceledException with ct untouched: that ends the probe
            // like any other page that breaks the pattern, and the first error stands.
            catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested) && ex is not RateLimitException)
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
        var xorKey = string.IsNullOrEmpty(page.XorKeyHex) ? null : Convert.FromHexString(page.XorKeyHex);
        if (xorKey is { Length: 0 })
        {
            xorKey = null;
        }

        var moved = false;
        try
        {
            if (page.Data != null)
            {
                // Already fetched inside a real browser session (see PageRequest.Data); re-requesting
                // this URL from here would hit the same block that made the browser fetch necessary.
                if (xorKey is null)
                {
                    await File.WriteAllBytesAsync(temp, page.Data, ct);
                }
                else
                {
                    await WriteXorBytesAsync(temp, page.Data, xorKey, ct);
                    logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
                }
            }
            else if (page.Fetch != null)
            {
                if (!page.SkipCooldown)
                {
                    await cooldown.WaitAsync(sourceName, ct);
                }

                var fetched = await page.Fetch(ct);
                if (xorKey is null)
                {
                    await File.WriteAllBytesAsync(temp, fetched, ct);
                }
                else
                {
                    await WriteXorBytesAsync(temp, fetched, xorKey, ct);
                    logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
                }
            }
            else
            {
                // Another download from the same source may have tripped its backoff after this chapter
                // started. A chapter already in flight is exactly what keeps hammering the source through
                // the cooldown, so honor it per page, not only when a worker picks up its next item.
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

                    if (request.Headers.Contains("Cookie"))
                    {
                        ProxyRoute.SendOnlyOwnCookies(request);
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
                    // Only a status that can make a ghost is worth waiting on its body; any other is recorded
                    // without one, which is enough to break the pattern.
                    var status = (int)response.StatusCode;
                    var size = GhostChapter.IsEligibleStatus(status) ? await ErrorBodySizeAsync(response.Content, ct) : null;
                    // A read the chapter's own cancellation cut short says nothing about the page.
                    if (!ct.IsCancellationRequested)
                    {
                        onFailure(new PageFailure(status, size));
                    }
                }

                response.EnsureSuccessStatusCode();

                await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                 bufferSize: CopyBufferSize, FileOptions.Asynchronous))
                {
                    await CopyWithStallTimeoutAsync(response.Content, file, page.Url, StallTimeout, time, ct, xorKey);
                }

                if (xorKey is not null)
                {
                    logger.LogDebug("XOR-decrypted page {Target}", Path.GetFileName(target));
                }
            }

            File.Move(temp, target, overwrite: true);
            moved = true;
            logger.LogDebug("Downloaded page {Target}", Path.GetFileName(target));
        }
        finally
        {
            if (!moved)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>The length of an error page, or null when it is too long to be a template or does not arrive.</summary>
    private static async Task<long?> ErrorBodySizeAsync(HttpContent content, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ErrorBodyTimeout);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using var body = await content.ReadAsStreamAsync(limit.Token);
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), limit.Token)) > 0)
            {
                total += read;
                if (total > MaxErrorBodyBytes)
                {
                    return null;
                }
            }

            return total;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Copies the body, failing when no bytes arrive for <paramref name="stallTimeout"/>. The stall
    /// clock runs on <paramref name="time"/> rather than <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/>
    /// so tests can drive it without depending on wall-clock scheduling. When <paramref name="xorKey"/>
    /// is provided, chunks are XOR-decrypted in place inside the rented copy buffer as they stream to
    /// disk so XOR-encrypted pages never allocate a full-page managed buffer or re-read the file.
    /// </summary>
    internal static async Task CopyWithStallTimeoutAsync(
        HttpContent content, Stream destination, string url, TimeSpan stallTimeout, TimeProvider time, CancellationToken ct,
        byte[]? xorKey = null)
    {
        await using var body = await content.ReadAsStreamAsync(ct);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stallTimer = time.CreateTimer(
            static s => ((CancellationTokenSource)s!).Cancel(), stall, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        var keyOffset = 0;
        try
        {
            while (true)
            {
                stallTimer.Change(stallTimeout, Timeout.InfiniteTimeSpan);
                var read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), stall.Token);
                // Only the read side can stall: a slow disk under the write is not the source's fault.
                stallTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (read == 0)
                {
                    return;
                }

                if (xorKey is not null)
                {
                    keyOffset = XorTransform(buffer.AsSpan(0, read), xorKey, keyOffset);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No data from {new Uri(url).Host} for {stallTimeout.TotalSeconds:0}s while downloading a page");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteXorBytesAsync(string path, byte[] source, byte[] key, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: CopyBufferSize, FileOptions.Asynchronous);
            var keyOffset = 0;
            for (var pos = 0; pos < source.Length; pos += CopyBufferSize)
            {
                var count = Math.Min(CopyBufferSize, source.Length - pos);
                source.AsSpan(pos, count).CopyTo(buffer);
                keyOffset = XorTransform(buffer.AsSpan(0, count), key, keyOffset);
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int XorTransform(Span<byte> data, byte[] key, int keyOffset)
    {
        var keyLen = key.Length;
        var k = keyOffset;
        for (var i = 0; i < data.Length; i++)
        {
            data[i] ^= key[k];
            if (++k == keyLen)
            {
                k = 0;
            }
        }

        return k;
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
