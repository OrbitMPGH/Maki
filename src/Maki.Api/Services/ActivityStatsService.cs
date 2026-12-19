using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

// Aggregates StatsEvents in memory for one activity window (Overview & Rewind).
public class ActivityStatsService(
    MakiDbContext db, IAppSettings appSettings, IUserSettingsStore userSettings,
    ICurrentUser currentUser, IMemoryCache? cache = null)
{
    internal const int TimelineDayBucketMaxDays = 62;
    private const int WindowsPerReader = 4;
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxZoneShift = TimeSpan.FromHours(14);

    // Explicit user predicate with filters off so admins can inspect another reader's year.
    private IQueryable<StatsEvent> EventsFor(int userId) =>
        db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters().Where(e => e.UserId == null || e.UserId == userId);

    private async Task<TimeZoneInfo> ResolveZoneAsync(int userId, int utcOffsetMinutes, CancellationToken ct) =>
        await UserTimeZone.TryResolveAsync(userSettings, userId, ct) ?? StatsInsightsService.FixedOffset(utcOffsetMinutes);

    public async Task<List<int>> YearsAsync(int userId, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ResolveZoneAsync(userId, utcOffsetMinutes, ct);
        if (!currentUser.AllRootFolders)
        {
            var all = await EventsFor(userId)
                .Select(e => new YearEventRow(
                    e.Type, e.UserId, e.SeriesId,
                    e.UserId == null && e.SeriesId == null ? e.SeriesKey : null,
                    e.Timestamp, e.Type == StatsEventType.SeriesRemoved ? e.PayloadJson : null))
                .ToListAsync(ct);
            var ids = all.Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).Distinct().ToList();
            var visibleIds = (await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
            var visible = await HideUnseenFoldersAsync(all, visibleIds, ct);
            return visible
                .Select(e => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc), zone).Year)
                .Distinct().OrderByDescending(y => y).ToList();
        }

        var utcYears = await EventsFor(userId).Select(e => e.Timestamp.Year).Distinct().ToListAsync(ct);
        HashSet<int> years = [];
        HashSet<DateTime> checkedBoundaries = [];

        int LocalYear(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).Year;

        async Task CheckBoundaryAsync(DateTime boundaryUtc)
        {
            if (!checkedBoundaries.Add(boundaryUtc)) return;
            var windowStart = boundaryUtc - MaxZoneShift;
            var windowEnd = boundaryUtc + MaxZoneShift;
            var nearBoundary = EventsFor(userId).Where(e => e.Timestamp >= windowStart && e.Timestamp < windowEnd);
            if (!await nearBoundary.AnyAsync(ct)) return;
            foreach (var t in await nearBoundary.Select(e => e.Timestamp).ToListAsync(ct)) years.Add(LocalYear(t));
        }

        foreach (var y in utcYears)
        {
            var yearStart = new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var yearEnd = new DateTime(y + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (await EventsFor(userId).AnyAsync(e => e.Timestamp >= yearStart + MaxZoneShift && e.Timestamp < yearEnd - MaxZoneShift, ct))
                years.Add(y);
            await CheckBoundaryAsync(yearStart);
            await CheckBoundaryAsync(yearEnd);
        }

        return years.OrderByDescending(y => y).ToList();
    }

    public async Task<ActivityStatsDto> StatsAsync(
        int userId, DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ResolveZoneAsync(userId, utcOffsetMinutes, ct);
        if (cache is null) return await ComputeAsync(userId, from, to, zone, ct);

        var access = ReadingBehaviourService.AccessKey(currentUser.AllRootFolders, currentUser.RootFolderIds);
        var freshness = await FreshnessAsync(userId, ct);
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{access}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}:{zone.Id}:{zone.BaseUtcOffset.Ticks}:{StatsEventService.VisibilityVersion}:{freshness}");
        var slot = cache.GetOrCreate(
            string.Create(CultureInfo.InvariantCulture, $"activity:{currentUser.UserId}:{userId}"),
            entry => { entry.SlidingExpiration = CacheFor; return new RecentAnswers<ActivityStatsDto>(WindowsPerReader); })!;
        if (slot.TryGet(key) is { } hit) return hit;

        var dto = await ComputeAsync(userId, from, to, zone, ct);
        slot.Put(key, dto);
        return dto;
    }

    private sealed class RecentAnswers<T>(int capacity) where T : class
    {
        private readonly LinkedList<(string Key, T Value, DateTime At)> _items = [];

        public T? TryGet(string key)
        {
            lock (_items)
            {
                for (var node = _items.First; node is not null; node = node.Next)
                    if (node.Value.Key == key && DateTime.UtcNow - node.Value.At < CacheFor)
                    {
                        _items.Remove(node);
                        _items.AddFirst(node);
                        return node.Value.Value;
                    }
                return null;
            }
        }

        public void Put(string key, T value)
        {
            lock (_items)
            {
                for (var node = _items.First; node is not null; node = node.Next)
                    if (node.Value.Key == key) { _items.Remove(node); break; }
                _items.AddFirst((key, value, DateTime.UtcNow));
                while (_items.Count > capacity) _items.RemoveLast();
            }
        }
    }

    private async Task<string> FreshnessAsync(int userId, CancellationToken ct)
    {
        var kavita = !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                     !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct));

        var conn = db.Database.GetDbConnection();
        var openedHere = conn.State != System.Data.ConnectionState.Open;
        if (openedHere) await db.Database.OpenConnectionAsync(ct);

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
            void AddParam(string name, object value) { var p = cmd.CreateParameter(); p.ParameterName = name; p.Value = value; cmd.Parameters.Add(p); }
            AddParam("@full", (int)IncognitoMode.Full);
            AddParam("@uid", userId);
            AddParam("@allFolders", currentUser.AllRootFolders ? 1 : 0);

            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SingleRow, ct);
            if (!await reader.ReadAsync(ct)) return kavita.ToString();

            return string.Create(CultureInfo.InvariantCulture,
                $"{kavita}:{reader.GetInt64(0)}:{reader.GetInt64(1)}:{reader.GetInt64(2)}:{reader.GetInt64(3)}:{reader.GetInt64(4)}:{reader.GetString(5)}:{reader.GetInt64(6)}:{reader.GetInt64(7)}:{reader.GetInt64(8)}:{reader.GetString(9)}:{reader.GetInt64(10)}:{reader.GetString(11)}:{reader.GetDouble(12)}");
        }
        finally
        {
            if (openedHere) await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<ActivityStatsDto> ComputeAsync(
        int userId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var utcStart = StatsInsightsService.ToUtc(from.ToDateTime(TimeOnly.MinValue), zone);
        var utcEnd = StatsInsightsService.ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var includeLiveReadPayloads = !currentUser.AllRootFolders;

        var events = await EventsFor(userId)
            .Where(e => e.Timestamp >= utcStart && e.Timestamp < utcEnd)
            .Select(e => new StatsEventRow(
                e.Type, e.UserId, e.SeriesId, e.SeriesKey, e.KavitaSeriesId, e.SeriesTitle, e.Value, e.Timestamp,
                e.Type == StatsEventType.SeriesRemoved || e.Type == StatsEventType.SeriesAdded || e.Type == StatsEventType.SeriesFinished ||
                ((e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead) && (e.SeriesId == null || includeLiveReadPayloads))
                    ? e.PayloadJson : null))
            .ToListAsync(ct);

        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        // Query filter stays ON so series outside caller's root folders never leak covers or genres.
        var seriesIds = events.Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).Distinct().ToList();
        var seriesMeta = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Genres, s.Tags, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);

        events = await HideUnseenFoldersAsync(events, seriesMeta.Keys.ToHashSet(), ct);

        string? Cover(int? seriesId) =>
            seriesId is int sid && seriesMeta.TryGetValue(sid, out var meta)
                ? SeriesDto.CoverUrlFor(sid, meta.CoverPath, meta.LastMetadataRefresh) : null;

        static string GroupKey(StatsEventRow e) =>
            e.SeriesKey ?? (e.SeriesId is int sid ? $"s{sid}" : e.KavitaSeriesId is int kid ? $"k{kid}" : e.SeriesTitle);

        T Identify<T>(IEnumerable<StatsEventRow> group, Func<int?, string, string?, T> build)
        {
            var ordered = group.OrderBy(e => e.Timestamp).ToList();
            var named = ordered.LastOrDefault(e => e.SeriesId is int id && seriesMeta.ContainsKey(id))
                        ?? ordered.LastOrDefault(e => e.SeriesId != null)
                        ?? ordered[^1];
            return build(named.SeriesId, named.SeriesTitle, Cover(named.SeriesId));
        }

        int Sum(StatsEventType t) => events.Where(e => e.Type == t).Sum(e => e.Value);
        int Count(StatsEventType t) => events.Count(e => e.Type == t);

        var daysActive = events
            .Where(e => e.Value > 0 && e.Type is StatsEventType.ChaptersRead or StatsEventType.VolumesRead or StatsEventType.ReadingTime)
            .Select(e => Local(e.Timestamp).Date).Distinct().Count();

        var useDayBuckets = to.DayNumber - from.DayNumber + 1 <= TimelineDayBucketMaxDays;
        string Bucket(DateTime utc) => Local(utc).ToString(useDayBuckets ? "yyyy-MM-dd" : "yyyy-MM", CultureInfo.InvariantCulture);

        var timeline = events
            .Where(e => e.Type is StatsEventType.ChaptersRead or StatsEventType.ChapterDownloaded or StatsEventType.SeriesAdded or StatsEventType.ReadingTime)
            .GroupBy(e => Bucket(e.Timestamp)).OrderBy(g => g.Key)
            .Select(g => new ActivityTimelinePointDto(
                g.Key,
                g.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.ChapterDownloaded).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.SeriesAdded).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value)))
            .ToList();

        var readEvents = events.Where(e => e.Type is StatsEventType.ChaptersRead or StatsEventType.VolumesRead).ToList();
        var perSeries = readEvents.GroupBy(GroupKey)
            .Select(g => Identify(g, (id, title, cover) => new ActivitySeriesStatDto(id, title, g.Sum(e => e.Value), cover))).ToList();
        var topRead = perSeries.OrderByDescending(s => s.Count).ThenBy(s => s.Title).Take(10).ToList();

        var topByTime = events.Where(e => e.Type == StatsEventType.ReadingTime).GroupBy(GroupKey)
            .Select(g => Identify(g, (id, title, cover) => new ActivitySeriesTimeDto(id, title, g.Sum(e => e.Value), cover)))
            .OrderByDescending(s => s.Seconds).ThenBy(s => s.Title).Take(10).ToList();

        var topKeys = topRead.Select(s => (s.SeriesId, s.Title)).ToHashSet();
        var leastRead = perSeries.Where(s => s.Count >= 1 && !topKeys.Contains((s.SeriesId, s.Title)))
            .OrderBy(s => s.Count).ThenBy(s => s.Title).Take(5).ToList();

        var genreWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var weightSource = readEvents.Count > 0 ? readEvents : events.Where(e => e.Type is StatsEventType.SeriesAdded or StatsEventType.SeriesRemoved).ToList();
        foreach (var e in weightSource)
        {
            List<string>? genres = null, tags = null;
            if (e.SeriesId is int sid && seriesMeta.TryGetValue(sid, out var meta)) (genres, tags) = (meta.Genres, meta.Tags);
            else if (e.PayloadJson is not null) { var snap = ParseSnapshot(e.PayloadJson); (genres, tags) = (snap?.Genres, snap?.Tags); }
            foreach (var g in genres ?? []) genreWeights[g] = genreWeights.GetValueOrDefault(g) + e.Value;
            foreach (var t in tags ?? []) tagWeights[t] = tagWeights.GetValueOrDefault(t) + e.Value;
        }

        static List<ActivityWeightedNameDto> Top(Dictionary<string, int> weights) => weights
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(10)
            .Select(kv => new ActivityWeightedNameDto(kv.Key, kv.Value)).ToList();

        List<ActivitySeriesEventDto> EventList(StatsEventType type) => events
            .Where(e => e.Type == type).OrderByDescending(e => e.Timestamp)
            .Select(e =>
            {
                var snapshot = ParseSnapshot(e.PayloadJson);
                var providerId = snapshot?.ProviderId ?? (e.SeriesKey?.StartsWith("mb:", StringComparison.Ordinal) == true ? e.SeriesKey[3..] : null);
                return new ActivitySeriesEventDto(e.SeriesId, e.SeriesTitle, Local(e.Timestamp), Cover(e.SeriesId) ?? snapshot?.CoverUrl, providerId);
            }).ToList();

        // Two queries so Series keeps its query filter while UserSeriesStates bypasses it.
        var dropRows = await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.Status == ReadingStatus.Dropped && s.StatusChangedAt >= utcStart && s.StatusChangedAt < utcEnd)
            .Select(s => new { s.SeriesId, DroppedAt = s.StatusChangedAt!.Value }).ToListAsync(ct);
        var dropSeriesIds = dropRows.Select(d => d.SeriesId).Distinct().ToList();
        var dropSeries = dropSeriesIds.Count == 0 ? [] : await db.Series.AsNoTracking()
            .Where(x => dropSeriesIds.Contains(x.Id) && x.Incognito != IncognitoMode.Full)
            .Select(x => new { x.Id, x.Title, x.CoverPath, x.LastMetadataRefresh }).ToDictionaryAsync(x => x.Id, ct);
        var droppedStates = dropRows.Where(d => dropSeries.ContainsKey(d.SeriesId))
            .Select(d => { var x = dropSeries[d.SeriesId]; return new { d.SeriesId, x.Title, d.DroppedAt, x.CoverPath, x.LastMetadataRefresh }; }).ToList();
        var droppedIds = droppedStates.Select(d => d.SeriesId).ToList();
        var droppedMarks = droppedIds.Count == 0 ? [] : (await db.ReadingStates.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.UserId == userId && r.SeriesId != null && droppedIds.Contains(r.SeriesId.Value))
            .Select(r => new { SeriesId = r.SeriesId!.Value, r.MaxChapter, r.LastProgressAt }).ToListAsync(ct))
            .GroupBy(r => r.SeriesId)
            .ToDictionary(g => g.Key, g => (MaxChapter: g.Max(r => r.MaxChapter), LastProgressAt: g.Max(r => r.LastProgressAt)));

        var dropped = droppedStates.OrderBy(d => d.DroppedAt).Select(d =>
        {
            var mark = droppedMarks.GetValueOrDefault(d.SeriesId);
            return new ActivityDroppedSeriesDto(
                d.SeriesId, d.Title, Local(mark.LastProgressAt == default ? d.DroppedAt : mark.LastProgressAt),
                mark.MaxChapter, Cover(d.SeriesId) ?? SeriesDto.CoverUrlFor(d.SeriesId, d.CoverPath, d.LastMetadataRefresh), Local(d.DroppedAt));
        }).ToList();

        var readTrackingAvailable =
            (!string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
             !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct))) ||
            await db.ReadingStates.AsNoTracking().IgnoreQueryFilters().AnyAsync(r => r.UserId == userId, ct);

        var (pagesRead, seriesStarted) = await PagesAndStartsAsync(userId, utcStart, utcEnd, ct);

        return new ActivityStatsDto(
            from, to, readTrackingAvailable,
            new ActivityTotalsDto(
                Sum(StatsEventType.ChaptersRead), Sum(StatsEventType.VolumesRead), Sum(StatsEventType.ChapterDownloaded),
                Count(StatsEventType.SeriesAdded), Count(StatsEventType.SeriesRemoved), Count(StatsEventType.SeriesFinished),
                dropped.Count, Sum(StatsEventType.ReadingTime), daysActive, pagesRead, seriesStarted),
            timeline, topRead, leastRead, Top(genreWeights), Top(tagWeights),
            EventList(StatsEventType.SeriesFinished), EventList(StatsEventType.SeriesAdded), EventList(StatsEventType.SeriesRemoved),
            dropped, topByTime);
    }

    private async Task<(int PagesRead, int SeriesStarted)> PagesAndStartsAsync(
        int userId, DateTime utcStart, DateTime utcEnd, CancellationToken ct)
    {
        var visible = (await db.Series.AsNoTracking().Where(s => s.Incognito != IncognitoMode.Full).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        var own = db.ChapterProgress.AsNoTracking().IgnoreQueryFilters().Where(p => p.UserId == userId && !p.Watched && p.PageCount > 0);

        var pageRows = await own.Where(p => p.UnreadAt == null && p.ReadSeconds > 0 && p.UpdatedAt >= utcStart && p.UpdatedAt < utcEnd)
            .Select(p => new { p.SeriesId, p.Completed, p.PageCount, p.PageIndex }).ToListAsync(ct);
        var pages = pageRows.Where(p => visible.Contains(p.SeriesId))
            .Sum(p => p.Completed ? p.PageCount : Math.Min(p.PageIndex + 1, p.PageCount));

        var firstReads = await own.Where(p => !p.BulkMarked).GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, First = g.Min(p => p.StartedAt) }).ToListAsync(ct);
        return (pages, firstReads.Count(f => f.First >= utcStart && f.First < utcEnd && visible.Contains(f.SeriesId)));
    }

    private static RemovedSeriesSnapshot? ParseSnapshot(string? payloadJson)
    {
        if (payloadJson is null) return null;
        try { return JsonSerializer.Deserialize<RemovedSeriesSnapshot>(payloadJson); }
        catch (JsonException) { return null; }
    }

    private interface IFolderFilterableEvent
    {
        StatsEventType Type { get; }
        int? UserId { get; }
        int? SeriesId { get; }
        string? SeriesKey { get; }
        string? PayloadJson { get; }
    }

    private sealed record YearEventRow(
        StatsEventType Type, int? UserId, int? SeriesId, string? SeriesKey, DateTime Timestamp, string? PayloadJson) : IFolderFilterableEvent;

    private sealed record StatsEventRow(
        StatsEventType Type, int? UserId, int? SeriesId, string? SeriesKey, int? KavitaSeriesId,
        string SeriesTitle, int Value, DateTime Timestamp, string? PayloadJson) : IFolderFilterableEvent;

    private async Task<List<T>> HideUnseenFoldersAsync<T>(List<T> events, HashSet<int> visibleSeriesIds, CancellationToken ct)
        where T : IFolderFilterableEvent
    {
        if (currentUser.AllRootFolders) return events;

        var orphanKeys = events.Where(e => e.UserId == null && e.SeriesId == null && e.SeriesKey != null)
            .Select(e => e.SeriesKey!).Distinct().ToList();
        var folderByKey = new Dictionary<string, int>();
        if (orphanKeys.Count > 0)
        {
            var removals = await db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
                .Where(e => e.Type == StatsEventType.SeriesRemoved && e.SeriesKey != null && orphanKeys.Contains(e.SeriesKey) && e.PayloadJson != null)
                .OrderBy(e => e.Timestamp).Select(e => new { e.SeriesKey, e.PayloadJson }).ToListAsync(ct);
            foreach (var r in removals)
                if (ParseSnapshot(r.PayloadJson)?.RootFolderId is int folder) folderByKey[r.SeriesKey!] = folder;
        }

        return events.Where(e =>
        {
            if (e.UserId != null) return true;
            if (e.SeriesId is int id) return visibleSeriesIds.Contains(id);
            var folder = e.Type == StatsEventType.SeriesRemoved ? ParseSnapshot(e.PayloadJson)?.RootFolderId : null;
            if (folder is null && e.SeriesKey != null && folderByKey.TryGetValue(e.SeriesKey, out var byKey)) folder = byKey;
            return folder is not int f || currentUser.RootFolderIds.Contains(f);
        }).ToList();
    }

    private sealed record RemovedSeriesSnapshot(
        [property: JsonPropertyName("genres")] List<string>? Genres,
        [property: JsonPropertyName("tags")] List<string>? Tags,
        [property: JsonPropertyName("providerId")] string? ProviderId,
        [property: JsonPropertyName("coverUrl")] string? CoverUrl,
        [property: JsonPropertyName("rootFolderId")] int? RootFolderId = null);
}
