using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

/// <summary>
/// Where a reader stands over all time: how they read, what is left and what is nearest its end, which
/// creators they keep coming back to, and how their ratings sit against the community's.
/// <para>
/// Per-user rows are read with filters off and an explicit user, because an admin may be looking at
/// somebody else. The <c>Series</c> reads keep the caller's filter, same as
/// <see cref="ActivityStatsService"/>: a series outside the caller's root folders never contributes a
/// title or a cover. Fully incognito series are left out everywhere, since their progress rows are
/// still written.
/// </para>
/// </summary>
public class StatsStandingService(
    MakiDbContext db,
    ReadingBehaviourService behaviour,
    UserMetricsService metrics,
    MangaBakaLocalStore mangaBaka,
    ICurrentUser currentUser,
    IMemoryCache cache)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    internal const int FinishNextTop = 24;
    private const int MinSittings = 3;
    private const int CreatorsTop = 8;
    private const int CreatorMinSeries = 2;
    private const int RatedTop = 12;
    private const int MinRatedPairs = 3;

    private sealed record SeriesRow(
        int Id, string Title, string? CoverPath, DateTime? LastMetadataRefresh,
        string? AuthorStory, string? AuthorArt, int? MangaBakaId, SeriesStatus Status, int? TotalChapters,
        bool Archived);

    private sealed record ProgressRow(int SeriesId, int ChapterId, bool Watched);

    /// <param name="userId">Resolved through <see cref="UserViewResolver"/>; no permission check here.</param>
    public async Task<StatsStandingDto> GetAsync(int userId, CancellationToken ct)
    {
        var targetAllRootFolders = userId == currentUser.UserId
            ? currentUser.AllRootFolders
            : await db.Users.AsNoTracking().IgnoreQueryFilters()
                .Where(u => u.Id == userId)
                .Select(u => u.AllRootFolders)
                .FirstOrDefaultAsync(ct);

        // The series rows come from the caller's folders and the behaviour lists from the target's,
        // so both grant sets are in the key: a revoked folder must not survive in the cache.
        var callerAccess = ReadingBehaviourService.AccessKey(currentUser.AllRootFolders, currentUser.RootFolderIds);
        var targetAccess = await behaviour.AccessKeyAsync(userId, targetAllRootFolders, ct);
        var dropped = await behaviour.DroppedKeyAsync(userId, ct);
        var key = $"standing:{currentUser.UserId}:{callerAccess}:{userId}:{targetAccess}:{StatsEventService.VisibilityVersion}:{dropped}";
        if (cache.TryGetValue<StatsStandingDto>(key, out var hit) && hit is not null)
        {
            return hit;
        }

        // Behaviour counts what the target can see. For somebody else, that is their own folder
        // grants, read off their account rather than borrowed from the admin asking, so the
        // aggregate numbers are scoped to the target's own folders; only the named lists are
        // trimmed to the caller's.
        var readingBehaviour = await behaviour.GetAsync(userId, targetAllRootFolders, refresh: false, ct);
        var pace = readingBehaviour.MedianSecondsPerChapter;

        var series = await db.Series.AsNoTracking()
            .Where(s => s.Incognito != IncognitoMode.Full)
            .Select(s => new SeriesRow(
                s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.AuthorStory, s.AuthorArt, s.MangaBakaId,
                s.Status, s.TotalChapters, s.ArchivedAt != null))
            .ToDictionaryAsync(s => s.Id, ct);

        if (userId != currentUser.UserId)
        {
            // The named lists come from the target's folders; the caller only sees titles in theirs.
            // Every list that names a series is trimmed, the binge examples and per-format pace too.
            bool Visible(int seriesId) => series.ContainsKey(seriesId);
            readingBehaviour = readingBehaviour with
            {
                Savoured = [.. readingBehaviour.Savoured.Where(b => Visible(b.SeriesId))],
                Devoured = [.. readingBehaviour.Devoured.Where(b => Visible(b.SeriesId))],
                Abandoned = [.. readingBehaviour.Abandoned.Where(b => Visible(b.SeriesId))],
                Dropped = [.. readingBehaviour.Dropped?.Where(b => Visible(b.SeriesId)) ?? []],
                Binge = readingBehaviour.Binge is { } binge
                    ? binge with { Examples = [.. binge.Examples.Where(e => Visible(e.SeriesId))] }
                    : null,
                PaceByFormat = readingBehaviour.PaceByFormat?
                    .Select(f => f with
                    {
                        Savoured = [.. f.Savoured.Where(b => Visible(b.SeriesId))],
                        Devoured = [.. f.Devoured.Where(b => Visible(b.SeriesId))]
                    })
                    .ToList()
            };
        }

        var held = await db.Chapters.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.ChapterFileId != null || c.FileRemovedAt != null)
            .GroupBy(c => c.SeriesId)
            .Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);

        // ReadCounts.Read semantics for the target: completed on a downloaded chapter, watched
        // included, because a watched run is not left to read.
        var progress = (await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
                .Where(p => p.UserId == userId && p.Completed && p.UnreadAt == null &&
                            db.Chapters.IgnoreQueryFilters().Any(c => c.Id == p.ChapterId &&
                                (c.ChapterFileId != null || c.FileRemovedAt != null)))
                .Select(p => new ProgressRow(p.SeriesId, p.ChapterId, p.Watched))
                .ToListAsync(ct))
            .Where(p => series.ContainsKey(p.SeriesId))
            .ToList();

        var perSeries = progress
            .GroupBy(p => p.SeriesId)
            .Select(g =>
            {
                var read = g.Select(p => p.ChapterId).Distinct().Count();
                var have = Math.Max(read, held.GetValueOrDefault(g.Key));
                return (SeriesId: g.Key, Read: read, Held: have, ReadNotWatched: g.Count(p => !p.Watched));
            })
            .ToList();

        string? Cover(SeriesRow s) => SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh);

        // ---- backlog ----
        // Everything the reader holds and has not read, started or not.
        var readBySeries = perSeries.ToDictionary(p => p.SeriesId, p => p.Read);
        var libraryUnread = held
            .Where(h => series.ContainsKey(h.Key))
            .Select(h => Math.Max(0, h.Value - readBySeries.GetValueOrDefault(h.Key)))
            .Where(u => u > 0)
            .ToList();
        var unreadTotal = libraryUnread.Sum();
        var backlog = new BacklogDto(
            unreadTotal,
            libraryUnread.Count,
            pace is double secs ? unreadTotal * secs / 3600 : null);

        // ---- finish next, and the series read last ----
        // Marking unread and watched ticks are not reading. Bulk ticks and imports are, but they carry the
        // time they were made, so they only date a series where nothing else does.
        var opened = (await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
                .Where(p => p.UserId == userId)
                .WhereReading()
                .GroupBy(p => p.SeriesId)
                .Select(g => new
                {
                    SeriesId = g.Key,
                    At = g.Max(p => p.UpdatedAt),
                    ReadAt = g.Max(p => !p.BulkMarked && p.PageCount > 0 ? (DateTime?)p.UpdatedAt : null)
                })
                .ToListAsync(ct))
            .Where(o => series.ContainsKey(o.SeriesId))
            .ToList();
        var shelved = await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId &&
                        (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped))
            .ToDictionaryAsync(s => s.SeriesId, s => s.Status, ct);
        var left = await UnreadOnDisk.CountAsync(db, userId, [.. opened.Select(o => o.SeriesId)], ct);
        SeriesLeftDto Left(int id) => new(
            id, series[id].Title, Cover(series[id]), readBySeries.GetValueOrDefault(id), left.GetValueOrDefault(id),
            pace is double secs ? (int)Math.Round(left.GetValueOrDefault(id) * secs) : null);

        var finishNext = opened
            .Where(o => left.ContainsKey(o.SeriesId) && !shelved.ContainsKey(o.SeriesId) && !series[o.SeriesId].Archived)
            .Select(o => Left(o.SeriesId))
            .OrderBy(s => s.Left).ThenBy(s => s.Title).ThenBy(s => s.SeriesId)
            .Take(FinishNextTop)
            .ToList();
        var whole = await WholeAsync(userId, [.. finishNext.Select(s => series[s.SeriesId])], ct);
        finishNext = [.. finishNext.Select(s => whole.Contains(s.SeriesId) ? s with { Finishes = true } : s)];

        var last = opened
            .Where(o => !(shelved.TryGetValue(o.SeriesId, out var status) && status == ReadingStatus.Dropped))
            .OrderByDescending(o => o.ReadAt != null).ThenByDescending(o => o.ReadAt ?? o.At).ThenBy(o => o.SeriesId)
            .FirstOrDefault();
        var lastRead = last is null
            ? null
            : Left(last.SeriesId) with { LastReadAt = DateTime.SpecifyKind(last.ReadAt ?? last.At, DateTimeKind.Utc) };

        // ---- creators ----
        // ReadCounts.ReadFor semantics: a watched season is not a creator somebody reads.
        var creators = Creators(perSeries
            .Where(p => p.ReadNotWatched > 0)
            .Select(p => (series[p.SeriesId].AuthorStory, series[p.SeriesId].AuthorArt, p.ReadNotWatched)));

        var ratings = await RatingsAsync(userId, series, ct);
        var fullyRead = (await metrics.GetAsync(userId, ct)).SeriesFullyRead;

        var dto = new StatsStandingDto(
            readingBehaviour, backlog, finishNext, lastRead, await MedianSittingAsync(userId, ct), creators, ratings,
            fullyRead);
        cache.Set(key, dto, CacheFor);
        return dto;
    }

    /// <summary>
    /// The complete series with no chapter missing: each one is on disk or read, and the list holds every
    /// number up to the last one, which is the catalogue's when it knows of more.
    /// </summary>
    private async Task<HashSet<int>> WholeAsync(int userId, IReadOnlyList<SeriesRow> candidates, CancellationToken ct)
    {
        var complete = candidates.Where(s => s.Status == SeriesStatus.Completed).ToList();
        if (complete.Count == 0)
        {
            return [];
        }

        var ids = complete.Select(s => s.Id).ToList();
        var seen = ReadCounts.SeenFor(db, userId);
        var chapters = (await db.Chapters.AsNoTracking().IgnoreQueryFilters()
                .Where(c => ids.Contains(c.SeriesId))
                .Select(c => new
                {
                    c.SeriesId, c.Number, Missing = c.ChapterFileId == null && !seen.Any(p => p.ChapterId == c.Id)
                })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId);
        return complete
            .Where(s => chapters[s.Id].Any() && !chapters[s.Id].Any(c => c.Missing) &&
                        HasEveryNumber([.. chapters[s.Id].Select(c => c.Number)], s.TotalChapters ?? 0))
            .Select(s => s.Id)
            .ToHashSet();
    }

    /// <summary>Two copies of a chapter, or one split into 10.1 and 10.2, are one number. Without numbers, as for a one-shot, the entries count.</summary>
    private static bool HasEveryNumber(IReadOnlyList<decimal?> numbers, int total)
    {
        var whole = numbers.OfType<decimal>().Select(Math.Floor).Where(n => n >= 1).ToHashSet();
        return whole.Count == 0 ? numbers.Count >= total : whole.Count >= Math.Max(total, whole.Max());
    }

    private async Task<int?> MedianSittingAsync(int userId, CancellationToken ct)
    {
        var rows = await db.VisibleReadingSessions().AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.UserId == userId)
            .OrderBy(s => s.StartedAt)
            .ToListAsync(ct);
        var seconds = ReadingSessionService.Combine(rows)
            .Select(s => s.ActiveSeconds)
            .Where(s => s > 0)
            .Order()
            .ToList();
        return seconds.Count < MinSittings ? null : seconds[seconds.Count / 2];
    }

    /// <summary>
    /// Credits are comma-joined strings. Somebody credited for both story and art on one series
    /// counts that series once.
    /// </summary>
    internal static List<CreatorReturnDto> Creators(
        IEnumerable<(string? AuthorStory, string? AuthorArt, int ChaptersRead)> readSeries)
    {
        var byName = new Dictionary<string, (string Name, bool Story, bool Art, int Series, int Chapters)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var (story, art, chapters) in readSeries)
        {
            var credits = Split(story).Select(n => (Name: n, Story: true))
                .Concat(Split(art).Select(n => (Name: n, Story: false)))
                .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var credit in credits)
            {
                var isStory = credit.Any(c => c.Story);
                var isArt = credit.Any(c => !c.Story);
                var current = byName.TryGetValue(credit.Key, out var c0)
                    ? c0
                    : (Name: credit.Key, Story: false, Art: false, Series: 0, Chapters: 0);
                byName[credit.Key] = (current.Name, current.Story || isStory, current.Art || isArt,
                    current.Series + 1, current.Chapters + chapters);
            }
        }

        return [.. byName.Values
            .Where(c => c.Series >= CreatorMinSeries)
            .OrderByDescending(c => c.Series).ThenByDescending(c => c.Chapters).ThenBy(c => c.Name)
            .Take(CreatorsTop)
            .Select(c => new CreatorReturnDto(c.Name, c.Story, c.Art, c.Series, c.Chapters))];

        static IEnumerable<string> Split(string? credits) =>
            (credits ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task<RatingGapDto?> RatingsAsync(
        int userId, Dictionary<int, SeriesRow> series, CancellationToken ct)
    {
        var rated = (await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
                .Where(s => s.UserId == userId && s.Rating != null)
                .Select(s => new { s.SeriesId, Rating = s.Rating!.Value })
                .ToListAsync(ct))
            .Where(r => series.TryGetValue(r.SeriesId, out var s) && s.MangaBakaId != null)
            .ToList();
        if (rated.Count < MinRatedPairs || !await mangaBaka.IsAvailableAsync(ct))
        {
            return null;
        }

        var community = (await mangaBaka.GetByIdsAsync(
                [.. rated.Select(r => (long)series[r.SeriesId].MangaBakaId!.Value).Distinct()], ct: ct))
            .Where(m => m.Rating != null)
            .ToDictionary(m => m.ProviderId, m => m.Rating!.Value / 10.0);

        return RatingGap(rated
            .Select(r => (Row: series[r.SeriesId], r.Rating))
            .Where(r => community.ContainsKey(r.Row.MangaBakaId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Select(r => new RatedSeriesDto(
                r.Row.Id, r.Row.Title, SeriesDto.CoverUrlFor(r.Row.Id, r.Row.CoverPath, r.Row.LastMetadataRefresh),
                r.Rating,
                community[r.Row.MangaBakaId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
            .ToList());
    }

    /// <summary>Null under three pairs: a mean of one or two ratings is an anecdote.</summary>
    internal static RatingGapDto? RatingGap(IReadOnlyList<RatedSeriesDto> pairs)
    {
        if (pairs.Count < MinRatedPairs)
        {
            return null;
        }

        return new RatingGapDto(
            pairs.Average(p => p.Yours - p.Community),
            pairs.Count,
            [.. pairs
                .OrderByDescending(p => Math.Abs(p.Yours - p.Community)).ThenBy(p => p.Title)
                .Take(RatedTop)]);
    }
}
