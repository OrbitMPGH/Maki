using System.Globalization;
using System.Text.Json;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

/// <summary>
/// Aggregates the append-only StatsEvents log into one window of reading activity. Feeds the
/// Stats page's Overview tab. Rewind counts the same events one by one, in <see cref="RewindService"/>.
/// <para>
/// On-demand and in-memory by design: a heavy year is low tens of thousands of tiny rows (one
/// indexed range query), SQLite's date functions don't translate timezone shifts, and the
/// genre/tag step needs an in-memory join against Series' JSON list columns anyway.
/// </para>
/// </summary>
public class ActivityStatsService(
    MakiDbContext db, IAppSettings appSettings, IUserSettingsStore userSettings,
    ICurrentUser currentUser, IMemoryCache? cache = null)
{
    internal const int TimelineDayBucketMaxDays = 62;

    /// <summary>
    /// How long one window's answer is reused. The key carries every input that can move it (see
    /// <see cref="FreshnessAsync"/>), so this only bounds how long an idle entry holds memory.
    /// </summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Events for one reader: their own, plus the library-wide ones that belong to nobody.
    /// <para>
    /// Filters are ignored and the predicate written out rather than leaning on the global
    /// <c>StatsEvent</c> filter, because an admin may be looking at somebody else's year and the
    /// ambient scope is still their own. Mirrors <see cref="UserMetricsService"/>.
    /// </para>
    /// </summary>
    private IQueryable<StatsEvent> EventsFor(int userId) =>
        db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.UserId == null || e.UserId == userId);

    /// <summary>
    /// Same resolution as <see cref="StatsInsightsService.GetAsync"/>: the reader's stored zone
    /// when they have one (correct across DST), else a fixed offset built from the browser's
    /// current one.
    /// </summary>
    private async Task<TimeZoneInfo> ResolveZoneAsync(int userId, int utcOffsetMinutes, CancellationToken ct) =>
        await UserTimeZone.TryResolveAsync(userSettings, userId, ct) ?? StatsInsightsService.FixedOffset(utcOffsetMinutes);

    /// <summary>
    /// No real-world zone shifts a timestamp across a year boundary by more than this; used to keep
    /// the boundary checks in <see cref="YearsAsync"/> to a handful of rows either side of Jan 1
    /// rather than a full-table scan.
    /// </summary>
    private static readonly TimeSpan MaxZoneShift = TimeSpan.FromHours(14);

    /// <param name="utcOffsetMinutes">JS getTimezoneOffset() semantics, used only when the reader
    /// has no stored time zone.</param>
    /// <remarks>
    /// Distinct UTC years come straight out of SQL (translated to <c>strftime('%Y', ...)</c>), which
    /// is exact for every event except one within <see cref="MaxZoneShift"/> of a year boundary, the
    /// only place a zone conversion can move a timestamp into the neighboring year. Those few rows,
    /// and only those, are pulled into memory and converted for real.
    /// </remarks>
    public async Task<List<int>> YearsAsync(int userId, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ResolveZoneAsync(userId, utcOffsetMinutes, ct);
        if (!currentUser.AllRootFolders)
        {
            // Only what the visibility check and the year need: no titles, and a payload only where
            // HideUnseenFoldersAsync reads one, a removal's snapshot of its root folder.
            var all = await EventsFor(userId)
                .Select(e => new YearEventRow(
                    e.Type,
                    e.UserId,
                    e.SeriesId,
                    e.UserId == null && e.SeriesId == null ? e.SeriesKey : null,
                    e.Timestamp,
                    e.Type == StatsEventType.SeriesRemoved ? e.PayloadJson : null))
                .ToListAsync(ct);
            var ids = all.Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).Distinct().ToList();
            var visibleIds = (await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => s.Id)
                .ToListAsync(ct)).ToHashSet();
            var visible = await HideUnseenFoldersAsync(all, visibleIds, ct);
            return visible
                .Select(e => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc), zone).Year)
                .Distinct()
                .OrderByDescending(y => y)
                .ToList();
        }

        var utcYears = await EventsFor(userId).Select(e => e.Timestamp.Year).Distinct().ToListAsync(ct);

        var years = new HashSet<int>();
        var checkedBoundaries = new HashSet<DateTime>();

        int LocalYear(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).Year;

        async Task CheckBoundaryAsync(DateTime boundaryUtc)
        {
            if (!checkedBoundaries.Add(boundaryUtc))
            {
                return;
            }

            var windowStart = boundaryUtc - MaxZoneShift;
            var windowEnd = boundaryUtc + MaxZoneShift;
            var nearBoundary = EventsFor(userId).Where(e => e.Timestamp >= windowStart && e.Timestamp < windowEnd);
            if (!await nearBoundary.AnyAsync(ct))
            {
                return;
            }

            var timestamps = await nearBoundary.Select(e => e.Timestamp).ToListAsync(ct);
            foreach (var t in timestamps)
            {
                years.Add(LocalYear(t));
            }
        }

        foreach (var y in utcYears)
        {
            var yearStart = new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var yearEnd = new DateTime(y + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            // Any event far enough from both boundaries can't have shifted out of this UTC year, so
            // its presence alone guarantees the year survives locally.
            var hasDeepEvent = await EventsFor(userId).AnyAsync(
                e => e.Timestamp >= yearStart + MaxZoneShift && e.Timestamp < yearEnd - MaxZoneShift, ct);
            if (hasDeepEvent)
            {
                years.Add(y);
            }

            await CheckBoundaryAsync(yearStart);
            await CheckBoundaryAsync(yearEnd);
        }

        return years.OrderByDescending(y => y).ToList();
    }

    /// <param name="userId">Whose year this is. Callers must have resolved it through
    /// <see cref="UserViewResolver"/> — this service does no permission checking of its own.</param>
    /// <param name="utcOffsetMinutes">JS getTimezoneOffset() semantics, used only when the reader
    /// has no stored time zone.</param>
    public async Task<ActivityStatsDto> StatsAsync(
        int userId, DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ResolveZoneAsync(userId, utcOffsetMinutes, ct);
        if (cache is null)
        {
            return await ComputeAsync(userId, from, to, zone, ct);
        }

        // The caller's own access is in the key: the series join and the removed-series check answer
        // differently for a caller limited to some root folders.
        var access = ReadingBehaviourService.AccessKey(currentUser.AllRootFolders, currentUser.RootFolderIds);
        var freshness = await FreshnessAsync(userId, ct);
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{access}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}:{zone.Id}:{zone.BaseUtcOffset.Ticks}:{StatsEventService.VisibilityVersion}:{freshness}");
        // One small slot per caller and reader, so the memory held is a few windows per pair no
        // matter how many windows or versions are asked for.
        var slot = cache.GetOrCreate(
            string.Create(CultureInfo.InvariantCulture, $"activity:{currentUser.UserId}:{userId}"),
            entry =>
            {
                entry.SlidingExpiration = CacheFor;
                return new RecentAnswers<ActivityStatsDto>(WindowsPerReader);
            })!;
        if (slot.TryGet(key) is { } hit)
        {
            return hit;
        }

        var dto = await ComputeAsync(userId, from, to, zone, ct);
        slot.Put(key, dto);
        return dto;
    }

    /// <summary>The Overview asks for one window at a time, plus a comparison.</summary>
    private const int WindowsPerReader = 4;

    /// <summary>The last few answers, newest first; anything older is dropped.</summary>
    private sealed class RecentAnswers<T>(int capacity) where T : class
    {
        private readonly LinkedList<(string Key, T Value, DateTime At)> _items = [];

        public T? TryGet(string key)
        {
            lock (_items)
            {
                for (var node = _items.First; node is not null; node = node.Next)
                {
                    if (node.Value.Key == key && DateTime.UtcNow - node.Value.At < CacheFor)
                    {
                        _items.Remove(node);
                        _items.AddFirst(node);
                        return node.Value.Value;
                    }
                }

                return null;
            }
        }

        public void Put(string key, T value)
        {
            lock (_items)
            {
                for (var node = _items.First; node is not null; node = node.Next)
                {
                    if (node.Value.Key == key)
                    {
                        _items.Remove(node);
                        break;
                    }
                }

                _items.AddFirst((key, value, DateTime.UtcNow));
                while (_items.Count > capacity)
                {
                    _items.RemoveLast();
                }
            }
        }
    }

    /// <summary>
    /// Moves whenever anything the answer reads changes: the reader's and the library's events and
    /// the reader's progress (count and newest, so a delete moves it too), their reading statuses and
    /// tracker marks, which series are fully incognito, which folder each series is in (for a caller
    /// limited to some folders), and whether Kavita is set up. The zone and
    /// <see cref="StatsEventService.VisibilityVersion"/> are in the key beside it.
    /// </summary>
    private async Task<string> FreshnessAsync(int userId, CancellationToken ct)
    {
        var kavita = !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                     !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct));

        var conn = db.Database.GetDbConnection();
        var openedHere = conn.State != System.Data.ConnectionState.Open;
        if (openedHere)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM Series WHERE Incognito = @full),
                    (SELECT COALESCE(SUM(Id), 0) FROM Series WHERE Incognito = @full),
                    (SELECT COUNT(*) FROM StatsEvents WHERE UserId IS NULL OR UserId = @uid),
                    (SELECT COALESCE(MAX(Id), 0) FROM StatsEvents WHERE UserId IS NULL OR UserId = @uid),
                    (SELECT COUNT(*) FROM ChapterProgress WHERE UserId = @uid),
                    (SELECT COALESCE(MAX(UpdatedAt), '') FROM ChapterProgress WHERE UserId = @uid),
                    (SELECT COALESCE(SUM(PageIndex + PageCount), 0) FROM ChapterProgress WHERE UserId = @uid),
                    CASE WHEN @allFolders = 1 THEN 0 ELSE (SELECT COALESCE(SUM(Id * RootFolderId), 0) FROM Series) END,
                    (SELECT COUNT(*) FROM UserSeriesStates WHERE UserId = @uid),
                    (SELECT COALESCE(MAX(StatusChangedAt), '') FROM UserSeriesStates WHERE UserId = @uid),
                    (SELECT COUNT(*) FROM ReadingStates WHERE UserId = @uid),
                    (SELECT COALESCE(MAX(LastProgressAt), '') FROM ReadingStates WHERE UserId = @uid),
                    (SELECT COALESCE(MAX(MaxChapter), 0.0) FROM ReadingStates WHERE UserId = @uid)
                """;
            var pFull = cmd.CreateParameter();
            pFull.ParameterName = "@full";
            pFull.Value = (int)IncognitoMode.Full;
            cmd.Parameters.Add(pFull);

            var pUid = cmd.CreateParameter();
            pUid.ParameterName = "@uid";
            pUid.Value = userId;
            cmd.Parameters.Add(pUid);

            var pFolders = cmd.CreateParameter();
            pFolders.ParameterName = "@allFolders";
            pFolders.Value = currentUser.AllRootFolders ? 1 : 0;
            cmd.Parameters.Add(pFolders);

            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SingleRow, ct);
            if (!await reader.ReadAsync(ct))
            {
                return kavita.ToString();
            }

            return string.Create(CultureInfo.InvariantCulture,
                $"{kavita}:{reader.GetInt64(0)}:{reader.GetInt64(1)}:{reader.GetInt64(2)}:{reader.GetInt64(3)}:{reader.GetInt64(4)}:{reader.GetString(5)}:{reader.GetInt64(6)}:{reader.GetInt64(7)}:{reader.GetInt64(8)}:{reader.GetString(9)}:{reader.GetInt64(10)}:{reader.GetString(11)}:{reader.GetDouble(12)}");
        }
        finally
        {
            if (openedHere)
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private async Task<ActivityStatsDto> ComputeAsync(
        int userId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {

        // [from, to] are inclusive local dates; convert the window edges to UTC.
        var utcStart = StatsInsightsService.ToUtc(from.ToDateTime(TimeOnly.MinValue), zone);
        var utcEnd = StatsInsightsService.ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);

        var includeLiveReadPayloads = !currentUser.AllRootFolders;
        var events = await EventsFor(userId)
            .Where(e => e.Timestamp >= utcStart && e.Timestamp < utcEnd)
            .Select(e => new StatsEventRow(
                e.Type,
                e.UserId,
                e.SeriesId,
                e.SeriesKey,
                e.KavitaSeriesId,
                e.SeriesTitle,
                e.Value,
                e.Timestamp,
                e.Type == StatsEventType.SeriesRemoved
                    || e.Type == StatsEventType.SeriesAdded
                    || e.Type == StatsEventType.SeriesFinished
                    || ((e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead)
                        && (e.SeriesId == null || includeLiveReadPayloads))
                    ? e.PayloadJson
                    : null))
            .ToListAsync(ct);

        DateTime Local(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        // Loaded up front because every list below wants a cover for it. One query either way —
        // the projection just carries three columns instead of two.
        var seriesIds = events.Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).Distinct().ToList();
        // Query filter left ON deliberately: this is the one join that reaches live library rows,
        // and a series in a root folder the caller cannot see should not hand back its cover or
        // its genres. Events keep their denormalized title either way.
        var seriesMeta = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Genres, s.Tags, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);

        events = await HideUnseenFoldersAsync(events, seriesMeta.Keys.ToHashSet(), ct);

        // Null for a removed series, which keeps its denormalized title but not its cover file.
        string? Cover(int? seriesId) =>
            seriesId is int sid && seriesMeta.TryGetValue(sid, out var meta)
                ? SeriesDto.CoverUrlFor(sid, meta.CoverPath, meta.LastMetadataRefresh)
                : null;

        // How one series' events find each other. SeriesKey first: it is the only identity a hard
        // delete cannot sever, so a series removed and added back aggregates as one entry instead
        // of an orphaned half and a live half. The rest are fallbacks for rows written before the
        // key existed and never repaired.
        static string GroupKey(StatsEventRow e) =>
            e.SeriesKey
            ?? (e.SeriesId is int sid ? $"s{sid}"
                : e.KavitaSeriesId is int kid ? $"k{kid}"
                : e.SeriesTitle);

        // Pick the identity to show for a group. The newest event that still resolves to a live
        // series wins, so a group spanning a delete and a re-add gets the current row's cover and
        // link rather than the orphaned half's nothing. Falls back to the newest event's title for
        // a series that is still gone.
        T Identify<T>(IEnumerable<StatsEventRow> group, Func<int?, string, string?, T> build)
        {
            var ordered = group.OrderBy(e => e.Timestamp).ToList();
            var live = ordered.LastOrDefault(e => e.SeriesId is int id && seriesMeta.ContainsKey(id))
                       ?? ordered.LastOrDefault(e => e.SeriesId != null);
            var named = live ?? ordered[^1];
            return build(named.SeriesId, named.SeriesTitle, Cover(named.SeriesId));
        }

        // ---- totals ----
        int Sum(StatsEventType t) => events.Where(e => e.Type == t).Sum(e => e.Value);
        int Count(StatsEventType t) => events.Count(e => e.Type == t);

        var daysActive = events
            .Where(e => e.Value > 0 && e.Type is StatsEventType.ChaptersRead or StatsEventType.VolumesRead or StatsEventType.ReadingTime)
            .Select(e => Local(e.Timestamp).Date)
            .Distinct()
            .Count();

        // ---- timeline ----
        var useDayBuckets = to.DayNumber - from.DayNumber + 1 <= TimelineDayBucketMaxDays;
        string Bucket(DateTime utc)
        {
            var local = Local(utc);
            return useDayBuckets ? local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : local.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        var timeline = events
            .Where(e => e.Type is StatsEventType.ChaptersRead or StatsEventType.ChapterDownloaded
                or StatsEventType.SeriesAdded or StatsEventType.ReadingTime)
            .GroupBy(e => Bucket(e.Timestamp))
            .OrderBy(g => g.Key)
            .Select(g => new ActivityTimelinePointDto(
                g.Key,
                g.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.ChapterDownloaded).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.SeriesAdded).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value)))
            .ToList();

        // ---- most/least read ----
        var readEvents = events
            .Where(e => e.Type is StatsEventType.ChaptersRead or StatsEventType.VolumesRead)
            .ToList();
        var secondsOf = events
            .Where(e => e.Type == StatsEventType.ReadingTime)
            .GroupBy(GroupKey)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Value));
        var countOf = readEvents.GroupBy(GroupKey).ToDictionary(g => g.Key, g => g.Sum(e => e.Value));
        var perSeries = readEvents
            .GroupBy(GroupKey)
            .Select(g => Identify(g, (id, title, cover) =>
                new ActivitySeriesStatDto(id, title, countOf[g.Key], cover, secondsOf.GetValueOrDefault(g.Key))))
            .ToList();
        var topRead = perSeries.OrderByDescending(s => s.Count).ThenBy(s => s.Title).Take(10).ToList();

        // ---- where the time went ----
        // Deliberately not folded into perSeries: these events carry seconds rather than a count
        // of chapters, and summing the two together would report a series as read 4,000 times.
        var topByTime = events
            .Where(e => e.Type == StatsEventType.ReadingTime)
            .GroupBy(GroupKey)
            .Select(g => Identify(g, (id, title, cover) =>
                new ActivitySeriesTimeDto(id, title, secondsOf[g.Key], cover, countOf.GetValueOrDefault(g.Key))))
            .OrderByDescending(s => s.Seconds).ThenBy(s => s.Title)
            .Take(10)
            .ToList();

        var topKeys = topRead.Select(s => (s.SeriesId, s.Title)).ToHashSet();
        var leastRead = perSeries
            .Where(s => s.Count >= 1 && !topKeys.Contains((s.SeriesId, s.Title)))
            .OrderBy(s => s.Count).ThenBy(s => s.Title)
            .Take(5)
            .ToList();

        // ---- favorite genres/tags ----
        // Weight = chapters/volumes read per series; when nothing was read in the window
        // (no Kavita), fall back to series added. Removed series contribute via their
        // snapshot payload.
        var genreWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddWeights(int? seriesId, string? payloadJson, int weight)
        {
            List<string>? genres = null, tags = null;
            if (seriesId is int sid && seriesMeta.TryGetValue(sid, out var meta))
            {
                (genres, tags) = (meta.Genres, meta.Tags);
            }
            else if (payloadJson is not null)
            {
                var snap = ParseSnapshot(payloadJson);
                (genres, tags) = (snap?.Genres, snap?.Tags);
            }

            foreach (var g in genres ?? [])
            {
                genreWeights[g] = genreWeights.GetValueOrDefault(g) + weight;
            }

            foreach (var t in tags ?? [])
            {
                tagWeights[t] = tagWeights.GetValueOrDefault(t) + weight;
            }
        }

        var weightSource = readEvents.Count > 0
            ? readEvents
            : events.Where(e => e.Type is StatsEventType.SeriesAdded or StatsEventType.SeriesRemoved).ToList();
        foreach (var e in weightSource)
        {
            AddWeights(e.SeriesId, e.PayloadJson, e.Value);
        }

        static List<ActivityWeightedNameDto> Top(Dictionary<string, int> weights) => weights
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
            .Take(10)
            .Select(kv => new ActivityWeightedNameDto(kv.Key, kv.Value))
            .ToList();

        // ---- event lists ----
        List<ActivitySeriesEventDto> EventList(StatsEventType type) => events
            .Where(e => e.Type == type)
            .OrderByDescending(e => e.Timestamp)
            .Select(e =>
            {
                var snapshot = ParseSnapshot(e.PayloadJson);
                var providerId = snapshot?.ProviderId
                    ?? (e.SeriesKey?.StartsWith("mb:", StringComparison.Ordinal) == true
                        ? e.SeriesKey[3..]
                        : null);
                return new ActivitySeriesEventDto(
                    e.SeriesId, e.SeriesTitle, Local(e.Timestamp),
                    Cover(e.SeriesId) ?? snapshot?.CoverUrl, providerId);
            })
            .ToList();

        // ---- dropped (the reader's own status; a read moves the series back to Reading and off this list) ----
        // The Series join keeps its filters on: a series in a root folder the caller can't see stays out.
        // Two queries: IgnoreQueryFilters reaches every table in a query, and the series read must
        // keep its filter so a series in a folder the caller cannot see stays out.
        var dropRows = await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.Status == ReadingStatus.Dropped &&
                        s.StatusChangedAt >= utcStart && s.StatusChangedAt < utcEnd)
            .Select(s => new { s.SeriesId, DroppedAt = s.StatusChangedAt!.Value })
            .ToListAsync(ct);
        var dropSeriesIds = dropRows.Select(d => d.SeriesId).Distinct().ToList();
        var dropSeries = dropSeriesIds.Count == 0
            ? []
            : await db.Series.AsNoTracking()
                .Where(x => dropSeriesIds.Contains(x.Id) && x.Incognito != IncognitoMode.Full)
                .Select(x => new { x.Id, x.Title, x.CoverPath, x.LastMetadataRefresh })
                .ToDictionaryAsync(x => x.Id, ct);
        var droppedStates = dropRows
            .Where(d => dropSeries.ContainsKey(d.SeriesId))
            .Select(d =>
            {
                var x = dropSeries[d.SeriesId];
                return new { d.SeriesId, x.Title, d.DroppedAt, x.CoverPath, x.LastMetadataRefresh };
            })
            .ToList();
        var droppedIds = droppedStates.Select(d => d.SeriesId).ToList();
        var droppedMarks = droppedIds.Count == 0
            ? []
            : (await db.ReadingStates.AsNoTracking().IgnoreQueryFilters()
                .Where(r => r.UserId == userId && r.SeriesId != null && droppedIds.Contains(r.SeriesId.Value))
                .Select(r => new { SeriesId = r.SeriesId!.Value, r.MaxChapter, r.LastProgressAt })
                .ToListAsync(ct))
            .GroupBy(r => r.SeriesId)
            .ToDictionary(g => g.Key, g => (MaxChapter: g.Max(r => r.MaxChapter), LastProgressAt: g.Max(r => r.LastProgressAt)));

        var dropped = droppedStates
            .OrderBy(d => d.DroppedAt)
            .Select(d =>
            {
                var mark = droppedMarks.GetValueOrDefault(d.SeriesId);
                return new ActivityDroppedSeriesDto(
                    d.SeriesId, d.Title,
                    Local(mark.LastProgressAt == default ? d.DroppedAt : mark.LastProgressAt),
                    mark.MaxChapter,
                    Cover(d.SeriesId) ?? SeriesDto.CoverUrlFor(d.SeriesId, d.CoverPath, d.LastMetadataRefresh),
                    Local(d.DroppedAt));
            })
            .ToList();

        // Reading is tracked from Kavita OR from the built-in reader. Gating this on Kavita
        // alone would hide the reads section from a reader-only user who is generating
        // ChaptersRead events right now.
        var readTrackingAvailable =
            (!string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
             !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct))) ||
            await db.ReadingStates.AsNoTracking().IgnoreQueryFilters()
                .AnyAsync(r => r.UserId == userId, ct);

        var (pagesRead, seriesStarted) = await PagesAndStartsAsync(userId, utcStart, utcEnd, ct);

        return new ActivityStatsDto(
            from, to, readTrackingAvailable,
            new ActivityTotalsDto(
                Sum(StatsEventType.ChaptersRead),
                Sum(StatsEventType.VolumesRead),
                Sum(StatsEventType.ChapterDownloaded),
                Count(StatsEventType.SeriesAdded),
                Count(StatsEventType.SeriesRemoved),
                Count(StatsEventType.SeriesFinished),
                dropped.Count,
                Sum(StatsEventType.ReadingTime),
                daysActive,
                pagesRead,
                seriesStarted),
            timeline,
            topRead,
            leastRead,
            Top(genreWeights),
            Top(tagWeights),
            EventList(StatsEventType.SeriesFinished),
            EventList(StatsEventType.SeriesAdded),
            EventList(StatsEventType.SeriesRemoved),
            dropped,
            topByTime);
    }

    /// <summary>
    /// Pages and series starts come off <c>ChapterProgress</c> rather than the event log, which has
    /// no page numbers. This query excludes Full incognito along with anything outside the caller's
    /// root folders. Imports (<c>PageCount == 0</c>) and watched marks are not reading.
    /// </summary>
    private async Task<(int PagesRead, int SeriesStarted)> PagesAndStartsAsync(
        int userId, DateTime utcStart, DateTime utcEnd, CancellationToken ct)
    {
        var visible = (await db.Series.AsNoTracking()
                .Where(s => s.Incognito != IncognitoMode.Full)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var own = db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.UserId == userId && !p.Watched && p.PageCount > 0);

        // Windowed on UpdatedAt, so re-reading an old chapter moves its pages into the current window.
        var pageRows = await own
            .Where(p => p.UnreadAt == null && p.ReadSeconds > 0
                && p.UpdatedAt >= utcStart && p.UpdatedAt < utcEnd)
            .Select(p => new { p.SeriesId, p.Completed, p.PageCount, p.PageIndex })
            .ToListAsync(ct);
        var pages = pageRows
            .Where(p => visible.Contains(p.SeriesId))
            .Sum(p => p.Completed ? p.PageCount : Math.Min(p.PageIndex + 1, p.PageCount));

        var firstReads = await own
            .Where(p => !p.BulkMarked)
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, First = g.Min(p => p.StartedAt) })
            .ToListAsync(ct);
        var started = firstReads.Count(f =>
            f.First >= utcStart && f.First < utcEnd && visible.Contains(f.SeriesId));

        return (pages, started);
    }

    internal static RemovedSeriesSnapshot? ParseSnapshot(string? payloadJson)
    {
        if (payloadJson is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RemovedSeriesSnapshot>(payloadJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The genres a removed series left behind in its snapshot, for <see cref="RewindService"/>.</summary>
    internal static IReadOnlyList<string> SnapshotGenres(string? payloadJson) => ParseSnapshot(payloadJson)?.Genres ?? [];

    private interface IFolderFilterableEvent
    {
        StatsEventType Type { get; }
        int? UserId { get; }
        int? SeriesId { get; }
        string? SeriesKey { get; }
        string? PayloadJson { get; }
    }

    private sealed record YearEventRow(
        StatsEventType Type,
        int? UserId,
        int? SeriesId,
        string? SeriesKey,
        DateTime Timestamp,
        string? PayloadJson) : IFolderFilterableEvent;

    private sealed record StatsEventRow(
        StatsEventType Type,
        int? UserId,
        int? SeriesId,
        string? SeriesKey,
        int? KavitaSeriesId,
        string SeriesTitle,
        int Value,
        DateTime Timestamp,
        string? PayloadJson) : IFolderFilterableEvent;

    /// <summary>
    /// Library events carry no user, so the query would otherwise hand every one of them to a caller
    /// restricted to some root folders. A live series is kept only when the caller can see it; a
    /// removed one has lost its row, so its root folder comes off the removal snapshot, found by the
    /// durable series key. A legacy snapshot with no folder recorded stays visible, as in
    /// <see cref="StatsInsightsService"/>.
    /// </summary>
    private async Task<List<T>> HideUnseenFoldersAsync<T>(
        List<T> events, HashSet<int> visibleSeriesIds, CancellationToken ct)
        where T : IFolderFilterableEvent
    {
        if (currentUser.AllRootFolders)
        {
            return events;
        }

        var orphanKeys = events
            .Where(e => e.UserId == null && e.SeriesId == null && e.SeriesKey != null)
            .Select(e => e.SeriesKey!)
            .Distinct()
            .ToList();
        var folderByKey = new Dictionary<string, int>();
        if (orphanKeys.Count > 0)
        {
            var removals = await db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
                .Where(e => e.Type == StatsEventType.SeriesRemoved && e.SeriesKey != null &&
                            orphanKeys.Contains(e.SeriesKey) && e.PayloadJson != null)
                .OrderBy(e => e.Timestamp)
                .Select(e => new { e.SeriesKey, e.PayloadJson })
                .ToListAsync(ct);
            foreach (var r in removals)
            {
                if (ParseSnapshot(r.PayloadJson)?.RootFolderId is int folder)
                {
                    folderByKey[r.SeriesKey!] = folder;
                }
            }
        }

        return events.Where(e =>
        {
            if (e.UserId != null)
            {
                return true;
            }

            if (e.SeriesId is int id)
            {
                return visibleSeriesIds.Contains(id);
            }

            var folder = e.Type == StatsEventType.SeriesRemoved ? ParseSnapshot(e.PayloadJson)?.RootFolderId : null;
            if (folder is null && e.SeriesKey != null && folderByKey.TryGetValue(e.SeriesKey, out var byKey))
            {
                folder = byKey;
            }

            return folder is not int f || currentUser.RootFolderIds.Contains(f);
        }).ToList();
    }

    internal sealed record RemovedSeriesSnapshot(
        [property: System.Text.Json.Serialization.JsonPropertyName("genres")] List<string>? Genres,
        [property: System.Text.Json.Serialization.JsonPropertyName("tags")] List<string>? Tags,
        [property: System.Text.Json.Serialization.JsonPropertyName("providerId")] string? ProviderId,
        [property: System.Text.Json.Serialization.JsonPropertyName("coverUrl")] string? CoverUrl,
        [property: System.Text.Json.Serialization.JsonPropertyName("rootFolderId")] int? RootFolderId = null);
}
