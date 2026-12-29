using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Kind"><c>story</c>, <c>author</c> or <c>feel</c>: the one reason it is here.</param>
/// <param name="SeriesId">The caller's own copy, or null for one to add.</param>
/// <param name="ChapterId">The chapter to read next in that copy, when one is on disk.</param>
public sealed record SeriesAfterPick(string Kind, MangaBakaRecommendation Item, int? SeriesId, int? ChapterId);

/// <param name="CanArchive">Archiving is offered: the caller may, and everyone who read the series has finished it.</param>
public sealed record SeriesAfterDto(IReadOnlyList<SeriesAfterPick> Picks, bool CanArchive);

/// <summary>
/// What to read after a finished series: the next part of its story, another by the same author and the
/// closest in feel, at most one of each. All of it comes from the local dump and the pool the "More like
/// this" rail already keeps. What the reader hid, dismissed, finished or may not see is left out.
/// </summary>
public class SeriesAfterService(
    MakiDbContext db,
    ICurrentUser currentUser,
    MangaBakaLocalStore store,
    SimilarSeriesService similar,
    CatalogueIndexCache catalogue,
    RecommendationFeedbackService feedback,
    HiddenContentService hidden)
{
    /// <summary>How long the page waits for the credit index. It loads in about 8 ms unless a new dump just came in.</summary>
    private static readonly TimeSpan CreditWait = TimeSpan.FromMilliseconds(250);

    private const int AuthorPool = 40;

    /// <summary>The relations worth going on with, nearest to the story first.</summary>
    private static readonly string[] StoryOrder = ["Sequel", "Main story", "Prequel", "Side story", "Spin-off"];

    /// <summary>Null when there is nothing to suggest, or the caller said "not now" since they finished it.</summary>
    public async Task<SeriesAfterDto?> ForAsync(int seriesId, DateTime? finishedAt, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series?.MangaBakaId is not int seed || !await store.IsAvailableAsync(ct))
        {
            return null;
        }

        var dismissed = await db.UserSeriesStates.AsNoTracking()
            .Where(s => s.SeriesId == seriesId)
            .Select(s => s.ArchiveHintDismissedAt)
            .FirstOrDefaultAsync(ct);
        if (dismissed is not null && !(dismissed < finishedAt))
        {
            return null;
        }

        var ratings = ContentRating.Allowed(currentUser.MaxContentRating);
        var story = (await store.GetRelatedAsync([seed], [seed], ratings, ct))
            .OrderBy(r => Array.IndexOf(StoryOrder, r.RelationKind) is >= 0 and var at ? at : StoryOrder.Length)
            .ThenBy(r => r.Year ?? int.MaxValue)
            .ToList();
        var authored = await store.GetByIdsAsync(await WorksByAuthorAsync(seed, ct), ratings, ct);
        var feel = await similar.GetAsync(seed, ratings, ct);

        var candidates = story.Concat(authored).Concat(feel).ToList();
        var ids = candidates.Select(IdOf).Where(id => id is <= int.MaxValue).Select(id => (int?)id).Distinct().ToList();
        var owned = await OwnedAsync(ids, ct);
        var skip = await feedback.SuppressedAsync(currentUser.UserId, ct);
        skip.UnionWith(owned.Values.Where(o => o.Done).Select(o => o.MangaBakaId));
        skip.UnionWith(await ElsewhereAsync(ids, owned, ct));
        skip.Add(seed);
        var hides = await hidden.PredicateAsync(candidates, ct);
        // Another edition or part of the same work is no answer to who else or what else.
        var ofTheStory = (await store.GetSameWorkIdsAsync(seed, ct: ct)).Concat(story.Select(IdOf).OfType<long>()).ToHashSet();

        var chosen = new List<(string Kind, MangaBakaRecommendation Item)>();
        void Take(string kind, IEnumerable<MangaBakaRecommendation> from)
        {
            if (from.FirstOrDefault(r => IdOf(r) is { } id && !skip.Contains(id) && hides?.Invoke(id) != true) is { } pick)
            {
                chosen.Add((kind, pick));
                skip.Add(IdOf(pick)!.Value);
            }
        }

        Take("story", story);
        Take("author", authored.Where(r => IdOf(r) is { } id && !ofTheStory.Contains(id)));
        Take("feel", feel.Where(r => IdOf(r) is { } id && !ofTheStory.Contains(id)));
        if (chosen.Count == 0)
        {
            return null;
        }

        var mine = chosen.Select(c => owned.GetValueOrDefault(IdOf(c.Item)!.Value)?.SeriesId).OfType<int>().ToList();
        var next = await new ContinueReadingService(db).NextForAsync(mine, ct, followPass: true);
        return new SeriesAfterDto(
            [.. chosen.Select(c =>
            {
                var own = owned.GetValueOrDefault(IdOf(c.Item)!.Value)?.SeriesId;
                return new SeriesAfterPick(c.Kind, c.Item.SlimForWire(), own,
                    own is int id ? next.GetValueOrDefault(id)?.ChapterId : null);
            })],
            currentUser.Has(MakiPermission.ArchiveSeries) &&
            await SeriesArchiveService.FinishedByAllAsync(db, series, ct));
    }

    private static long? IdOf(MangaBakaRecommendation item) => long.TryParse(item.ProviderId, out var id) ? id : null;

    private sealed record Owned(int SeriesId, long MangaBakaId, bool Done);

    /// <summary>
    /// Which of <paramref name="ids"/> the caller's library holds, by catalogue id: of two copies the one
    /// that isn't archived, then the older. Done means there is no reason to send them there: finished, dropped or archived.
    /// </summary>
    private async Task<Dictionary<long, Owned>> OwnedAsync(List<int?> ids, CancellationToken ct) =>
        (await db.Series.AsNoTracking()
            .Where(s => ids.Contains(s.MangaBakaId))
            .OrderBy(s => s.ArchivedAt != null).ThenBy(s => s.Id)
            .Select(s => new Owned(
                s.Id,
                s.MangaBakaId!.Value,
                s.ArchivedAt != null ||
                db.ReadingStates.Any(r => r.SeriesId == s.Id && r.Finished) ||
                db.UserSeriesStates.Any(u => u.SeriesId == s.Id &&
                    (u.Status == ReadingStatus.Completed || u.Status == ReadingStatus.Dropped))))
            .ToListAsync(ct))
        .GroupBy(o => o.MangaBakaId)
        .ToDictionary(g => g.Key, g => g.First());

    /// <summary>In the library, but in a folder the caller has no access to: not theirs, and not to be added either.</summary>
    private async Task<IEnumerable<long>> ElsewhereAsync(
        List<int?> ids, Dictionary<long, Owned> owned, CancellationToken ct) =>
        currentUser.AllRootFolders
            ? []
            : (await db.Series.IgnoreQueryFilters().AsNoTracking()
                .Where(s => ids.Contains(s.MangaBakaId))
                .Select(s => (long)s.MangaBakaId!.Value)
                .ToListAsync(ct)).Where(id => !owned.ContainsKey(id));

    /// <summary>The works of whoever wrote it, most read first. Empty while the credit index is not at hand.</summary>
    private async Task<IReadOnlyList<long>> WorksByAuthorAsync(long seed, CancellationToken ct)
    {
        if (!(await store.GetHopFactsAsync([seed], ct)).TryGetValue(seed, out var facts))
        {
            return [];
        }

        CatalogueIndexes? indexes;
        try
        {
            indexes = catalogue.GetIfReady() ??
                      await Task.Run(() => catalogue.GetAsync(CancellationToken.None), ct).WaitAsync(CreditWait, ct);
        }
        catch (TimeoutException)
        {
            return [];
        }

        if (indexes?.Credits is not { IsEmpty: false } credits)
        {
            return [];
        }

        foreach (var name in facts.Authors.Where(CreditNames.IsPerson))
        {
            if (credits.TryResolve(name, CreditRole.Author, out var nameId) &&
                credits.WorksOf(nameId, CreditRole.Author) is { Length: > 1 } works)
            {
                return [.. works.Take(AuthorPool)];
            }
        }

        return [];
    }
}
