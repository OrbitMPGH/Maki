namespace Maki.Sources.AnimeSama;

public class AnimeSamaSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("animesama");

    private static readonly Regex PanneauScanPattern = new("""panneauScan\("(.+?)"\s*,\s*"(.+?)"\)""", RegexOptions.Compiled);
    // imgOeuvre lives in panneauAnime/panneauScan's document.write template, not the live DOM.
    private static readonly Regex ImgOeuvreSrcPattern = new(@"id=""imgOeuvre""[^>]*\ssrc=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LineComment = new(@"//[^\n]*", RegexOptions.Compiled);
    private static readonly Regex ActiveResetPattern = new(@"resetListe\s*\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex CallPattern = new(
        """(?<name>creerListe|newSPF|newSP|finirListe|resetListe)\s*\(\s*(?<args>(?:"[^"]*"|[^)"])*)\)""",
        RegexOptions.Compiled);

    public string Name => "animesama";
    public string DisplayName => "Anime-Sama";
    public string BaseUrl => Environment.GetEnvironmentVariable("MAKI_SOURCE_ANIMESAMA_BASEURL")?.TrimEnd('/') ?? "https://anime-sama.to";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public IReadOnlyList<string> CoverHosts => ["cdn.jsdelivr.net"];
    public IReadOnlyList<string> SupportedLanguages => ["fr"];

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        if (SourceUrl.PathTail(url, BaseUrl, "/catalogue/") is not { } tail) return null;
        var segments = tail.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length switch
        {
            1 => segments[0],
            3 when segments[1].StartsWith("scan", StringComparison.OrdinalIgnoreCase) => string.Join('/', segments),
            _ => null
        };
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await SourceHelp.ParseHtmlAsync(
            await _fetcher.GetHtmlAsync($"{BaseUrl}/catalogue/?type[]=Scans&search={Uri.EscapeDataString(title)}&page=1", ct), ct);

        var results = new List<SourceSeriesResult>();
        foreach (var card in doc.QuerySelectorAll("#list_catalog > div.catalog-card"))
        {
            var seriesId = SlugFromHref(card.QuerySelector("a[href]")?.GetAttribute("href"));
            var titleText = SourceHelp.Text(card.QuerySelector("h2.card-title"));
            if (seriesId is null || titleText is null) continue;
            results.Add(new SourceSeriesResult(seriesId, titleText, $"{BaseUrl}/catalogue/{seriesId}/", card.QuerySelector("img.card-image")?.GetAttribute("src")));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var slug = Slug(sourceSeriesId);
        var html = await _fetcher.GetHtmlAsync($"{BaseUrl}/catalogue/{slug}/", ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);

        var cover = ImgOeuvreSrcPattern.Match(html) is { Success: true } m
            ? m.Groups[1].Value
            : SourceHelp.Meta(doc, "og:image");

        return new SourceSeriesDetail(
            sourceSeriesId,
            SourceHelp.Text(doc.QuerySelector("div.my-2 h1")) ?? slug,
            $"{BaseUrl}/catalogue/{sourceSeriesId}/",
            cover,
            SourceHelp.Text(doc.QuerySelector("p#synopsisText")),
            StatusFrom(doc));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var resolvedId = await ResolvePanelAsync(sourceSeriesId, ct);
        var (_, _, labels, scanUrl) = await LoadOeuvreAsync(resolvedId, ct);

        var chapters = new List<SourceChapter>(labels.Count);
        foreach (var label in labels)
        {
            var parsed = ChapterNumberParser.Parse(label);
            // Null-number chapters need a distinct Title so specials don't collide in ChapterIdentity.
            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, $"{resolvedId}|{label}", label, parsed.Number, Volume: null,
                Title: parsed.Number is null ? label : null, Language: "fr", ReleaseDate: null, Url: scanUrl));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var sep = chapter.SourceChapterId.LastIndexOf('|');
        if (sep < 0) throw new InvalidOperationException($"animesama: malformed chapter id '{chapter.SourceChapterId}'");

        var resolvedId = chapter.SourceChapterId[..sep];
        var label = chapter.SourceChapterId[(sep + 1)..];
        var (oeuvre, counts, labels, _) = await LoadOeuvreAsync(resolvedId, ct);

        var position = labels.IndexOf(label) + 1;
        if (position <= 0) throw new InvalidOperationException($"animesama: label '{label}' not found for '{resolvedId}'");
        if (!counts.TryGetValue(position, out var pageCount))
            throw new InvalidOperationException($"animesama: no page count for position {position} of '{resolvedId}'");
        if (pageCount == 0)
            throw new ChapterLockedException($"animesama: chapter '{label}' of '{resolvedId}' has 0 pages (position {position})");

        var encodedOeuvre = Uri.EscapeDataString(oeuvre);
        return SourceHelp.RefererPages(
            Enumerable.Range(1, pageCount).Select(n => $"{BaseUrl}/s2/scans/{encodedOeuvre}/{position}/{n}.jpg"),
            BaseUrl);
    }

    private async Task<string> ResolvePanelAsync(string sourceSeriesId, CancellationToken ct)
    {
        var segments = sourceSeriesId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 3) return sourceSeriesId;

        var slug = segments[0];
        var panel = FirstScanPanel(await _fetcher.GetHtmlAsync($"{BaseUrl}/catalogue/{slug}/", ct))
            ?? throw new InvalidOperationException($"animesama: no scan panel found for '{slug}'");
        return $"{slug}/{panel}";
    }

    private async Task<(string Oeuvre, IReadOnlyDictionary<int, int> Counts, List<string> Labels, string ScanUrl)>
        LoadOeuvreAsync(string resolvedId, CancellationToken ct)
    {
        var scanUrl = $"{BaseUrl}/catalogue/{resolvedId}/";
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetHtmlAsync(scanUrl, ct), ct);
        var oeuvre = SourceHelp.Text(doc.QuerySelector("#titreOeuvre"))
            ?? throw new InvalidOperationException($"animesama: no #titreOeuvre on {scanUrl}");

        var counts = await FetchCountsAsync(oeuvre, ct);
        return (oeuvre, counts, BuildLabels(doc, counts.Count), scanUrl);
    }

    private async Task<Dictionary<int, int>> FetchCountsAsync(string oeuvre, CancellationToken ct)
    {
        // Site JS reads innerHTML, which re-escapes '&' as '&amp;'; retry with that form if needed.
        var counts = await TryFetchCountsAsync(oeuvre, ct)
            ?? (oeuvre.Contains('&') ? await TryFetchCountsAsync(oeuvre.Replace("&", "&amp;"), ct) : null)
            ?? throw new InvalidOperationException($"animesama: oeuvre '{oeuvre}' not found");

        for (var pos = 1; pos <= counts.Count; pos++)
            if (!counts.ContainsKey(pos))
                throw new InvalidOperationException($"animesama: page-count keys for '{oeuvre}' are not exactly 1..{counts.Count}");
        return counts;
    }

    private async Task<Dictionary<int, int>?> TryFetchCountsAsync(string oeuvre, CancellationToken ct)
    {
        var countUrl = $"{BaseUrl}/s2/scans/get_nb_chap_et_img.php?oeuvre={Uri.EscapeDataString(oeuvre)}";
        var countBody = PreUnwrap.Unwrap(await _fetcher.GetHtmlAsync(countUrl, ct), countUrl);

        using var countsJson = JsonDocument.Parse(countBody);
        if (countsJson.RootElement.TryGetProperty("error", out _)) return null;

        var counts = new Dictionary<int, int>();
        foreach (var prop in countsJson.RootElement.EnumerateObject())
        {
            if (int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var position))
                counts[position] = JsonRead.Int(prop.Value)
                    ?? throw new InvalidDataException(
                        $"Anime-Sama page count for position {position} is not an integer: {BodyText.Snippet(prop.Value.GetRawText())}");
        }

        return counts;
    }

    internal static List<string> BuildLabels(IDocument doc, int total)
    {
        List<string>? labels = null;
        foreach (var script in doc.QuerySelectorAll("script"))
        {
            var stripped = LineComment.Replace(BlockComment.Replace(script.TextContent, string.Empty), string.Empty);
            if (!ActiveResetPattern.IsMatch(stripped)) continue;
            labels = BuildLabelsFromCalls(stripped, total);
            break;
        }

        labels ??= Enumerable.Range(1, total).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        if (labels.Count != total)
            throw new InvalidOperationException($"animesama: scan-list script produced {labels.Count} labels, expected {total}");
        return labels;
    }

    private static List<string> BuildLabelsFromCalls(string stripped, int total)
    {
        var labels = new List<string>();
        var delay = 0;

        foreach (Match match in CallPattern.Matches(stripped))
        {
            var args = match.Groups["args"].Value.Trim();
            switch (match.Groups["name"].Value)
            {
                case "creerListe":
                    var parts = args.Split(',');
                    var a = int.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
                    var b = int.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
                    for (var i = a; i <= b; i++) labels.Add(i.ToString(CultureInfo.InvariantCulture));
                    break;
                case "newSP":
                case "newSPF":
                    labels.Add(args.Trim('"'));
                    delay++;
                    break;
                case "finirListe":
                    var n = int.Parse(args, CultureInfo.InvariantCulture);
                    for (var i = n; i <= total - delay; i++) labels.Add(i.ToString(CultureInfo.InvariantCulture));
                    break;
            }
        }

        return labels;
    }

    internal static string? FirstScanPanel(string html)
    {
        foreach (Match match in PanneauScanPattern.Matches(html))
        {
            var (label, path) = (match.Groups[1].Value, match.Groups[2].Value);
            if ((label == "nom" && path == "url") || path.Contains("/va", StringComparison.Ordinal)) continue;
            return path;
        }

        return null;
    }

    private static string? StatusFrom(IDocument doc) =>
        doc.QuerySelectorAll("span.info-lbl")
            .FirstOrDefault(l => l.TextContent.Contains("État", StringComparison.Ordinal))
            ?.NextElementSibling?.TextContent.Trim();

    private static string Slug(string sourceSeriesId) => sourceSeriesId.Split('/', 2)[0];

    private static string? SlugFromHref(string? href)
    {
        if (string.IsNullOrEmpty(href)) return null;
        var path = Uri.TryCreate(href, UriKind.Absolute, out var uri) ? uri.AbsolutePath : href;
        const string marker = "/catalogue/";
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var tail = path[(index + marker.Length)..].Trim('/');
        return tail.Length == 0 ? null : tail.Split('/')[0];
    }
}
