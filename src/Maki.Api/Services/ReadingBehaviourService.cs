namespace Maki.Api.Services;

public record BehaviourSeries(int SeriesId, string Title, string? CoverUrl, double Measure);
public record LengthSweetSpot(double Finished, double Stalled, int FinishedCount, int StalledCount);
public record BingeExample(int SeriesId, string Title, string? CoverUrl, int Chapters, int ActiveDays, int SpanDays, IReadOnlyList<int> PerDay);
public record BingeHabit(int Series, int Binged, IReadOnlyList<BingeExample> Examples);

public record FormatPace(
    string Format, double MedianSeconds, int TimedChapters,
    IReadOnlyList<BehaviourSeries> Savoured, IReadOnlyList<BehaviourSeries> Devoured);

public record ReadingBehaviour(
    int SeriesStarted, int SeriesFinished, double? FinishRate, double? MedianStopPoint, double? MedianSecondsPerChapter,
    int TimedChapters, int ChaptersRead, int ReadingDays, double? MedianChaptersPerReadingDay, int? BiggestDayCount,
    DateOnly? BiggestDay, IReadOnlyList<BehaviourSeries> Savoured, IReadOnlyList<BehaviourSeries> Devoured,
    IReadOnlyList<BehaviourSeries> Abandoned, DateTime GeneratedAt, IReadOnlyList<int> StopPointHistogram,
    LengthSweetSpot? Length = null, BingeHabit? Binge = null, IReadOnlyList<FormatPace>? PaceByFormat = null);

public class ReadingBehaviourService(IServiceScopeFactory scopeFactory, IUserSettingsStore userSettings, ILogger<ReadingBehaviourService> logger) {
    const int MinTimedForPace = 4;
    const int MinTimedOverall = 10;
    const int Named = 3;
    const double MinProgressToAbandon = 0.1;
    const int StalledAfterDays = 30;
    const int HistogramBuckets = 10;
    const int MinLengthSide = 2;
    const int MinBingeChapters = 5;
    const int MinBingeSeries = 3;
    const int BingeDays = 2;
    const int BingeExamples = 6;
    const int MinTimedPerFormat = 10;
    const int CacheSlots = 40;
    static readonly TimeSpan CacheFor = Mins(30);
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly Dictionary<(int UserId, string Access, long Visibility), (ReadingBehaviour Behaviour, DateTime GeneratedAt)> _cache = [];
    internal static string AccessKey(bool allRootFolders, IEnumerable<int> rootFolderIds) =>
        allRootFolders ? "*" : string.Join(',', rootFolderIds.Order());
    public async Task<string> AccessKeyAsync(int userId, bool allRootFolders, CancellationToken ct) {
        if (allRootFolders) return AccessKey(true, []);
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var folders = await db.UserRootFolders.AsNoTracking().IgnoreQueryFilters().Where(g => g.UserId == userId)
            .Select(g => g.RootFolderId)
            .ToListAsync(ct);
        return AccessKey(false, folders);
    }

    public Task<ReadingBehaviour> GetAsync(ICurrentUser scope, bool refresh, CancellationToken ct = default) =>
        GetAsync(scope.UserId, scope.AllRootFolders, refresh, ct);
    public async Task<ReadingBehaviour> GetAsync(int userId, bool allRootFolders, bool refresh, CancellationToken ct = default) {
        var key = (userId, await AccessKeyAsync(userId, allRootFolders, ct), StatsEventService.VisibilityVersion);
        await _lock.WaitAsync(ct);
        try {
            if (!refresh && _cache.TryGetValue(key, out var hit) && UtcNow - hit.GeneratedAt < CacheFor)
                return hit.Behaviour;
            var behaviour = await BuildAsync(userId, allRootFolders, ct);
            _cache[key] = (behaviour, UtcNow);
            while (_cache.Count > CacheSlots) _cache.Remove(_cache.MinBy(kv => kv.Value.GeneratedAt).Key);
            return behaviour;
        } finally { _lock.Release(); }
    }

    record ProgressRow(int SeriesId, int ReadSeconds, int PageCount, DateTime FinishedAt, bool BulkMarked);
    record SeriesInfo(string Title, string? CoverUrl, string? Type, int? TotalChapters);
    async Task<ReadingBehaviour> BuildAsync(int userId, bool allRootFolders, CancellationToken ct) {
        var started = UtcNow;
        var timeZone = await UserTimeZone.ResolveAsync(userSettings, userId, ct);
        List<ProgressRow> progress;
        Dictionary<int, int> downloaded;
        Dictionary<int, (string Title, string? CoverUrl)> titles;
        Dictionary<int, SeriesInfo> info;
        using (var dbScope = scopeFactory.CreateScope()) {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(userId, allRootFolders);

            var visible = await db.Series.Where(s => s.Incognito != IncognitoMode.Full)
                .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.Type, s.TotalChapters })
                .ToListAsync(ct);
            var visibleIds = visible.Select(v => v.Id).ToHashSet();
            titles = visible.ToDictionary(v => v.Id, v => (v.Title, SeriesDto.CoverUrlFor(v.Id, v.CoverPath, v.LastMetadataRefresh)));
            info = visible.ToDictionary(v => v.Id, v => new SeriesInfo(v.Title, titles[v.Id].CoverUrl, v.Type, v.TotalChapters));

