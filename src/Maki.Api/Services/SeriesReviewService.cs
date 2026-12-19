namespace Maki.Api.Services;

public record SeriesReviews(IReadOnlyList<MangaReview> Reviews, IReadOnlyList<MangaReview> QuickTakes,
    IReadOnlyList<string> Unavailable)
{
    public static readonly SeriesReviews Empty = new([], [], []);
}

public class SeriesReviewService(MalReviewClient mal, AniListReviewClient aniList, KitsuReactionClient kitsu)
{
    private static readonly Task<IReadOnlyList<MangaReview>?> None = Task.FromResult<IReadOnlyList<MangaReview>?>([]);

    internal int DropExpired() => mal.DropExpired() + aniList.DropExpired() + kitsu.DropExpired();

    public async Task<SeriesReviews> GetAsync(int? malId, int? aniListId, int? kitsuId, CancellationToken ct = default)
    {
        var malTask = malId is int m ? mal.GetReviewsAsync(m, ct) : None;
        var aniListTask = aniListId is not null || malId is not null ? aniList.GetReviewsAsync(aniListId, malId, ct) : None;
        var kitsuTask = kitsuId is int k ? kitsu.GetReactionsAsync(k, ct) : None;
        await Task.WhenAll(malTask, aniListTask, kitsuTask);

        var unavailable = new List<string>();
        if (malTask.Result is null) unavailable.Add(ReviewSource.MyAnimeList);

        if (aniListTask.Result is null) unavailable.Add(ReviewSource.AniList);

        if (kitsuTask.Result is null) unavailable.Add(ReviewSource.Kitsu);

        return new SeriesReviews(
            Interleave(malTask.Result ?? [], aniListTask.Result ?? []),
            kitsuTask.Result ?? [],
            unavailable);
    }

    internal static List<MangaReview> Interleave(IReadOnlyList<MangaReview> first, IReadOnlyList<MangaReview> second)
    {
        var merged = new List<MangaReview>(first.Count + second.Count);
        for (var i = 0; i < Math.Max(first.Count, second.Count); i++)
        {
            if (i < first.Count) merged.Add(first[i]);

            if (i < second.Count) merged.Add(second[i]);
        }

        return merged;
    }
}
