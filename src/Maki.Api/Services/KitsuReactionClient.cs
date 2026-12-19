using System.Globalization;
using System.Text.Json;

namespace Maki.Api.Services;

public class KitsuReactionClient(IHttpClientFactory httpClientFactory, ILogger<KitsuReactionClient> logger)
{
    public const string HttpClientName = "kitsu-reactions";
    private const int MaxReactions = 2;
    private readonly ReviewCache<int> _cache = new(TimeSpan.FromHours(12));

    internal int DropExpired() => _cache.DropExpired();

    public Task<IReadOnlyList<MangaReview>?> GetReactionsAsync(int kitsuId, CancellationToken ct = default) =>
        _cache.GetOrFetchAsync(kitsuId, () => FetchAsync(kitsuId, ct));

    private async Task<IReadOnlyList<MangaReview>?> FetchAsync(int kitsuId, CancellationToken ct)
    {
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var json = await client.GetStringAsync(
                $"media-reactions?filter[mangaId]={kitsuId}&sort=-upVotesCount&page[limit]=5" +
                "&include=user,libraryEntry&fields[users]=name&fields[libraryEntries]=ratingTwenty", ct);
            return ParseReactions(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Fetching Kitsu reactions for {KitsuId} failed", kitsuId);
            return null;
        }
    }

    internal static List<MangaReview> ParseReactions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        List<MangaReview> reactions = [];
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return reactions;

        var included = new Dictionary<(string, string), JsonElement>();
        if (root.TryGetProperty("included", out var inc) && inc.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in inc.EnumerateArray())
                if (ReviewText.JsonString(item, "type") is { } type && ReviewText.JsonString(item, "id") is { } id &&
                    item.TryGetProperty("attributes", out var attrs))
                    included[(type, id)] = attrs;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (reactions.Count >= MaxReactions) break;
            if (!item.TryGetProperty("attributes", out var attrs) ||
                ReviewText.JsonString(attrs, "heldReason") is not null ||
                ReviewText.JsonString(attrs, "reaction")?.Trim() is not { Length: > 0 } text)
                continue;

            var author = Related(item, "user", included) is { } user ? ReviewText.JsonString(user, "name") : null;
            double? score = Related(item, "libraryEntry", included) is { } entry && ReviewText.JsonInt(entry, "ratingTwenty") is int r and > 0
                ? r / 2.0 : null;
            var date = ReviewText.JsonString(attrs, "createdAt") is { } created &&
                       DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

            reactions.Add(new MangaReview(
                author, score, text, Url: null, date, [], ReviewSource.Kitsu, Likes: ReviewText.JsonInt(attrs, "upVotesCount")));
        }
        return reactions;
    }

    private static JsonElement? Related(JsonElement item, string relationship, Dictionary<(string, string), JsonElement> included) =>
        item.TryGetProperty("relationships", out var rels) &&
        rels.TryGetProperty(relationship, out var rel) &&
        rel.TryGetProperty("data", out var link) && link.ValueKind == JsonValueKind.Object &&
        ReviewText.JsonString(link, "type") is { } type && ReviewText.JsonString(link, "id") is { } id &&
        included.TryGetValue((type, id), out var attrs) ? attrs : null;
}
