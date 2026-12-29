using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The series page's story row: the works MangaBaka links to a series, in reading order, with the
/// caller's own copies marked. What the caller hid, dismissed or may not see is left out before the
/// places are numbered, so nothing in the answer shows that something was there.
/// </summary>
public class SeriesStoryService(
    MakiDbContext db, MangaBakaLocalStore dump, HiddenContentService hidden, ICurrentUser currentUser,
    IUserSettings userSettings)
{
    private sealed record Owned(
        int Id, int MangaBakaId, string Title, string? OriginalTitle, List<LocalizedTitle> AltTitles, string? CoverPath,
        DateTime? LastMetadataRefresh, NewChapterMonitorMode MonitorNewItems);

    /// <summary>Null when the caller has no such series.</summary>
    public async Task<SeriesStoryDto?> ForSeriesAsync(int seriesId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.MangaBakaId })
            .FirstOrDefaultAsync(ct);
        if (series is null)
        {
            return null;
        }

        if (series.MangaBakaId is not int mangaBakaId)
        {
            return SeriesStoryDto.Empty;
        }

        var story = await dump.GetStoryAsync(mangaBakaId, ContentRating.Allowed(currentUser.MaxContentRating), ct);
        if (story.Count < 2)
        {
            return SeriesStoryDto.Empty;
        }

        var ids = story.SelectMany(s => s.Ids).ToHashSet();
        var libraryIds = ids.Where(id => id <= int.MaxValue).Select(id => (int)id).ToList();
        var owned = (await db.Series.AsNoTracking()
                .Where(s => s.MangaBakaId != null && libraryIds.Contains(s.MangaBakaId.Value))
                .OrderBy(s => s.Id)
                .Select(s => new Owned(
                    s.Id, s.MangaBakaId!.Value, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath,
                    s.LastMetadataRefresh, s.MonitorNewItems))
                .ToListAsync(ct))
            // Two rows of one work: the page's own one, or the older.
            .OrderBy(s => s.Id == seriesId ? 0 : 1)
            .DistinctBy(s => s.MangaBakaId)
            .ToDictionary(s => (long)s.MangaBakaId);
        // In the library, but in a folder the caller has no access to: not theirs, and not offered as new either.
        var elsewhere = currentUser.AllRootFolders
            ? []
            : (await db.Series.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.MangaBakaId != null && libraryIds.Contains(s.MangaBakaId.Value))
                .Select(s => (long)s.MangaBakaId!.Value)
                .ToListAsync(ct)).Where(id => !owned.ContainsKey(id)).ToHashSet();
        var feedback = await FeedbackAsync(ids, ct);
        var isHidden = await hidden.PredicateAsync(ids, ct);

        var shown = story
            .Select(place => (Place: place, Owned: place.Ids.Select(id => owned.GetValueOrDefault(id)).FirstOrDefault(s => s is not null)))
            .Where(x => x.Place.Here || Shown(x.Place, x.Owned is not null))
            .ToList();
        if (shown.Count < 2)
        {
            return SeriesStoryDto.Empty;
        }

        var progress = await ProgressAsync(
            shown.Select(x => x.Owned).OfType<Owned>().ToDictionary(s => s.Id, s => s.MonitorNewItems), ct);
        var titleLanguage = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        return new SeriesStoryDto(
            shown.Any(x => !x.Place.Here && x.Place.Relation is StoryOrder.Prequel or StoryOrder.Sequel or StoryOrder.MainStory),
            [.. shown.Select((x, i) => Item(x.Place, x.Owned, i + 1))]);

        bool Shown(MangaBakaStoryItem place, bool isOwned) =>
            (isOwned || place.Pick is not null) &&
            !place.Ids.Any(id =>
                elsewhere.Contains(id) ||
                feedback.TryGetValue(id, out var refused) && (refused.Hidden || !isOwned) ||
                isHidden?.Invoke(id) == true);

        SeriesStoryItemDto Item(MangaBakaStoryItem place, Owned? own, int order)
        {
            if (own is null)
            {
                return new SeriesStoryItemDto(order, place.Relation, place.Here, Owned: false) { Item = place.Pick?.SlimForWire() };
            }

            var totals = progress.GetValueOrDefault(own.Id);
            return new SeriesStoryItemDto(order, place.Relation, place.Here, Owned: true)
            {
                SeriesId = own.Id,
                Title = SeriesDto.DisplayTitleFor(own.Title, own.OriginalTitle, own.AltTitles, titleLanguage),
                CoverUrl = SeriesDto.CoverUrlFor(own.Id, own.CoverPath, own.LastMetadataRefresh),
                Read = totals?.Read,
                Readable = totals?.Readable ?? totals?.Have ?? 0,
            };
        }
    }

    /// <summary>
    /// The works the caller turned away. <see cref="RecommendationFeedbackService.SuppressedAsync(int, CancellationToken)"/>
    /// also covers one marked as read elsewhere, which stops it being offered but is no reason to hide the caller's own copy.
    /// </summary>
    private async Task<Dictionary<long, (bool Hidden, bool Known)>> FeedbackAsync(HashSet<long> ids, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var wanted = ids.ToList();
        return (await db.RecommendationFeedback.AsNoTracking()
                .Where(x => x.UserId == currentUser.UserId && wanted.Contains(x.ProviderId))
                .Select(x => new { x.ProviderId, x.Exposure, x.Suppression, x.DismissedUntilUtc })
                .ToListAsync(ct))
            .Select(x => (x.ProviderId,
                Hidden: x.Suppression == RecommendationSuppression.Hidden ||
                        x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now,
                Known: x.Exposure != RecommendationExposure.None))
            .Where(x => x.Hidden || x.Known)
            .GroupBy(x => x.ProviderId)
            .ToDictionary(g => g.Key, g => (g.Any(x => x.Hidden), g.Any(x => x.Known)));
    }

    /// <summary>The figures the Library's cards show, for these series only.</summary>
    private async Task<Dictionary<int, SeriesProgressScope.Totals>> ProgressAsync(
        Dictionary<int, NewChapterMonitorMode> series, CancellationToken ct)
    {
        var ids = series.Keys.ToList();
        var counts = await LibraryListRows.ChapterTalliesAsync(
            db.Chapters.Where(c => ids.Contains(c.SeriesId)), ReadCounts.Read(db).Where(p => ids.Contains(p.SeriesId)),
            id => series.GetValueOrDefault(id) == NewChapterMonitorMode.None, ct);
        var read = (await ReadCounts.Read(db)
                .Where(p => ids.Contains(p.SeriesId))
                .Select(p => p.SeriesId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        return ids.ToDictionary(
            id => id, id => LibraryListRows.ProgressTotals(counts.GetValueOrDefault(id), read.Contains(id) ? 1 : null));
    }
}
