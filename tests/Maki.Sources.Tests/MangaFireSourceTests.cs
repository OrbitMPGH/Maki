using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Sources;
using Maki.Sources.MangaFire;

namespace Maki.Sources.Tests;

/// <summary>
/// MangaFireSource.ListChaptersAsync drives everything through MangaFireBrowser, a sealed class
/// that owns a real headless Chromium and can't be faked in a unit test. The filtering/mapping
/// logic that decides what an item's language is (MangaFireSource.BuildChapters) is pure once the
/// browser has handed back its raw items and whether the language switch it attempted succeeded,
/// so it's tested directly against hand-built item JSON instead.
/// </summary>
public class MangaFireSourceTests
{
    private static string Item(string id, decimal number, string? language) =>
        language is null
            ? $$"""{"id":{{id}},"number":{{number}},"name":"Ch. {{number}}","type":"official"}"""
            : $$"""{"id":{{id}},"number":{{number}},"name":"Ch. {{number}}","type":"official","language":"{{language}}"}""";

    [Fact]
    public void BuildChapters_labels_unlabelled_items_with_the_requested_language_when_the_switch_matched()
    {
        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug", [Item("1", 1m, null)], ["es"]);

        var chapter = Assert.Single(chapters);
        Assert.Equal("es", chapter.Language);
    }

    [Fact]
    public void BuildChapters_reads_the_volume_of_a_whole_volume_upload_listed_as_chapter_zero()
    {
        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug",
            [
                """{"id":1,"number":0,"name":"Volume 9","type":"official","language":"en"}""",
                """{"id":2,"number":0,"name":"Prologue","type":"official","language":"en"}""",
            ],
            ["en"]);

