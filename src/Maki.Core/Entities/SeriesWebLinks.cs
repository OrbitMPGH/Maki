namespace Maki.Core.Entities;

/// <summary>A labeled external link for a series. <see cref="Site"/> is a stable lowercase key.</summary>
public record MetadataLink(string Site, string Url);

/// <summary>
/// External site links for a series, built from its cross-provider ids. Used for
/// the ComicInfo.xml Web field (comma-separated, Kavita-compatible), the Kavita
/// metadata push, and the clickable link buttons in the UI.
/// </summary>
public static class SeriesWebLinks
{
    /// <summary>Labeled links (site key + url) for every cross-id the series has.</summary>
    public static List<MetadataLink> Labeled(Series series)
    {
        List<MetadataLink> links = [];
        if (series.MangaBakaId is int mangaBaka)
        {
            links.Add(new("mangabaka", $"https://mangabaka.org/{mangaBaka}"));
        }

        if (series.AniListId is int aniList)
        {
            links.Add(new("anilist", $"https://anilist.co/manga/{aniList}"));
        }

        if (series.MalId is int mal)
        {
            links.Add(new("myanimelist", $"https://myanimelist.net/manga/{mal}"));
        }

        if (series.KitsuId is int kitsu)
        {
            links.Add(new("kitsu", $"https://kitsu.app/manga/{kitsu}"));
        }

        if (!string.IsNullOrWhiteSpace(series.MangaUpdatesId))
        {
            links.Add(new("mangaupdates", $"https://www.mangaupdates.com/series/{series.MangaUpdatesId}"));
        }

        if (!string.IsNullOrWhiteSpace(series.MangaDexUuid))
        {
            links.Add(new("mangadex", $"https://mangadex.org/title/{series.MangaDexUuid}"));
        }

        return links;
    }

    public static List<string> For(Series series) =>
        Labeled(series).Select(l => l.Url).ToList();

    private const string MangaBaka = "https://mangabaka.org/";

    private static readonly string[] Prefixes =
    [
        MangaBaka, "https://anilist.co/manga/", "https://myanimelist.net/manga/",
        "https://kitsu.app/manga/", "https://www.mangaupdates.com/series/", "https://mangadex.org/title/",
    ];

    public static bool IsMangaBaka(string url) => url.StartsWith(MangaBaka, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="url"/> has the form of a link Maki writes, for this series or another.</summary>
    public static bool IsMakiForm(string url) =>
        Prefixes.Any(prefix => url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Comma-separated form for ComicInfo Web / Kavita webLinks; null when there are none.</summary>
    public static string? Joined(Series series) =>
        For(series) is { Count: > 0 } links ? string.Join(",", links) : null;
}
