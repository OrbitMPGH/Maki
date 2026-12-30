using System.Runtime.CompilerServices;
using Maki.Core.Releases;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Reads every mapping's dates for a set of series, marked with whether their source's dates can
/// be trusted, for <see cref="ReleaseHistory"/>. Disabled mappings are read too: they no longer
/// list anything, but what they listed still happened when it did.
/// </summary>
public static class ReleaseSightings
{
    private readonly record struct SightingRow(
        int SeriesId, string SourceName, int ChapterId, DateTime? ReleaseDate, DateTime? FirstSeenAt);

    public static async Task<Dictionary<int, List<ChapterSighting>>> ForSeriesAsync(
        MakiDbContext db, SourceRegistry sources, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var bySeries = new Dictionary<int, List<ChapterSighting>>();
        if (seriesIds.Count == 0)
        {
            return bySeries;
        }

        await foreach (var (seriesId, sightings) in StreamBySeriesAsync(db, sources, seriesIds, ct))
        {
            bySeries[seriesId] = [.. sightings];
        }

        return bySeries;
    }

    /// <summary>
    /// Streams sightings grouped by <c>SeriesId</c> in ascending order using a single reused buffer,
    /// avoiding materializing every sighting across the whole library at once.
    /// </summary>
    public static async IAsyncEnumerable<(int SeriesId, IReadOnlyList<ChapterSighting> Sightings)> StreamBySeriesAsync(
        MakiDbContext db,
        SourceRegistry sources,
        IReadOnlyCollection<int> seriesIds,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (seriesIds.Count == 0)
        {
            yield break;
        }

        var reliable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var buffer = new List<ChapterSighting>();
        var currentSeriesId = -1;

        await foreach (var row in db.ChapterSourceLinks.AsNoTracking()
            .Where(l => seriesIds.Contains(l.SourceMapping!.SeriesId))
            .Where(l => l.ReleaseDate != null || l.FirstSeenAt != null)
            .OrderBy(l => l.SourceMapping!.SeriesId)
            .Select(l => new SightingRow(
                l.SourceMapping!.SeriesId, l.SourceMapping.SourceName, l.ChapterId, l.ReleaseDate, l.FirstSeenAt))
            .AsAsyncEnumerable()
            .WithCancellation(ct))
        {
            if (currentSeriesId != row.SeriesId)
            {
                if (buffer.Count > 0)
                {
                    yield return (currentSeriesId, buffer);
                    buffer.Clear();
                }

                currentSeriesId = row.SeriesId;
            }

            if (!reliable.TryGetValue(row.SourceName, out var trusted))
            {
                // A source that is gone from the registry can't vouch for its dates.
                trusted = sources.Find(row.SourceName)?.ReleaseDatesAreReliable ?? false;
                reliable[row.SourceName] = trusted;
            }

            buffer.Add(new ChapterSighting(row.ChapterId, row.ReleaseDate, trusted, row.FirstSeenAt));
        }

        if (buffer.Count > 0)
        {
            yield return (currentSeriesId, buffer);
        }
    }
}