        Assert.Equal(9, chapters.Single(c => c.Title == "Volume 9").Volume);
        Assert.Null(chapters.Single(c => c.Title == "Prologue").Volume);
    }

    [Fact]
    public void EnsureLanguageMatched_throws_when_the_switch_failed()
    {
        // The switch to "es" failed, so the browser is still showing whatever language was loaded
        // before the attempt - not necessarily es. Returning [] here would read to
        // ChapterSyncService as a clean empty snapshot and delete every ChapterSourceLink, so
        // ListChaptersAsync must throw instead of ever reaching BuildChapters.
        var ex = Assert.Throws<InvalidOperationException>(
            () => MangaFireSource.EnsureLanguageMatched(languageMatched: false, requested: "es"));

        Assert.Contains("es", ex.Message);
    }

    [Fact]
    public void EnsureLanguageMatched_does_not_throw_when_the_switch_matched()
    {
        MangaFireSource.EnsureLanguageMatched(languageMatched: true, requested: "es");
    }

    [Fact]
    public void EnsurePagerAdvanced_throws_when_the_next_page_cannot_be_reached()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => MangaFireBrowser.EnsurePagerAdvanced(advanced: false, pageNo: 3, expected: 5));

        Assert.Contains("3", ex.Message);
        Assert.Contains("5", ex.Message);
    }

    [Fact]
    public void EnsurePagerAdvanced_does_not_throw_when_the_page_was_reached()
    {
        MangaFireBrowser.EnsurePagerAdvanced(advanced: true, pageNo: 3, expected: 5);
    }

    [Fact]
    public void BuildChapters_drops_unlabelled_items_when_several_languages_were_requested()
    {
        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug", [Item("1", 1m, null)], ["en", "es"]);

        Assert.Empty(chapters);
    }

    [Fact]
    public void BuildChapters_keeps_a_labelled_item()
    {
        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug", [Item("1", 1m, "es")], ["es"]);

        var chapter = Assert.Single(chapters);
        Assert.Equal("es", chapter.Language);
    }

    [Fact]
    public void BuildChapters_drops_a_labelled_item_whose_language_was_not_requested()
    {
        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug", [Item("1", 1m, "fr")], ["es"]);

        Assert.Empty(chapters);
    }

    [Fact]
    public void BuildChapters_prefers_the_official_release_when_both_exist_for_the_same_number()
    {
        const string unofficial = """{"id":1,"number":5,"name":"Ch. 5 (fan)","type":"fan"}""";
        const string official = """{"id":2,"number":5,"name":"Ch. 5","type":"official"}""";

        var chapters = MangaFireSource.BuildChapters(
            "7wypj-some-slug", [unofficial, official], ["en"]);

        var chapter = Assert.Single(chapters);
        Assert.Equal("2", chapter.SourceChapterId);
    }

    [Fact]
    public void BuildChapters_reads_the_v2_string_ids_and_snake_case_dates()
    {
        var chapters = MangaFireSource.BuildChapters(
            "6wz07-kakkoi",
            ["""{"id":"7m9vj3e","number":76,"name":"A tiny princess","volume":6,"language":"en","type":"unofficial","created_at":1792992015,"updated_at":1792992015}"""],
            ["en"]);

        var chapter = Assert.Single(chapters);
        Assert.Equal("7m9vj3e", chapter.SourceChapterId);
        Assert.Equal(76m, chapter.Number);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1792992015).UtcDateTime, chapter.ReleaseDate);
    }

    [Fact]
    public void The_v2_search_detail_links_and_pages_payloads_parse()
    {
        using var search = JsonDocument.Parse(
            """{"data":[{"id":"dkw","url":"/title/dkw-one-piece","title":"One Piece","poster":{"medium":"https://s.mfcdn.nl/p@300.webp"}}],"meta":{"last_page":1}}""");
        var hit = Assert.Single(MangaFireSource.ParseSearch(search.RootElement));
        Assert.Equal("dkw-one-piece", hit.SourceSeriesId);
        Assert.Equal("https://s.mfcdn.nl/p@300.webp", hit.CoverUrl);

        using var detail = JsonDocument.Parse(
            """
            {"data":{"id":"6wz07","title":"Kakkoi","status":"releasing","synopsis_html":"A <b>boyish</b> friend.<br>More",
             "links":[{"site":"mal","url":"https://myanimelist.net/manga/162128"},{"site":"mb","url":"https://mangabaka.org/1476"},{"site":"x","url":"https://www.cmoa.jp/title/280310/"}]}}
            """);
        var series = MangaFireSource.ParseDetail("6wz07-kakkoi", detail.RootElement);
        Assert.Equal("Kakkoi", series.Title);
        Assert.Equal("A boyish friend.\nMore", series.Description);
        var ids = MangaFireSource.ParseExternalIds(detail.RootElement);
        Assert.Equal("162128", ids["mal"]);
        Assert.Equal("1476", ids["mangabaka"]);

        using var pages = JsonDocument.Parse(
            """{"data":{"id":"7m9vj3e","pages":{"items":[{"url":"https://pw6.mfcdn2.xyz/a/p.jpg","width":1400,"height":1973},{"url":"https://pw6.mfcdn2.xyz/b/p.jpg"}]}}}""");
        var requests = MangaFireSource.ParsePages("7m9vj3e", pages.RootElement);
        Assert.Equal(["https://pw6.mfcdn2.xyz/a/p.jpg", "https://pw6.mfcdn2.xyz/b/p.jpg"], requests.Select(p => p.Url));
        Assert.Equal("https://mangafire.to/", requests[0].Headers!["Referer"]);
    }

    [Theory]
    [InlineData("https://mangafire.to/api/v2/titles/6wz07/chapters?order=desc&page=1&vrf=x", true)]
    [InlineData("https://mangafire.to/api/titles/6wz07/chapters?page=2", true)]
    [InlineData("https://mangafire.to/api/v2/titles/6wz07/recommendations?page=1", false)]
    [InlineData("https://mangafire.to/title/6wz07/chapters", false)]
    public void Chapter_list_calls_match_with_or_without_a_version(string url, bool expected) =>
        Assert.Equal(expected, MangaFireBrowser.IsChaptersUrl(url));

    [Fact]
    public void Detail_pages_and_search_calls_match_only_their_own_endpoint()
    {
        Assert.True(MangaFireBrowser.IsDetailUrl("https://mangafire.to/api/v2/titles/6wz07?vrf=x", "6wz07"));
        Assert.False(MangaFireBrowser.IsDetailUrl("https://mangafire.to/api/v2/titles/6wz07/chapters?vrf=x", "6wz07"));
        Assert.False(MangaFireBrowser.IsDetailUrl("https://mangafire.to/api/v2/titles/6wz070?vrf=x", "6wz07"));
        Assert.True(MangaFireBrowser.IsPagesUrl("https://mangafire.to/api/v2/chapters/7m9vj3e?vrf=x", "7m9vj3e"));
        Assert.True(MangaFireBrowser.IsSearchUrl("https://mangafire.to/api/v2/titles?keyword=one+piece&page=1"));
        Assert.False(MangaFireBrowser.IsSearchUrl("https://mangafire.to/api/v2/filter-options?vrf=x"));
    }

    [Theory]
    [InlineData("https://mangafire.to/api/v2/titles/m31yx?vrf=x", true)]
    [InlineData("https://mangafire.to/api/v2/chapters/7m9vj3e?vrf=x", true)]
    [InlineData("https://mangafire.to/api/v2/titles/m31yx/recommendations?page=1", false)]
    [InlineData("https://mangafire.to/api/v2/titles?keyword=carl", false)]
    [InlineData("https://mangafire.to/api/v2/me?vrf=x", false)]
    public void Only_the_title_or_chapter_endpoint_itself_can_report_a_removed_title(string url, bool expected) =>
        Assert.Equal(expected, MangaFireBrowser.IsEntityRoute(url));

    private static SourceSeriesResult Hit(string id) => new(id, id, $"https://mangafire.to/title/{id}");

    [Fact]
    public void A_moved_title_is_found_under_its_exact_slug_only()
    {
        var results = new[]
        {
            Hit("20qjl-dungeon-crawler-carl"),
            Hit("20qjl-dungeon-crawler-carl"),
            Hit("qqk6w-dungeon-crawler-our-failing-marriage"),
            Hit("kw9qr-dungeon-crawler-carll"),
        };

        var same = MangaFireSource.SameSlug("m31yx-dungeon-crawler-carl", results);

        Assert.Equal(["20qjl-dungeon-crawler-carl"], same.Select(r => r.SourceSeriesId));
        Assert.Empty(MangaFireSource.SameSlug("m31yx-dungeon-crawler-carl", [Hit("m31yx-dungeon-crawler-carl"), .. results]));
        Assert.Null(MangaFireSource.SlugOf("m31yx"));
        Assert.Null(MangaFireSource.SlugOf("m31yx-"));
    }

    [Fact]
    public void Tracker_ids_decide_between_titles_that_share_a_slug()
    {
        var ours = new Dictionary<string, string> { ["mangabaka"] = "1476" };
        IReadOnlyDictionary<string, string> Ids(string mb) => new Dictionary<string, string> { ["mangabaka"] = mb };

        Assert.Equal("monox-x", MangaFireSource.PickMoved(
            [(Hit("3x57y-x"), Ids("999")), (Hit("monox-x"), Ids("1476"))], ours)?.SourceSeriesId);
        Assert.Null(MangaFireSource.PickMoved([(Hit("3x57y-x"), Ids("999")), (Hit("monox-x"), null)], ours));
        Assert.Null(MangaFireSource.PickMoved([(Hit("3x57y-x"), Ids("1476")), (Hit("monox-x"), Ids("1476"))], ours));
        Assert.Equal("3x57y-x", MangaFireSource.PickMoved([(Hit("3x57y-x"), null)], ours)?.SourceSeriesId);
        Assert.Null(MangaFireSource.PickMoved([(Hit("3x57y-x"), null), (Hit("monox-x"), null)], ours));
        Assert.Null(MangaFireSource.PickMoved([(Hit("3x57y-x"), Ids("999"))], ours));
        Assert.Equal("3x57y-x", MangaFireSource.PickMoved([(Hit("3x57y-x"), null)], null)?.SourceSeriesId);
    }

    [Fact]
    public void An_encrypted_answer_decrypts_with_the_page_key()
    {
        const string json = """{"data":{"id":"6wz07"}}""";
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);

        using var deflated = new MemoryStream();
        using (var deflate = new DeflateStream(deflated, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(Encoding.UTF8.GetBytes(json));
        }

        var plain = deflated.ToArray();
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        Assert.Equal(json, MangaFireCipher.Decrypt([.. nonce, .. cipher, .. tag], key));

        tag[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => MangaFireCipher.Decrypt([.. nonce, .. cipher, .. tag], key));
    }

    private static KnownChapters Known(params (string Id, decimal Number)[] chapters) =>
        new(chapters.Select(c => c.Id), chapters.Select(c => ((decimal?)c.Number, (int?)null, "en")));

    [Fact]
    public void A_page_of_known_ids_ends_the_walk()
    {
        Assert.True(MangaFireSource.PageIsKnown(
            "s", [Item("12", 12m, "en"), Item("11", 11m, "en")], ["en"], Known(("12", 12m), ("11", 11m))));
    }

    [Fact]
    public void A_page_with_an_unknown_chapter_keeps_walking()
    {
        Assert.False(MangaFireSource.PageIsKnown(
            "s", [Item("13", 13m, "en"), Item("12", 12m, "en")], ["en"], Known(("12", 12m))));
    }

    [Fact]
    public void A_second_upload_of_a_known_chapter_counts_as_known()
    {
        var page = new[]
        {
            Item("77", 12m, "en"),
            """{"id":12,"number":12,"name":"Ch. 12","type":"unofficial","language":"en"}""",
        };

        Assert.True(MangaFireSource.PageIsKnown("s", page, ["en"], Known(("12", 12m))));
    }

    [Fact]
    public void A_page_with_nothing_in_the_wanted_language_keeps_walking()
    {
        Assert.False(MangaFireSource.PageIsKnown(
            "s", [Item("40", 40m, "es"), Item("39", 39m, "es")], ["en"], Known(("12", 12m))));
    }

    [Fact]
    public void Other_languages_on_a_mixed_page_do_not_keep_the_walk_going()
    {
        Assert.True(MangaFireSource.PageIsKnown(
            "s", [Item("40", 40m, "es"), Item("12", 12m, "en")], ["en"], Known(("12", 12m))));
    }
}
