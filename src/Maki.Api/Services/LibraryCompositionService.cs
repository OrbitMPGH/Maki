namespace Maki.Api.Services;

public class LibraryCompositionService(MakiDbContext db, ICurrentUser currentUser, IMemoryCache cache, IUserSettingsStore userSettings) {
    static readonly TimeSpan CacheFor = Secs(60);
    const int TopGenreCount = 15;
    const int LargestSeriesCount = 10;

    static readonly TimeSpan ReliabilityWindow = Days(30);
    static readonly TimeSpan RequestResolvedWindow = Days(90);
    public async Task<LibraryCompositionDto> GetAsync(CancellationToken ct) {
        var key = $"librarycomposition:{currentUser.UserId}";
        if (cache.TryGetValue(key, out LibraryCompositionDto? cached) && cached is not null) return cached;
        var stats = await ComputeAsync(ct);
        cache.Set(key, stats, CacheFor);
        return stats;
    }

    async Task<LibraryCompositionDto> ComputeAsync(CancellationToken ct) {
        var series = db.Series.AsNoTracking().Active();
        var files = db.ChapterFiles.AsNoTracking().Where(f => db.Series.Active().Any(s => s.Id == f.SeriesId));

        var seriesTotals = await series.GroupBy(_ => 1)
            .Select(
        g => new { Total = g.Count(), Monitored = g.Count(s => s.MonitorNewItems != NewChapterMonitorMode.None), Completed = g.Count(s => s.Status == SeriesStatus.Completed)})
            .FirstOrDefaultAsync(ct);
        var chapterTotals = await db.Chapters.AsNoTracking().Active().GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Downloaded = g.Count(c => c.ChapterFileId != null) })
            .FirstOrDefaultAsync(ct);
        var fileTotals = await files.GroupBy(_ => 1).Select(g => new { Total = g.Count(), Bytes = g.Sum(f => (long)f.Size) })
            .FirstOrDefaultAsync(ct);
        var totals = new LibraryCompositionTotalsDto(
            seriesTotals?.Total ?? 0, seriesTotals?.Monitored ?? 0, seriesTotals?.Completed ?? 0, chapterTotals?.Total ?? 0,
            chapterTotals?.Downloaded ?? 0, fileTotals?.Total ?? 0, fileTotals?.Bytes ?? 0);
        var byType = (await series.GroupBy(s => s.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
            .Select(g => new NamedCountDto(Blank(g.Key) ? "Unknown" : g.Key, g.Count))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Name).ToList();
        var byStatus = (await series.GroupBy(s => s.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
            .Select(g => new NamedCountDto(g.Key.ToString(), g.Count))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Name).ToList();
        var bySource = (await files.GroupBy(f => f.SourceName)
                .Select(g => new { g.Key, Files = g.Count(), Bytes = g.Sum(f => (long?)f.Size) ?? 0 })
                .ToListAsync(ct))
            .Select(g => new SourceUsageDto(Blank(g.Key) ? "Unknown" : g.Key, g.Files, g.Bytes))
            .OrderByDescending(g => g.Bytes).ThenBy(g => g.Name).ToList();

        var genreLists = await series.Select(s => s.Genres).ToListAsync(ct);
        var genreCounts = new Dictionary<string, int>(OrdIgnoreCase);
        foreach (var g in genreLists.SelectMany(g => g)) genreCounts[g] = genreCounts.GetValueOrDefault(g) + 1;
        var topGenres = genreCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(TopGenreCount)
            .Select(kv => new NamedCountDto(kv.Key, kv.Value)).ToList();
        var largestRaw = await files.GroupBy(f => f.SeriesId)
            .Select(g => new { SeriesId = g.Key, Files = g.Count(), Bytes = g.Sum(f => (long?)f.Size) ?? 0 })
            .OrderByDescending(g => g.Bytes).Take(LargestSeriesCount).ToListAsync(ct);
        var largestIds = largestRaw.Select(g => g.SeriesId).ToList();
        var largestMeta = await series.Where(s => largestIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);
        var largest = largestRaw.Where(g => largestMeta.ContainsKey(g.SeriesId))
            .Select(g => {
                var meta = largestMeta[g.SeriesId];
                return new SeriesSizeDto(
                    g.SeriesId, meta.Title, SeriesDto.CoverUrlFor(g.SeriesId, meta.CoverPath, meta.LastMetadataRefresh), g.Files,
                    g.Bytes);
            })
            .ToList();
        var byContentRating = (await series.GroupBy(s => s.ContentRating).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))

            .GroupBy(g => Blank(g.Key) ? "unknown" : g.Key)
            .Select(g => new NamedCountDto(g.Key, g.Sum(x => x.Count)))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Name).ToList();
        var sourceReliability = await GetSourceReliabilityAsync(ct);
        var requests = await GetRequestSummaryAsync(ct);
        var monitorCatches = await GetMonitorCatchesAsync(ct);
        return new LibraryCompositionDto(totals, byType, byStatus, bySource, topGenres, largest, byContentRating, sourceReliability, requests, monitorCatches);
    }

    public async Task<IReadOnlyList<LibraryGrowthDto>> GetGrowthAsync(DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct) {
        var key = $"librarygrowth:{currentUser.UserId}:{from:O}:{to:O}:{utcOffsetMinutes}";
        if (cache.TryGetValue(key, out IReadOnlyList<LibraryGrowthDto>? cached) && cached is not null) return cached;
        var growth = await ComputeGrowthAsync(from, to, utcOffsetMinutes, ct);
        cache.Set(key, growth, CacheFor);
        return growth;
    }

    async Task<IReadOnlyList<LibraryGrowthDto>> ComputeGrowthAsync(DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct) {
        var zone = await UserTimeZone.TryResolveAsync(userSettings, currentUser.UserId, ct)
                   ?? StatsInsightsService.FixedOffset(utcOffsetMinutes);
        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        var today = DateOnly.FromDateTime(Local(UtcNow));
        if (to > today) to = today;
        if (to < from) return [];
        var fromUtc = StatsInsightsService.ToUtc(from.ToDateTime(TimeOnly.MinValue), zone);
        var toUtc = StatsInsightsService.ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var series = db.Series.AsNoTracking().Active();
        var files = db.ChapterFiles.AsNoTracking().Where(f => db.Series.Active().Any(s => s.Id == f.SeriesId));
        var running = await series.CountAsync(s => s.Added < fromUtc, ct);
        var runningBytes = await files.Where(f => f.DateAdded < fromUtc).SumAsync(f => f.Size, ct);
        var useDays = to.DayNumber - from.DayNumber + 1 <= ActivityStatsService.TimelineDayBucketMaxDays;
        var format = useDays ? "yyyy-MM-dd" : "yyyy-MM";
        string Bucket(DateTime utc) => Local(utc).ToString(format, Inv);
        var seriesByBucket = (await series.Where(s => s.Added >= fromUtc && s.Added < toUtc).Select(s => s.Added).ToListAsync(ct))
            .GroupBy(Bucket).ToDictionary(g => g.Key, g => g.Count());
        var bytesByBucket = (await files.Where(f => f.DateAdded >= fromUtc && f.DateAdded < toUtc).Select(f => new { f.DateAdded, f.Size })
                .ToListAsync(ct))
            .GroupBy(f => Bucket(f.DateAdded)).ToDictionary(g => g.Key, g => g.Sum(f => f.Size));

        List<LibraryGrowthDto> growth = [];
        var cursor = useDays ? from : new DateOnly(from.Year, from.Month, 1);
        while (cursor <= to) {
            var bucket = cursor.ToString(format, Inv);
            var added = seriesByBucket.GetValueOrDefault(bucket);
            var bytes = bytesByBucket.GetValueOrDefault(bucket);
            running += added;
            runningBytes += bytes;

            if (growth.Count > 0 || running > 0 || runningBytes > 0)
                growth.Add(new LibraryGrowthDto(bucket, added, running, bytes, runningBytes));
            cursor = useDays ? cursor.AddDays(1) : cursor.AddMonths(1);
        }
        return growth;
    }

    async Task<IReadOnlyList<SourceReliabilityDto>> GetSourceReliabilityAsync(CancellationToken ct) {
        var since = UtcNow - ReliabilityWindow;
        var rows = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.QueuedAt >= since && (q.Status == QueueStatus.Completed || q.Status == QueueStatus.Failed))
            .Select(q => new {
            Name = q.SourceMapping != null ? q.SourceMapping.SourceName : null, q.Protocol, q.Status, q.QueuedAt, q.CompletedAt})
            .ToListAsync(ct);
        return rows.GroupBy(r => Blank(r.Name) ? r.Protocol.ToString().ToLowerInvariant() : r.Name)
            .Select(g => {
                var completed = g.Where(r => r.Status == QueueStatus.Completed).ToList();
                var failed = g.Count(r => r.Status == QueueStatus.Failed);
                var durations = completed.Where(r => r.CompletedAt.HasValue).Select(r => (r.CompletedAt!.Value - r.QueuedAt).TotalSeconds)
                    .OrderBy(s => s).ToList();
                return new SourceReliabilityDto(g.Key, completed.Count, failed, durations.Count == 0 ? null : (int)Median(durations));
            })
            .OrderByDescending(r => r.Completed + r.Failed).ThenBy(r => r.Name).ToList();
    }

    async Task<RequestSummaryDto> GetRequestSummaryAsync(CancellationToken ct) {
        var isAdmin = currentUser.Has(MakiPermission.Admin);
        var source = isAdmin ? db.SeriesRequests.IgnoreQueryFilters() : db.SeriesRequests;
        var open = await source.AsNoTracking()
            .CountAsync(r => r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing, ct);
        var since = UtcNow - RequestResolvedWindow;
        var resolved = await source.AsNoTracking().Where(r => r.ResolvedAt != null && r.ResolvedAt >= since)
            .Select(r => new { r.Created, r.ResolvedAt })
            .ToListAsync(ct);
        var hours = resolved.Select(r => (r.ResolvedAt!.Value - r.Created).TotalHours).OrderBy(h => h).ToList();
        return new RequestSummaryDto( isAdmin, open, resolved.Count, hours.Count == 0 ? null : Median(hours));
    }

    async Task<int> GetMonitorCatchesAsync(CancellationToken ct) {
        var since = UtcNow - ReliabilityWindow;
        return await db.DownloadQueue.AsNoTracking()
            .CountAsync(q =>
                q.Origin == DownloadOrigin.MonitorRefresh && q.Status == QueueStatus.Completed && q.CompletedAt != null && q.QueuedAt >= since, ct);
    }

    static double Median(List<double> sorted) {
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
    }
}
