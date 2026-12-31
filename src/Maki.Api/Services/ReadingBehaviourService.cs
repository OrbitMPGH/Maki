using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>A series named as an example of how the reader reads, not of what they read.</summary>
/// <param name="Measure">
/// Median seconds per chapter in
/// <see cref="ReadingBehaviour.Savoured"/> and <see cref="ReadingBehaviour.Devoured"/>, the completion
/// fraction (0 to 1) in <see cref="ReadingBehaviour.Abandoned"/>.
/// </param>
/// <param name="LastReadAt">UTC. Only set in <see cref="ReadingBehaviour.Abandoned"/> and <see cref="ReadingBehaviour.Dropped"/>.</param>
/// <param name="ChaptersLeft">Unread chapters on disk, only set in the same two lists.</param>
public record BehaviourSeries(
    int SeriesId, string Title, string? CoverUrl, double Measure, DateTime? LastReadAt = null, int ChaptersLeft = 0);

/// <summary>
/// How long the series a reader finishes are, against the ones they stall on. Length is the
/// series' known chapter count where the catalogue has one, else what is on disk.
/// </summary>
public record LengthSweetSpot(double Finished, double Stalled, int FinishedCount, int StalledCount);

/// <summary>One series' reading, by the days it was read on.</summary>
/// <param name="PerDay">Chapters finished on each day the series was read, in order. Days without
/// reading are left out, so a two-day binge is two entries however long ago it started.</param>
public record BingeExample(
    int SeriesId, string Title, string? CoverUrl, int Chapters, int ActiveDays, int SpanDays,
    IReadOnlyList<int> PerDay);

/// <summary>
/// Whether a reader binges a series or follows it: of the series with enough dated chapters, how
/// many were read in one or two days.
/// </summary>
public record BingeHabit(int Series, int Binged, IReadOnlyList<BingeExample> Examples);

/// <summary>Pace within one reading format, with its own slow and fast series.</summary>
/// <param name="Format"><c>paged</c> or <c>strip</c> (manhwa and manhua).</param>
public record FormatPace(
    string Format, double MedianSeconds, int TimedChapters,
    IReadOnlyList<BehaviourSeries> Savoured, IReadOnlyList<BehaviourSeries> Devoured);

/// <summary>
/// How somebody reads, as opposed to what. Every field is null when there is not enough to say,
/// rather than zero: "no answer" and "the answer is nothing" are different, and a reader with no
/// timed chapters has not read infinitely fast.
/// </summary>
/// <param name="FinishRate">
/// Finished series against finished and stopped ones, so a series still being read counts for
/// neither side. Null under ten of those. Finished means read to the end of what they hold, not of
/// the series' real length: nobody can finish chapters that are not on disk, and counting them would
/// make every ongoing series look abandoned.
/// </param>
/// <param name="MedianStopPoint">
/// How far into the ones they stopped reading they got, as a share. The number behind "you bail
/// around a fifth of the way in".
/// </param>
/// <param name="MedianSecondsPerChapter">
/// Typical chapter, over the chapters that carry a time at all. Median rather than mean because a
/// single tab left open overnight moves a mean and not a median.
/// </param>
/// <param name="TimedChapters">
/// How many chapters that median rests on. Reported because the native reader is the only thing
/// that records time: an OPDS or Kavita reader can have thousands of reads and no timed ones.
/// </param>
/// <param name="BiggestDayCount">Most chapters finished in one day, in the reader's own time zone.</param>
/// <param name="Abandoned">
/// Every series that has gone quiet: unfinished, at least a tenth in, untouched for 30 days and not
/// marked as dropped. Most chapters read first.
/// </param>
/// <param name="StopPointHistogram">
/// Stopped series by how far in they are, ten buckets of a tenth each (bucket 0 is under 10%).
/// Unlike <paramref name="MedianStopPoint"/> this keeps the barely-sampled ones, so the chart shows
/// the whole shape.
/// </param>
/// <param name="SeriesReading">Unfinished series read within the last 30 days and not dropped.</param>
/// <param name="SeriesQuiet">
/// How many series are in <paramref name="Abandoned"/>, before an admin's view of it is trimmed.
/// </param>
/// <param name="Dropped">
/// The series marked as dropped at least a tenth in. With <paramref name="Abandoned"/> these are the ones
/// <paramref name="MedianStopPoint"/> is the median of.
/// </param>
public record ReadingBehaviour(
    int SeriesStarted,
    int SeriesFinished,
    double? FinishRate,
    double? MedianStopPoint,
    double? MedianSecondsPerChapter,
    int TimedChapters,
    int ChaptersRead,
    int ReadingDays,
    double? MedianChaptersPerReadingDay,
    int? BiggestDayCount,
    DateOnly? BiggestDay,
    IReadOnlyList<BehaviourSeries> Savoured,
    IReadOnlyList<BehaviourSeries> Devoured,
    IReadOnlyList<BehaviourSeries> Abandoned,
    DateTime GeneratedAt,
    IReadOnlyList<int> StopPointHistogram,
    int SeriesReading = 0,
    int SeriesQuiet = 0,
    LengthSweetSpot? Length = null,
    BingeHabit? Binge = null,
    IReadOnlyList<FormatPace>? PaceByFormat = null,
    IReadOnlyList<BehaviourSeries>? Dropped = null);

