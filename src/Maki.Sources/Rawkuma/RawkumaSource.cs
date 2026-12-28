using System.Globalization;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Rawkuma;

/// <summary>
/// Rawkuma scraper, a Japanese raw aggregator. The site is a Nuxt app: search, series, chapter list and
/// pages are all read from the state its pages ship (<see cref="NuxtPayload"/>). Series id is the slug and
/// chapter id the chapter number. Before December 2026 the site ran on WordPress and a chapter id was
/// "chapter-1193.407873"; its old addresses redirect to the new ones, which keeps those ids readable.
/// Domain-rotating: <see cref="BaseUrl"/> honours <c>MAKI_SOURCE_RAWKUMA_BASEURL</c>.
/// </summary>
public class RawkumaSource(IHtmlFetcher htmlFetcher, string? baseUrlOverride = null) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("rawkuma");

    private const string DefaultBaseUrl = "https://rawkuma.net";

    /// <summary>
    /// <paramref name="baseUrlOverride"/> takes precedence over the env var; it exists so a unit test
    /// can point at a mirror without touching process environment variables. DI never supplies it
    /// (nothing registers a bare <c>string</c>), so the constructor falls back to its default.
    /// </summary>
    private readonly string _baseUrl =
        (baseUrlOverride ?? Environment.GetEnvironmentVariable("MAKI_SOURCE_RAWKUMA_BASEURL"))?.TrimEnd('/')
            ?? DefaultBaseUrl;

    public string Name => "rawkuma";
    public string DisplayName => "Rawkuma";
    public string BaseUrl => _baseUrl;
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public IReadOnlyList<string> SupportedLanguages => ["ja"];
    public IReadOnlyList<string> CoverHosts => ["cdn.rawkuma.com"];

    /// <summary>
    /// "/series/{slug}", or "/manga/{slug}" from before the rebuild. A chapter URL names the series first
    /// too, so only a bare one-segment tail is a series page.
    /// </summary>
    public string? ResolveSeriesIdFromUrl(Uri url) =>
        UrlText.OnlySegmentAfter(url, BaseUrl, "/series/") ?? UrlText.OnlySegmentAfter(url, BaseUrl, "/manga/");

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/library?q={Uri.EscapeDataString(title.Trim())}";
        var library = Find(await FetchesAsync(url, ct), url, "library",
            f => f.Key.StartsWith("library:", StringComparison.Ordinal) && f.Data.IsArray);

        var results = new List<SourceSeriesResult>();
        foreach (var item in library.Items)
        {
            // Novels are in the same list and are not readable here.
            if (string.Equals(item["type"].Text, "novel", StringComparison.OrdinalIgnoreCase) ||
                item["slug"].Text is not { Length: > 0 } slug)
            {
                continue;
            }

            results.Add(new SourceSeriesResult(slug, item["title"].Text ?? slug, SeriesUrl(slug), Rebase(item["coverUrl"].Text)));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var series = await GetSeriesItemAsync(sourceSeriesId, ct);
        return new SourceSeriesDetail(
            sourceSeriesId,
            series["title"].Text ?? sourceSeriesId,
            SeriesUrl(sourceSeriesId),
            Rebase(series["coverUrl"].Text),
            BodyText.Plain(series["synopsis"].Text),
            MapStatus(series["status"].Text));
    }

    /// <summary>The site knows each series' MangaUpdates id, on the series page only.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var series = await GetSeriesItemAsync(sourceSeriesId, ct);
        return long.TryParse(series["muId"].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? SourceExternalIds.From((ExternalIdService.MangaUpdates, ToBase36(id)))
            : null;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        // Told apart from the page's other lists by its rows, or by its message when it has none.
        var url = SeriesUrl(sourceSeriesId);
        var list = Find(await FetchesAsync(url, ct), url, "chapter list",
            f => f.Data.IsArray && (f.Message == "Chapter list" ||
                                    f.Data.Items.Take(1).Any(row => row["number"].Text is not null && row["publishedAt"].Text is not null)));

        var chapters = new List<SourceChapter>();
        foreach (var row in list.Items)
        {
            if (row["number"].Text is not { Length: > 0 } number)
            {
                continue;
            }

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                number,
                number,
                ChapterNumberParser.Parse(number).Number,
                Volume: null,
                Title: null,
                Language: "ja",
                UtcDate.Parse(row["publishedAt"].Text),
                Url: $"{url}/chapter/{number}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var url = chapter.SourceChapterId.StartsWith("chapter-", StringComparison.Ordinal)
            ? $"{BaseUrl}/manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}/"
            : $"{SeriesUrl(chapter.SourceSeriesId)}/chapter/{chapter.SourceChapterId}";
        var reader = Find(await FetchesAsync(url, ct), url, "chapter", f => f.Data["images"].IsArray);

        var pages = reader["images"].Items
            .OrderBy(image => int.TryParse(image["imageIndex"].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                ? at
                : int.MaxValue)
            .Select(image => image["url"].Text)
            .ToPageRequests(BaseUrl);

        if (pages.Count == 0)
        {
            // Usually a chapter still being uploaded, not a broken source; let the pipeline retry.
            throw new ChapterLockedException(
                $"Rawkuma chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} has no pages yet");
        }

        return new ChapterPages(pages);
    }

    private string SeriesUrl(string slug) => $"{BaseUrl}/series/{slug}";

    private async Task<NuxtPayload.Value> GetSeriesItemAsync(string slug, CancellationToken ct)
    {
        var url = SeriesUrl(slug);
        return Find(await FetchesAsync(url, ct), url, "series",
            f => f.Data["slug"].Text is not null && f.Data["title"].Text is not null && f.Data["status"].Text is not null);
    }

    private sealed record Fetch(string Key, string? Message, NuxtPayload.Value Data);

    private async Task<List<Fetch>> FetchesAsync(string url, CancellationToken ct)
    {
        var html = await _fetcher.GetHtmlAsync(url, ct);
        var payload = NuxtPayload.Of(await HtmlRead.ParseAsync(html, ct)) ?? throw BodyText.Unexpected(url, html);
        return [.. payload.Fetches.Select(f => new Fetch(f.Key, f.Value["message"].Text, f.Value["data"]))];
    }

    private static NuxtPayload.Value Find(List<Fetch> fetches, string url, string what, Func<Fetch, bool> matches) =>
        (fetches.FirstOrDefault(matches) ??
         throw new InvalidOperationException($"Rawkuma's page at {url} has no {what} in its data")).Data;

    /// <summary>MangaBaka stores MangaUpdates ids as a lowercase base36 slug (e.g. "pb8uwds" for One Piece).</summary>
    internal static string ToBase36(long value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value <= 0)
        {
            return "0";
        }

        var chars = new Stack<char>();
        while (value > 0)
        {
            chars.Push(digits[(int)(value % 36)]);
            value /= 36;
        }

        return new string(chars.ToArray());
    }

    private static string? MapStatus(string? raw) => raw?.ToLowerInvariant() switch
    {
        "ongoing" => "Ongoing",
        "completed" => "Completed",
        "cancelled" => "Cancelled",
        "hiatus" or "on hiatus" => "Hiatus",
        _ => null
    };

    /// <summary>
    /// A cover on the site's own host moves to the configured <see cref="BaseUrl"/>, so a mirror override
    /// takes effect; one on any other host (cdn.rawkuma.com) passes through untouched.
    /// </summary>
    private string? Rebase(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        if (!IsDefaultHost(uri.Host) ||
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri) ||
            IsDefaultHost(baseUri.Host))
        {
            return url;
        }

        return $"{BaseUrl}{uri.PathAndQuery}{uri.Fragment}";
    }

    private static bool IsDefaultHost(string host) =>
        host.Equals("rawkuma.net", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("www.rawkuma.net", StringComparison.OrdinalIgnoreCase);
}
