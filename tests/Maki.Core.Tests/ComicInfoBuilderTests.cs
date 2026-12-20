using Maki.Core.ComicInfo;
namespace Maki.Core.Tests;
public class ComicInfoBuilderTests {
    private static Series TestSeries(SeriesStatus status = SeriesStatus.Ongoing) => new() { Title = "Berserk", Overview = "Dark fantasy.", Status = status, TotalChapters = 399, AuthorStory = "MIURA Kentaro", AuthorArt = "MIURA Kentaro", Genres = ["action", "fantasy"], MangaBakaId = 1692 };
    [Fact] public void List_fields_are_trimmed_and_joined_without_stray_spaces() {
        var series = TestSeries();
        series.Publisher = "MANGA Plus, Shueisha, VIZ Media, Norma Editorial, Panini Manga México , Devir";
        series.AuthorStory = " FUJIMOTO  Tatsuki ,";
        series.AuthorArt = "   ";
        series.Genres = ["action ", "", " dark  fantasy"];
        var info = ComicInfoBuilder.Build(series, new Chapter { Number = 1, Language = "en" }, pageCount: 1);
        Equal("MANGA Plus, Shueisha, VIZ Media, Norma Editorial, Panini Manga México, Devir", info.Publisher);
        Equal("FUJIMOTO Tatsuki", info.Writer);
        Null(info.Penciller);
        Equal("action, dark fantasy", info.Genre);
    }
    [Fact] public void User_tags_become_the_series_group_in_a_stable_order() {
        var chapter = new Chapter { Number = 1, Language = "en" };
        var tagged = ComicInfoBuilder.Build(TestSeries(), chapter, pageCount: 1, userTags: ["To read", "Favourites"]);
        var untagged = ComicInfoBuilder.Build(TestSeries(), chapter, pageCount: 1, userTags: []);
        Equal("Favourites, To read", tagged.SeriesGroup);
        Null(untagged.SeriesGroup);
    }
    [Fact] public void Localized_series_prefers_the_alt_title_in_the_chapters_language() {
        var series = TestSeries();
        series.OriginalTitle = "ベルセルク";
        series.AltTitles = [new LocalizedTitle("Berserk: La Edición Definitiva", "es")];
        var spanish = ComicInfoBuilder.Build(series, new Chapter { Number = 1, Language = "es" }, pageCount: 1);
        Equal("Berserk: La Edición Definitiva", spanish.LocalizedSeries);
        var latam = ComicInfoBuilder.Build(series, new Chapter { Number = 1, Language = "es-la" }, pageCount: 1);
        Equal("ベルセルク", latam.LocalizedSeries);
    }
    [Fact] public void An_english_chapter_localizes_to_the_native_title_not_another_english_name() {
        var series = TestSeries();
        series.OriginalTitle = "ベルセルク";
        series.AltTitles = [new LocalizedTitle("Berserk: The Complete Edition", "en")];
        var info = ComicInfoBuilder.Build(series, new Chapter { Number = 1, Language = "en" }, pageCount: 1);
        Equal("ベルセルク", info.LocalizedSeries);
    }
    [Fact] public void Builds_expected_fields() {
        var chapter = new Chapter { Number = 10.5m, Volume = 3, Title = "The Guardians", Language = "en", ReleaseDate = new DateTime(2020, 5, 1) };
        var info = ComicInfoBuilder.Build(TestSeries(), chapter, pageCount: 20);
        Equal("Berserk", info.Series);
        Equal("The Guardians", info.Title);
        Equal("10.5", info.Number);
        Equal("3", info.VolumeSerialized);
        Null(info.CountSerialized);
        Equal("MIURA Kentaro", info.Writer);
        Equal("action, fantasy", info.Genre);
        Equal("en", info.LanguageISO);
        Equal("YesAndRightToLeft", info.Manga);
        Equal("20", info.PageCount);
        Equal("2020", info.Year);
    }
    [Theory] [InlineData("manga", "YesAndRightToLeft")]
    [InlineData("manhwa", "Yes")]
    [InlineData("manhua", "Yes")]
    [InlineData("oel", "No")]
    [InlineData(null, "YesAndRightToLeft")]
    public void Manga_reading_direction_follows_the_series_type(string? type, string expected) {
        var series = TestSeries();
        series.Type = type;
        Equal(expected, ComicInfoBuilder.Build(series, new Chapter { Number = 1 }, 10).Manga);
    }
    [Fact] public void Count_set_when_completed() {
        var info = ComicInfoBuilder.Build(TestSeries(SeriesStatus.Completed), new Chapter { Number = 1 }, 10);
        Equal("399", info.CountSerialized);
    }
    [Fact] public void Serializes_to_valid_xml() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Language = "en" }, 10);
        var xml = ComicInfoBuilder.Serialize(info);
        StartsWith("<?xml", xml);
        Contains("<ComicInfo", xml);
        Contains("<Series>Berserk</Series>", xml);
        Contains("<Number>1</Number>", xml);
        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(xml);
        Equal("ComicInfo", doc.DocumentElement!.Name);
    }
    [Theory] [InlineData("safe", "Teen")]
    [InlineData("suggestive", "Mature 17+")]
    [InlineData("erotica", "Adults Only 18+")]
    [InlineData("pornographic", "X18+")]
    [InlineData("Erotica", "Adults Only 18+")]
    [InlineData("unrated", null)]
    [InlineData(null, null)]
    public void Content_rating_maps_to_a_comicinfo_age_rating(string? contentRating, string? expected) {
        var series = TestSeries();
        series.ContentRating = contentRating;
        Equal(expected, ComicInfoBuilder.Build(series, new Chapter { Number = 1 }, 10).AgeRating);
    }
    [Fact] public void Scan_group_is_written_as_scan_information_and_round_trips() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1 }, 10, group: " Group Name ");
        Equal("Group Name", info.ScanInformation);
        var xml = ComicInfoBuilder.Serialize(info);
        Contains("<ScanInformation>Group Name</ScanInformation>", xml);
        Equal("Group Name", ComicInfoBuilder.Deserialize(new StringReader(xml))!.ScanInformation);
    }
    [Theory] [InlineData(null)]
    [InlineData("  ")]
    public void No_scan_group_leaves_scan_information_unset(string? group) {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1 }, 10, group);
        Null(info.ScanInformation);
        DoesNotContain("<ScanInformation", ComicInfoBuilder.Serialize(info));
    }
    [Fact] public void Characters_xml_cannot_carry_are_stripped_instead_of_failing_the_write() {
        var series = TestSeries();
        series.Overview = "Dark\u0008 fantasy\u001F with \U0001F5E1 and a lone \uD800 surrogate.";
        series.AuthorStory = "MIURA\u0001 Kentaro";
        var info = ComicInfoBuilder.Build(series, new Chapter { Number = 1, Language = "en", Title = "Bad\uFFFE" }, 10);
        var xml = ComicInfoBuilder.Serialize(info);
        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(xml);
        Equal("Dark fantasy with \U0001F5E1 and a lone  surrogate.", doc.SelectSingleNode("/ComicInfo/Summary")!.InnerText);
        Equal("MIURA Kentaro", doc.SelectSingleNode("/ComicInfo/Writer")!.InnerText);
        Equal("Bad", doc.SelectSingleNode("/ComicInfo/Title")!.InnerText);
    }
    [Fact] public void Pages_mark_the_cover_and_every_spread() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Language = "en" }, pageCount: 4, widePages: [false, false, true]);
        Equal(["0", "1", "2", "3"], info.Pages!.Select(p => p.Image));
        Equal(["FrontCover", null, null, null], info.Pages!.Select(p => p.Type));
        Equal([null, null, "true", null], info.Pages!.Select(p => p.DoublePage));
    }
    [Fact] public void No_pages_writes_no_pages_block() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Language = "en" }, pageCount: 0);
        Null(info.Pages);
        DoesNotContain("<Pages", ComicInfoBuilder.Serialize(info));
    }
    [Fact] public void The_group_is_the_translator_and_provenance_fills_the_notes() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Language = "en" }, pageCount: 1, group: " Band of the Hawk ", provenance: new ComicInfoProvenance("MangaDex", "https://mangadex.org/chapter/abc", QualityTier.Scanlator));
        Equal("Band of the Hawk", info.Translator);
        Equal("Band of the Hawk", info.ScanInformation);
        Equal("Source: MangaDex; URL: https://mangadex.org/chapter/abc; Quality: Scanlator", info.Notes);
    }
    [Fact] public void Notes_leave_out_what_is_unknown() { Null(ComicInfoPages.NotesFor(null)); Null(ComicInfoPages.NotesFor(new ComicInfoProvenance(null, " ", QualityTier.Unknown))); Equal("Quality: Volume", ComicInfoPages.NotesFor(new ComicInfoProvenance(null, null, QualityTier.Volume))); }
    [Fact] public void Elements_are_written_in_schema_order_with_unmodelled_ones_in_their_place() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Title = "The Black Swordsman", Language = "en", ReleaseDate = new DateTime(1990, 1, 1) }, pageCount: 2, group: "Group", userTags: ["Shelf"], provenance: new ComicInfoProvenance("MangaDex", null, QualityTier.Official), widePages: [false, true]);
        var foreign = new System.Xml.XmlDocument();
        var characters = foreign.CreateElement("Characters");
        characters.InnerText = "Guts";
        var community = foreign.CreateElement("CommunityRating");
        community.InnerText = "4.5";
        info.Unmodelled = [community, characters];
        var root = System.Xml.Linq.XDocument.Parse(ComicInfoBuilder.Serialize(info)).Root!;
        var names = root.Elements().Select(e => e.Name.LocalName).ToList();
        var positions = names.Select(n => Array.IndexOf(ComicInfoBuilder.SchemaOrder, n)).ToList();
        DoesNotContain(-1, positions);
        Equal(positions.Order(), positions);
        True(names.IndexOf("Characters") < names.IndexOf("ScanInformation"));
        True(names.IndexOf("Pages") < names.IndexOf("CommunityRating"));
    }
    [Fact] public void A_written_document_reads_back_with_its_pages() {
        var info = ComicInfoBuilder.Build(TestSeries(), new Chapter { Number = 1, Language = "en" }, pageCount: 3, widePages: [false, true, false]);
        var xml = ComicInfoBuilder.Serialize(info);
        var read = ComicInfoBuilder.Deserialize(new StringReader(xml))!;
        Equal(3, read.Pages!.Count);
        Equal("true", read.Pages[1].DoublePage);
        Equal(xml, ComicInfoBuilder.Serialize(read));
    }
    [Fact] public void Volume_only_chapter_in_completed_series_writes_total_volumes_as_count() {
        var series = TestSeries(SeriesStatus.Completed);
        series.TotalChapters = 119;
        series.TotalVolumes = 12;
        var volumeOnly = ComicInfoBuilder.Build(series, new Chapter { Number = null, Volume = 3, Language = "en" }, pageCount: 1);
        Equal("12", volumeOnly.CountSerialized);
        series.TotalVolumes = null;
        var unknownVolumes = ComicInfoBuilder.Build(series, new Chapter { Number = null, Volume = 3, Language = "en" }, pageCount: 1);
        Null(unknownVolumes.CountSerialized);
        var numbered = ComicInfoBuilder.Build(series, new Chapter { Number = 5, Volume = 1, Language = "en" }, pageCount: 1);
        Equal("119", numbered.CountSerialized);
    }
    [Fact] public void Deserialize_rejects_oversized_xml_documents() {
        var padding = new string('a', 1024 * 1024 + 100);
        var xml = $"<ComicInfo><Series>Test</Series><Summary>{padding}</Summary></ComicInfo>";
        Null(ComicInfoBuilder.Deserialize(new StringReader(xml)));
    }
}
