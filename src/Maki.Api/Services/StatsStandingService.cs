using System.Globalization;
using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

public class StatsStandingService(
    MakiDbContext db, ReadingBehaviourService behaviour, UserMetricsService metrics,
    MangaBakaLocalStore mangaBaka, ICurrentUser currentUser, IMemoryCache cache, TimeProvider clock)
{
    internal static readonly TimeSpan MidwayRecent = TimeSpan.FromDays(60);
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private const int BacklogTop = 8, MidwayTop = 6, CreatorsTop = 8, CreatorMinSeries = 2, RatedTop = 12, MinRatedPairs = 3;

    private sealed record SeriesRow(
        int Id, string Title, string? CoverPath, DateTime? LastMetadataRefresh,
        string? AuthorStory, string? AuthorArt, int? MangaBakaId);

    private sealed record ProgressRow(int SeriesId, int ChapterId, bool Watched, DateTime UpdatedAt);

    public async Task<StatsStandingDto> GetAsync(int userId, CancellationToken ct)
    {
        var targetAllRootFolders = userId == currentUser.UserId
            ? currentUser.AllRootFolders
            : await db.Users.AsNoTracking().IgnoreQueryFilters()
                .Where(u => u.Id == userId).Select(u => u.AllRootFolders).FirstOrDefaultAsync(ct);

        var callerAccess = ReadingBehaviourService.AccessKey(currentUser.AllRootFolders, currentUser.RootFolderIds);
        var targetAccess = await behaviour.AccessKeyAsync(userId, targetAllRootFolders, ct);
        var key = $"standing:{currentUser.UserId}:{callerAccess}:{userId}:{targetAccess}:{StatsEventService.VisibilityVersion}";
        if (cache.TryGetValue<StatsStandingDto>(key, out var hit) && hit is not null) return hit;

        var readingBehaviour = await behaviour.GetAsync(userId, targetAllRootFolders, refresh: false, ct);
        var pace = readingBehaviour.MedianSecondsPerChapter;

        var series = await db.Series.AsNoTracking()
            .Where(s => s.Incognito != IncognitoMode.Full)
            .Select(s => new SeriesRow(s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.AuthorStory, s.AuthorArt, s.MangaBakaId))
            .ToDictionaryAsync(s => s.Id, ct);

        if (userId != currentUser.UserId)
        {
            bool Visible(int seriesId) => series.ContainsKey(seriesId);
            readingBehaviour = readingBehaviour with
            {
                Savoured = [.. readingBehaviour.Savoured.Where(b => Visible(b.SeriesId))],
                Devoured = [.. readingBehaviour.Devoured.Where(b => Visible(b.SeriesId))],
                Abandoned = [.. readingBehaviour.Abandoned.Where(b => Visible(b.SeriesId))],
                Binge = readingBehaviour.Binge is { } binge ? binge with { Examples = [.. binge.Examples.Where(e => Visible(e.SeriesId))] } : null,
                PaceByFormat = readingBehaviour.PaceByFormat?
                    .Select(f => f with { Savoured = [.. f.Savoured.Where(b => Visible(b.SeriesId))], Devoured = [.. f.Devoured.Where(b => Visible(b.SeriesId))] })
                    .ToList()
            };
        }

        var held = await db.Chapters.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.ChapterFileId != null || c.FileRemovedAt != null)
            .GroupBy(c => c.SeriesId).Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);

        var progress = (await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
                .Where(p => p.UserId == userId && p.Completed && p.UnreadAt == null &&
                            db.Chapters.IgnoreQueryFilters().Any(c => c.Id == p.ChapterId && (c.ChapterFileId != null || c.FileRemovedAt != null)))
                .Select(p => new ProgressRow(p.SeriesId, p.ChapterId, p.Watched, p.UpdatedAt)).ToListAsync(ct))
            .Where(p => series.ContainsKey(p.SeriesId)).ToList();

        var lastTouched = await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.UnreadAt == null && !p.Watched && p.PageCount > 0)
            .GroupBy(p => p.SeriesId).Select(g => new { SeriesId = g.Key, At = g.Max(p => p.UpdatedAt) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);

        var perSeries = progress.GroupBy(p => p.SeriesId).Select(g =>
        {
            var read = g.Select(p => p.ChapterId).Distinct().Count();
            var have = Math.Max(read, held.GetValueOrDefault(g.Key));
            return (SeriesId: g.Key, Read: read, Held: have, Unread: have - read,
                LastReadAt: lastTouched.GetValueOrDefault(g.Key), ReadNotWatched: g.Count(p => !p.Watched));
        }).ToList();

        static string? Cover(SeriesRow s) => SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh);

        var readBySeries = perSeries.ToDictionary(p => p.SeriesId, p => p.Read);
        var libraryUnread = held.Where(h => series.ContainsKey(h.Key))
            .Select(h => Math.Max(0, h.Value - readBySeries.GetValueOrDefault(h.Key))).Where(u => u > 0).ToList();
        var unreadTotal = libraryUnread.Sum();
        var withUnread = perSeries.Where(p => p.Unread > 0).ToList();
        var backlog = new BacklogDto(
            unreadTotal, libraryUnread.Count, pace is double secs ? unreadTotal * secs / 3600 : null,
            [.. withUnread.OrderByDescending(p => p.Unread).ThenBy(p => series[p.SeriesId].Title).Take(BacklogTop)
                .Select(p => new BacklogSeriesDto(p.SeriesId, series[p.SeriesId].Title, Cover(series[p.SeriesId]), p.Read, p.Unread))]);

        var recentAfter = clock.GetUtcNow().UtcDateTime - MidwayRecent;
        var shelved = (await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
                .Where(s => s.UserId == userId && (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped))
                .Select(s => s.SeriesId).ToListAsync(ct)).ToHashSet();
        var midway = withUnread
            .Where(p => p.ReadNotWatched > 0 && p.LastReadAt >= recentAfter && !shelved.Contains(p.SeriesId))
            .OrderByDescending(p => p.LastReadAt).Take(MidwayTop)
            .Select(p => new MidwaySeriesDto(
                p.SeriesId, series[p.SeriesId].Title, Cover(series[p.SeriesId]), p.Read, p.Held,
                pace is double s ? (int)Math.Round(p.Unread * s) : null, DateTime.SpecifyKind(p.LastReadAt, DateTimeKind.Utc)))
            .ToList();

        var creators = Creators(perSeries.Where(p => p.ReadNotWatched > 0)
            .Select(p => (series[p.SeriesId].AuthorStory, series[p.SeriesId].AuthorArt, p.ReadNotWatched)));
        var ratings = await RatingsAsync(userId, series, ct);
        var fullyRead = (await metrics.GetAsync(userId, ct)).SeriesFullyRead;

        var dto = new StatsStandingDto(readingBehaviour, backlog, midway, creators, ratings, fullyRead);
        cache.Set(key, dto, CacheFor);
        return dto;
    }

    internal static List<CreatorReturnDto> Creators(IEnumerable<(string? AuthorStory, string? AuthorArt, int ChaptersRead)> readSeries)
    {
        var byName = new Dictionary<string, (string Name, bool Story, bool Art, int Series, int Chapters)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (story, art, chapters) in readSeries)
        {
            var credits = Split(story).Select(n => (Name: n, Story: true))
                .Concat(Split(art).Select(n => (Name: n, Story: false)))
                .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var credit in credits)
            {
                var cur = byName.TryGetValue(credit.Key, out var c0) ? c0 : (Name: credit.Key, Story: false, Art: false, Series: 0, Chapters: 0);
                byName[credit.Key] = (cur.Name, cur.Story || credit.Any(c => c.Story), cur.Art || credit.Any(c => !c.Story), cur.Series + 1, cur.Chapters + chapters);
            }
        }
        return [.. byName.Values.Where(c => c.Series >= CreatorMinSeries)
            .OrderByDescending(c => c.Series).ThenByDescending(c => c.Chapters).ThenBy(c => c.Name).Take(CreatorsTop)
            .Select(c => new CreatorReturnDto(c.Name, c.Story, c.Art, c.Series, c.Chapters))];

        static IEnumerable<string> Split(string? credits) =>
            (credits ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task<RatingGapDto?> RatingsAsync(int userId, Dictionary<int, SeriesRow> series, CancellationToken ct)
    {
        var rated = (await db.UserSeriesStates.AsNoTracking().IgnoreQueryFilters()
                .Where(s => s.UserId == userId && s.Rating != null)
                .Select(s => new { s.SeriesId, Rating = s.Rating!.Value }).ToListAsync(ct))
            .Where(r => series.TryGetValue(r.SeriesId, out var s) && s.MangaBakaId != null).ToList();
        if (rated.Count < MinRatedPairs || !await mangaBaka.IsAvailableAsync(ct)) return null;

        var community = (await mangaBaka.GetByIdsAsync([.. rated.Select(r => (long)series[r.SeriesId].MangaBakaId!.Value).Distinct()], ct: ct))
            .Where(m => m.Rating != null).ToDictionary(m => m.ProviderId, m => m.Rating!.Value / 10.0);

        return RatingGap(rated
            .Select(r => (Row: series[r.SeriesId], r.Rating, Key: series[r.SeriesId].MangaBakaId!.Value.ToString(CultureInfo.InvariantCulture)))
            .Where(r => community.ContainsKey(r.Key))
            .Select(r => new RatedSeriesDto(r.Row.Id, r.Row.Title, SeriesDto.CoverUrlFor(r.Row.Id, r.Row.CoverPath, r.Row.LastMetadataRefresh), r.Rating, community[r.Key]))
            .ToList());
    }

    internal static RatingGapDto? RatingGap(IReadOnlyList<RatedSeriesDto> pairs) =>
        pairs.Count < MinRatedPairs ? null : new RatingGapDto(
            pairs.Average(p => p.Yours - p.Community), pairs.Count,
            [.. pairs.OrderByDescending(p => Math.Abs(p.Yours - p.Community)).ThenBy(p => p.Title).Take(RatedTop)]);
}
