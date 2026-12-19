using Maki.Core.Releases;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

// Reads mapping dates (including disabled mappings) marked with source reliability for ReleaseHistory.
public static class ReleaseSightings
{
    public static async Task<Dictionary<int, List<ChapterSighting>>> ForSeriesAsync(
        MakiDbContext db, SourceRegistry sources, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var rows = await db.ChapterSourceLinks
            .Where(l => seriesIds.Contains(l.SourceMapping!.SeriesId) && (l.ReleaseDate != null || l.FirstSeenAt != null))
            .Select(l => new { l.SourceMapping!.SeriesId, l.SourceMapping.SourceName, l.ChapterId, l.ReleaseDate, l.FirstSeenAt })
            .ToListAsync(ct);

        var reliable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var bySeries = new Dictionary<int, List<ChapterSighting>>();
        foreach (var row in rows)
        {
            if (!reliable.TryGetValue(row.SourceName, out var trusted))
                reliable[row.SourceName] = trusted = sources.Find(row.SourceName)?.ReleaseDatesAreReliable ?? false;
            if (!bySeries.TryGetValue(row.SeriesId, out var list))
                bySeries[row.SeriesId] = list = [];
            list.Add(new ChapterSighting(row.ChapterId, row.ReleaseDate, trusted, row.FirstSeenAt));
        }
        return bySeries;
    }
}
