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
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

/// <summary>Slim series projection carrying only what the upcoming list and display title need.</summary>
public sealed record UpcomingSeriesInfo(
    int Id,
    string Title,
    string? OriginalTitle,
    List<LocalizedTitle> AltTitles,
    string? CoverPath,
    DateTime? LastMetadataRefresh,
    SeriesStatus Status,
    DateTime? LastCheckAt,
    DateTime? NextCheckAt);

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
    MangaBakaLocalStore? dump = null,
    IMemoryCache? cache = null)
{
    /// <summary>How many release days <see cref="WithReleasesAsync"/> gives: half a year of a weekly series.</summary>
    public const int MaxReleaseDays = 24;

    private static readonly TimeSpan UpcomingCacheTtl = TimeSpan.FromMinutes(2);

    private static long _version;

    internal static long CurrentVersion => Volatile.Read(ref _version);

    internal Func<long>? VersionSource { get; init; }

    /// <summary>Invalidates cached upcoming lists after chapter syncs, refreshes, archives, or mapping changes.</summary>
    public static void Invalidate() => Interlocked.Increment(ref _version);

    private sealed record CachedUpcoming(
        long Version, string DisabledKey, bool Adaptive, List<(UpcomingSeriesInfo Series, ReleaseOutlookDto Outlook)> Items);

    private readonly record struct SeriesTimingRow(
        int Id, SeriesStatus Status, DateTime? LastCheckAt, DateTime? NextCheckAt, int? MangaBakaId);

    private readonly record struct AnnouncementRow(int SeriesId, string SourceName, DateTime At);

    public async Task<ReleaseOutlookDto?> ForSeriesAsync(int seriesId, CancellationToken ct) =>
        (await SingleAsync(seriesId, ct))?.Outlook;

    private async Task<(SeriesTimingRow Series, List<ChapterSighting> Sightings, ReleaseOutlookDto Outlook)?> SingleAsync(
        int seriesId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new SeriesTimingRow(s.Id, s.Status, s.LastCheckAt, s.NextCheckAt, s.MangaBakaId))
            .FirstOrDefaultAsync(ct);
        if (series.Id == 0)
        {
            return null;
        }

        return await SingleForTimingRowAsync(series, ct);
    }

    internal async Task<ReleaseOutlookDto> ForKnownSeriesAsync(Series series, CancellationToken ct) =>
        (await SingleForTimingRowAsync(
            new SeriesTimingRow(series.Id, series.Status, series.LastCheckAt, series.NextCheckAt, series.MangaBakaId), ct)).Outlook;

    internal async Task<ReleaseOutlookDto> ForKnownSeriesWithReleasesAsync(Series series, CancellationToken ct)
    {
        var (row, sightings, outlook) = await SingleForTimingRowAsync(
            new SeriesTimingRow(series.Id, series.Status, series.LastCheckAt, series.NextCheckAt, series.MangaBakaId), ct);
        return await AttachReleasesAsync(row, sightings, outlook, ct);
    }

    private async Task<(SeriesTimingRow Series, List<ChapterSighting> Sightings, ReleaseOutlookDto Outlook)> SingleForTimingRowAsync(
        SeriesTimingRow series, CancellationToken ct)
    {
        var disabled = await availability.DisabledAsync(ct);
        var refreshing = await RefreshMonitoredSeriesJob.Refreshable(db, disabled).AnyAsync(s => s.Id == series.Id, ct);
        var sightings = await ReleaseSightings.ForSeriesAsync(db, sources, [series.Id], ct);
        var seen = sightings.GetValueOrDefault(series.Id) ?? [];
        var outlook = await BuildFromPreloadedAsync(series, seen, refreshing, disabled, ct);
        return (series, seen, outlook);
    }

    /// <summary><see cref="ForSeriesAsync"/> plus what the series page draws: the release days, and the year a finished series ended.</summary>
    public async Task<ReleaseOutlookDto?> WithReleasesAsync(int seriesId, CancellationToken ct)
    {
        if (await SingleAsync(seriesId, ct) is not var (series, sightings, outlook))
        {
            return null;
        }

        return await AttachReleasesAsync(series, sightings, outlook, ct);
    }

    private async Task<ReleaseOutlookDto> AttachReleasesAsync(
        SeriesTimingRow series, List<ChapterSighting> sightings, ReleaseOutlookDto outlook, CancellationToken ct) =>
        outlook with
        {
            Releases = await ReleaseDaysAsync(sightings, ct),
            EndYear = series is { Status: SeriesStatus.Completed, MangaBakaId: { } id } && dump is not null
                ? await dump.GetEndYearAsync(id, ct)
                : null,
        };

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
    public async Task<List<(UpcomingSeriesInfo Series, ReleaseOutlookDto Outlook)>> UpcomingAsync(CancellationToken ct)
    {
        var disabled = await availability.DisabledAsync(ct);
        var adaptive = await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";
        if (cache is not null)
        {
            var version = VersionSource?.Invoke() ?? Volatile.Read(ref _version);
            var disabledKey = disabled.Count == 0
                ? string.Empty
                : string.Join('\0', disabled.Order(StringComparer.Ordinal));
            var cacheKey = ("releaseoutlook:upcoming", await ScopeCacheKeyAsync(ct));
            if (cache.TryGetValue(cacheKey, out CachedUpcoming? cached) &&
                cached is not null &&
                cached.Version == version &&
                cached.Adaptive == adaptive &&
                string.Equals(cached.DisabledKey, disabledKey, StringComparison.Ordinal))
            {
                return cached.Items;
            }

            var computed = await ComputeUpcomingAsync(disabled, adaptive, ct);
            var currentVersion = VersionSource?.Invoke() ?? Volatile.Read(ref _version);
            if (currentVersion == version)
            {
                cache.Set(cacheKey, new CachedUpcoming(version, disabledKey, adaptive, computed), new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = UpcomingCacheTtl
                });
            }
            return computed;
        }

        return await ComputeUpcomingAsync(disabled, adaptive, ct);
    }

    private async Task<string> ScopeCacheKeyAsync(CancellationToken ct)
    {
        if (db.Scope.Unrestricted || db.Scope.AllRootFolders)
        {
            return "-1";
        }

        if (db.Scope.RootFolderIds is { } folders)
        {
            return string.Join(",", folders.Order());
        }

        var granted = await db.UserRootFolders.AsNoTracking().IgnoreQueryFilters()
            .Where(g => g.UserId == db.Scope.UserId)
            .Select(g => g.RootFolderId)
            .OrderBy(id => id)
            .ToListAsync(ct);
        return string.Join(",", granted);
    }

    private async Task<List<(UpcomingSeriesInfo Series, ReleaseOutlookDto Outlook)>> ComputeUpcomingAsync(
        List<string> disabled, bool adaptive, CancellationToken ct)
    {
        var ids = await RefreshMonitoredSeriesJob.RefreshableSeriesIdsAsync(db, disabled, ct);
        if (ids.Count == 0)
        {
            return [];
        }

        var series = await db.Series.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new UpcomingSeriesInfo(
                s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath,
                s.LastMetadataRefresh, s.Status, s.LastCheckAt, s.NextCheckAt))
            .ToListAsync(ct);
        if (series.Count == 0)
        {
            return [];
        }

        var timings = new List<SeriesTimingRow>(series.Count);
        foreach (var s in series)
        {
            timings.Add(new SeriesTimingRow(s.Id, s.Status, s.LastCheckAt, s.NextCheckAt, null));
        }

        var outlooks = await BuildAsync(timings, ids.ToHashSet(), disabled, ct, adaptive);

        var upcoming = new List<(UpcomingSeriesInfo Series, ReleaseOutlookDto Outlook)>();
        foreach (var s in series)
        {
            var outlook = outlooks[s.Id];
            if (ExpectsMore(outlook))
            {
                upcoming.Add((s, outlook));
            }
        }

        upcoming.Sort(static (a, b) =>
        {
            var cmp = Nullable.Compare(
                a.Outlook.AnnouncedAt ?? a.Outlook.WindowStart,
                b.Outlook.AnnouncedAt ?? b.Outlook.WindowStart);
            return cmp != 0 ? cmp : a.Series.Id.CompareTo(b.Series.Id);
        });
        return upcoming;
    }

    /// <summary>A next chapter is announced, or its window is open or recently closed.</summary>
    public static bool ExpectsMore(ReleaseOutlookDto? outlook) =>
        outlook is not null &&
        (outlook.AnnouncedAt is not null || outlook.State is CadenceState.Expected or CadenceState.Late);

    private async Task<ReleaseOutlookDto> BuildFromPreloadedAsync(
        SeriesTimingRow series, List<ChapterSighting> seen, bool refreshable,
        List<string> disabled, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var adaptive = await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";
        var announcements = await LoadAnnouncementsAsync([series.Id], disabled, now, ct);
        return BuildOne(series, seen, announcements, refreshable, now, adaptive);
    }

    private async Task<Dictionary<int, ReleaseOutlookDto>> BuildAsync(
        List<SeriesTimingRow> series, HashSet<int> refreshable, List<string> disabled, CancellationToken ct, bool? adaptiveOverride = null)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = new List<int>(series.Count);
        var byId = new Dictionary<int, SeriesTimingRow>(series.Count);
        foreach (var s in series)
        {
            ids.Add(s.Id);
            byId[s.Id] = s;
        }

        var adaptive = adaptiveOverride ?? await settings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";
        var announcements = await LoadAnnouncementsAsync(ids, disabled, now, ct);

        var result = new Dictionary<int, ReleaseOutlookDto>(series.Count);
        await foreach (var (seriesId, seen) in ReleaseSightings.StreamBySeriesAsync(db, sources, ids, ct))
        {
            if (!byId.TryGetValue(seriesId, out var s))
            {
                continue;
            }

            result[seriesId] = BuildOne(s, seen, announcements, refreshable.Contains(seriesId), now, adaptive);
        }

        foreach (var s in series)
        {
            if (!result.ContainsKey(s.Id))
            {
                result[s.Id] = BuildOne(s, [], announcements, refreshable.Contains(s.Id), now, adaptive);
            }
        }

        return result;
    }

    private async Task<Dictionary<int, AnnouncementRow>> LoadAnnouncementsAsync(
        List<int> ids, List<string> disabled, DateTime now, CancellationToken ct)
    {
        var disabledSet = disabled.Count == 0 ? null : new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);

        // The soonest announcement still worth showing, per series, among usable mappings.
        var announcementFloor = now - RefreshSchedule.AnnouncedWatch;
        var announcements = new Dictionary<int, AnnouncementRow>();
        await foreach (var m in db.SourceMappings.AsNoTracking()
            .Where(m => ids.Contains(m.SeriesId) && m.Enabled && m.AnnouncedNextReleaseAt != null && m.AnnouncedNextReleaseAt > announcementFloor)
            .Select(m => new AnnouncementRow(m.SeriesId, m.SourceName, m.AnnouncedNextReleaseAt!.Value))
            .AsAsyncEnumerable()
            .WithCancellation(ct))
        {
            if (disabledSet is not null && disabledSet.Contains(m.SourceName))
            {
                continue;
            }

            if (!announcements.TryGetValue(m.SeriesId, out var existing) || m.At < existing.At)
            {
                announcements[m.SeriesId] = m;
            }
        }

        return announcements;
    }

    private ReleaseOutlookDto BuildOne(
        SeriesTimingRow s,
        IReadOnlyList<ChapterSighting> seen,
        Dictionary<int, AnnouncementRow> announcements,
        bool refreshable,
        DateTime now,
        bool adaptive)
    {
        var trusted = seen.Count == 0 ? [] : ReleaseHistory.ReleaseTimes(seen, now);
        var cadence = ReleaseCadence.Estimate(trusted, now);
        var lastNew = ReleaseHistory.LastNewChapter(trusted, seen, now);

        AnnouncementRow? announced = announcements.TryGetValue(s.Id, out var found) ? found : null;
        // Already out: the chapter it announced has been seen, so the date is history.
        if (announced is { } ann && lastNew is { } latest && latest >= ann.At)
        {
            announced = null;
        }

        var plan = RefreshSchedule.Plan(s.LastCheckAt ?? now, lastNew, s.Status, announced?.At, adaptive);
        return new ReleaseOutlookDto(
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
            announced is { } a ? sources.Find(a.SourceName)?.DisplayName ?? a.SourceName : null,
            refreshable,
            plan.Tier,
            s.LastCheckAt,
            s.NextCheckAt);
    }
}
