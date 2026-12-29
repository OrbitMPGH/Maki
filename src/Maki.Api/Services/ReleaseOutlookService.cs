using System.Globalization;
using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Releases;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Builds <see cref="ReleaseOutlookDto"/>s from stored dates: <see cref="ReleaseCadence"/> for the
/// window, the mappings for an announced date, <see cref="RefreshSchedule"/> for why the next
/// check is when it is. Reads only; nothing here touches a source.
/// </summary>
public class ReleaseOutlookService(
    MakiDbContext db,
    SourceRegistry sources,
    SourceAvailability availability,
    IAppSettings settings,
    TimeProvider time,
    MangaBakaLocalStore? dump = null)
{
    /// <summary>How many release days <see cref="WithReleasesAsync"/> gives: half a year of a weekly series.</summary>
    public const int MaxReleaseDays = 24;

    public async Task<ReleaseOutlookDto?> ForSeriesAsync(int seriesId, CancellationToken ct) =>
        (await SingleAsync(seriesId, ct))?.Outlook;

    private async Task<(Series Series, List<ChapterSighting> Sightings, ReleaseOutlookDto Outlook)?> SingleAsync(
        int seriesId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null)
        {
            return null;
        }

        var disabled = await availability.DisabledAsync(ct);
        var refreshing = await RefreshMonitoredSeriesJob.Refreshable(db, disabled).AnyAsync(s => s.Id == seriesId, ct);
        var sightings = await ReleaseSightings.ForSeriesAsync(db, sources, [seriesId], ct);
        var outlooks = await BuildAsync([series], sightings, refreshing ? [seriesId] : [], disabled, ct);
        return (series, sightings.GetValueOrDefault(seriesId) ?? [], outlooks[seriesId]);
    }

    /// <summary><see cref="ForSeriesAsync"/> plus what the series page draws: the release days, and the year a finished series ended.</summary>
    public async Task<ReleaseOutlookDto?> WithReleasesAsync(int seriesId, CancellationToken ct)
    {
        if (await SingleAsync(seriesId, ct) is not var (series, sightings, outlook))
        {
            return null;
        }

        return outlook with
        {
            Releases = await ReleaseDaysAsync(sightings, ct),
            EndYear = series is { Status: SeriesStatus.Completed, MangaBakaId: { } id } && dump is not null
                ? await dump.GetEndYearAsync(id, ct)
                : null,
        };
    }

    private async Task<List<ReleaseDayDto>> ReleaseDaysAsync(List<ChapterSighting> sightings, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        // As in ReleaseCadence: UTC days, and nothing dated ahead.
        var days = ReleaseHistory.ReleaseTimesByChapter(sightings, now)
            .Where(x => x.Value <= now)
            .GroupBy(x => DateOnly.FromDateTime(x.Value))
            .OrderByDescending(g => g.Key)
            .Take(MaxReleaseDays)
            .Reverse()
            .ToList();
        var ids = days.SelectMany(g => g).Select(x => x.Key).ToList();
        var numbers = await db.Chapters.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.Number != null)
            .ToDictionaryAsync(c => c.Id, c => c.Number!.Value, ct);
        return days
            .Select(g =>
            {
                var numbered = g.Where(x => numbers.ContainsKey(x.Key)).Select(x => numbers[x.Key]).Distinct().ToList();
                return new ReleaseDayDto(
                    g.Max(x => x.Value),
                    numbered.Count == 0 ? null : numbered.Max().ToString("0.###", CultureInfo.InvariantCulture),
                    numbered.Count + g.Count(x => !numbers.ContainsKey(x.Key)));
            })
            .ToList();
    }

    /// <summary>
    /// Every refreshed series whose next chapter can be placed: an announced date, or a window that
    /// is open or recently closed. Irregular and stalled series are left out rather than guessed at.
    /// </summary>
    public async Task<List<(Series Series, ReleaseOutlookDto Outlook)>> UpcomingAsync(CancellationToken ct)
    {
        var disabled = await availability.DisabledAsync(ct);
        var ids = await RefreshMonitoredSeriesJob.RefreshableSeriesIdsAsync(db, disabled, ct);
        var series = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var sightings = await ReleaseSightings.ForSeriesAsync(db, sources, [.. series.Select(s => s.Id)], ct);
        var outlooks = await BuildAsync(series, sightings, ids.ToHashSet(), disabled, ct);

        return series
            .Select(s => (Series: s, Outlook: outlooks[s.Id]))
            .Where(x => ExpectsMore(x.Outlook))
            .OrderBy(x => x.Outlook.AnnouncedAt ?? x.Outlook.WindowStart)
            .ToList();
    }

    /// <summary>A next chapter is announced, or its window is open or recently closed.</summary>
    public static bool ExpectsMore(ReleaseOutlookDto? outlook) =>
        outlook is not null &&
        (outlook.AnnouncedAt is not null || outlook.State is CadenceState.Expected or CadenceState.Late);

    private async Task<Dictionary<int, ReleaseOutlookDto>> BuildAsync(
        List<Series> series, Dictionary<int, List<ChapterSighting>> sightings, HashSet<int> refreshable,
        List<string> disabled, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = series.Select(s => s.Id).ToList();
        var adaptive = await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";

        // The soonest announcement still worth showing, per series, among usable mappings.
        var announcements = (await db.SourceMappings.AsNoTracking()
                .Where(m => ids.Contains(m.SeriesId) && m.Enabled && m.AnnouncedNextReleaseAt != null)
                .Select(m => new { m.SeriesId, m.SourceName, At = m.AnnouncedNextReleaseAt!.Value })
                .ToListAsync(ct))
            .Where(m => !disabled.Contains(m.SourceName, StringComparer.OrdinalIgnoreCase))
            .Where(m => m.At > now - RefreshSchedule.AnnouncedWatch)
            .GroupBy(m => m.SeriesId)
            .ToDictionary(g => g.Key, g => g.MinBy(m => m.At)!);

        var result = new Dictionary<int, ReleaseOutlookDto>();
        foreach (var s in series)
        {
            var seen = sightings.GetValueOrDefault(s.Id) ?? [];
            var cadence = ReleaseCadence.Estimate(ReleaseHistory.ReleaseTimes(seen, now), now);
            var lastNew = ReleaseHistory.LastNewChapter(seen, now);

            var announced = announcements.GetValueOrDefault(s.Id);
            // Already out: the chapter it announced has been seen, so the date is history.
            if (announced is not null && lastNew is { } latest && latest >= announced.At)
            {
                announced = null;
            }

            var plan = RefreshSchedule.Plan(s.LastCheckAt ?? now, lastNew, s.Status, announced?.At, adaptive);
            result[s.Id] = new ReleaseOutlookDto(
                cadence.State,
                cadence.ReleaseDays,
                cadence.Interval,
                cadence.Spread,
                cadence.LastRelease,
                cadence.WindowStart,
                cadence.WindowEnd,
                cadence.Confidence,
                cadence.Hits,
                cadence.Checked,
                announced?.At,
                announced is null ? null : sources.Find(announced.SourceName)?.DisplayName ?? announced.SourceName,
                refreshable.Contains(s.Id),
                plan.Tier,
                s.LastCheckAt,
                s.NextCheckAt);
        }

        return result;
    }
}
