using Maki.Core.Sources;
using Maki.Sources.Taiyo;

namespace Maki.Sources.Tests;

public class TaiyoSourceTests
{
    private const string OnePiece = "3cec0768-c247-468c-97fe-76e9a556d6ee";

    private static TaiyoSource SourceFor(Dictionary<string, string> responses, out FakeHttpClientFactory factory)
    {
        factory = new FakeHttpClientFactory(responses);
        return new TaiyoSource(factory);
    }

    private static SourceChapter ChapterOf(string id) => new("taiyo", OnePiece, id, "1140", 1140m, null, null, "pt-br", null);

    [Fact]
    public async Task Search_reads_ids_main_titles_covers_and_synopses()
    {
        var source = SourceFor(new() { ["medias/search"] = FakeHttpClientFactory.Fixture("taiyo-search.json") }, out var factory);

        var results = await source.SearchAsync("Blue Lock");

        Assert.Equal("https://api.taiyo.moe/medias/search", Assert.Single(factory.Requests));
        Assert.Equal(["Blue Lock: Episode Nagi", "Blue Lock"], results.Select(r => r.Title));
        var blueLock = results[1];
        Assert.Equal("72662e4f-e90b-4e75-be1c-dcb78a33660f", blueLock.SourceSeriesId);
        Assert.Equal("https://taiyo.moe/media/72662e4f-e90b-4e75-be1c-dcb78a33660f", blueLock.Url);
        Assert.StartsWith("https://cdn.taiyo.moe/medias/72662e4f-e90b-4e75-be1c-dcb78a33660f/covers/", blueLock.CoverUrl);
        Assert.False(string.IsNullOrWhiteSpace(blueLock.Description));
    }

    [Fact]
    public async Task GetSeries_parses_title_main_cover_and_status()
    {
        var source = SourceFor(new() { [$"medias/{OnePiece}"] = FakeHttpClientFactory.Fixture("taiyo-series.json") }, out _);

        var detail = await source.GetSeriesAsync(OnePiece);

        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("Ongoing", detail.Status);
        Assert.Equal(
            $"https://cdn.taiyo.moe/medias/{OnePiece}/covers/ce486545-1165-4054-97b8-d004f7aea01b.jpg",
            detail.CoverUrl);
        Assert.StartsWith("One Piece começa", detail.Description);
    }

    [Fact]
    public async Task GetExternalIds_reads_bare_ids_and_links()
    {
        var source = SourceFor(new() { [$"medias/{OnePiece}"] = FakeHttpClientFactory.Fixture("taiyo-series.json") }, out _);

        var ids = await source.GetExternalIdsAsync(OnePiece);

        Assert.NotNull(ids);
        Assert.Equal("30013", ids[ExternalIdService.AniList]);
        Assert.Equal("13", ids[ExternalIdService.Mal]);
        Assert.Equal("pb8uwds", ids[ExternalIdService.MangaUpdates]);
        Assert.Equal("a1c7c817-4e59-43b7-9365-09675a149a6f", ids[ExternalIdService.MangaDex]);
        // Its Kitsu link names the slug, which cannot be compared.
        Assert.Equal(4, ids.Count);
    }

    [Fact]
    public async Task ListChapters_leaves_out_external_and_foreign_chapters_and_names_groups()
    {
        var source = SourceFor(new() { ["/chapters?"] = FakeHttpClientFactory.Fixture("taiyo-chapters.json") }, out var factory);

        var chapters = await source.ListChaptersAsync(OnePiece);

        Assert.Equal(
            $"https://api.taiyo.moe/medias/{OnePiece}/chapters?page=1&perPage=100&contentRating=NORMAL,SUGGESTIVE,NSFW,NSFL",
            Assert.Single(factory.Requests));
        Assert.Equal([290m, 291m], chapters.Select(c => c.Number!.Value));
        var first = chapters[0];
        Assert.Equal("3e592066-d706-4433-b0e9-28e6d4b98a54", first.SourceChapterId);
        Assert.Equal((33, "Blue Bad Boy", "Kakusei Project", "pt-BR"), (first.Volume, first.Title, first.Group, first.Language));
        Assert.Equal(DateTimeKind.Utc, first.ReleaseDate!.Value.Kind);
        Assert.Null(chapters[1].Volume);
    }

