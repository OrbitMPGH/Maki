using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Keeps <see cref="SourceMappingRejection"/> in step with what the user links and unlinks. Both
/// helpers only stage changes; the caller's save writes them with the mapping change itself.
/// </summary>
public static class SourceMappingRejections
{
    /// <summary>Stages a rejection of <paramref name="mapping"/>'s entry, unless one is already on record.</summary>
    public static async Task RejectAsync(MakiDbContext db, SourceRegistry? registry, SourceMapping mapping, CancellationToken ct)
    {
        var canonical = Canonical(registry, mapping.SourceName, mapping.SourceSeriesId);
        var known = await db.SourceMappingRejections.IgnoreQueryFilters()
            .Where(r => r.SeriesId == mapping.SeriesId && r.SourceName == mapping.SourceName)
            .Select(r => r.SourceSeriesId)
            .ToListAsync(ct);
        if (known.Any(id => Canonical(registry, mapping.SourceName, id) == canonical) ||
            db.SourceMappingRejections.Local.Any(r =>
                r.SeriesId == mapping.SeriesId && r.SourceName == mapping.SourceName &&
                Canonical(registry, r.SourceName, r.SourceSeriesId) == canonical))
        {
            return;
        }

        db.SourceMappingRejections.Add(new SourceMappingRejection
        {
            SeriesId = mapping.SeriesId,
            SourceName = mapping.SourceName,
            SourceSeriesId = mapping.SourceSeriesId,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>
    /// A manual link of a rejected entry means the user changed their mind, so the rejection goes; the
    /// source's search state goes too, since a mapped source has none.
    /// </summary>
    public static async Task ForgetForLinkAsync(
        MakiDbContext db, SourceRegistry? registry, int seriesId, string sourceName, string sourceSeriesId, CancellationToken ct)
    {
        var canonical = Canonical(registry, sourceName, sourceSeriesId);
        var rejections = await db.SourceMappingRejections
            .Where(r => r.SeriesId == seriesId && r.SourceName == sourceName)
            .ToListAsync(ct);
        db.SourceMappingRejections.RemoveRange(
            rejections.Where(r => Canonical(registry, sourceName, r.SourceSeriesId) == canonical));
        db.SourceSearchStates.RemoveRange(
            await db.SourceSearchStates.Where(s => s.SeriesId == seriesId && s.SourceName == sourceName).ToListAsync(ct));
    }

    private static string Canonical(SourceRegistry? registry, string sourceName, string sourceSeriesId) =>
        registry?.Find(sourceName)?.CanonicalSeriesId(sourceSeriesId) ?? sourceSeriesId;
}
