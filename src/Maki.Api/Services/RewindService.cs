using System.Globalization;
using System.Text.Json;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// A reader's year or month for Rewind: the same read events the Stats page counts, handed over one by one
/// instead of summed, plus what Rewind says about the series behind them.
/// <para>
/// Same scoping as <see cref="ActivityStatsService"/>: per-user rows are read with filters off and an
/// explicit user, while the <c>Series</c> join keeps the caller's filter, so a series outside their root
/// folders keeps only the title the event carries. A removed one keeps its genres and a MangaBaka cover too.
/// </para>
/// </summary>
public class RewindService(
    MakiDbContext db,
    IUserSettingsStore userSettings,
    MangaBakaLocalStore mangaBaka,
    ICurrentUser currentUser,
    TimeProvider clock)
{
    /// <summary>Below this a year is too thin to offer on Home. Stats still plays it.</summary>
    internal const int MinChaptersForCard = 20;

    /// <summary>What a Rewind needs to be offered on the shelf and announced in the inbox.</summary>
    internal const int MinChapters = 10;
    internal const int MinDays = 3;

    /// <summary>Finished months on the shelf.</summary>
    private const int ShelfMonths = 12;

    private const int CardCovers = 4;

    /// <summary>One save at a time: closing Rewind and putting its card away can arrive together, and each keeps what the other wrote.</summary>
    private static readonly SemaphoreSlim Saving = new(1, 1);

    /// <summary>Longest page id a client may store as where it left off.</summary>
    private const int MaxPageLength = 32;

    /// <param name="userId">Resolved through <see cref="UserViewResolver"/>; no permission check here.</param>
    /// <param name="utcOffsetMinutes">JS getTimezoneOffset() semantics, used only when the reader has
    /// no stored time zone.</param>
    /// <param name="month">1 to 12 for that month alone, null for the whole year.</param>
    public async Task<RewindDto> GetAsync(
        int userId, int year, int utcOffsetMinutes, CancellationToken ct, int? month = null)
    {
        var zone = await ZoneAsync(userId, utcOffsetMinutes, ct);
        var start = new DateOnly(year, month ?? 1, 1);
        var end = (month == null ? start.AddYears(1) : start.AddMonths(1)).AddDays(-1);
        var utcStart = StatsInsightsService.ToUtc(start.ToDateTime(TimeOnly.MinValue), zone);
        var utcEnd = StatsInsightsService.ToUtc(end.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);

        var own = db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters().Where(e => e.UserId == userId);
        var events = (await own
                .Where(e => e.Timestamp >= utcStart && e.Timestamp < utcEnd && e.Value > 0 &&
                            (e.Type == StatsEventType.ChaptersRead ||
                             e.Type == StatsEventType.VolumesRead ||
                             e.Type == StatsEventType.SeriesFinished ||
                             e.Type == StatsEventType.ReadingTime))
                .Select(e => new EventRow(
                    e.Id, e.Type, e.SeriesId, e.SeriesKey, e.KavitaSeriesId, e.SeriesTitle, e.Value, e.Timestamp,
                    e.SeriesId == null ? e.PayloadJson : null))
                .ToListAsync(ct))
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .ToList();

        var reads = events
            .Where(e => e.Type is StatsEventType.ChaptersRead or StatsEventType.VolumesRead)
            .ToList();

        DateTime Local(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        var today = DateOnly.FromDateTime(Local(clock.GetUtcNow().UtcDateTime));
        var lastDay = today < end && today >= start ? today : end;
        // Somebody who began in July did not have six months of reading nothing.
        var startedThisYear = !await own.AnyAsync(
            e => e.Timestamp < utcStart && (e.Type == StatsEventType.ChaptersRead ||
                                            e.Type == StatsEventType.VolumesRead ||
                                            e.Type == StatsEventType.ReadingTime), ct);
        var firstDay = startedThisYear && reads.Count > 0 ? DateOnly.FromDateTime(Local(reads[0].Timestamp)) : start;

        var groups = reads.GroupBy(e => e.GroupKey).ToList();
        var index = groups.Select((g, i) => (g.Key, i)).ToDictionary(x => x.Key, x => x.i);
        var series = await SeriesAsync(userId, groups, events, own, utcStart, utcEnd, ct);

        return new RewindDto(
            year,
            firstDay,
            lastDay,
            reads.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value),
            reads.Where(e => e.Type == StatsEventType.VolumesRead).Sum(e => e.Value),
            events.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value),
            series,
            [.. reads.Select(e =>
            {
                var at = Local(e.Timestamp);
                return new[]
                {
                    index[e.GroupKey],
                    DateOnly.FromDateTime(at).DayNumber - firstDay.DayNumber,
                    at.Hour * 60 + at.Minute,
                    e.Value
                };
            })],
            month);
    }

    private async Task<TimeZoneInfo> ZoneAsync(int userId, int utcOffsetMinutes, CancellationToken ct) =>
        await UserTimeZone.TryResolveAsync(userSettings, userId, ct) ?? StatsInsightsService.FixedOffset(utcOffsetMinutes);

    private async Task<List<RewindSeriesDto>> SeriesAsync(
        int userId, List<IGrouping<string, EventRow>> groups, List<EventRow> events, IQueryable<StatsEvent> own,
        DateTime utcStart, DateTime utcEnd, CancellationToken ct)
    {
        var ids = groups.SelectMany(g => g).Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).Distinct().ToList();
        // Query filter left on: this is the join that reaches live rows, and one in a folder the
        // caller cannot see must not hand back its cover.
        var live = await db.Series.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new
            {
                s.Id, s.Title, s.Genres, s.ContentRating, s.CoverPath, s.LastMetadataRefresh, s.MangaBakaId, s.TotalChapters,
                s.MonitorNewItems
            })
            .ToDictionaryAsync(s => s.Id, ct);

        // A chapter the reader switched off is not "left". In a None series every chapter is stamped off,
        // which says nothing about the reader.
        var tallies = await LibraryListRows.ChapterTalliesAsync(
            db.Chapters.AsNoTracking().IgnoreQueryFilters().Where(c => ids.Contains(c.SeriesId)),
            ReadCounts.SeenFor(db, userId),
            _ => false, ct);
        var progress = await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.UserId == userId && ids.Contains(p.SeriesId))
            .GroupBy(p => p.SeriesId)
            .Select(g => new
            {
                SeriesId = g.Key,
                Read = g.Count(p => p.Completed),
                // A past year is not told by what was read after it.
                ReadByThen = g.Count(p => p.Completed && p.StartedAt < utcEnd),
                Before = g.Any(p => p.StartedAt < utcStart)
            })
            .ToDictionaryAsync(x => x.SeriesId, ct);
        var ratings = await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.Rating != null && ids.Contains(s.SeriesId))
            .ToDictionaryAsync(s => s.SeriesId, s => s.Rating!.Value, ct);
        var community = await CommunityAsync(
            [.. live.Values.Where(s => ratings.ContainsKey(s.Id) && s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value)], ct);

        var earlier = (await own
                .Where(e => e.Timestamp < utcStart &&
                            (e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead))
                .Select(e => new { e.SeriesKey, e.SeriesId, e.KavitaSeriesId, e.SeriesTitle })
                .Distinct()
                .ToListAsync(ct))
            .Select(e => GroupKeyOf(e.SeriesKey, e.SeriesId, e.KavitaSeriesId, e.SeriesTitle))
            .ToHashSet();
        var finished = events.Where(e => e.Type == StatsEventType.SeriesFinished).Select(e => e.GroupKey).ToHashSet();

        var removed = await RemovedAsync(groups, ct);

        var result = new List<RewindSeriesDto>(groups.Count);
        foreach (var group in groups)
        {
            // The newest event that still points at a live series names the group, as on the Stats page.
            var named = group.LastOrDefault(e => e.SeriesId is int id && live.ContainsKey(id)) ?? group.Last();
            if (named.SeriesId is int sid && live.TryGetValue(sid, out var row))
            {
                var done = progress.GetValueOrDefault(sid);
                var tally = tallies.GetValueOrDefault(sid);
                // The metadata counts whole chapters, the ones switched off here among them.
                var length = tally is { Wanted: > 0 } && row.MonitorNewItems != NewChapterMonitorMode.None
                    ? Math.Max((row.TotalChapters ?? 0) - (tally.SwitchedOff - tally.SwitchedOffSpecials), tally.Wanted)
                    : Math.Max(row.TotalChapters ?? 0, tally?.Known ?? 0);
                // More chapters marked read than the year has events for: the rest came from an import,
                // which logs none, so this is somebody carrying on rather than starting.
                var isNew = !earlier.Contains(group.Key) && done?.Before != true &&
                            (done?.ReadByThen ?? 0) <= group.Sum(e => e.Value);
                result.Add(new RewindSeriesDto(
                    sid,
                    named.SeriesTitle,
                    SeriesDto.CoverUrlFor(sid, row.CoverPath, row.LastMetadataRefresh),
                    Math.Max(0, length - (done?.Read ?? 0)),
                    row.Genres,
                    string.IsNullOrWhiteSpace(row.ContentRating)
                        ? null
                        : row.ContentRating.ToLowerInvariant() is "erotica" or "pornographic",
                    finished.Contains(group.Key),
                    isNew,
                    ratings.TryGetValue(sid, out var rating) ? rating : null,
                    row.MangaBakaId is int mb && community.TryGetValue(mb.ToString(CultureInfo.InvariantCulture), out var average)
                        ? average
                        : null));
            }
            else
            {
                var gone = removed.GetValueOrDefault(group.Key);
                var payload = group.Select(e => e.PayloadJson).LastOrDefault(p => p != null);
                result.Add(new RewindSeriesDto(
                    null, named.SeriesTitle, gone?.CoverUrl, null,
                    gone?.Genres ?? ActivityStatsService.SnapshotGenres(payload), null,
                    finished.Contains(group.Key), !earlier.Contains(group.Key), null, null));
            }
        }

        return result;
    }

    /// <summary>
    /// Genres and MangaBaka covers for the series that have left the library, whose rows and poster files
    /// are gone. Both come by the removal snapshot, which also says which folder it was in. An event that
    /// still has a series id is one the caller may not see, so its group is never looked up here.
    /// </summary>
    private async Task<Dictionary<string, RemovedSeries>> RemovedAsync(
        List<IGrouping<string, EventRow>> groups, CancellationToken ct)
    {
        var keys = groups
            .Where(g => g.All(e => e.SeriesId == null) && g.Last().SeriesKey != null)
            .Select(g => g.Key)
            .ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        var removals = await db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.Type == StatsEventType.SeriesRemoved && e.SeriesKey != null &&
                        keys.Contains(e.SeriesKey) && e.PayloadJson != null)
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Select(e => new { Key = e.SeriesKey!, e.PayloadJson })
            .ToListAsync(ct);
        // A snapshot from before folders were recorded stays visible, as in StatsInsightsService.
        var snapshots = removals
            .GroupBy(r => r.Key)
            .Select(g => (g.Key, Snapshot: ActivityStatsService.ParseSnapshot(g.Last().PayloadJson)))
            .Where(s => s.Snapshot != null && (currentUser.AllRootFolders ||
                s.Snapshot.RootFolderId is not int folder || currentUser.RootFolderIds.Contains(folder)))
            .ToList();

        // The snapshot keeps the original picture, which can be several megabytes; the catalogue has a small one.
        var ids = snapshots
            .Select(s => long.TryParse(s.Snapshot!.ProviderId, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        var small = ids.Count > 0 && await mangaBaka.IsAvailableAsync(ct)
            ? (await mangaBaka.GetByIdsAsync(ids, ct: ct)).ToDictionary(m => m.ProviderId, m => m.ThumbUrlHiDpi)
            : [];

        return snapshots.ToDictionary(
            s => s.Key,
            s => new RemovedSeries(
                s.Snapshot!.Genres, small.GetValueOrDefault(s.Snapshot.ProviderId ?? "") ?? s.Snapshot.CoverUrl));
    }

    private sealed record RemovedSeries(IReadOnlyList<string>? Genres, string? CoverUrl);

    private async Task<Dictionary<string, double>> CommunityAsync(List<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || !await mangaBaka.IsAvailableAsync(ct))
        {
            return [];
        }

        return (await mangaBaka.GetByIdsAsync([.. ids.Distinct()], ct: ct))
            .Where(m => m.Rating != null)
            .GroupBy(m => m.ProviderId)
            .ToDictionary(g => g.Key, g => g.First().Rating!.Value / 10.0);
    }

    // ---- the shelf in Stats ----

    /// <summary>
    /// What there is to play: this year, the last finished months, then the years before. One scan of the
    /// reader's read events, and one look at the series behind the covers.
    /// </summary>
    /// <param name="own">The caller's own shelf, where a card says it is new until it was played.</param>
    public async Task<IReadOnlyList<RewindShelfItemDto>> ShelfAsync(
        int userId, int utcOffsetMinutes, bool own, CancellationToken ct)
    {
        var zone = await ZoneAsync(userId, utcOffsetMinutes, ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone));
        var reads = await ReadsAsync(userId, zone, null, null, ct);

        var years = reads.GroupBy(r => r.Day.Year)
            .Where(g => g.Key <= today.Year && Enough(g))
            .OrderByDescending(g => g.Key)
            .Select(g => (Year: g.Key, Month: (int?)null, Top: MostRead(g), Chapters: g.Sum(r => r.Value)))
            .ToList();
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var months = reads.Where(r => r.Day < thisMonth)
            .GroupBy(r => (r.Day.Year, r.Day.Month))
            .Where(Enough)
            .OrderByDescending(g => g.Key.Year).ThenByDescending(g => g.Key.Month)
            .Take(ShelfMonths)
            .Select(g => (g.Key.Year, Month: (int?)g.Key.Month, Top: MostRead(g), Chapters: g.Sum(r => r.Value)));
        var cards = years.Where(y => y.Year == today.Year)
            .Concat(months)
            .Concat(years.Where(y => y.Year != today.Year))
            .ToList();
        if (cards.Count == 0)
        {
            return [];
        }

        // A few more than fit, for the ones without a cover to show.
        var ids = cards.SelectMany(c => c.Top.Take(CardCovers * 3)).Distinct().ToList();
        var covers = (await db.Series.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.CoverPath != null)
                .Select(s => new { s.Id, s.CoverPath, s.LastMetadataRefresh })
                .ToListAsync(ct))
            .Select(s => (s.Id, Url: SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh)))
            .Where(s => s.Url != null)
            .ToDictionary(s => s.Id, s => s.Url!);
        var played = own ? await PlayedAsync(userId, ct) : null;

        return [.. cards.Select(c => new RewindShelfItemDto(
            c.Year,
            c.Month,
            c.Chapters,
            [.. c.Top.Where(covers.ContainsKey).Take(CardCovers).Select(id => covers[id])],
            c.Month == null && c.Year == today.Year,
            played != null && !(c.Month == null && c.Year == today.Year) && !played.Contains(PeriodKey(c.Year, c.Month))))];
    }

    /// <summary>What the inbox says about a finished year or month, or null when too little was read in it.</summary>
    internal async Task<RewindNews?> NewsAsync(int userId, int year, int? month, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = new DateOnly(year, month ?? 1, 1);
        var end = month == null ? start.AddYears(1) : start.AddMonths(1);
        var reads = await ReadsAsync(userId, zone,
            StatsInsightsService.ToUtc(start.ToDateTime(TimeOnly.MinValue), zone),
            StatsInsightsService.ToUtc(end.ToDateTime(TimeOnly.MinValue), zone), ct);
        if (!Enough(reads))
        {
            return null;
        }

        // Only the most read one is named, and a push copy can show on a lock screen: an adult title is left out.
        var top = reads.GroupBy(r => r.GroupKey).OrderByDescending(g => g.Sum(r => r.Value)).First()
            .LastOrDefault(r => r.SeriesId != null)?.SeriesId;
        var rating = top == null
            ? null
            : await db.Series.AsNoTracking().Where(s => s.Id == top).Select(s => new { s.ContentRating }).FirstOrDefaultAsync(ct);
        var named = rating != null && rating.ContentRating?.ToLowerInvariant() is not ("erotica" or "pornographic");
        return new RewindNews(
            reads.Where(r => !r.Volumes).Sum(r => r.Value), reads.Where(r => r.Volumes).Sum(r => r.Value), named ? top : null);
    }

    /// <summary>
    /// Remembers that somebody played a finished year or month. A running one is left out: its card is only new
    /// once it is over.
    /// </summary>
    public async Task SavePlayedAsync(int userId, int year, int? month, int utcOffsetMinutes, CancellationToken ct)
    {
        var start = new DateOnly(year, month ?? 1, 1);
        if (await TodayAsync(userId, utcOffsetMinutes, ct) < (month == null ? start.AddYears(1) : start.AddMonths(1)))
        {
            return;
        }

        await Saving.WaitAsync(ct);
        try
        {
            var played = await PlayedAsync(userId, ct);
            if (played.Add(PeriodKey(year, month)))
            {
                // Zero-padded, so the newest sort last. The shelf never shows more than this many.
                await userSettings.SetAsync(userId, SettingKeys.UiRewindPlayed,
                    string.Join(',', played.Order(StringComparer.Ordinal).TakeLast(MaxPlayed)), ct);
            }
        }
        finally
        {
            Saving.Release();
        }
    }

    private const int MaxPlayed = 60;

    private async Task<HashSet<string>> PlayedAsync(int userId, CancellationToken ct) =>
        (await userSettings.GetAsync(userId, SettingKeys.UiRewindPlayed, ct) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static string PeriodKey(int year, int? month) => month == null ? $"{year:0000}" : $"{year:0000}-{month:00}";

    private async Task<List<ReadRow>> ReadsAsync(
        int userId, TimeZoneInfo zone, DateTime? utcStart, DateTime? utcEnd, CancellationToken ct)
    {
        var reads = db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.UserId == userId && e.Value > 0 &&
                        (e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead));
        if (utcStart is { } from && utcEnd is { } to)
        {
            reads = reads.Where(e => e.Timestamp >= from && e.Timestamp < to);
        }

        return [.. (await reads
                .Select(e => new { e.Id, e.Type, e.SeriesId, e.SeriesKey, e.KavitaSeriesId, e.SeriesTitle, e.Value, e.Timestamp })
                .ToListAsync(ct))
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Select(e => new ReadRow(
                GroupKeyOf(e.SeriesKey, e.SeriesId, e.KavitaSeriesId, e.SeriesTitle),
                e.SeriesId,
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc), zone)),
                e.Value,
                e.Type == StatsEventType.VolumesRead))];
    }

    private static bool Enough(IEnumerable<ReadRow> reads)
    {
        var rows = reads as IReadOnlyCollection<ReadRow> ?? [.. reads];
        return rows.Sum(r => r.Value) >= MinChapters && rows.Select(r => r.Day).Distinct().Count() >= MinDays;
    }

    /// <summary>The library's series by how much was read of each, most first.</summary>
    private static List<int> MostRead(IEnumerable<ReadRow> reads) =>
        [.. reads.GroupBy(r => r.GroupKey)
            .OrderByDescending(g => g.Sum(r => r.Value))
            .Select(g => g.LastOrDefault(r => r.SeriesId != null)?.SeriesId)
            .OfType<int>()];

    private sealed record ReadRow(string GroupKey, int? SeriesId, DateOnly Day, int Value, bool Volumes);

    // ---- the card on Home ----

    /// <summary>
    /// The year Home offers on a given day: from 20 December to the end of it, then the year before
    /// until 15 January. Null the rest of the time. Mirrored by <c>rewindSeason</c> in the frontend.
    /// </summary>
    internal static int? SeasonYear(DateOnly today) => today switch
    {
        { Month: 12, Day: >= 20 } => today.Year,
        { Month: 1, Day: <= 15 } => today.Year - 1,
        _ => null
    };

    public async Task<RewindCardDto> CardAsync(int userId, int utcOffsetMinutes, CancellationToken ct)
    {
        var today = await TodayAsync(userId, utcOffsetMinutes, ct);
        if (SeasonYear(today) is not int year)
        {
            return new RewindCardDto(false, today.Year, false, null);
        }

        var state = RewindCardState.Parse(await userSettings.GetAsync(userId, SettingKeys.UiRewind, ct), year);
        // Once watched it has done its work. The Stats page still has it.
        if (state.Hidden || state.Watched)
        {
            return new RewindCardDto(false, year, state.Watched, state.Page);
        }

        var zone = await ZoneAsync(userId, utcOffsetMinutes, ct);
        var utcStart = StatsInsightsService.ToUtc(new DateTime(year, 1, 1), zone);
        var utcEnd = StatsInsightsService.ToUtc(new DateTime(year + 1, 1, 1), zone);
        var read = await db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.UserId == userId && e.Timestamp >= utcStart && e.Timestamp < utcEnd &&
                        (e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead))
            .SumAsync(e => e.Value, ct);
        return new RewindCardDto(read >= MinChaptersForCard, year, state.Watched, state.Page);
    }

    /// <summary>
    /// Remembers how far somebody got with the year Home offers today. Stats plays any year on any day, and
    /// that says nothing about the card: one watched in June would hide the finished year in December.
    /// </summary>
    public async Task SaveCardAsync(
        int userId, int year, int utcOffsetMinutes, RewindCardUpdate update, CancellationToken ct)
    {
        if (SeasonYear(await TodayAsync(userId, utcOffsetMinutes, ct)) != year)
        {
            return;
        }

        await Saving.WaitAsync(ct);
        try
        {
            var state = RewindCardState.Parse(await userSettings.GetAsync(userId, SettingKeys.UiRewind, ct), year);
            var page = update.Page is { Length: > 0 and <= MaxPageLength } p ? p : null;
            await userSettings.SetAsync(userId, SettingKeys.UiRewind, new RewindCardState(
                year,
                update.Hidden ?? state.Hidden,
                update.Watched ?? state.Watched,
                update.Watched == true ? null : page ?? state.Page).Serialize(), ct);
        }
        finally
        {
            Saving.Release();
        }
    }

    private async Task<DateOnly> TodayAsync(int userId, int utcOffsetMinutes, CancellationToken ct) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            clock.GetUtcNow().UtcDateTime, await ZoneAsync(userId, utcOffsetMinutes, ct)));

    private static string GroupKeyOf(string? key, int? seriesId, int? kavitaId, string title) =>
        key ?? (seriesId is int sid ? $"s{sid}" : kavitaId is int kid ? $"k{kid}" : title);

    private sealed record EventRow(
        long Id,
        StatsEventType Type,
        int? SeriesId,
        string? SeriesKey,
        int? KavitaSeriesId,
        string SeriesTitle,
        int Value,
        DateTime Timestamp,
        string? PayloadJson)
    {
        /// <summary>How one series' events find each other; see <see cref="ActivityStatsService"/>.</summary>
        public string GroupKey { get; } = GroupKeyOf(SeriesKey, SeriesId, KavitaSeriesId, SeriesTitle);
    }
}

/// <summary>
/// What <see cref="SettingKeys.UiRewind"/> holds: one year and how far its reader got. A row for another
/// year, or one that does not parse, reads as nothing seen yet.
/// </summary>
internal sealed record RewindCardState(int Year, bool Hidden, bool Watched, string? Page)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static RewindCardState Parse(string? json, int year) =>
        Read(json) is { } state && state.Year == year ? state : new RewindCardState(year, false, false, null);

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    private static RewindCardState? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RewindCardState>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <param name="SeriesId">The most read series, when the reader can see it and it is not an adult one.</param>
internal sealed record RewindNews(int Chapters, int Volumes, int? SeriesId);

/// <summary>What changes about one year's card. A property left out stays as it was.</summary>
public record RewindCardUpdate(bool? Hidden = null, bool? Watched = null, string? Page = null);
