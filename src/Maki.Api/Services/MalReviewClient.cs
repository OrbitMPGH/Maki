namespace Maki.Api.Services;

public partial class MalReviewClient(IHttpClientFactory httpClientFactory, ILogger<MalReviewClient> logger) {
    public const string HttpClientName = "mal-web";
    const int MaxReviews = 3;
    readonly ReviewCache<int> _cache = new(Hours(12));
    internal int DropExpired() => _cache.DropExpired();
    public Task<IReadOnlyList<MangaReview>?> GetReviewsAsync(int malId, CancellationToken ct = default) =>
        _cache.GetOrFetchAsync(malId, () => FetchAsync(malId, ct));
    async Task<IReadOnlyList<MangaReview>?> FetchAsync(int malId, CancellationToken ct) {
        try {
            var client = httpClientFactory.CreateClient(HttpClientName);
            return ParseReviews(await client.GetStringAsync($"manga/{malId}/_", ct));
        } catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) {
            logger.LogWarning(ex, "Fetching MAL reviews for {MalId} failed", malId);
            return null;
        }
    }

    internal static List<MangaReview> ParseReviews(string html) {
        List<MangaReview> reviews = [];
        var blocks = html.Split("review-element js-review-element", StringSplitOptions.None);
        for (var i = 1; i < blocks.Length && reviews.Count < MaxReviews; i++) {
            var block = blocks[i];
            if (SpoilerMarkerRegex().IsMatch(block)) continue;
            var text = ReviewTextRegex().Match(block);
            if (!text.Success) continue;
            var body = CleanText(text.Groups[1].Value);
            if (Blank(body)) continue;
            var author = FirstGroup(AuthorRegex().Match(block));
            var date = FirstGroup(DateRegex().Match(block));
            if (DateTime.TryParse(date, Inv, DateTimeStyles.None, out var parsed))
                date = parsed.ToString("yyyy-MM-dd", Inv);
            var url = UrlRegex().Match(block) is { Success: true } u
                ? "https://myanimelist.net/" + WebUtility.HtmlDecode(u.Groups[1].Value) : null;
            int? score = RatingRegex().Match(block) is { Success: true } r && int.TryParse(r.Groups[1].Value, out var s) ? s : null;
            List<string> tags = [];
            if (SentimentRegex().Match(block) is { Success: true } sent)
                tags.Add(sent.Groups[1].Value switch {
                    "recommended" => "discover.review.recommended",
                    "mixed-feelings" => "discover.review.mixedFeelings",
                    "not-recommended" => "discover.review.notRecommended",
                    _ => sent.Groups[1].Value,
                });
            if (block.Contains("tag preliminary", Ordinal)) tags.Add("discover.review.preliminary");
            reviews.Add(new MangaReview(author, score, ReviewText.Truncate(body), url, date, tags));
        }
        return reviews;
    }

    static string CleanText(string inner) {

        inner = ReadMoreSeamRegex().Replace(inner, " ");
        inner = LineBreakRegex().Replace(inner, "\n");
        inner = TagRegex().Replace(inner, "");
        inner = WebUtility.HtmlDecode(inner);
        if (SurvivingEntityRegex().IsMatch(inner)) inner = WebUtility.HtmlDecode(inner);
        inner = LineIndentRegex().Replace(inner, "\n");
        return CollapseBlankLinesRegex().Replace(inner, "\n\n").Trim();
    }

    static string? FirstGroup(Match m) => m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    [GeneratedRegex(@"review-manga-reviewer"">([^<]+)<", IgnoreCase)] private static partial Regex AuthorRegex();
    [GeneratedRegex(@"class=""update_at""[^>]*>([^<]+)<", IgnoreCase)] private static partial Regex DateRegex();
    [GeneratedRegex(@"(reviews\.php\?id=\d+)", IgnoreCase)] private static partial Regex UrlRegex();
    [GeneratedRegex(@"Rating:\s*<span class=""num"">(\d+)</span>", IgnoreCase)] private static partial Regex RatingRegex();
    [GeneratedRegex(@"<div class=""tag (recommended|mixed-feelings|not-recommended)", IgnoreCase)] private static partial Regex SentimentRegex();

    [GeneratedRegex(@"class=""[^""]*\bspoiler(?:[-_][^""]*)?\b", IgnoreCase)] private static partial Regex SpoilerMarkerRegex();
    [GeneratedRegex(@"<div class=""text"">(.*?)</div>\s*<div class=""rating", IgnoreCase | Singleline)] private static partial Regex ReviewTextRegex();
    [GeneratedRegex(@"<br\s*/?>[ \t]*\r?\n?", IgnoreCase)] private static partial Regex LineBreakRegex();
    [GeneratedRegex(@"\s*<span class=""js-visible[^""]*""[^>]*>\.\.\.</span>(?:\s*<span class=""js-hidden""[^>]*>)?", IgnoreCase)] private static partial Regex ReadMoreSeamRegex();
    [GeneratedRegex(@"&(?:amp|quot|apos|lt|gt|nbsp|#0?39);", IgnoreCase)] private static partial Regex SurvivingEntityRegex();
    [GeneratedRegex(@"[ \t]*\r?\n[ \t]*")] private static partial Regex LineIndentRegex();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex TagRegex();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex CollapseBlankLinesRegex();
}
