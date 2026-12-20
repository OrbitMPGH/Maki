using Maki.Sources.MangaLib;
namespace Maki.Sources.Tests;
public class MangaLibSourceTests {
    private static MangaLibSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static MangaLibSource WithSearch() => SourceFor(new() { ["api/manga?q="] = Fix("mangalib-search.json") });
    private static MangaLibSource WithSeries() => SourceFor(new() { ["api/manga/206--one-piece?"] = Fix("mangalib-series.json") });
    private static MangaLibSource WithChapters() => SourceFor(new() { ["api/manga/206--one-piece/chapters"] = Fix("mangalib-chapters.json") });
    [Fact] public async Task Search_maps_hits_preferring_the_english_title() {
        var results = await WithSearch().SearchAsync("one piece");
        Equal(5, results.Count);
        Equal("206--one-piece", results[0].SourceSeriesId);
        Equal("One Piece", results[0].Title);
        Equal("One Piece A", results[1].Title);
        Equal("https://mangalib.me/ru/manga/206--one-piece", results[0].Url);
        Equal("https://cover.cdnlibs.org/uploads/cover/one-piece/cover/89a48c0c-4c5d-4636-8143-5933ae1da6bb.jpg", results[0].CoverUrl);
    }
    [Fact] public async Task Search_falls_back_to_original_title() { var results = await WithSearch().SearchAsync("one piece"); Equal("One Piece Special - Roronoa Zoro Falls Into the Sea", results[3].Title); Equal("One piece dj - Sani de Kakurenbo", results[4].Title); }
    [Fact] public async Task Search_returns_null_cover_when_the_row_carries_none() { var results = await WithSearch().SearchAsync("one piece"); Null(results[4].CoverUrl); }
    [Fact] public async Task GetSeries_reads_title_status_cover_and_joins_summary_paragraphs() {
        var detail = await WithSeries().GetSeriesAsync("206--one-piece");
        Equal("Ван Пис", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://mangalib.me/ru/manga/206--one-piece", detail.Url);
        Equal("https://cover.cdnlibs.org/uploads/cover/one-piece/cover/89a48c0c-4c5d-4636-8143-5933ae1da6bb.jpg", detail.CoverUrl);
        Equal("Gold Roger was king of the pirates. His last words sent the world into an age of pirates.\n" + "A rookie named Luffy sets sail to find the One Piece.", detail.Description);
    }
    [Fact] public async Task ListChapters_picks_the_first_open_branch_and_skips_fully_closed_chapters() {
        var chapters = await WithChapters().ListChaptersAsync("206--one-piece");
        Equal([null, null, 1m, 2.5m], chapters.Select(c => c.Number));
        var first = chapters.Single(c => c.Number == 1m);
        Equal("1|1|3978", first.SourceChapterId);
        Equal("ru", first.Language);
        Equal(1, first.Volume);
        Equal("Прототип", first.Title);
        Equal(Utc(2021, 6, 14, 0, 54, 44), first.ReleaseDate);
        var second = chapters.Single(c => c.Number == 2.5m);
        Equal("1|2.5|4002", second.SourceChapterId);
        Null(second.Title);
        Equal(Utc(2021, 6, 21), second.ReleaseDate);
    }
    [Fact] public async Task ListChapters_keeps_a_titled_extra_with_no_number_and_a_null_number() { var chapters = await WithChapters().ListChaptersAsync("206--one-piece"); var announcement = chapters.Single(c => c.SourceChapterId == "1||4004"); Null(announcement.Number); Equal("Announcement only", announcement.Title); }
    [Fact] public async Task ListChapters_builds_a_fallback_title_for_an_untitled_extra_with_no_number() { var chapters = await WithChapters().ListChaptersAsync("206--one-piece"); var extra = chapters.Single(c => c.SourceChapterId == "2||4005"); Null(extra.Number); Equal("Vol. 2 extra", extra.Title); }
    [Fact] public async Task GetPages_orders_by_slug_and_builds_urls_from_the_download_image_server() {
        var source = SourceFor(new() { ["api/manga/206--one-piece/chapter?"] = Fix("mangalib-pages.json"), ["api/constants"] = Fix("mangalib-constants.json") });
        var pages = await source.GetPagesAsync(new SourceChapter("mangalib", "206--one-piece", "108|1194|", "1194", 1194m, 108, null, "ru", null));
        Equal(13, pages.Pages.Count);
        Equal("https://img3.cdnlibs.org//manga/one-piece/chapters/4552795/4d451765-39fd-415c-9eef-1dd693bd0b5e.jpg", pages.Pages[0].Url);
        All(pages.Pages, p => Equal("https://mangalib.me/", p.Headers!["Referer"]));
        DoesNotContain(pages.Pages, p => p.Url.Contains("img2.imglib.info"));
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_when_the_chapter_serves_no_pages() {
        var source = SourceFor(new() { ["api/manga/206--one-piece/chapter?"] = "{\"data\":{\"pages\":[]}}", ["api/constants"] = Fix("mangalib-constants.json") });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("mangalib", "206--one-piece", "1|9999|", "9999", 9999m, 1, null, "ru", null)));
    }
}
