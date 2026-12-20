namespace Maki.Core.Metadata;

public static class SeriesMetadataMapper {
    public static Series NewFromMetadata(SeriesMetadata metadata) {
        var now = DateTime.UtcNow;
        return new Series {
            Title = metadata.Title, SortTitle = SortTitleFor(metadata.Title), OriginalTitle = metadata.OriginalTitle,
            AltTitles = [.. metadata.AltTitles], Status = metadata.Status, Type = metadata.Type, Overview = metadata.Description,
            Year = metadata.Year, Genres = [.. metadata.Genres], Tags = [.. metadata.Tags],
            ContentRating = metadata.ContentRating, MangaBakaId = metadata.MangaBakaId, AniListId = metadata.AniListId,
            MalId = metadata.MalId, KitsuId = metadata.KitsuId, MangaUpdatesId = metadata.MangaUpdatesId,
            MangaDexUuid = metadata.MangaDexUuid, TotalChapters = metadata.TotalChapters, TotalVolumes = metadata.TotalVolumes,
            AuthorStory = metadata.AuthorStory, AuthorArt = metadata.AuthorArt, Publisher = metadata.Publisher,
            HasAnime = metadata.HasAnime, AnimeName = metadata.AnimeName, AnimeStart = metadata.AnimeStart,
            AnimeEnd = metadata.AnimeEnd, Added = now, LastMetadataRefresh = now};
    }

    public static string SortTitleFor(string title) {
        var lowered = title.ToLowerInvariant();
        foreach (var article in (string[])["the ", "a ", "an "])
            if (lowered.StartsWith(article, StringComparison.Ordinal)) return lowered[article.Length..];
        return lowered;
    }

    public static string SortTitleFromUser(string sortTitle) => sortTitle.Trim().ToLowerInvariant();
}
