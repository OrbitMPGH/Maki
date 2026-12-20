namespace Maki.Sources.CuuTruyen;

public class CuuTruyenSource(IHtmlFetcher htmlFetcher, IHttpClientFactory httpClientFactory) : FetcherSourceBase(htmlFetcher, "cuutruyen") {
    public const string HttpClientName = "source-cuutruyen";
    const int ReencodeQuality = 90;
    static readonly byte[] DrmKey = "3141592653589793"u8.ToArray();
    static readonly Regex SeriesUrlPattern = new(@"^/mangas/(\d+)/?$", Compiled);
    static readonly (string From, string To)[] HostRewrites =
        [("storage-ct.lrclib.net", "storage-bravo.cuutruyen.net"), ("storage-ct-riften.site", "storage-charlie.cuutruyen.net")];
    HttpClient ImageClient => httpClientFactory.CreateClient(HttpClientName);

    public override string Name => "cuutruyen";
    public override string DisplayName => "Cứu Truyện";
    public override string BaseUrl => Environment.GetEnvironmentVariable("MAKI_SOURCE_CUUTRUYEN_BASEURL")?.TrimEnd('/') ?? "https://cuutruyen.net";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["vi"];
    public override IReadOnlyList<string> CoverHosts => ["cuutruyen.net"];

