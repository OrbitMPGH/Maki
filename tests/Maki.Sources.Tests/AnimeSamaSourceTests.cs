using AngleSharp.Html.Parser;
using Maki.Sources.AnimeSama;
namespace Maki.Sources.Tests;
public class AnimeSamaSourceTests {
    private static readonly HtmlParser Parser = new();
    [Fact] public async Task Search_parses_results() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/?type"] = Fix("animesama-search.html") }));
        var results = await source.SearchAsync("one piece");
        NotEmpty(results);
        var first = results[0];
        Equal("one-piece", first.SourceSeriesId);
        Equal("One Piece", first.Title);
        Equal("https://anime-sama.to/catalogue/one-piece/", first.Url);
        StartsWith("https://cdn.jsdelivr.net", first.CoverUrl);
    }
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/one-piece/"] = Fix("animesama-series.html") }));
        var detail = await source.GetSeriesAsync("one-piece");
        Equal("one-piece", detail.SourceSeriesId);
        Equal("One Piece", detail.Title);
        Equal("En cours", detail.Status);
        StartsWith("https://cdn.jsdelivr.net", detail.CoverUrl);
        Contains("Gold Roger", detail.Description);
    }
    [Fact] public async Task ListChapters_parses_bw_labels_and_normalizes_ascending() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/one-piece/scan_noir-et-blanc/vf/"] = Fix("animesama-scan.html"), ["get_nb_chap_et_img.php"] = Fix("animesama-chapters.json") }));
        var chapters = await source.ListChaptersAsync("one-piece/scan_noir-et-blanc/vf");
        Equal(1194, chapters.Count);
        All(chapters, c => Equal("fr", c.Language));
        var oneShot = chapters[0];
        Null(oneShot.Number);
        Equal("One Shot", oneShot.NumberRaw);
        Equal("one-piece/scan_noir-et-blanc/vf|One Shot", oneShot.SourceChapterId);
        Equal("One Shot", oneShot.Title);
        var last = chapters[^1];
        Equal(1193m, last.Number);
        Equal("1193", last.NumberRaw);
        Equal("one-piece/scan_noir-et-blanc/vf|1193", last.SourceChapterId);
        Null(last.Title);
        var first = chapters[1];
        Equal(1m, first.Number);
        Null(first.Title);
    }
    [Fact] public async Task ListChapters_keeps_every_text_special() {
        const string html = """
            <html><body>
            <h3 id="titreOeuvre">Foo</h3>
            <script>
            $(document).ready(function(){
                resetListe();
                creerListe(1, 2);newSP("Bonus A");newSP("Bonus B");
                finirListe(3);
            });
            </script>
            </body></html>
            """;
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/foo/scan/vf/"] = html, ["get_nb_chap_et_img.php"] = """{"1":5,"2":5,"3":5,"4":5,"5":5}""" }));
        var chapters = await source.ListChaptersAsync("foo/scan/vf");
        Equal(5, chapters.Count);
        Equal(new[] { "Bonus A", "Bonus B" }, chapters.Where(c => c.Number is null).Select(c => c.Title));
    }
    [Fact] public async Task ListChapters_throws_on_error_json() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/some-slug/scan/vf/"] = Fix("animesama-scan-notfound.html"), ["get_nb_chap_et_img.php"] = Fix("animesama-chapters-error.json") }));
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("some-slug/scan/vf"));
    }
    [Fact] public async Task GetPages_for_label_1193_points_at_position_1194() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/one-piece/scan_noir-et-blanc/vf/"] = Fix("animesama-scan.html"), ["get_nb_chap_et_img.php"] = Fix("animesama-chapters.json") }));
        var chapter = new SourceChapter("animesama", "one-piece/scan_noir-et-blanc/vf", "one-piece/scan_noir-et-blanc/vf|1193", "1193", 1193, null, null, "fr", null);
        var pages = await source.GetPagesAsync(chapter);
        Equal(18, pages.Pages.Count);
        var page = pages.Pages[0];
        Equal("https://anime-sama.to/s2/scans/One%20Piece/1194/1.jpg", page.Url);
        Equal("https://anime-sama.to/", page.Headers!["Referer"]);
    }
    [Fact] public async Task ListChapters_retries_the_count_endpoint_with_amp_escaped_ampersand() {
        const string rawAttemptError = """{"error":"Oeuvre 'Foo & Bar' not found"}""";
        const string escapedAttemptCounts = """{"1":5,"2":6,"3":7}""";
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/foo-bar/scan/vf/"] = Fix("animesama-scan-ampersand.html"), ["oeuvre=Foo%20%26%20Bar"] = rawAttemptError, ["oeuvre=Foo%20%26amp%3B%20Bar"] = escapedAttemptCounts }));
        var chapters = await source.ListChaptersAsync("foo-bar/scan/vf");
        Equal(3, chapters.Count);
    }
    [Fact] public async Task ListChapters_throws_when_both_ampersand_forms_come_back_not_found() {
        const string notFoundEither = """{"error":"Oeuvre 'Foo & Bar' not found"}""";
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/foo-bar/scan/vf/"] = Fix("animesama-scan-ampersand.html"), ["get_nb_chap_et_img.php"] = notFoundEither }));
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("foo-bar/scan/vf"));
    }
    [Fact] public async Task ListChapters_throws_when_page_count_keys_are_sparse() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/one-piece/scan/vf/"] = Fix("animesama-scan-plain.html"), ["get_nb_chap_et_img.php"] = """{"1":5,"3":7}""" }));
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("one-piece/scan/vf"));
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_when_position_has_zero_pages() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/one-piece/scan/vf/"] = Fix("animesama-scan-plain.html"), ["get_nb_chap_et_img.php"] = """{"1":0}""" }));
        var chapter = new SourceChapter("animesama", "one-piece/scan/vf", "one-piece/scan/vf|1", "1", 1, null, null, "fr", null);
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(chapter));
    }
    [Fact] public void FirstScanPanel_skips_template_and_returns_first_real_panel() { var html = Fix("animesama-series.html"); Equal("scan/vf", AnimeSamaSource.FirstScanPanel(html)); }
    [Fact] public async Task BuildLabels_handles_creerListe_newSP_and_finirListe() {
        var html = Fix("animesama-scan.html");
        var doc = await Parser.ParseDocumentAsync(html);
        var labels = AnimeSamaSource.BuildLabels(doc, 1194);
        Equal(1194, labels.Count);
        Equal("1", labels[0]);
        Equal("1045", labels[1044]);
        Equal("One Shot", labels[1045]);
        Equal("1046", labels[1046]);
        Equal("1193", labels[1193]);
    }
    [Fact]
    public async Task BuildLabels_falls_back_to_1_through_total_without_a_script() { var html = Fix("animesama-scan-plain.html"); var doc = await Parser.ParseDocumentAsync(html); var labels = AnimeSamaSource.BuildLabels(doc, 1004); Equal(1004, labels.Count); Equal("1", labels[0]); Equal("1004", labels[^1]); }
    [Fact] public async Task BuildLabels_handles_newSP_zero_like_solo_leveling() {
        const string html = """
            <html><body>
            <script>
            $(document).ready(function(){
                /*
                resetListe(); toujours au debut en premier
                creerListe(debut, fin);newSP(special); on en met autant qu'on veut
                finirListe(debut de la fin);
                */
                resetListe();newSP(0);
                finirListe(1);
            });
            </script>
            </body></html>
            """;
        var doc = await Parser.ParseDocumentAsync(html);
        var labels = AnimeSamaSource.BuildLabels(doc, 202);
        Equal(202, labels.Count);
        Equal("0", labels[0]);
        Equal("1", labels[1]);
        Equal("201", labels[^1]);
    }
    [Fact] public async Task BuildLabels_keeps_a_parenthesis_inside_a_quoted_label() {
        const string html = """
            <html><body>
            <script>
                resetListe();creerListe(1, 2);newSP("Bonus (partie 1)");finirListe(3);
            </script>
            </body></html>
            """;
        var doc = await Parser.ParseDocumentAsync(html);
        Equal(["1", "2", "Bonus (partie 1)", "3"], AnimeSamaSource.BuildLabels(doc, 4));
    }
    [Fact] public async Task ListChapters_throws_on_a_non_integer_page_count() {
        var source = new AnimeSamaSource(Html(new() { ["/catalogue/foo/scan/vf/"] = "<html><body><h4 id=\"titreOeuvre\">Foo</h4></body></html>", ["get_nb_chap_et_img.php"] = """{"1":5,"2":"many"}""" }));
        await ThrowsAsync<InvalidDataException>(() => source.ListChaptersAsync("foo/scan/vf"));
    }
}