            var rows = await db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Completed && !p.Watched)
                .Select(p => new ProgressRow(p.SeriesId, p.ReadSeconds, p.PageCount, p.CompletedAt ?? p.UpdatedAt, p.BulkMarked))
                .ToListAsync(ct);
            progress = [.. rows.Where(r => visibleIds.Contains(r.SeriesId))];
            downloaded = await db.Chapters.IgnoreQueryFilters()
                .Where(c => visibleIds.Contains(c.SeriesId) && (c.ChapterFileId != null || c.FileRemovedAt != null))
                .GroupBy(c => c.SeriesId)
                .Select(g => new { SeriesId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);
        }
        if (progress.Count == 0)
            return new ReadingBehaviour(0, 0, null, null, null, 0, 0, 0, null, null, null, [], [], [], UtcNow, new int[HistogramBuckets]);
        var bySeries = progress.GroupBy(p => p.SeriesId).ToList();

        var completion = new List<(int SeriesId, double Fraction, int Read)>();
        foreach (var group in bySeries) {
            var held = downloaded.GetValueOrDefault(group.Key);
            if (held <= 0) continue;
            completion.Add((group.Key, Min(1.0, (double)group.Count() / held), group.Count()));
        }
        var seriesStarted = completion.Count;
        var seriesFinished = completion.Count(c => c.Fraction >= 1.0);
        var unfinished = completion.Where(c => c.Fraction < 1.0).ToList();
        var histogram = new int[HistogramBuckets];
        foreach (var u in unfinished) histogram[Min(HistogramBuckets - 1, (int)(u.Fraction * HistogramBuckets))]++;

        var timed = progress.Where(p => p.ReadSeconds > 0).ToList();
        var paceBySeries = timed.GroupBy(p => p.SeriesId).Where(g => g.Count() >= MinTimedForPace)
            .Select(g => (SeriesId: g.Key, Median: Median([.. g.Select(p => (double)p.ReadSeconds)])!.Value))
            .ToList();

        var days = progress.Where(p => p.PageCount > 0 && !p.BulkMarked)
            .GroupBy(p => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(p.FinishedAt, timeZone)))
            .Select(g => (Day: g.Key, Count: g.Count()))
            .ToList();
        var biggest = days.Count == 0 ? default : days.MaxBy(d => d.Count);
        var pooled = SlowAndFast(paceBySeries, titles);
        var behaviour = new ReadingBehaviour(
        SeriesStarted: seriesStarted, SeriesFinished: seriesFinished,
        FinishRate: seriesStarted > 0 ? (double)seriesFinished / seriesStarted : null,
        MedianStopPoint: Median([.. unfinished.Where(u => u.Fraction >= MinProgressToAbandon).Select(u => u.Fraction)]),
        MedianSecondsPerChapter: timed.Count >= MinTimedOverall ? Median([.. timed.Select(p => (double)p.ReadSeconds)]) : null,
        TimedChapters: timed.Count, ChaptersRead: progress.Count, ReadingDays: days.Count,
        MedianChaptersPerReadingDay: Median([.. days.Select(d => (double)d.Count)]),
        BiggestDayCount: days.Count == 0 ? null : biggest.Count, BiggestDay: days.Count == 0 ? null : biggest.Day,
        Savoured: pooled.Slow, Devoured: pooled.Fast,
        Abandoned: Name(unfinished.Where(u => u.Fraction >= MinProgressToAbandon).OrderByDescending(u => u.Read).Select(u => (u.SeriesId, Median: u.Fraction)), titles),
        GeneratedAt: UtcNow, StopPointHistogram: histogram,
        Length: Length(completion, downloaded, info, bySeries.ToDictionary(g => g.Key, g => g.Max(p => p.FinishedAt)), UtcNow),
        Binge: Binge(progress, timeZone, info), PaceByFormat: PaceByFormat(timed, paceBySeries, info, titles));
        logger.LogInformation(
            "Built reading behaviour over {Chapters} chapter(s) in {Elapsed:F1}s",
            progress.Count, (UtcNow - started).TotalSeconds);
        return behaviour;
    }

    static LengthSweetSpot? Length(
        List<(int SeriesId, double Fraction, int Read)> completion, Dictionary<int, int> downloaded,
        Dictionary<int, SeriesInfo> info, Dictionary<int, DateTime> lastRead, DateTime now) {
        double LengthOf(int id) =>
            Max(downloaded.GetValueOrDefault(id), info.TryGetValue(id, out var i) ? i.TotalChapters ?? 0 : 0);
        var measured = completion.Select(c => (c.SeriesId, c.Read, Length: LengthOf(c.SeriesId))).Where(c => c.Length > 0)
            .Select(c => (c.SeriesId, c.Length, Share: c.Read / c.Length))
            .ToList();
        var finished = measured.Where(c => c.Share >= 1.0).Select(c => c.Length).ToList();
        var stalled = measured
            .Where(c => c.Share >= MinProgressToAbandon && c.Share < 1.0 &&
                now - lastRead.GetValueOrDefault(c.SeriesId, now) >= Days(StalledAfterDays))
            .Select(c => c.Length).ToList();
        if (finished.Count < MinLengthSide || stalled.Count < MinLengthSide) return null;
        return new LengthSweetSpot(Median(finished)!.Value, Median(stalled)!.Value, finished.Count, stalled.Count);
    }

    static BingeHabit? Binge(List<ProgressRow> progress, TimeZoneInfo timeZone, Dictionary<int, SeriesInfo> info) {
        var series = progress.Where(p => p.PageCount > 0 && !p.BulkMarked && info.ContainsKey(p.SeriesId)).GroupBy(p => p.SeriesId)
            .Where(g => g.Count() >= MinBingeChapters)
            .Select(g => {
                var days = g.Select(p => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(p.FinishedAt, timeZone))).ToList();
                var first = days.Min();
                var span = days.Max().DayNumber - first.DayNumber + 1;
                return (SeriesId: g.Key, Days: days, First: first, Span: span, Active: days.Distinct().Count());
            })
            .ToList();
        if (series.Count < MinBingeSeries) return null;

        var binged = series.Where(x => x.Span <= BingeDays).ToList();
        var picks = binged.OrderByDescending(x => x.Days.Count).ThenBy(x => x.SeriesId).Take(BingeExamples - 1).ToList();
        var spread = series.Where(x => x.Span > BingeDays).OrderByDescending(x => x.Active).ThenBy(x => x.SeriesId).FirstOrDefault();
        if (spread.Days is not null) picks.Add(spread);
        return new BingeHabit(
            series.Count,
            binged.Count,
            [.. picks.Select(x => {
                var perDay = x.Days.GroupBy(d => d).OrderBy(g => g.Key).Select(g => g.Count()).ToList();
                var s = info[x.SeriesId];
                return new BingeExample(x.SeriesId, s.Title, s.CoverUrl, x.Days.Count, x.Active, x.Span, perDay);
            })]);
    }

    static IReadOnlyList<FormatPace>? PaceByFormat(
        List<ProgressRow> timed, List<(int SeriesId, double Median)> paceBySeries, Dictionary<int, SeriesInfo> info,
        Dictionary<int, (string Title, string? CoverUrl)> titles) {
        bool IsStrip(int seriesId) =>
            info.TryGetValue(seriesId, out var i) && (i.Type == SeriesTypes.Manhwa || i.Type == SeriesTypes.Manhua);
        var formats = new[] { ("paged", false), ("strip", true) }
            .Select(f => {
                var chapters = timed.Where(p => IsStrip(p.SeriesId) == f.Item2).Select(p => (double)p.ReadSeconds).ToList();
                var series = paceBySeries.Where(p => IsStrip(p.SeriesId) == f.Item2).ToList();
                return (Format: f.Item1, Chapters: chapters, Series: series);
            })
            .ToList();
        if (formats.Any(f => f.Chapters.Count < MinTimedPerFormat)) return null;
        return [.. formats.Select(f => {
            var (slow, fast) = SlowAndFast(f.Series, titles);
            return new FormatPace(f.Format, Median(f.Chapters)!.Value, f.Chapters.Count, slow, fast);
        })];
    }

    static (IReadOnlyList<BehaviourSeries> Slow, IReadOnlyList<BehaviourSeries> Fast) SlowAndFast(IEnumerable<(int SeriesId, double Median)> paced, Dictionary<int, (string Title, string? CoverUrl)> titles) {
        var ranked = paced.Where(p => titles.ContainsKey(p.SeriesId)).OrderByDescending(p => p.Median).ThenBy(p => p.SeriesId).ToList();
        var slowCount = Min(Named, (ranked.Count + 1) / 2);
        var fastCount = Min(Named, ranked.Count - slowCount);
        var slow = Name(ranked.Take(slowCount), titles);
        var fast = Name(Enumerable.Reverse(ranked).Take(fastCount), titles);
        return (slow, fast);
    }

    static IReadOnlyList<BehaviourSeries> Name(IEnumerable<(int SeriesId, double Median)> ranked, Dictionary<int, (string Title, string? CoverUrl)> titles) =>
        [.. ranked.Where(r => titles.ContainsKey(r.SeriesId)).Take(Named)
            .Select(r => new BehaviourSeries(r.SeriesId, titles[r.SeriesId].Title, titles[r.SeriesId].CoverUrl, r.Median))];
    static double? Median(List<double> values) {
        if (values.Count == 0) return null;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }
}