    public override string? ResolveSeriesIdFromUrl(Uri url) {
        var baseHost = new Uri(BaseUrl).Host;
        if (!EqI(url.Host, baseHost) && !EqI(url.Host, $"www.{baseHost}") && !EqI(baseHost, $"www.{url.Host}")) return null;
        return SeriesUrlPattern.Match(url.AbsolutePath) is { Success: true } m ? m.Groups[1].Value : null;
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var root = await GetJsonAsync($"{BaseUrl}/api/v2/mangas/search?q={Uri.EscapeDataString(title)}&page=1&per_page=24", ct);
        return root.Items("data").Select(item => item.Property("id") is { Length: > 0 } id
            ? new SourceSeriesResult(id, item.NonEmpty("name") ?? id, $"{BaseUrl}/mangas/{id}", RewriteHost(item.Str("cover_url")))
            : null).OfType<SourceSeriesResult>().ToList();
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var data = (await GetJsonAsync($"{BaseUrl}/api/v2/mangas/{sourceSeriesId}", ct)).GetProperty("data");
        var desc = data.NonEmpty("full_description") is { } full && SourceHelp.ParseHtml(full).Body.Text() is { } text ? text : data.Str("description");
        var status = "Ongoing";
        foreach (var tag in data.Items("tags")) {
            var lower = tag.Str("name")?.ToLowerInvariant();
            if (lower is null) continue;
            if (lower.Contains("hoàn thành", Ordinal)) { status = "Completed"; break; }
            if (lower.Contains("tạm ngưng", Ordinal)) { status = "Hiatus"; break; }
        }
        return new SourceSeriesDetail(sourceSeriesId, data.NonEmpty("name") ?? sourceSeriesId,
            $"{BaseUrl}/mangas/{sourceSeriesId}", RewriteHost(data.Str("cover_url")), desc, status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var data = (await GetJsonAsync($"{BaseUrl}/api/v2/mangas/{sourceSeriesId}/chapters", ct)).Arr("data")
            ?? throw new InvalidOperationException($"Unexpected response from {BaseUrl}/api/v2/mangas/{sourceSeriesId}/chapters: missing or non-array 'data'");
        List<SourceChapter> chapters = [];
        foreach (var entry in data.EnumerateArray()) {
            if (!EqI(entry.Str("status"), "processed") || entry.Property("id") is not { Length: > 0 } id) continue;
            var raw = entry.Property("number");
            var parsed = ChapterNumberParser.Parse(raw);
            var title = entry.NonEmpty("name") ?? (parsed.Number is null ? raw : null);
            DateTime? release = entry.Str("created_at") is { } c && DateTimeOffset.TryParse(c, Inv, DateTimeStyles.None, out var d) ? d.UtcDateTime : null;
            chapters.Add(MakeChapter(sourceSeriesId, id, raw, parsed.Number, title: title, releaseDate: release, url: $"{BaseUrl}/mangas/{sourceSeriesId}/chapters/{id}"));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var data = (await GetJsonAsync($"{BaseUrl}/api/v2/chapters/{chapter.SourceChapterId}", ct)).GetProperty("data");
        var entries = data.Items("pages").OrderBy(p => p.Int("order") ?? 0).ToList();
        if (entries.Count == 0) throw new ChapterLockedException($"CuuTruyen chapter {chapter.SourceChapterId} has no pages");
        var headers = SourceHelp.Referer(BaseUrl);
        List<PageRequest> pages = new(entries.Count);
        foreach (var page in entries) {
            if (page.Str("image_url") is not { Length: > 0 } imageUrl) continue;
            var url = RewriteHost(imageUrl)!;
            var drm = page.Str("drm_data");
            pages.Add(Blank(drm) ? new PageRequest(url, headers)
                : new PageRequest(url, headers, Fetch: async token => await UnscrambleAsync(await FetchBytesAsync(url, headers, token), drm, token)));
        }
        return new ChapterPages(pages);
    }

    async Task<byte[]> FetchBytesAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct) {
        PublicAddressGuard.EnsureAllowed(url);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        using var res = await ImageClient.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    internal static async Task<byte[]> UnscrambleAsync(byte[] imageBytes, string drmData, CancellationToken ct = default) {
        var encrypted = Convert.FromBase64String(drmData.Replace("\n", "", Ordinal).Replace("\r", "", Ordinal));
        var decrypted = new byte[encrypted.Length];
        for (var i = 0; i < encrypted.Length; i++) decrypted[i] = (byte)(encrypted[i] ^ DrmKey[i % DrmKey.Length]);
        var map = Encoding.UTF8.GetString(decrypted);
        if (!map.StartsWith("#v4|", Ordinal)) throw new InvalidDataException("unsupported CuuTruyen DRM");
        var strips = map.Split('|').Skip(1).Where(t => t.Length > 0).Select(t => {
            var dash = t.IndexOf('-');
            if (dash < 0) throw new InvalidDataException($"malformed CuuTruyen DRM strip '{t}'");
            return (Dy: int.Parse(t[..dash], Inv), H: int.Parse(t[(dash + 1)..], Inv));
        }).ToList();
        var format = ImageCodec.DetectFormat(imageBytes);
        return await ImageWorkGate.RunAsync(() => {
            NativeRaster? dest = null;
            try {
                using (var src = Raster.DecodeNative(imageBytes, format is not (null or ImageFormat.Jpeg))) {
                    dest = NativeRaster.Allocate(src.Width, src.Height, src.Bands, zeroInitialize: true, opaqueAlpha: true);
                    var srcY = 0;
                    foreach (var (dy, h) in strips) {
                        var height = Min(h, Min(src.Height - srcY, dest.Height - dy));
                        if (height > 0 && dy >= 0) dest.CopyFrom(src, 0, srcY, src.Width, height, 0, dy);
                        srcY += h;
                    }
                }
                return Task.FromResult(format switch {
                    null or ImageFormat.Jpeg => Raster.EncodeJpeg(dest, ReencodeQuality),
                    ImageFormat.Webp => IsLosslessWebp(imageBytes) ? Raster.EncodeWebpLossless(dest) : Raster.EncodeWebp(dest, ReencodeQuality, effort: 4),
                    ImageFormat.Gif => Raster.EncodeGif(dest),
                    _ => Raster.EncodePng(dest)
                });
            } finally { dest?.Dispose(); }
        }, 2 * ImageWorkGate.Weigh(imageBytes), ct);
    }

    internal static bool IsLosslessWebp(ReadOnlySpan<byte> bytes) {
        for (var offset = 12; offset + 8 <= bytes.Length;) {
            var fourCc = bytes.Slice(offset, 4);
            if (fourCc.SequenceEqual("VP8L"u8)) return true;
            if (fourCc.SequenceEqual("VP8 "u8)) return false;
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            offset += 8 + (int)Min(size + (size & 1), int.MaxValue - 8);
        }
        return false;
    }

    static string? RewriteHost(string? url) {
        if (Empty(url)) return url;
        foreach (var (from, to) in HostRewrites)
            if (url.Contains(from, OrdinalIgnoreCase)) return url.Replace(from, to, OrdinalIgnoreCase);
        return url;
    }
}
