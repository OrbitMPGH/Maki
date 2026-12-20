namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/recommendations")]
public class RecommendationRabbitHoleController(
    RabbitHoleService rabbitHole, RecommendationFeedbackService feedback, HiddenContentService hidden, ICurrentUser currentUser,
    MakiDbContext db) : ControllerBase {
    private const int MaxVisited = 100;
    [HttpGet("rabbit-hole/{id:long}")]
    public async Task<IActionResult> Get(long id, [FromQuery] string? visited, CancellationToken ct) {
        var stops = ParseIds(visited);
        var result = await rabbitHole.GetAsync(
            id, stops, ContentRating.Allowed(currentUser.MaxContentRating), ExcludedAsync,
            (candidates, token) => hidden.PredicateAsync(candidates, token), ct);
        return Ok(result);
    }

    private async Task<IReadOnlySet<long>> ExcludedAsync(IReadOnlyCollection<long> candidates, CancellationToken ct) {
        var ids = candidates.Where(c => c is > 0 and <= int.MaxValue).Select(c => (int)c).ToList();
        var excluded = new HashSet<long>(
        await db.Series.Where(s => s.MangaBakaId != null && ids.Contains(s.MangaBakaId.Value)).Select(s => (long)s.MangaBakaId!.Value).ToListAsync(ct));
        excluded.UnionWith(await feedback.SuppressedAsync(currentUser.UserId, ct));
        return excluded;
    }

    internal static IReadOnlyList<long> ParseIds(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0)
                .Where(parsed => parsed > 0)
                .Distinct()
                .TakeLast(MaxVisited)
                .ToList();
}
