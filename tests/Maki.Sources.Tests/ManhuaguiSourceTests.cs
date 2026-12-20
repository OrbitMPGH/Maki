using Maki.Sources.Manhuagui;
namespace Maki.Sources.Tests;
public class ManhuaguiSourceTests {
    private static ManhuaguiSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    [Fact] public async Task Search_parses_id_title_and_cover() {
        var source = SourceFor(new() { ["/s/"] = Fix("manhuagui-search.html") });
        var results = await source.SearchAsync("海贼王");
        NotEmpty(results);
        var first = results[0];
        Equal("1128", first.SourceSeriesId);
        Equal("ONE PIECE航海王", first.Title);
        Equal("https://cf.mhgui.com/cpic/b/1128.jpg", first.CoverUrl);
        Contains("/comic/1128/", first.Url);
    }
    [Fact] public async Task GetSeries_parses_title_status_and_cover() {
        var source = SourceFor(new() { ["/comic/1128/"] = Fix("manhuagui-series.html") });
        var detail = await source.GetSeriesAsync("1128");
        Equal("ONE PIECE航海王", detail.Title);
        Equal("Ongoing", detail.Status);
        Equal("https://cf.mhgui.com/cpic/h/1128.jpg", detail.CoverUrl);
        False(string.IsNullOrWhiteSpace(detail.Description));
    }
    [Fact] public async Task ListChapters_splits_chapters_and_volumes_and_skips_extras() {
        var source = SourceFor(new() { ["/comic/1128/"] = Fix("manhuagui-series.html") });
        var chapters = await source.ListChaptersAsync("1128");
        var numberedChapters = chapters.Where(c => c.Number is not null).ToList();
        var volumes = chapters.Where(c => c.Volume is not null && c.Number is null).ToList();
        Equal(516, numberedChapters.Count);
        Equal(112, volumes.Count);
        All(chapters, c => Equal("zh-Hans", c.Language));
        Equal(516 + 112, chapters.Count);
        All(chapters, c => False(string.IsNullOrEmpty(c.Title)));
        Contains(chapters, c => c.SourceChapterId == "909042" && c.Number == 1193m);
    }
    [Fact] public async Task ListChapters_tags_latest_chapter_with_release_date() {
        var source = SourceFor(new() { ["/comic/1128/"] = Fix("manhuagui-series.html") });
        var chapters = await source.ListChaptersAsync("1128");
        var latest = Single(chapters, c => c.SourceChapterId == "909042");
        Equal(new DateTime(2026, 9, 17), latest.ReleaseDate);
        All(chapters.Where(c => c.SourceChapterId != "909042"), c => Null(c.ReleaseDate));
    }
    [Fact] public async Task ListChapters_parses_audit_gated_viewstate_fallback() {
        var source = SourceFor(new() { ["/comic/99999/"] = Fix("manhuagui-viewstate.html") });
        var chapters = await source.ListChaptersAsync("99999");
        var chapter = Single(chapters);
        Equal("555111", chapter.SourceChapterId);
        Equal(5m, chapter.Number);
    }
    [Fact] public void PackedScript_stops_at_the_first_packer_tail() {
        var html = Fix("manhuagui-chapter.html") + "<script>eval(function(){}('x',10,1,'AAAA'['split']('|'),0,{}))</script>";
        var data = PackedScript.Unpack(html);
        Equal(909042, data.Cid);
        Equal(16, data.Files.Count);
    }
    [Fact] public void PackedScript_unpacks_the_chapter_fixture() {
        var html = Fix("manhuagui-chapter.html");
        var data = PackedScript.Unpack(html);
        Equal(1128, data.Bid);
        Equal(909042, data.Cid);
        Equal(16, data.Files.Count);
        Equal("0001.jpg.webp", data.Files[0]);
        Equal("/ps1/h/op/第1193话/", data.Path);
        Equal(1791463300, data.Sl.E);
        Equal("0jIfZ8oXiLbJkHmVEPieag", data.Sl.M);
    }
    [Fact] public async Task GetPages_builds_encoded_urls_with_referer() {
        var source = SourceFor(new() { ["/909042.html"] = Fix("manhuagui-chapter.html") });
        var pages = await source.GetPagesAsync(new SourceChapter("manhuagui", "1128", "909042", "第1193话", 1193, null, "第1193话", "zh-Hans", null));
        Equal(16, pages.Pages.Count);
        var first = pages.Pages[0];
        StartsWith("https://i.hamreus.com/ps1/h/op/%E7%AC%AC1193%E8%AF%9D/0001.jpg.webp?e=", first.Url);
        Equal("https://www.manhuagui.com/", first.Headers!["Referer"]);
    }
}
[Collection(BaseUrlOverrideCollection.Name)]
public class ManhuaguiBaseUrlOverrideTests {
    [Theory] [InlineData("https://mirror.example/comic/1128/", "1128")]
    [InlineData("https://www.mirror.example/comic/1128", "1128")]
    [InlineData("https://www.manhuagui.com/comic/1128/", "1128")]
    [InlineData("https://mirror.example/comic/1128/909042.html", null)]
    [InlineData("https://other.example/comic/1128/", null)]
    public void ResolveSeriesIdFromUrl_AcceptsTheOverriddenHost(string url, string? expected) { using var _ = new BaseUrlOverride("MAKI_SOURCE_MANHUAGUI_BASEURL", "https://mirror.example"); ISource source = new ManhuaguiSource(new FakeHttpClientFactory([])); Equal(expected, source.ResolveSeriesIdFromUrl(new Uri(url))); }
}
