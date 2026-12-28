using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Dynasty;

/// <summary>
/// Dynasty Scans (yuri manga and doujinshi aggregator). Every permalink page has a JSON
/// twin at the same path plus ".json"; we use those instead of scraping markup, except
/// for search, which has no JSON endpoint ("/search.json" 500s). Series id and chapter id
/// are both the site's own permalink (e.g. "citrus", "citrus_ch01"). Only entries of
/// type "Series" are supported: doujins, anthologies and issues are collections of
/// unrelated one-shots that don't map to one MangaBaka entry.
/// </summary>
public partial class DynastySource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-dynasty";

    public string Name => "dynasty";
    public string DisplayName => "Dynasty Scans";
    public string BaseUrl => "https://dynasty-scans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Doujinshi;
    public SourceRating Rating => SourceRating.Mature;
    public IReadOnlyList<string> CoverHosts => [];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    [GeneratedRegex(@"^Volume\s+(\d+)(?!\d|\.\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeHeaderPattern();

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true);
        if (tail is null)
        {
            return null;
        }

        return tail.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? tail[..^".json".Length] : tail;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"search?q={Uri.EscapeDataString(title)}&classes%5B%5D=Series", ct);

        var results = new List<SourceSeriesResult>();
        foreach (var link in doc.QuerySelectorAll("dl.chapter-list dd a.name[href^='/series/']"))
        {
            var href = link.GetAttribute("href");
            if (string.IsNullOrEmpty(href))
            {
                continue;
            }

            var name = link.TextContent.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            // No covers in search results; SearchController's own detail lookup fills one in.
            results.Add(new SourceSeriesResult(href["/series/".Length..], name, $"{BaseUrl}{href}"));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);

        var name = JsonRead.Property(root, "name") ?? sourceSeriesId;
        var cover = JsonRead.Property(root, "cover");
        var description = BodyText.Plain(JsonRead.Property(root, "description"));

        return new SourceSeriesDetail(
            sourceSeriesId,
            name,
            $"{BaseUrl}/series/{sourceSeriesId}",
            string.IsNullOrEmpty(cover) ? null : $"{BaseUrl}{cover}",
            description,
            StatusTag(root));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);

        if (!root.TryGetArray("taggings", out var initial))
        {
            throw new InvalidOperationException(
                $"Dynasty Scans entry '{sourceSeriesId}' has a missing or non-array 'taggings'");
        }

        var taggings = new List<JsonElement>(initial.EnumerateArray());

        // Only large doujin/anthology tags paginate; a plain series rarely does, but honour
        // total_pages when it shows up rather than silently truncating the chapter list.
        if (root.TryGetProperty("total_pages", out var totalPagesEl) && totalPagesEl.ValueKind == JsonValueKind.Number)
        {
            var totalPages = totalPagesEl.GetInt32();
            for (var page = 2; page <= totalPages; page++)
            {
                var pageRoot = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json?page={page}", ct);
                if (pageRoot.TryGetArray("taggings", out var more))
                {
                    taggings.AddRange(more.EnumerateArray());
                }
            }
        }

        var chapters = new List<SourceChapter>();
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        int? volume = null;
        foreach (var tagging in taggings)
        {
            if (tagging.TryGetProperty("header", out var headerEl) && headerEl.ValueKind == JsonValueKind.String)
            {
                // A header applies to every chapter after it until the next one; "Extra", "Volume 10.5"
                // or any other header that isn't a whole "Volume N" resets the running volume to null.
                var match = VolumeHeaderPattern().Match(headerEl.GetString() ?? string.Empty);
                volume = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
                continue;
            }

            var permalink = JsonRead.Property(tagging, "permalink");
            if (string.IsNullOrEmpty(permalink))
            {
                continue;
            }

            var rawTitle = JsonRead.Property(tagging, "title");
            var parsed = ChapterNumberParser.Parse(rawTitle, volume?.ToString(CultureInfo.InvariantCulture));

            // ChapterIdentity.Matches identifies a null-number chapter by (IsOneShot, Language,
            // Title) alone, ignoring Volume entirely. A null Title here would make every
            // colon-less special ("Vol. 1 Special", "Vol. 7 Extra", ...) match on sync no matter
            // which volume it came from, collapsing them all into one chapter row after the
            // first. Numbered chapters aren't looked up by Title, so they keep the null fallback.
            var colonIndex = rawTitle?.IndexOf(": ", StringComparison.Ordinal) ?? -1;
            var chapterTitle = colonIndex >= 0 ? rawTitle![(colonIndex + 2)..]
                : parsed.Number is null ? rawTitle
                : null;

            if (ScanlatorTags(tagging) is { Length: > 0 } group)
            {
                groups.TryAdd(permalink, group);
            }

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                permalink,
                rawTitle,
                parsed.Number,
                parsed.Volume,
                chapterTitle,
                Language: "en",
                ReleaseDate: UtcDate.ParseExact(JsonRead.Property(tagging, "released_on"), "yyyy-MM-dd"),
                Url: $"{BaseUrl}/chapters/{permalink}"));
        }

        // Set after Normalize, which takes same-titled specials of two groups for one chapter's uploads.
        return SourceChapterList.Normalize(chapters)
            .Select(c => c with { Group = groups.GetValueOrDefault(c.SourceChapterId) })
            .ToList();
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"chapters/{chapter.SourceChapterId}.json", ct);
        if (!root.TryGetArray("pages", out var pageArray))
        {
            throw new InvalidOperationException(
                $"No page list in the response for chapters/{chapter.SourceChapterId}.json");
        }

        return new ChapterPages(pageArray.EnumerateArray()
            .Select(page => JsonRead.Property(page, "url"))
            .Where(url => !string.IsNullOrEmpty(url))
            .Select(url => $"{BaseUrl}{url}")
            .ToPageRequests(BaseUrl));
    }

    private static string ScanlatorTags(JsonElement tagging) =>
        tagging.TryGetArray("tags", out var tags)
            ? string.Join(", ", tags.EnumerateArray()
                .Where(tag => JsonRead.Property(tag, "type") == "Scanlator")
                .Select(tag => JsonRead.Property(tag, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name)))
            : string.Empty;

    private static void RequireSeries(string sourceSeriesId, JsonElement root)
    {
        var type = JsonRead.Property(root, "type");
        if (!string.Equals(type, "Series", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Dynasty Scans entry '{sourceSeriesId}' is a {type ?? "unknown type"}, not a Series");
        }
    }

    private static string? StatusTag(JsonElement root)
    {
        if (!root.TryGetArray("tags", out var tags))
        {
            return null;
        }

        foreach (var tag in tags.EnumerateArray())
        {
            if (string.Equals(JsonRead.Property(tag, "type"), "Status", StringComparison.Ordinal))
            {
                return JsonRead.Property(tag, "name");
            }
        }

        return null;
    }
}