    [Fact]
    public async Task ListChapters_walks_every_page()
    {
        var source = SourceFor(new()
        {
            ["page=3&"] = Rows(3, 201), ["page=2&"] = Rows(2, 201), ["page=1&"] = Rows(1, 201)
        }, out var factory);

        var chapters = await source.ListChaptersAsync(OnePiece);

        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.Equal(3, factory.Requests.Count);
    }

    [Fact]
    public async Task ListChapters_with_an_empty_page_before_the_end_throws()
    {
        var source = SourceFor(new()
        {
            ["page=2&"] = """{"success":true,"data":[],"meta":{"total":201}}""", ["page=1&"] = Rows(1, 201)
        }, out _);

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync(OnePiece));
    }

    [Fact]
    public async Task ListChapters_that_still_has_pages_at_the_cap_throws()
    {
        var source = SourceFor(new() { ["/chapters?"] = Rows(1, 1_000_000) }, out var factory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync(OnePiece));
        Assert.Equal(TaiyoSource.MaxChapterPages, factory.Requests.Count);
    }

    [Theory]
    [InlineData("""{"success":false,"code":"MEDIA_NOT_FOUND"}""")]
    [InlineData("""{"success":true,"data":[]}""")]
    public async Task ListChapters_throws_on_an_answer_that_is_not_a_listing(string body)
    {
        var source = SourceFor(new() { ["/chapters?"] = body }, out _);

        await Assert.ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync(OnePiece));
    }

    [Fact]
    public async Task GetPages_reads_the_page_urls_of_a_chapter_id_stored_before_the_move()
    {
        var source = SourceFor(new()
        {
            ["https://api.taiyo.moe/chapters/a28e4286-b9b8-42b1-8264-76506e0c4349"] = FakeHttpClientFactory.Fixture("taiyo-pages.json"),
        }, out _);

        var pages = await source.GetPagesAsync(ChapterOf("a28e4286-b9b8-42b1-8264-76506e0c4349"));

        Assert.Equal(3, pages.Pages.Count);
        var first = pages.Pages[0];
        Assert.Equal(
            "https://cdn.taiyo.moe/medias/3cec0768-c247-468c-97fe-76e9a556d6ee/chapters/a28e4286-b9b8-42b1-8264-76506e0c4349/beb54fd5-3534-4a3c-b0a3-4002441898e5.jpg",
            first.Url);
        Assert.Equal("https://taiyo.moe/", first.Headers!["Referer"]);
    }

    [Fact]
    public async Task GetPages_throws_ChapterLockedException_when_there_are_no_pages()
    {
        var source = SourceFor(new() { ["/chapters/x"] = """{"success":true,"data":{"id":"x","pages":[]}}""" }, out _);

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("x")));
    }

    [Fact]
    public void ResolveSeriesIdFromUrl_accepts_media_urls_and_rejects_others()
    {
        ISource source = SourceFor(new(), out _);

        Assert.Equal(OnePiece, source.ResolveSeriesIdFromUrl(new Uri($"https://taiyo.moe/media/{OnePiece}")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri("https://taiyo.moe/chapter/a28e4286-b9b8-42b1-8264-76506e0c4349/1")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri($"https://cdn.taiyo.moe/medias/{OnePiece}")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri($"https://example.com/media/{OnePiece}")));
    }

    private static string Rows(int number, int total) =>
        $$$"""{"success":true,"data":[{"id":"c{{{number}}}","title":"","number":{{{number}}},"volume":null,"language":"pt_br","isExternal":false,"groups":[]}],"meta":{"page":{{{number}}},"perPage":100,"total":{{{total}}}}}""";
}
