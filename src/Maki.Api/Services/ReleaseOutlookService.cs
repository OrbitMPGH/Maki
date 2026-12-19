using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Releases;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class ReleaseOutlookService(
    MakiDbContext db, SourceRegistry sources, SourceAvailability availability, IAppSettings settings, TimeProvider time)
{
    public async Task<ReleaseOutlookDto?> ForSeriesAsync(int seriesId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return null;
        var disabled = await availability.DisabledAsync(ct);
        var refreshing = await RefreshMonitoredSeriesJob.Refreshable(db, disabled).AnyAsync(s => s.Id == seriesId, ct);
        return (await BuildAsync([series], refreshing ? [seriesId] : [], disabled, ct))[seriesId];
    }

    public async Task<List<(Series Series, ReleaseOutlookDto Outlook)>> UpcomingAsync(CancellationToken ct)
    {
        var disabled = await availability.DisabledAsync(ct);
        var ids = await RefreshMonitoredSeriesJob.RefreshableSeriesIdsAsync(db, disabled, ct);
        var series = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var outlooks = await BuildAsync(series, ids.ToHashSet(), disabled, ct);
        return series
            .Select(s => (Series: s, Outlook: outlooks[s.Id]))
            .Where(x => ExpectsMore(x.Outlook))
            .OrderBy(x => x.Outlook.AnnouncedAt ?? x.Outlook.WindowStart).ToList();
    }

    public static bool ExpectsMore(ReleaseOutlookDto? outlook) =>
        outlook is not null && (outlook.AnnouncedAt is not null || outlook.State is CadenceState.Expected or CadenceState.Late);

    private async Task<Dictionary<int, ReleaseOutlookDto>> BuildAsync(
        List<Series> series, HashSet<int> refreshable, List<string> disabled, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = series.Select(s => s.Id).ToList();
        var sightings = await ReleaseSightings.ForSeriesAsync(db, sources, ids, ct);
        var adaptive = await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";

        var announcements = (await db.SourceMappings.AsNoTracking()
                .Where(m => ids.Contains(m.SeriesId) && m.Enabled && m.AnnouncedNextReleaseAt != null)
                .Select(m => new { m.SeriesId, m.SourceName, At = m.AnnouncedNextReleaseAt!.Value })
                .ToListAsync(ct))
            .Where(m => !disabled.Contains(m.SourceName, StringComparer.OrdinalIgnoreCase) && m.At > now - RefreshSchedule.AnnouncedWatch)
            .GroupBy(m => m.SeriesId).ToDictionary(g => g.Key, g => g.MinBy(m => m.At)!);

        var result = new Dictionary<int, ReleaseOutlookDto>();
        foreach (var s in series)
        {
            var seen = sightings.GetValueOrDefault(s.Id) ?? [];
            var cadence = ReleaseCadence.Estimate(ReleaseHistory.ReleaseTimes(seen, now), now);
            var lastNew = ReleaseHistory.LastNewChapter(seen, now);
            var announced = announcements.GetValueOrDefault(s.Id);
            if (announced is not null && lastNew is { } latest && latest >= announced.At) announced = null;

            var plan = RefreshSchedule.Plan(s.LastCheckAt ?? now, lastNew, s.Status, announced?.At, adaptive);
            result[s.Id] = new ReleaseOutlookDto(
                cadence.State, cadence.ReleaseDays, cadence.Interval, cadence.Spread,
                cadence.LastRelease, cadence.WindowStart, cadence.WindowEnd, cadence.Confidence,
                cadence.Hits, cadence.Checked, announced?.At,
                announced is null ? null : sources.Find(announced.SourceName)?.DisplayName ?? announced.SourceName,
                refreshable.Contains(s.Id), plan.Tier, s.LastCheckAt, s.NextCheckAt);
        }
        return result;
    }
}