/// <summary>
/// The reading habits already implied by <c>ChapterProgress</c> and thrown away everywhere else.
///
/// <para>
/// <c>TasteWeights</c> computes depth, completion ratio and engagement per series and reduces all
/// three to one number for the recommender. The Stats page reports totals and rankings. Neither
/// ever says whether somebody finishes what they start, how fast they read, or where they give up,
/// which is what this answers.
/// </para>
///
/// <para>
/// Needs no catalogue and no index: it is entirely about the reader, so it works on an install with
/// no MangaBaka database at all.
/// </para>
/// </summary>
public class ReadingBehaviourService(
    IServiceScopeFactory scopeFactory,
    IUserSettingsStore userSettings,
    ILogger<ReadingBehaviourService> logger)
{
    /// <summary>Timed chapters a series needs before its pace is worth naming.</summary>
    private const int MinTimedForPace = 4;

    /// <summary>Timed chapters overall before a median is worth reporting at all.</summary>
    private const int MinTimedOverall = 10;

    /// <summary>Series named in each of the two pace lists.</summary>
    private const int Named = 3;

    /// <summary>The same when the other side has none, and its place is free.</summary>
    private const int NamedAlone = 6;

    /// <summary>
    /// How far from its format's median a series' own pace has to be before it is named as slow or
    /// fast. Closer than that is the reader's usual pace.
    /// </summary>
    private const double ClearPaceRatio = 1.15;

    /// <summary>Finished and stopped series together before their ratio is a finish rate.</summary>
    private const int MinSettled = 10;

    /// <summary>
    /// How far in somebody has to have got before stopping counts as abandoning rather than as not
    /// having started. One chapter of forty is a sample, not a verdict.
    /// </summary>
    private const double MinProgressToAbandon = 0.1;

    /// <summary>
    /// Days without a read before a part-read series counts as stopped, so a series somebody is in
    /// the middle of this week is not called abandoned or set against the ones they finish.
    /// </summary>
    private const int StalledAfterDays = 30;

    private const int HistogramBuckets = 10;

    /// <summary>Finished and stalled series each needed before the two lengths are compared.</summary>
    private const int MinLengthSide = 2;

    /// <summary>Dated chapters a series needs before how it was read says anything.</summary>
    private const int MinBingeChapters = 5;

    /// <summary>Series with enough dated chapters before binge-or-follow is offered.</summary>
    private const int MinBingeSeries = 3;

    /// <summary>Reading days at or under which a series counts as binged.</summary>
    private const int BingeDays = 2;

    /// <summary>Series drawn as day strips: the biggest binges and one series read over many days.</summary>
    private const int BingeExamples = 6;


    /// <summary>Timed chapters each format needs before the split is offered.</summary>
    private const int MinTimedPerFormat = 10;

    private const int CacheSlots = 40;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<(int UserId, string Access, long Visibility, string Dropped), (ReadingBehaviour Behaviour, DateTime GeneratedAt)> _cache = [];

    /// <summary>
    /// Which series a user can see, as a cache-key fragment. Part of the key so a changed grant misses
    /// the cache instead of serving titles from a folder the user has since lost.
    /// </summary>
    internal static string AccessKey(bool allRootFolders, IEnumerable<int> rootFolderIds) =>
        allRootFolders ? "*" : string.Join(',', rootFolderIds.Order());

    public async Task<string> AccessKeyAsync(int userId, bool allRootFolders, CancellationToken ct)
    {
        if (allRootFolders)
        {
            return AccessKey(true, []);
        }

        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var folders = await db.UserRootFolders.AsNoTracking().IgnoreQueryFilters()
            .Where(g => g.UserId == userId)
            .Select(g => g.RootFolderId)
            .ToListAsync(ct);
        return AccessKey(false, folders);
    }

    /// <summary>
    /// The series a user has marked as dropped, as a cache-key fragment, so marking one (or undoing
    /// it) shows at once instead of when the cache runs out.
    /// </summary>
    public async Task<string> DroppedKeyAsync(int userId, CancellationToken ct)
    {
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return string.Join(',', await DroppedAsync(db, userId, ct));
    }

    private static Task<List<int>> DroppedAsync(MakiDbContext db, int userId, CancellationToken ct) =>
        db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.Status == ReadingStatus.Dropped)
            .OrderBy(s => s.SeriesId)
            .Select(s => s.SeriesId)
            .ToListAsync(ct);

    public Task<ReadingBehaviour> GetAsync(
        ICurrentUser scope, bool refresh, CancellationToken ct = default) =>
        GetAsync(scope.UserId, scope.AllRootFolders, refresh, ct);

    /// <summary>
    /// For a named user, as the stats page's admin view needs. <paramref name="allRootFolders"/> and
    /// that user's own folder grants decide which series count, same as for a signed-in caller.
    /// </summary>
    public async Task<ReadingBehaviour> GetAsync(
        int userId, bool allRootFolders, bool refresh, CancellationToken ct = default)
    {
        var key = (userId, await AccessKeyAsync(userId, allRootFolders, ct), StatsEventService.VisibilityVersion,
            await DroppedKeyAsync(userId, ct));
        await _lock.WaitAsync(ct);
        try
        {
            if (!refresh &&
                _cache.TryGetValue(key, out var hit) &&
                DateTime.UtcNow - hit.GeneratedAt < CacheFor)
            {
                return hit.Behaviour;
            }

            var behaviour = await BuildAsync(userId, allRootFolders, ct);
            _cache[key] = (behaviour, DateTime.UtcNow);

            while (_cache.Count > CacheSlots)
            {
                _cache.Remove(_cache.MinBy(kv => kv.Value.GeneratedAt).Key);
            }

            return behaviour;
        }
        finally
        {
            _lock.Release();
        }
    }

    private sealed record ProgressRow(
        int SeriesId, int ReadSeconds, int PageCount, DateTime FinishedAt, bool BulkMarked, bool External);

    private sealed record SeriesInfo(string Title, string? CoverUrl, string? Type, int? TotalChapters);

    private async Task<ReadingBehaviour> BuildAsync(int userId, bool allRootFolders, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var timeZone = await UserTimeZone.ResolveAsync(userSettings, userId, ct);

        List<ProgressRow> progress;
        Dictionary<int, int> downloaded;
        Dictionary<int, (string Title, string? CoverUrl)> titles;
        Dictionary<int, SeriesInfo> info;
        Dictionary<int, DateTime> lastRead;
        Dictionary<int, DateTime> nextArrived;
        int firstChapterOpen;
        HashSet<int> dropped;
        Dictionary<int, int> left;
        using (var dbScope = scopeFactory.CreateScope())
        {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(userId, allRootFolders);

            // Visible, non-incognito series only, resolved under the scoped query so root-folder
            // visibility applies; the progress read below bypasses filters and intersects with this.
            var visible = await db.Series
                .Where(s => s.Incognito != IncognitoMode.Full)
                .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.Type, s.TotalChapters })
                .ToListAsync(ct);
            var visibleIds = visible.Select(v => v.Id).ToHashSet();
            titles = visible.ToDictionary(
                v => v.Id,
                v => (v.Title, SeriesDto.CoverUrlFor(v.Id, v.CoverPath, v.LastMetadataRefresh)));
            info = visible.ToDictionary(
                v => v.Id,
                v => new SeriesInfo(v.Title, titles[v.Id].CoverUrl, v.Type, v.TotalChapters));

            // Watched chapters are excluded on the same rule ReadCounts.ReadFor uses: ticking off an
            // anime season is not reading, and it carries no time and no page count to measure.
            var rows = await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => p.UserId == userId && p.Completed && !p.Watched)
                .Select(p => new ProgressRow(p.SeriesId, p.ReadSeconds, p.PageCount, p.CompletedAt ?? p.UpdatedAt, p.BulkMarked, p.External))
                .ToListAsync(ct);
            progress = [.. rows.Where(r => visibleIds.Contains(r.SeriesId))];

            downloaded = await db.Chapters.IgnoreQueryFilters()
                .Where(c => visibleIds.Contains(c.SeriesId) && (c.ChapterFileId != null || c.FileRemovedAt != null))
                .GroupBy(c => c.SeriesId)
                .Select(g => new { SeriesId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);

            // A chapter half read yesterday, or read a second time, is reading too. Bulk ticks and
            // imports carry the day they were made, so they only stand in where nothing else does.
            var touched = await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => p.UserId == userId && p.UnreadAt == null && !p.Watched && !p.BulkMarked && p.PageCount > 0)
                .GroupBy(p => p.SeriesId)
                .Select(g => new { SeriesId = g.Key, At = g.Max(p => p.UpdatedAt) })
                .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);

            dropped = [.. await DroppedAsync(db, userId, ct)];

            // Opened, with no chapter finished yet: being read all the same.
            var finishedAny = progress.Select(p => p.SeriesId).ToHashSet();
            firstChapterOpen = touched.Count(x => visibleIds.Contains(x.Key) && downloaded.ContainsKey(x.Key)
                && !finishedAny.Contains(x.Key)
                && !dropped.Contains(x.Key) && started - x.Value < TimeSpan.FromDays(StalledAfterDays));

            // Except the sync with Kavita or a tracker: after its first day, when it brings in years of
            // reading at once, a chapter it adds was read since the pass before.
            var syncedFrom = progress.Where(p => p.External).Min(p => (DateTime?)p.FinishedAt)?.AddDays(1);
            lastRead = progress.GroupBy(p => p.SeriesId).ToDictionary(g => g.Key, g =>
            {
                if (!touched.TryGetValue(g.Key, out var at)) return g.Max(p => p.FinishedAt);
                var synced = g.Where(p => p.External && p.FinishedAt >= syncedFrom).Max(p => (DateTime?)p.FinishedAt);
                return synced > at ? synced.Value : at;
            });

            left = await UnreadOnDisk.CountAsync(
                db, userId,
                [.. lastRead.Where(l => dropped.Contains(l.Key) || started - l.Value >= TimeSpan.FromDays(StalledAfterDays))
                    .Select(l => l.Key)], ct);

            // Waiting for a chapter is not being away: with nothing left to read, the days count from
            // the first unread chapter that came in. A replaced file says nothing about when that was.
            var idle = lastRead.Where(l => started - l.Value >= TimeSpan.FromDays(StalledAfterDays))
                .Select(l => l.Key).ToList();
            var unread = db.Chapters.IgnoreQueryFilters()
                .Where(c => idle.Contains(c.SeriesId) && c.ChapterFileId != null
                    && !db.ChapterProgress.IgnoreQueryFilters().Any(p =>
                        p.UserId == userId && p.ChapterId == c.Id && p.Completed));
            var backlog = (await unread
                .Where(c => !db.ChapterFiles.Where(ChapterFile.IsNewContent).Any(f => f.Id == c.ChapterFileId))
                .Select(c => c.SeriesId).Distinct().ToListAsync(ct)).ToHashSet();
            nextArrived = (await unread
                .Join(db.ChapterFiles, c => c.ChapterFileId, f => f.Id, (c, f) => new { c.SeriesId, f.DateAdded })
                .GroupBy(x => x.SeriesId)
                .Select(g => new { SeriesId = g.Key, At = g.Min(x => x.DateAdded) })
                .ToListAsync(ct)).Where(x => !backlog.Contains(x.SeriesId)).ToDictionary(x => x.SeriesId, x => x.At);
        }

        if (progress.Count == 0)
        {
            return new ReadingBehaviour(
                0, 0, null, null, null, 0, 0, 0, null, null, null, [], [], [], DateTime.UtcNow,
                new int[HistogramBuckets]);
        }

        var bySeries = progress.GroupBy(p => p.SeriesId).ToList();

        // ---- finishing ----
        var completion = new List<(int SeriesId, double Fraction, int Read)>();
        foreach (var group in bySeries)
        {
            var held = downloaded.GetValueOrDefault(group.Key);
            if (held <= 0)
            {
                continue; // read chapters that are no longer on disk: no denominator to judge by
            }

            completion.Add((group.Key, Math.Min(1.0, (double)group.Count() / held), group.Count()));
        }

        var seriesStarted = completion.Count;
        var seriesFinished = completion.Count(c => c.Fraction >= 1.0);
        var unfinished = completion.Where(c => c.Fraction < 1.0).ToList();

        // The one place that decides a series has stopped; the list, the median, the chart, the
        // finish rate and the length comparison all read it.
        bool Resting(DateTime since) => started - since >= TimeSpan.FromDays(StalledAfterDays);
        bool Stopped(int seriesId) =>
            dropped.Contains(seriesId) ||
            (Resting(lastRead[seriesId]) && !(nextArrived.TryGetValue(seriesId, out var came) && !Resting(came)));

        var stopped = unfinished.Where(u => Stopped(u.SeriesId)).ToList();
        var histogram = new int[HistogramBuckets];
        foreach (var u in stopped)
        {
            histogram[Math.Min(HistogramBuckets - 1, (int)(u.Fraction * HistogramBuckets))]++;
        }

        var abandoned = stopped.Where(u => u.Fraction >= MinProgressToAbandon).ToList();
        List<BehaviourSeries> StoppedSeries(bool given) =>
            [.. abandoned.Where(u => dropped.Contains(u.SeriesId) == given)
                .OrderByDescending(u => u.Read).ThenBy(u => u.SeriesId)
                .Select(u => new BehaviourSeries(
                    u.SeriesId, titles[u.SeriesId].Title, titles[u.SeriesId].CoverUrl, u.Fraction,
                    DateTime.SpecifyKind(lastRead[u.SeriesId], DateTimeKind.Utc), left.GetValueOrDefault(u.SeriesId)))];
        var quiet = StoppedSeries(false);
        var settled = seriesFinished + abandoned.Count;

        // ---- pace ----
        // Zero seconds means unknown, not instant: Kavita imports and OPDS page fetches never carry
        // time. Treating those as fast reading would make every imported library look like a blur.
        var timed = progress.Where(p => p.ReadSeconds > 0).ToList();
        var paceBySeries = timed
            .GroupBy(p => p.SeriesId)
            .Where(g => g.Count() >= MinTimedForPace)
            .Select(g => (SeriesId: g.Key, Median: Median([.. g.Select(p => (double)p.ReadSeconds)])!.Value))
            .ToList();

        // ---- days ----
        // Imports and bulk "mark read" ticks are dropped here rather than everywhere: they say what
        // was read but not when, so a single tick would otherwise become the reader's "biggest day"
        // for ever. Days are dated by first completion, which a re-read leaves alone. OPDS reads
        // carry no time but are real, so they count.
        var days = progress
            .Where(p => p.PageCount > 0 && !p.BulkMarked)
            .GroupBy(p => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(p.FinishedAt, timeZone)))
            .Select(g => (Day: g.Key, Count: g.Count()))
            .ToList();
        var biggest = days.Count == 0 ? default : days.MaxBy(d => d.Count);

        var formatMedians = timed
            .GroupBy(p => IsStrip(info, p.SeriesId))
            .ToDictionary(g => g.Key, g => Median([.. g.Select(p => (double)p.ReadSeconds)])!.Value);
        var pooled = SlowAndFast(paceBySeries, id => formatMedians[IsStrip(info, id)], titles);
        var behaviour = new ReadingBehaviour(
            SeriesStarted: seriesStarted,
            SeriesFinished: seriesFinished,
            FinishRate: settled >= MinSettled ? (double)seriesFinished / settled : null,
            MedianStopPoint: Median([.. abandoned.Select(u => u.Fraction)]),
            MedianSecondsPerChapter: timed.Count >= MinTimedOverall
                ? Median([.. timed.Select(p => (double)p.ReadSeconds)])
                : null,
            TimedChapters: timed.Count,
            ChaptersRead: progress.Count,
            ReadingDays: days.Count,
            MedianChaptersPerReadingDay: Median([.. days.Select(d => (double)d.Count)]),
            BiggestDayCount: days.Count == 0 ? null : biggest.Count,
            BiggestDay: days.Count == 0 ? null : biggest.Day,
            Savoured: pooled.Slow,
            Devoured: pooled.Fast,
            Abandoned: quiet,
            GeneratedAt: DateTime.UtcNow,
            StopPointHistogram: histogram,
            SeriesReading: unfinished.Count - stopped.Count + firstChapterOpen,
            SeriesQuiet: quiet.Count,
            Length: Length(completion, downloaded, info, Stopped),
            Binge: Binge(progress, timeZone, info),
            PaceByFormat: PaceByFormat(timed, paceBySeries, info, titles),
            Dropped: StoppedSeries(true));

        logger.LogInformation(
            "Built reading behaviour over {Chapters} chapter(s) in {Elapsed:F1}s",
            progress.Count, (DateTime.UtcNow - started).TotalSeconds);

        return behaviour;
    }

    /// <summary>
    /// Median length of the finished series against the stalled ones. A series' length is the larger
    /// of what is on disk and the catalogue's count, and both sides are judged against it, not
    /// against the disk alone: three downloaded chapters of a two-hundred-chapter run, all read, are
    /// a sample, not a finished long series. Stalled is read at least
    /// <see cref="MinProgressToAbandon"/> of that length and stopped, so a series being read right now
    /// is on neither side.
    /// </summary>
    private static LengthSweetSpot? Length(
        List<(int SeriesId, double Fraction, int Read)> completion,
        Dictionary<int, int> downloaded,
        Dictionary<int, SeriesInfo> info,
        Func<int, bool> stopped)
    {
        double LengthOf(int id) =>
            Math.Max(downloaded.GetValueOrDefault(id), info.TryGetValue(id, out var i) ? i.TotalChapters ?? 0 : 0);

        var measured = completion
            .Select(c => (c.SeriesId, c.Read, Length: LengthOf(c.SeriesId)))
            .Where(c => c.Length > 0)
            .Select(c => (c.SeriesId, c.Length, Share: c.Read / c.Length))
            .ToList();
        var finished = measured.Where(c => c.Share >= 1.0).Select(c => c.Length).ToList();
        var stalled = measured
            .Where(c => c.Share >= MinProgressToAbandon && c.Share < 1.0 && stopped(c.SeriesId))
            .Select(c => c.Length).ToList();
        if (finished.Count < MinLengthSide || stalled.Count < MinLengthSide)
        {
            return null;
        }

        return new LengthSweetSpot(Median(finished)!.Value, Median(stalled)!.Value, finished.Count, stalled.Count);
    }

    /// <summary>
    /// How many series were read in one or two days, over the series with
    /// <see cref="MinBingeChapters"/> dated chapters. Imports and bulk ticks carry no real date, so
    /// they are left out as the reading days are. The examples are the three biggest binges and,
    /// when there is one, the series read over the most days, so the strip shows both shapes.
    /// </summary>
    private static BingeHabit? Binge(List<ProgressRow> progress, TimeZoneInfo timeZone, Dictionary<int, SeriesInfo> info)
    {
        var series = progress
            .Where(p => p.PageCount > 0 && !p.BulkMarked && info.ContainsKey(p.SeriesId))
            .GroupBy(p => p.SeriesId)
            .Where(g => g.Count() >= MinBingeChapters)
            .Select(g =>
            {
                var days = g.Select(p => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(p.FinishedAt, timeZone)))
                    .ToList();
                var first = days.Min();
                var span = days.Max().DayNumber - first.DayNumber + 1;
                return (SeriesId: g.Key, Days: days, First: first, Span: span, Active: days.Distinct().Count());
            })
            .ToList();
        if (series.Count < MinBingeSeries)
        {
            return null;
        }

        // By calendar span, not reading days: three chapters in January and three in June is two
        // reading days and no binge.
        var binged = series.Where(x => x.Span <= BingeDays).ToList();
        var picks = binged.OrderByDescending(x => x.Days.Count).ThenBy(x => x.SeriesId).Take(BingeExamples - 1).ToList();
        var spread = series.Where(x => x.Span > BingeDays)
            .OrderByDescending(x => x.Active).ThenBy(x => x.SeriesId).FirstOrDefault();
        if (spread.Days is not null)
        {
            picks.Add(spread);
        }

        return new BingeHabit(
            series.Count,
            binged.Count,
            [.. picks.Select(x =>
            {
                var perDay = x.Days.GroupBy(d => d).OrderBy(g => g.Key).Select(g => g.Count()).ToList();
                var s = info[x.SeriesId];
                return new BingeExample(x.SeriesId, s.Title, s.CoverUrl, x.Days.Count, x.Active, x.Span, perDay);
            })]);
    }

    private static bool IsStrip(Dictionary<int, SeriesInfo> info, int seriesId) =>
        info.TryGetValue(seriesId, out var i) && (i.Type == SeriesTypes.Manhwa || i.Type == SeriesTypes.Manhua);

    /// <summary>
    /// Pace split into paged and long-strip reading, with each format's own slow and fast series.
    /// A long-strip chapter is one tall page and takes longer than a twenty-page manga chapter, so
    /// pooled lists name strips as "slow" and manga as "fast" whatever the reader's pace. Only
    /// offered when both formats have <see cref="MinTimedPerFormat"/> timed chapters; the cut is the
    /// one <see cref="ReadingTimeEstimateService"/> uses.
    /// </summary>
    private static IReadOnlyList<FormatPace>? PaceByFormat(
        List<ProgressRow> timed,
        List<(int SeriesId, double Median)> paceBySeries,
        Dictionary<int, SeriesInfo> info,
        Dictionary<int, (string Title, string? CoverUrl)> titles)
    {
        var formats = new[] { ("paged", false), ("strip", true) }
            .Select(f =>
            {
                var chapters = timed.Where(p => IsStrip(info, p.SeriesId) == f.Item2).Select(p => (double)p.ReadSeconds).ToList();
                var series = paceBySeries.Where(p => IsStrip(info, p.SeriesId) == f.Item2).ToList();
                return (Format: f.Item1, Chapters: chapters, Series: series);
            })
            .ToList();
        if (formats.Any(f => f.Chapters.Count < MinTimedPerFormat))
        {
            return null;
        }

        return [.. formats.Select(f =>
        {
            var median = Median(f.Chapters)!.Value;
            var (slow, fast) = SlowAndFast(f.Series, _ => median, titles);
            return new FormatPace(f.Format, median, f.Chapters.Count, slow, fast);
        })];
    }

    /// <summary>
    /// The series read clearly slower and clearly faster (<see cref="ClearPaceRatio"/>) than the median
    /// chapter of their own format, so no series is in both and either list can be empty.
    /// </summary>
    private static (IReadOnlyList<BehaviourSeries> Slow, IReadOnlyList<BehaviourSeries> Fast) SlowAndFast(
        IReadOnlyCollection<(int SeriesId, double Median)> paced,
        Func<int, double> usual,
        Dictionary<int, (string Title, string? CoverUrl)> titles)
    {
        var slow = paced.Where(p => p.Median >= usual(p.SeriesId) * ClearPaceRatio)
            .OrderByDescending(p => p.Median).ThenBy(p => p.SeriesId);
        var fast = paced.Where(p => p.Median * ClearPaceRatio <= usual(p.SeriesId))
            .OrderBy(p => p.Median).ThenBy(p => p.SeriesId);
        var slowest = Name(slow, titles);
        var fastest = Name(fast, titles);
        return (
            fastest.Count == 0 ? slowest : [.. slowest.Take(Named)],
            slowest.Count == 0 ? fastest : [.. fastest.Take(Named)]);
    }

    private static IReadOnlyList<BehaviourSeries> Name(
        IEnumerable<(int SeriesId, double Median)> ranked,
        Dictionary<int, (string Title, string? CoverUrl)> titles) =>
        [.. ranked
            .Where(r => titles.ContainsKey(r.SeriesId))
            .Take(NamedAlone)
            .Select(r => new BehaviourSeries(
                r.SeriesId, titles[r.SeriesId].Title, titles[r.SeriesId].CoverUrl, r.Median))];

    /// <summary>Median, or null for an empty set. Even counts take the mean of the middle pair.</summary>
    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }
}
