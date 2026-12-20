namespace Maki.Core.Entities;

public record MetadataLink(string Site, string Url);

public static class SeriesWebLinks {
    public static List<MetadataLink> Labeled(Series series) {
        List<MetadataLink> links = [];
        if (series.MangaBakaId is int mangaBaka) links.Add(new("mangabaka", $"https://mangabaka.org/{mangaBaka}"));
        if (series.AniListId is int aniList) links.Add(new("anilist", $"https://anilist.co/manga/{aniList}"));
        if (series.MalId is int mal) links.Add(new("myanimelist", $"https://myanimelist.net/manga/{mal}"));
        if (series.KitsuId is int kitsu) links.Add(new("kitsu", $"https://kitsu.app/manga/{kitsu}"));
        if (!string.IsNullOrWhiteSpace(series.MangaUpdatesId))
            links.Add(new("mangaupdates", $"https://www.mangaupdates.com/series/{series.MangaUpdatesId}"));
        if (!string.IsNullOrWhiteSpace(series.MangaDexUuid))
            links.Add(new("mangadex", $"https://mangadex.org/title/{series.MangaDexUuid}"));
        return links;
    }

    public static List<string> For(Series series) => Labeled(series).Select(l => l.Url).ToList();
    public static string? Joined(Series series) => For(series) is { Count: > 0 } links ? string.Join(",", links) : null;
}
