namespace Maki.Core.Tests;
public class SeriesWebLinksTests {
    [Fact] public void AllIds() {
        var series = new Series { MangaBakaId = 377, AniListId = 30013, MalId = 21, MangaUpdatesId = "d2ttegm", MangaDexUuid = "a1c7c817-4e59-43b7-9365-09675a149a6f" };
        Equal(["https://mangabaka.org/377", "https://anilist.co/manga/30013", "https://myanimelist.net/manga/21", "https://www.mangaupdates.com/series/d2ttegm", "https://mangadex.org/title/a1c7c817-4e59-43b7-9365-09675a149a6f"], SeriesWebLinks.For(series));
        Equal("https://mangabaka.org/377,https://anilist.co/manga/30013,https://myanimelist.net/manga/21," + "https://www.mangaupdates.com/series/d2ttegm,https://mangadex.org/title/a1c7c817-4e59-43b7-9365-09675a149a6f", SeriesWebLinks.Joined(series));
    }
    [Fact] public void NoIds() { var series = new Series(); Empty(SeriesWebLinks.For(series)); Null(SeriesWebLinks.Joined(series)); }
    [Fact] public void BlankStringIdsAreSkipped() {
        var series = new Series { MangaBakaId = 1, MangaUpdatesId = " ", MangaDexUuid = "" };
        Equal(["https://mangabaka.org/1"], SeriesWebLinks.For(series));
    }
}
