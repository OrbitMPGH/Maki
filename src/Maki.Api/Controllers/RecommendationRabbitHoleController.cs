using System.Globalization;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/recommendations")]
public class RecommendationRabbitHoleController(
    RabbitHoleService rabbitHole,
    RecommendationFeedbackService feedback,
    HiddenContentService hidden,
    ICurrentUser currentUser,
    MakiDbContext db) : ControllerBase
{
    /// <summary>Stops a client can name as visited; a longer trail keeps its most recent ones.</summary>
    private const int MaxVisited = 100;

    /// <summary>
    /// "Where next" for one series in the Discover modal: picks in five lanes and a mixed row. The
    /// caller's library, dismissed and hidden titles, the trail's stops (<paramref name="visited"/>,
    /// comma-separated MangaBaka ids) and those stops' franchises are left out, and everything stays
    /// under the caller's content-rating ceiling. Empty, never an error, when there is no dump or
    /// vector index, like the series page's "More like this".
    /// </summary>
    [HttpGet("rabbit-hole/{id:long}")]
    public async Task<IActionResult> Get(long id, [FromQuery] string? visited, CancellationToken ct)
    {
        var stops = ParseIds(visited);
        var result = await rabbitHole.GetAsync(
            id, stops, ContentRating.Allowed(currentUser.MaxContentRating), ExcludedAsync,
            (candidates, token) => hidden.PredicateAsync(candidates, token), ct);
        return Ok(result);
    }

    /// <summary>
    /// Of the candidates, the ones in the caller's library or dismissed by them. Ownership is asked
    /// for these ids only, through the scoped query filter, so a series in a root folder this caller
    /// cannot see is not "owned" to them.
    /// </summary>
    private async Task<IReadOnlySet<long>> ExcludedAsync(IReadOnlyCollection<long> candidates, CancellationToken ct)
    {
        var ids = candidates.Where(c => c is > 0 and <= int.MaxValue).Select(c => (int)c).ToList();
        var excluded = new HashSet<long>(await db.Series
            .Where(s => s.MangaBakaId != null && ids.Contains(s.MangaBakaId.Value))
            .Select(s => (long)s.MangaBakaId!.Value)
            .ToListAsync(ct));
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
