using Maki.Sources.MangaPlus;
namespace Maki.Sources.Tests;
public class MangaPlusSourceTests {
    private static MangaPlusSource SourceFor(Dictionary<string, byte[]> responses) => new(new FakeHttpClientFactory([], responses));
    private static MangaPlusSource WithCatalog() => SourceFor(new() { ["title_list/allV2"] = FakeHttpClientFactory.BinaryFixture("mangaplus-titles.pb") });
    private static MangaPlusSource WithDetail() => SourceFor(new() { ["title_detailV3"] = FakeHttpClientFactory.BinaryFixture("mangaplus-detail.pb") });
    private static MangaPlusSource WithViewer() => SourceFor(new() { ["manga_viewer"] = FakeHttpClientFactory.BinaryFixture("mangaplus-viewer.pb") });
    [Fact] public async Task Search_matches_catalog_titles() {
        var results = await WithCatalog().SearchAsync("2.5 Dimensional Seduction"); var hit = Assert.Single(results); Assert.Equal("100282", hit.SourceSeriesId); Assert.Equal("2.5 Dimensional Seduction", hit.Title);
        Assert.Equal("https://mangaplus.shueisha.co.jp/titles/100282", hit.Url); Assert.StartsWith("https://jumpg-assets.tokyo-cdn.com/secure/title/100282/", hit.CoverUrl);
    }
    [Fact] public async Task Search_lists_every_language_edition_of_a_title_english_first() { var results = await WithCatalog().SearchAsync("Apple to Orange"); Assert.Equal(["100237", "200108"], results.Select(r => r.SourceSeriesId)); Assert.DoesNotContain("[English]", results[0].Description); Assert.StartsWith("[Spanish]", results[1].Description); }
    [Fact] public async Task ListChapters_reports_the_language_of_the_mapped_title() { var chapters = await WithDetail().ListChaptersAsync("100020"); Assert.All(chapters, c => Assert.Equal("en", c.Language)); }
    [Fact] public async Task ListChapters_throws_for_an_unmapped_non_null_language_id() {
        var source = SourceFor(new() { ["title_detailV3"] = [0x0a, 0x06, 0x42, 0x04, 0x0a, 0x02, 0x38, 0x08] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("100020"));
    }
    [Fact] public async Task GetSeries_reads_the_title_block_and_overview() { var detail = await WithDetail().GetSeriesAsync("100020"); Assert.Equal("One Piece", detail.Title); Assert.StartsWith("As a child, Monkey D. Luffy", detail.Description); Assert.StartsWith("https://jumpg-assets.tokyo-cdn.com/secure/title/100020/", detail.CoverUrl); }
    [Fact] public async Task ListChapters_reads_every_chapter_list_in_the_group() { var chapters = await WithDetail().ListChaptersAsync("100020"); Assert.Contains(chapters, c => c.Number == 1); Assert.Contains(chapters, c => c.Number == 1188); }
    [Fact] public async Task ListChapters_dates_each_chapter_and_announces_the_next_one() {
        var source = WithDetail(); Assert.Null(source.AnnouncedNextRelease("100020")); var chapters = await source.ListChaptersAsync("100020");
        Assert.Equal(new DateTime(2026, 8, 23, 15, 0, 0, DateTimeKind.Utc), chapters.Single(c => c.Number == 1191).ReleaseDate); Assert.Equal(DateTimeKind.Utc, chapters.Single(c => c.Number == 1).ReleaseDate!.Value.Kind);
        Assert.Equal(new DateTime(2026, 9, 6, 15, 0, 0, DateTimeKind.Utc), source.AnnouncedNextRelease("100020"));
    }
    [Fact] public async Task ListChapters_maps_the_hash_prefixed_name_and_subtitle() {
        var chapters = await WithDetail().ListChaptersAsync("100020"); var first = chapters.Single(c => c.Number == 1); Assert.Equal("001", first.NumberRaw); Assert.Equal("Chapter 1: Romance Dawn", first.Title);
        Assert.Equal("1000486", first.SourceChapterId); Assert.Equal("https://mangaplus.shueisha.co.jp/viewer/1000486", first.Url);
    }
    [Fact] public async Task GetPages_carries_the_per_page_xor_key_and_skips_ad_slots() {
        var chapter = new Maki.Core.Sources.SourceChapter("mangaplus", "100020", "1000486", "1", 1, null, null, "en", null, null); var pages = await WithViewer().GetPagesAsync(chapter); Assert.Equal(3, pages.Pages.Count);
        Assert.EndsWith("/manga_page/high/1.jpg", new Uri(pages.Pages[0].Url).AbsolutePath); Assert.All(pages.Pages, p => Assert.Equal(128, p.XorKeyHex!.Length));
    }
    [Fact] public async Task An_error_response_throws_the_english_popup_subject() {
        var source = SourceFor(new() { ["title_list/allV2"] = FakeHttpClientFactory.BinaryFixture("mangaplus-banned.pb") });
        var error = await Assert.ThrowsAsync<SourceErrorException>(() => source.SearchAsync("one piece")); Assert.StartsWith("Account Banned: ", error.Message);
    }
    [Fact] public async Task A_subscriber_only_chapter_reads_as_not_found_so_the_next_source_is_tried() {
        var source = SourceFor(new() { ["manga_viewer"] = FakeHttpClientFactory.BinaryFixture("mangaplus-viewer-subscription.pb") });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(new SourceChapter("mangaplus", "100188", "1013145", null, null, null, null, "en", null)));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, error.StatusCode); Assert.Contains("Invalid user access(11302)", error.Message);
    }
}
