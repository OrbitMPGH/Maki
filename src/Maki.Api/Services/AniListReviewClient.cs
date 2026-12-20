namespace Maki.Api.Services;

public partial class AniListReviewClient(IHttpClientFactory httpClientFactory, ILogger<AniListReviewClient> logger) {
    public const string HttpClientName = "anilist-reviews";
    const int MaxReviews = 3;

    const string Query = """
        query ($id: Int, $idMal: Int) {
          Media(id: $id, idMal: $idMal, type: MANGA) {
            reviews(sort: [RATING_DESC], perPage: 6) {
              nodes { summary body score rating createdAt siteUrl user { name } }
            }
          }
        }
        """;
    readonly ReviewCache<string> _cache = new(Hours(12));
    internal int DropExpired() => _cache.DropExpired();
    public Task<IReadOnlyList<MangaReview>?> GetReviewsAsync(int? aniListId, int? malId, CancellationToken ct = default) {
        if (aniListId is null && malId is null) return Task.FromResult<IReadOnlyList<MangaReview>?>([]);
        var key = aniListId is int al ? $"al:{al}" : $"mal:{malId}";
        return _cache.GetOrFetchAsync(key, () => FetchAsync(aniListId, malId, ct));
    }

    async Task<IReadOnlyList<MangaReview>?> FetchAsync(int? aniListId, int? malId, CancellationToken ct) {
        var variables = aniListId is int al
            ? new Dictionary<string, int> { ["id"] = al }
            : new Dictionary<string, int> { ["idMal"] = malId!.Value };
        try {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.PostAsJsonAsync("", new { query = Query, variables }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.StatusCode == HttpStatusCode.NotFound && body.Contains("\"Media\":null", Ordinal))
                return [];
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("AniList reviews for {Key} returned {Status}", aniListId ?? malId, (int)response.StatusCode);
                return null;
            }
            return ParseReviews(body);
        } catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogWarning(ex, "Fetching AniList reviews for {Key} failed", aniListId ?? malId);
            return null;
        }
    }

    internal static List<MangaReview> ParseReviews(string json) {
        using var doc = JsonDocument.Parse(json);
        List<MangaReview> reviews = [];
        if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("Media", out var media) || media.ValueKind != JsonValueKind.Object ||
            !media.TryGetProperty("reviews", out var page) || page.ValueKind != JsonValueKind.Object ||
            !page.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return reviews;
        foreach (var node in nodes.EnumerateArray()) {
            if (reviews.Count >= MaxReviews) break;
            var title = ReviewText.JsonString(node, "summary")?.Trim();
            var text = CleanBody(ReviewText.JsonString(node, "body") ?? "");
            if (title is { Length: > 0 } && text.StartsWith(title, OrdinalIgnoreCase))
                text = text[title.Length..].TrimStart();
            if (Blank(text)) continue;
            double? score = ReviewText.JsonInt(node, "score") is int s and > 0 ? s / 10.0 : null;
            var date = ReviewText.JsonInt(node, "createdAt") is int unix
                ? DateTimeOffset.FromUnixTimeSeconds(unix).ToString("yyyy-MM-dd", Inv) : null;
            var author = node.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                ? ReviewText.JsonString(user, "name") : null;
            reviews.Add(
                new MangaReview(
                author, score, ReviewText.Truncate(text), ReviewText.JsonString(node, "siteUrl"), date, [], ReviewSource.AniList,
                title, ReviewText.JsonInt(node, "rating")));
        }
        return reviews;
    }

    internal static string CleanBody(string body) {
        var text = SpoilerRegex().Replace(body, "");
        text = EmbedRegex().Replace(text, "");
        text = LineBreakTagRegex().Replace(text, "\n");
        text = HtmlTagRegex().Replace(text, "");
        text = LinkRegex().Replace(text, "$1");
        text = text.Replace("~~~", "", Ordinal);
        text = RuleLineRegex().Replace(text, "");
        text = HeadingRegex().Replace(text, "");
        text = QuoteRegex().Replace(text, "");
        text = StrongRegex().Replace(text, "");
        text = ItalicRegex().Replace(text, "$1");
        text = WebUtility.HtmlDecode(text);
        text = TrailingSpaceRegex().Replace(text, "\n");
        return BlankLinesRegex().Replace(text, "\n\n").Trim();
    }

    [GeneratedRegex(@"~!.*?!~", Singleline)] private static partial Regex SpoilerRegex();
    [GeneratedRegex(@"\b(?:img|webm|youtube)\d*%?\s*\([^)]*\)", IgnoreCase)] private static partial Regex EmbedRegex();
    [GeneratedRegex(@"<br\s*/?>", IgnoreCase)] private static partial Regex LineBreakTagRegex();
    [GeneratedRegex(@"<[^>\n]+>")] private static partial Regex HtmlTagRegex();
    [GeneratedRegex(@"\[([^\]\n]*)\]\([^)\s]*\)")] private static partial Regex LinkRegex();
    [GeneratedRegex(@"^[ \t]*(?:[-_*][ \t]*){3,}$", Multiline)] private static partial Regex RuleLineRegex();
    [GeneratedRegex(@"^[ \t]*#{1,6}[ \t]*", Multiline)] private static partial Regex HeadingRegex();
    [GeneratedRegex(@"^[ \t]*>[ \t]?", Multiline)] private static partial Regex QuoteRegex();
    [GeneratedRegex(@"\*{2,}|_{2,}|~~")] private static partial Regex StrongRegex();
    [GeneratedRegex(@"(?<![\w*])[*_](?=\S)([^*_\n]+?)(?<=\S)[*_](?![\w*])")] private static partial Regex ItalicRegex();
    [GeneratedRegex(@"[ \t]+\r?\n|\r\n")] private static partial Regex TrailingSpaceRegex();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex BlankLinesRegex();
}
