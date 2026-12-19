using Maki.Core.Images;

namespace Maki.Sources.CuuTruyen;

public class CuuTruyenSource(IHtmlFetcher htmlFetcher, IHttpClientFactory httpClientFactory) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("cuutruyen");

    public const string HttpClientName = "source-cuutruyen";

    private const int ReencodeQuality = 90;
    // Frontend XOR key for drm_data (ASCII digits of pi).
    private static readonly byte[] DrmKey = "3141592653589793"u8.ToArray();
    private static readonly Regex SeriesUrlPattern = new(@"^/mangas/(\d+)/?$", RegexOptions.Compiled);
    private static readonly (string From, string To)[] HostRewrites =
    [
        ("storage-ct.lrclib.net", "storage-bravo.cuutruyen.net"),
        ("storage-ct-riften.site", "storage-charlie.cuutruyen.net")
    ];

    private HttpClient ImageClient => httpClientFactory.CreateClient(HttpClientName);

    public string Name => "cuutruyen";
    public string DisplayName => "Cứu Truyện";
    public string BaseUrl => Environment.GetEnvironmentVariable("MAKI_SOURCE_CUUTRUYEN_BASEURL")?.TrimEnd('/') ?? "https://cuutruyen.net";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["vi"];
    public IReadOnlyList<string> CoverHosts => ["cuutruyen.net"];

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var baseHost = new Uri(BaseUrl).Host;
        if (!url.Host.Equals(baseHost, StringComparison.OrdinalIgnoreCase) &&
            !url.Host.Equals($"www.{baseHost}", StringComparison.OrdinalIgnoreCase) &&
            !baseHost.Equals($"www.{url.Host}", StringComparison.OrdinalIgnoreCase))
            return null;

        return SeriesUrlPattern.Match(url.AbsolutePath) is { Success: true } m ? m.Groups[1].Value : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await FetchJsonAsync($"{BaseUrl}/api/v2/mangas/search?q={Uri.EscapeDataString(title)}&page=1&per_page=24", ct);
        if (JsonRead.Arr(root, "data") is not { } data) return [];

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            if (JsonRead.Property(item, "id") is not { Length: > 0 } id) continue;
            var name = JsonRead.Str(item, "name");
            results.Add(new SourceSeriesResult(
                id, string.IsNullOrEmpty(name) ? id : name, $"{BaseUrl}/mangas/{id}", RewriteHost(JsonRead.Str(item, "cover_url"))));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var data = (await FetchJsonAsync($"{BaseUrl}/api/v2/mangas/{sourceSeriesId}", ct)).GetProperty("data");
        var title = JsonRead.Str(data, "name");

        return new SourceSeriesDetail(
            sourceSeriesId,
            string.IsNullOrEmpty(title) ? sourceSeriesId : title,
            $"{BaseUrl}/mangas/{sourceSeriesId}",
            RewriteHost(JsonRead.Str(data, "cover_url")),
            Description(data),
            Status(data));
    }

    private static string? Description(JsonElement data) =>
        JsonRead.NonEmpty(data, "full_description") is { } full && SourceHelp.Text(SourceHelp.ParseHtml(full).Body) is { } text
            ? text
            : JsonRead.Str(data, "description");

    private static string Status(JsonElement data)
    {
        if (JsonRead.Arr(data, "tags") is not { } tags) return "Ongoing";
        foreach (var tag in tags.EnumerateArray())
        {
            var lower = JsonRead.Str(tag, "name")?.ToLowerInvariant();
            if (lower is null) continue;
            if (lower.Contains("hoàn thành", StringComparison.Ordinal)) return "Completed";
            if (lower.Contains("tạm ngưng", StringComparison.Ordinal)) return "Hiatus";
        }

        return "Ongoing";
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await FetchJsonAsync($"{BaseUrl}/api/v2/mangas/{sourceSeriesId}/chapters", ct);
        if (JsonRead.Arr(root, "data") is not { } data)
            throw new InvalidOperationException(
                $"Unexpected response from {BaseUrl}/api/v2/mangas/{sourceSeriesId}/chapters: missing or non-array 'data'");

        var chapters = new List<SourceChapter>();
        foreach (var entry in data.EnumerateArray())
        {
            if (!string.Equals(JsonRead.Str(entry, "status"), "processed", StringComparison.OrdinalIgnoreCase)) continue;
            if (ToChapter(sourceSeriesId, entry) is { } chapter) chapters.Add(chapter);
        }

        return SourceChapterList.Normalize(chapters);
    }

    private SourceChapter? ToChapter(string sourceSeriesId, JsonElement entry)
    {
        if (JsonRead.Property(entry, "id") is not { Length: > 0 } id) return null;

        var numberRaw = JsonRead.Property(entry, "number");
        var parsed = ChapterNumberParser.Parse(numberRaw);
        var name = JsonRead.Str(entry, "name");
        // Keep Title non-null for specials so ChapterIdentity doesn't collapse distinct ones.
        var title = !string.IsNullOrEmpty(name) ? name : (parsed.Number is null ? numberRaw : null);
        DateTime? releaseDate = JsonRead.Str(entry, "created_at") is { } created &&
            DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.UtcDateTime
            : null;

        return new SourceChapter(
            Name, sourceSeriesId, id, numberRaw, parsed.Number, Volume: null, title, Language: "vi", releaseDate,
            Url: $"{BaseUrl}/mangas/{sourceSeriesId}/chapters/{id}");
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var data = (await FetchJsonAsync($"{BaseUrl}/api/v2/chapters/{chapter.SourceChapterId}", ct)).GetProperty("data");
        if (JsonRead.Arr(data, "pages") is not { } pagesEl)
            throw new ChapterLockedException($"CuuTruyen chapter {chapter.SourceChapterId} has no pages");

        var entries = pagesEl.EnumerateArray().OrderBy(p => JsonRead.Int(p, "order") ?? 0).ToList();
        if (entries.Count == 0)
            throw new ChapterLockedException($"CuuTruyen chapter {chapter.SourceChapterId} has no pages");

        var headers = SourceHelp.Referer(BaseUrl);
        var pages = new List<PageRequest>(entries.Count);
        foreach (var page in entries)
        {
            var imageUrl = JsonRead.Str(page, "image_url");
            if (string.IsNullOrEmpty(imageUrl)) continue;

            var url = RewriteHost(imageUrl)!;
            var drmData = JsonRead.Str(page, "drm_data");
            pages.Add(string.IsNullOrWhiteSpace(drmData)
                ? new PageRequest(url, headers)
                : new PageRequest(url, headers, Fetch: async token =>
                    await UnscrambleAsync(await FetchBytesAsync(url, headers, token), drmData, token)));
        }

        return new ChapterPages(pages);
    }

    private async Task<byte[]> FetchBytesAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        PublicAddressGuard.EnsureAllowed(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
        using var response = await ImageClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    internal static async Task<byte[]> UnscrambleAsync(byte[] imageBytes, string drmData, CancellationToken ct = default)
    {
        var encrypted = Convert.FromBase64String(
            drmData.Replace("\n", string.Empty, StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal));
        var decrypted = new byte[encrypted.Length];
        for (var i = 0; i < encrypted.Length; i++) decrypted[i] = (byte)(encrypted[i] ^ DrmKey[i % DrmKey.Length]);

        var map = Encoding.UTF8.GetString(decrypted);
        if (!map.StartsWith("#v4|", StringComparison.Ordinal)) throw new InvalidDataException("unsupported CuuTruyen DRM");

        var strips = map.Split('|').Skip(1).Where(t => t.Length > 0).Select(t =>
        {
            var dash = t.IndexOf('-');
            if (dash < 0) throw new InvalidDataException($"malformed CuuTruyen DRM strip '{t}'");
            return (Dy: int.Parse(t[..dash], CultureInfo.InvariantCulture), H: int.Parse(t[(dash + 1)..], CultureInfo.InvariantCulture));
        }).ToList();

        var format = ImageCodec.DetectFormat(imageBytes);
        var preserveAlpha = format is not (null or ImageFormat.Jpeg);
        return await ImageWorkGate.RunAsync(() =>
        {
            NativeRaster? destination = null;
            try
            {
                using (var source = Raster.DecodeNative(imageBytes, preserveAlpha))
                {
                    destination = NativeRaster.Allocate(source.Width, source.Height, source.Bands, zeroInitialize: true, opaqueAlpha: true);
                    var sourceY = 0;
                    foreach (var (dy, h) in strips)
                    {
                        var height = Math.Min(h, Math.Min(source.Height - sourceY, destination.Height - dy));
                        if (height > 0 && dy >= 0) destination.CopyFrom(source, 0, sourceY, source.Width, height, 0, dy);
                        sourceY += h;
                    }
                }

                return Task.FromResult(Encode(destination, format, imageBytes));
            }
            finally { destination?.Dispose(); }
        }, 2 * ImageWorkGate.Weigh(imageBytes), ct);
    }

    private static byte[] Encode(NativeRaster page, ImageFormat? format, byte[] original) => format switch
    {
        null or ImageFormat.Jpeg => Raster.EncodeJpeg(page, ReencodeQuality),
        ImageFormat.Webp => IsLosslessWebp(original) ? Raster.EncodeWebpLossless(page) : Raster.EncodeWebp(page, ReencodeQuality, effort: 4),
        ImageFormat.Gif => Raster.EncodeGif(page),
        _ => Raster.EncodePng(page),
    };

    internal static bool IsLosslessWebp(ReadOnlySpan<byte> bytes)
    {
        for (var offset = 12; offset + 8 <= bytes.Length;)
        {
            var fourCc = bytes.Slice(offset, 4);
            if (fourCc.SequenceEqual("VP8L"u8)) return true;
            if (fourCc.SequenceEqual("VP8 "u8)) return false;
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            offset += 8 + (int)Math.Min(size + (size & 1), int.MaxValue - 8);
        }

        return false;
    }

    private async Task<JsonElement> FetchJsonAsync(string url, CancellationToken ct) =>
        JsonRead.Parse(await PreUnwrap.UnwrapAsync(await _fetcher.GetHtmlAsync(url, ct), url, ct));

    private static string? RewriteHost(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        foreach (var (from, to) in HostRewrites)
            if (url.Contains(from, StringComparison.OrdinalIgnoreCase))
                return url.Replace(from, to, StringComparison.OrdinalIgnoreCase);
        return url;
    }
}
