using System.Text.Json;
using Maki.Core.Sources;
using Maki.Core.Sources.Custom;
using Maki.Sources.Common;
using Maki.Sources.Custom;
using Maki.Sources.MangaDex;
using Maki.Sources.MangaLivre;

namespace Maki.Sources.Tests;

/// <summary>
/// The names a series page credits, for markup no recorded fixture shows. The other sources assert theirs
/// beside the rest of their series detail.
/// </summary>
public class SourceCreditsTests
{
    [Theory]
    [InlineData("Aki Mori, Ren Sato / aki mori", new[] { "Aki Mori", "Ren Sato" })]
    [InlineData(" Updating ", null)]
    [InlineData("Unknown, Ren Sato", new[] { "Ren Sato" })]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_line_of_text_becomes_distinct_names(string? text, string[]? names) =>
        Assert.Equal(names, SourceCredits.Of(SourceCredits.Split(text)));

    [Theory]
    [InlineData("""{"a":"Aki Mori/Ren Sato"}""", new[] { "Aki Mori", "Ren Sato" })]
    [InlineData("""{"a":[{"name":"Aki Mori"},"Ren Sato"]}""", new[] { "Aki Mori", "Ren Sato" })]
    [InlineData("""{"a":{"name":"Aki Mori"}}""", new[] { "Aki Mori" })]
    [InlineData("""{"a":[{"id":1},5,null]}""", null)]
    [InlineData("""{"b":"Aki Mori"}""", null)]
    [InlineData("[]", null)]
    public void Json_names_come_from_text_objects_and_arrays(string json, string[]? names) =>
        Assert.Equal(names, SourceCredits.Of(SourceCredits.Names(JsonDocument.Parse(json).RootElement, "a")));

    [Fact]
    public async Task MangaDex_reads_authors_artists_and_tracker_ids_in_one_request()
    {
        const string id = "a1c7c817-4e59-43b7-9365-09675a149a6f";
        var factory = new FakeHttpClientFactory(new()
        {
            [$"manga/{id}"] = $$$"""
                {"result":"ok","data":{"id":"{{{id}}}","type":"manga",
                 "attributes":{"title":{"en":"One Piece"},"altTitles":[],"description":{},"links":{"mal":"13"},"status":"ongoing"},
                 "relationships":[{"id":"1","type":"author","attributes":{"name":"Oda Eiichiro"}},
                                  {"id":"1","type":"artist","attributes":{"name":"Oda Eiichiro"}},
                                  {"id":"2","type":"artist","attributes":{"name":"Someone"}}]}}
                """
        });

        var detail = await new MangaDexSource(factory).GetSeriesAsync(id);

        Assert.Equal(["Oda Eiichiro", "Someone"], detail.Authors!);
        Assert.Equal("13", detail.ExternalIds![ExternalIdService.Mal]);
        Assert.Contains("includes[]=author&includes[]=artist", Uri.UnescapeDataString(Assert.Single(factory.Requests)));
    }

    [Fact]
    public async Task MangaLivre_reads_the_madara_credit_rows()
    {
        const string page = """
            <div class="post-title"><h1>Frieren</h1></div>
            <div class="author-content"><a>Yamada Kanehito</a></div><div class="artist-content"><a>Abe Tsukasa</a></div>
            """;
        var source = new MangaLivreSource(new FakeHttpClientFactory(new() { ["manga/frieren"] = page }));

        Assert.Equal(["Yamada Kanehito", "Abe Tsukasa"], (await source.GetSeriesAsync("frieren")).Authors!);
    }

    [Theory]
    [InlineData("""<div class="tsinfo"><div class="imptdt">Author <i>Aki Mori</i></div><div class="imptdt">Artist <i>Ren Sato</i></div></div>""")]
    [InlineData("""<div class="fmed"><b>Author</b><span>Aki Mori</span></div><div class="fmed"><b>Artist</b><span>Ren Sato</span></div>""")]
    [InlineData("""<table class="infotable"><tr><td>Author</td><td>Aki Mori</td></tr><tr><td>Artist</td><td>Ren Sato</td></tr></table>""")]
    public async Task MangaThemesia_reads_each_of_the_themes_info_layouts(string info)
    {
        var definition = new CustomSourceDefinition
        {
            Id = "abcdefgh1234", Name = "Test", BaseUrl = "https://themesia.test", Engine = CustomEngines.MangaThemesia,
            Sample = new CustomSample
            {
                SeriesUrl = "https://themesia.test/manga/x/", ChapterUrl = "https://themesia.test/x-chapter-1/", Query = "x"
            }
        };
        var fetcher = new FakeHtmlFetcher(new() { ["/manga/x/"] = $"""<h1 class="entry-title">X</h1>{info}""" });
        var source = new CustomSource(definition, fetcher, new FakeHttpClientFactory([]), new SpacingGate(TimeSpan.Zero));

        Assert.Equal(["Aki Mori", "Ren Sato"], (await source.GetSeriesAsync("x")).Authors!);
    }
}
