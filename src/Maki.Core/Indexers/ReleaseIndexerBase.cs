namespace Maki.Core.Indexers;

public abstract class ReleaseIndexerBase(IHttpClientFactory httpClientFactory, string httpClientName) : IReleaseIndexer
{
    public const string DownloadHttpClientName = "indexer-download";
    private const int MaxTorrentFileBytes = 20 * 1024 * 1024;
    private const int MaxRedirects = 5;

    public abstract IndexerBackend Backend { get; }
    public abstract Task<IReadOnlyList<IndexerRelease>> SearchAsync(IndexerSettings s, string query, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<IndexerInfo>> GetIndexersAsync(IndexerSettings s, CancellationToken ct = default);
    public abstract Task<bool> PingAsync(IndexerSettings s, CancellationToken ct = default);

    protected HttpClient CreateHttpClient() => httpClientFactory.CreateClient(httpClientName);

    protected HttpClient CreateClient(IndexerSettings s, string? apiKeyHeader = null)
    {
        var client = CreateHttpClient();
        client.BaseAddress = new Uri(s.Url.TrimEnd('/') + "/");
        if (apiKeyHeader is not null)
        {
            client.DefaultRequestHeaders.Remove(apiKeyHeader);
            client.DefaultRequestHeaders.Add(apiKeyHeader, s.ApiKey);
        }
        return client;
    }

    // SocketsHttpHandler throws UriFormatException on redirects to magnet:, so redirects are followed manually.
    public static SocketsHttpHandler CreateDownloadLinkHandler() => new() { AllowAutoRedirect = false };

    public virtual async Task<TorrentLink> FetchTorrentAsync(string downloadUrl, CancellationToken ct = default)
    {
        var client = httpClientFactory.CreateClient(DownloadHttpClientName);
        var url = new Uri(downloadUrl);
        for (var hop = 0; ; hop++)
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (RawLocation(response) is { } location)
            {
                if (location.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                    return new(null, location);

                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    if (hop >= MaxRedirects || !Uri.TryCreate(url, location, out var next)
                        || (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps))
                        throw new InvalidDataException("The download link redirected somewhere Maki cannot follow");
                    url = next;
                    continue;
                }
            }

            response.EnsureSuccessStatusCode();
            return new(await ReadTorrentFileAsync(response, ct), null);
        }
    }

    // Raw Location header because magnets with unescaped characters fail Uri parsing.
    private static string? RawLocation(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues("Location", out var values) && values.FirstOrDefault() is { Length: > 0 } value
            ? value.Trim()
            : null;

    private static async Task<byte[]> ReadTorrentFileAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxTorrentFileBytes)
            throw new InvalidDataException("The download link served more than a torrent file");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxTorrentFileBytes)
                throw new InvalidDataException("The download link served more than a torrent file");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
