using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class SeriesIdentityService(MakiDbContext db, ILogger<SeriesIdentityService> logger)
{
    public async Task<(int Events, int ReadingStates)> AdoptOrphansAsync(Series series, CancellationToken ct)
    {
        // Two keys, because a re-added series usually resolves to a provider id while the rows it
        // is adopting may predate the column (repaired to a title key) or have been written when
        // the series had no ids yet. Both are exact matches; nothing fuzzy happens here.
        var key = SeriesIdentity.For(series);
        var titleKey = SeriesIdentity.ForTitle(series.Title);
        var canAdoptHidden = series.Incognito == IncognitoMode.Full;

        // SeriesKey is rewritten to the new series' canonical key too, not just SeriesId: the
        // aggregation groups by SeriesKey first (it survives a hard delete, SeriesId doesn't), so
        // an orphan still carrying its old title key would keep aggregating as a separate entry
        // from the live series' new events even after adoption.
        var events = await db.StatsEvents.IgnoreQueryFilters()
            .Where(e => e.SeriesId == null && e.SeriesKey != null &&
                        (!e.HiddenAfterRemoval || canAdoptHidden) &&
                        (e.SeriesKey == key || e.SeriesKey == titleKey))
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.SeriesId, series.Id)
                                       .SetProperty(e => e.SeriesKey, key), ct);

        var sessions = await db.ReadingSessions.IgnoreQueryFilters()
            .Where(r => r.SeriesId == null && r.SeriesKey != null &&
                        (!r.HiddenAfterRemoval || canAdoptHidden) &&
                        (r.SeriesKey == key || r.SeriesKey == titleKey))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.SeriesId, series.Id)
                                       .SetProperty(r => r.SeriesKey, key), ct);

        var readingStates = await AdoptReadingStatesAsync(series, titleKey, ct);

        // Visible orphans adopted by a Full series become hidden, so cached stats must miss.
        if (canAdoptHidden && (events > 0 || sessions > 0)) StatsEventService.InvalidateVisibility();

        if (events > 0 || readingStates > 0)
        {
            logger.LogInformation(
                "Adopted {Events} activity event(s) and {States} reading state(s) from a previous copy of {Title} (key {Key})",
                events, readingStates, series.Title, key);
        }

        return (events, readingStates);
    }

    public Task RekeyAsync(Series series, string oldKey, CancellationToken ct) => RekeyAsync(db, series, oldKey, ct);

    internal static async Task SettleRefreshAsync(
        MakiDbContext db, Series series, int? mangaBakaIdBefore, string keyBefore, CancellationToken ct)
    {
        // The tracked rows count too: the refresh job saves once per chunk, so two old ids the dump merged into
        // one would both pass a check of the database alone.
        if (series.MangaBakaId != mangaBakaIdBefore && series.MangaBakaId is { } adopted &&
            (db.Series.Local.Any(s => s.MangaBakaId == adopted && s.Id != series.Id) ||
             await db.Series.IgnoreQueryFilters().AnyAsync(s => s.MangaBakaId == adopted && s.Id != series.Id, ct)))
            series.MangaBakaId = mangaBakaIdBefore;

        await RekeyAsync(db, series, keyBefore, ct);
    }

    private static async Task RekeyAsync(MakiDbContext db, Series series, string oldKey, CancellationToken ct)
    {
        var key = SeriesIdentity.For(series);
        if (key == oldKey) return;

        await db.StatsEvents.IgnoreQueryFilters()
            .Where(e => e.SeriesId == series.Id && e.SeriesKey == oldKey)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.SeriesKey, key), ct);
        await db.ReadingSessions.IgnoreQueryFilters()
            .Where(r => r.SeriesId == series.Id && r.SeriesKey == oldKey)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.SeriesKey, key), ct);
    }

    private async Task<int> AdoptReadingStatesAsync(Series series, string titleKey, CancellationToken ct)
    {
        // Probe before materializing. The title comparison is a regex normalization SQLite cannot
        // express, so the rows themselves have to come back as tracked entities to be matched — but
        // an install that has never deleted a series has none, and this call sits on the hot path of
        // a bulk import. Answered from IX_ReadingStates_Tombstones, whose filter this predicate
        // matches exactly; the load below reuses the same index.
        if (!await db.ReadingStates.IgnoreQueryFilters()
                .AnyAsync(r => r.SeriesId == null && r.KavitaSeriesId == null, ct))
        {
            return 0;
        }

        var tombstones = await db.ReadingStates.IgnoreQueryFilters()
            .Where(r => r.SeriesId == null && r.KavitaSeriesId == null).ToListAsync(ct);

        var matches = tombstones.Where(r => SeriesIdentity.ForTitle(r.Title) == titleKey).ToList();
        if (matches.Count == 0) return 0;

        var live = await db.ReadingStates.IgnoreQueryFilters().Where(r => r.SeriesId == series.Id).ToListAsync(ct);

        var adopted = 0;
        foreach (var group in matches.GroupBy(r => r.UserId))
        {
            // Per user: their tombstones plus whatever they already have for this series.
            var existing = live.Where(r => r.UserId == group.Key)
                .OrderByDescending(r => r.MaxChapter).FirstOrDefault();

            if (existing is null)
            {
                // Nothing live to merge into — promote the furthest tombstone and drop the rest.
                var best = group.OrderByDescending(r => r.MaxChapter).First();
                best.SeriesId = series.Id;
                best.Title = series.Title;
                best.UpdatedAt = DateTime.UtcNow;
                foreach (var extra in group.Where(r => r != best))
                    db.ReadingStates.Remove(extra);

                adopted++;
                continue;
            }

            // Forward-only, same rule the tracker itself follows: take the furthest of each mark
            // and the latest progress timestamp, never lower anything.
            foreach (var t in group)
            {
                existing.MaxChapter = Math.Max(existing.MaxChapter, t.MaxChapter);
                existing.MaxVolume = Math.Max(existing.MaxVolume, t.MaxVolume);
                existing.Finished |= t.Finished;
                if (t.LastProgressAt > existing.LastProgressAt) existing.LastProgressAt = t.LastProgressAt;

                db.ReadingStates.Remove(t);
                adopted++;
            }

            existing.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return adopted;
    }
}
