using System.IO.Compression;
using System.Text;
using Maki.Core.ComicInfo;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Parsing;
using Maki.Core.Quality;

namespace Maki.Core.Tests;

public class ComicInfoUpdaterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-ci-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Series TestSeries() => new()
    {
        Title = "Berserk",
        Overview = "Dark fantasy.",
        Status = SeriesStatus.Ongoing,
        AuthorStory = "MIURA Kentaro",
        AuthorArt = "MIURA Kentaro",
        Genres = ["action", "fantasy"],
        MangaBakaId = 1692,
        FolderName = "Berserk"
    };

    private string CreateCbz(string name, string? comicInfoXml, int pages = 3)
    {
        var path = Path.Combine(_dir, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        if (comicInfoXml != null)
        {
            var entry = archive.CreateEntry("ComicInfo.xml");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(comicInfoXml);
        }

        for (var i = 1; i <= pages; i++)
        {
            var page = archive.CreateEntry($"{i:000}.jpg", CompressionLevel.NoCompression);
            using var stream = page.Open();
            stream.Write("fake image bytes"u8);
        }

        return path;
    }

    /// <summary>A reader has the archive open for a moment while an import replaces it, which Windows refuses.</summary>
    [Fact]
    public void A_half_written_copy_from_a_killed_run_does_not_stop_the_rewrite()
    {
        var path = CreateCbz("Berserk Ch.2.cbz", null);
        var partial = Maki.Core.Naming.FileNameSanitizer.PartialPath(path);
        File.WriteAllText(partial, "half");

        Assert.True(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));

        Assert.Equal("Berserk", ReadComicInfo(path).Series);
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public async Task An_archive_open_for_a_moment_is_still_rewritten()
    {
        var path = CreateCbz("Berserk Ch.1.cbz", null);
        var open = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var closing = Task.Run(async () =>
        {
            await Task.Delay(150);
            await open.DisposeAsync();
        });

        Assert.True(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));
        await closing;
        Assert.Equal("Berserk", ReadComicInfo(path).Series);
    }

    private static ComicInfo.ComicInfo ReadComicInfo(string cbzPath)
    {
        using var archive = ZipFile.OpenRead(cbzPath);
        var entry = archive.Entries.Single(e => e.Name == "ComicInfo.xml");
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        memory.Position = 0;
        return ComicInfoBuilder.Deserialize(memory)!;
    }

    [Fact]
    public void Standardizes_foreign_comicinfo_and_preserves_unmanaged_fields()
    {
        // A release group's ComicInfo: romaji series title, publisher info we must keep.
        var path = CreateCbz("Berserk v01.cbz", """
            <?xml version="1.0"?>
            <ComicInfo>
              <Series>Beruseruku</Series>
              <Title>The Black Swordsman</Title>
              <Publisher>Dark Horse</Publisher>
              <Translator>Duane Johnson</Translator>
              <Volume>1</Volume>
            </ComicInfo>
            """);

        var rewritten = ComicInfoUpdater.UpdateFile(
            path, TestSeries(), ReleaseNameParser.ParseFileName(path), chapter: null);

        Assert.True(rewritten);
        var info = ReadComicInfo(path);
        Assert.Equal("Berserk", info.Series);                 // standardized
        Assert.Equal("Dark fantasy.", info.Summary);          // standardized
        Assert.Equal("The Black Swordsman", info.Title);      // preserved
        Assert.Equal("Dark Horse", info.Publisher);           // preserved
        Assert.Equal("Duane Johnson", info.Translator);       // preserved
        Assert.Equal("1", info.VolumeSerialized);
        Assert.Equal("3", info.PageCount);
        Assert.Equal("YesAndRightToLeft", info.Manga);
    }

    [Fact]
    public void Fills_scan_information_and_age_rating_from_the_stored_values()
    {
        var path = CreateCbz("Berserk v01.cbz", comicInfoXml: null);
        var series = TestSeries();
        series.ContentRating = "suggestive";

        ComicInfoUpdater.UpdateFile(path, series, ReleaseNameParser.ParseFileName(path), null, "Group Name");

        var info = ReadComicInfo(path);
        Assert.Equal("Group Name", info.ScanInformation);
        Assert.Equal("Mature 17+", info.AgeRating);
    }

    [Fact]
    public void Keeps_existing_scan_information_and_age_rating_when_maki_has_no_value()
    {
        var path = CreateCbz("Berserk v01.cbz", """
            <?xml version="1.0"?>
            <ComicInfo>
              <ScanInformation>Old Group</ScanInformation>
              <AgeRating>Teen</AgeRating>
            </ComicInfo>
            """);

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null, group: null);

        var info = ReadComicInfo(path);
        Assert.Equal("Old Group", info.ScanInformation);
        Assert.Equal("Teen", info.AgeRating);
    }

    [Fact]
    public void User_tags_replace_the_series_group_and_no_tags_keep_the_files_own()
    {
        const string xml = """
            <?xml version="1.0"?>
            <ComicInfo>
              <SeriesGroup>Old Shelf</SeriesGroup>
            </ComicInfo>
            """;
        var tagged = CreateCbz("Berserk v01.cbz", xml);
        var untagged = CreateCbz("Berserk v02.cbz", xml);

        ComicInfoUpdater.UpdateFile(tagged, TestSeries(), ReleaseNameParser.ParseFileName(tagged), null,
            userTags: ["Favourites", " dark  fantasy "]);
        ComicInfoUpdater.UpdateFile(untagged, TestSeries(), ReleaseNameParser.ParseFileName(untagged), null,
            userTags: []);

        Assert.Equal("dark fantasy, Favourites", ReadComicInfo(tagged).SeriesGroup);
        Assert.Equal("Old Shelf", ReadComicInfo(untagged).SeriesGroup);
    }

    [Fact]
    public void A_known_group_replaces_the_scan_information_a_file_declared()
    {
        var path = CreateCbz("Berserk v01.cbz", """
            <?xml version="1.0"?>
            <ComicInfo>
              <ScanInformation>Old Group</ScanInformation>
            </ComicInfo>
            """);

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null, "New Group");

        Assert.Equal("New Group", ReadComicInfo(path).ScanInformation);
    }

    [Fact]
    public void Keeps_the_existing_fields_of_a_file_that_declares_utf16()
    {
        var path = CreateCbz("Berserk v01.cbz", """
            <?xml version="1.0" encoding="utf-16"?>
            <ComicInfo>
              <Publisher>Dark Horse</Publisher>
            </ComicInfo>
            """);

        Assert.True(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));

        Assert.Equal("Dark Horse", ReadComicInfo(path).Publisher);
    }

    [Theory]
    [InlineData("manga", "YesAndRightToLeft")]
    [InlineData("manhwa", "Yes")]
    [InlineData("manhua", "Yes")]
    [InlineData("oel", "No")]
    public void Reading_direction_follows_the_series_type(string type, string expected)
    {
        var path = CreateCbz("Berserk v01.cbz", "<ComicInfo><Manga>YesAndRightToLeft</Manga></ComicInfo>");
        var series = TestSeries();
        series.Type = type;

        ComicInfoUpdater.UpdateFile(path, series, ReleaseNameParser.ParseFileName(path), null);

        Assert.Equal(expected, ReadComicInfo(path).Manga);
    }

    [Fact]
    public void An_unknown_type_keeps_the_direction_the_file_declared()
    {
        var path = CreateCbz("Berserk v01.cbz", "<ComicInfo><Manga>No</Manga></ComicInfo>");

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        Assert.Equal("No", ReadComicInfo(path).Manga);
    }

    [Fact]
    public void A_differently_cased_modelled_element_is_not_written_twice()
    {
        var path = CreateCbz("Berserk v01.cbz", "<ComicInfo><summary>Old</summary><Characters>Guts</Characters></ComicInfo>");

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.Entries.Single(e => e.Name == "ComicInfo.xml").Open());
        var root = System.Xml.Linq.XDocument.Parse(reader.ReadToEnd()).Root!;
        Assert.Equal("Dark fantasy.", Assert.Single(root.Elements(), e => string.Equals(e.Name.LocalName, "summary", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("Guts", root.Element("Characters")!.Value);
    }

    [Fact]
    public void A_differently_cased_element_fills_an_empty_modelled_field_before_it_is_dropped()
    {
        var path = CreateCbz("Berserk v01.cbz", "<ComicInfo><publisher>Dark Horse</publisher><TRANSLATOR>Duane</TRANSLATOR></ComicInfo>");

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        var info = ReadComicInfo(path);
        Assert.Equal("Dark Horse", info.Publisher);
        Assert.Equal("Duane", info.Translator);
        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.Entries.Single(e => e.Name == "ComicInfo.xml").Open());
        var root = System.Xml.Linq.XDocument.Parse(reader.ReadToEnd()).Root!;
        Assert.Single(root.Elements(), e => e.Name.LocalName.Equals("publisher", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Creates_comicinfo_when_archive_has_none()
    {
        var path = CreateCbz("Berserk 010.5.cbz", comicInfoXml: null);

        var chapter = new Chapter { Number = 10.5m, Title = "The Guardians", Language = "en" };
        var rewritten = ComicInfoUpdater.UpdateFile(
            path, TestSeries(), ReleaseNameParser.ParseFileName(path), chapter);

        Assert.True(rewritten);
        var info = ReadComicInfo(path);
        Assert.Equal("Berserk", info.Series);
        Assert.Equal("10.5", info.Number);
        Assert.Equal("The Guardians", info.Title);
        Assert.Equal("en", info.LanguageISO);
    }

    [Fact]
    public void Second_pass_is_a_no_op()
    {
        var path = CreateCbz("Berserk v02.cbz", "<ComicInfo><Series>Old</Series></ComicInfo>");
        var series = TestSeries();
        var parsed = ReleaseNameParser.ParseFileName(path);

        Assert.True(ComicInfoUpdater.UpdateFile(path, series, parsed, null));
        Assert.False(ComicInfoUpdater.UpdateFile(path, series, parsed, null));
    }

    [Fact]
    public void Malformed_comicinfo_is_replaced_not_fatal()
    {
        var path = CreateCbz("Berserk v03.cbz", "<ComicInfo><Series>unclosed");

        var rewritten = ComicInfoUpdater.UpdateFile(
            path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        Assert.True(rewritten);
        Assert.Equal("Berserk", ReadComicInfo(path).Series);
    }

    private static Series CompletedSeries(int? totalVolumes)
    {
        var series = TestSeries();
        series.Status = SeriesStatus.Completed;
        series.TotalChapters = 119;
        series.TotalVolumes = totalVolumes;
        return series;
    }

    [Fact]
    public void Volume_file_counts_volumes()
    {
        var path = CreateCbz("Rough v12.cbz", comicInfoXml: null);

        ComicInfoUpdater.UpdateFile(path, CompletedSeries(12), ReleaseNameParser.ParseFileName(path), null);

        Assert.Equal("12", ReadComicInfo(path).CountSerialized);
    }

    [Fact]
    public void Volume_file_omits_count_when_volume_total_unknown()
    {
        var path = CreateCbz("Rough v12.cbz", "<ComicInfo><Count>119</Count></ComicInfo>");

        ComicInfoUpdater.UpdateFile(path, CompletedSeries(null), ReleaseNameParser.ParseFileName(path), null);

        Assert.Null(ReadComicInfo(path).CountSerialized);
    }

    [Fact]
    public void Chapter_file_counts_chapters()
    {
        var path = CreateCbz("Rough 119.cbz", comicInfoXml: null);
        var chapter = new Chapter { Number = 119, Volume = 12, Language = "en" };

        ComicInfoUpdater.UpdateFile(path, CompletedSeries(12), ReleaseNameParser.ParseFileName(path), chapter);

        Assert.Equal("119", ReadComicInfo(path).CountSerialized);
    }

    [Fact]
    public void Pages_survive_the_rewrite()
    {
        var path = CreateCbz("Berserk v04.cbz", "<ComicInfo><Series>Old</Series></ComicInfo>", pages: 5);

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        using var archive = ZipFile.OpenRead(path);
        var pages = archive.Entries.Where(e => e.Name.EndsWith(".jpg")).OrderBy(e => e.Name).ToList();
        Assert.Equal(5, pages.Count);
        using var reader = new StreamReader(pages[0].Open());
        Assert.Equal("fake image bytes", reader.ReadToEnd());
        Assert.Single(archive.Entries, e => e.Name == "ComicInfo.xml");
    }

    [Fact]
    public void Fields_the_class_does_not_model_survive_the_rewrite()
    {
        var path = CreateCbz("Berserk v05.cbz", """
            <?xml version="1.0"?>
            <ComicInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:noNamespaceSchemaLocation="ComicInfo.xsd">
              <Series>Beruseruku</Series>
              <Characters>Guts, Casca</Characters>
              <Teams>Band of the Hawk</Teams>
              <CommunityRating>4.5</CommunityRating>
              <Pages>
                <Page Image="0" Type="FrontCover" DoublePage="false" />
                <Page Image="4" DoublePage="true" />
              </Pages>
            </ComicInfo>
            """);

        Assert.True(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));

        using (var archive = ZipFile.OpenRead(path))
        {
            using var reader = new StreamReader(archive.Entries.Single(e => e.Name == "ComicInfo.xml").Open());
            var doc = System.Xml.Linq.XDocument.Parse(reader.ReadToEnd());
            var root = doc.Root!;
            Assert.Equal("Berserk", root.Element("Series")!.Value);
            Assert.Equal("Guts, Casca", root.Element("Characters")!.Value);
            Assert.Equal("Band of the Hawk", root.Element("Teams")!.Value);
            Assert.Equal("4.5", root.Element("CommunityRating")!.Value);
            var pages = root.Element("Pages")!.Elements("Page").ToList();
            Assert.Equal(2, pages.Count);
            Assert.Equal("FrontCover", pages[0].Attribute("Type")!.Value);
            Assert.Equal("true", pages[1].Attribute("DoublePage")!.Value);
        }

        Assert.False(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));
    }

    private string CreateImageCbz(string name, params (int Width, int Height)[] pages)
    {
        var path = Path.Combine(_dir, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 0; i < pages.Length; i++)
        {
            var entry = archive.CreateEntry($"{i + 1:000}.png", CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(new Raster(pages[i].Width, pages[i].Height).EncodePng());
        }

        return path;
    }

    [Fact]
    public void A_file_without_pages_gets_the_cover_and_its_spreads_marked()
    {
        var path = CreateImageCbz("Berserk Ch.1.cbz", (40, 60), (120, 60), (40, 60));

        Assert.True(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));

        var pages = ReadComicInfo(path).Pages!;
        Assert.Equal(["FrontCover", null, null], pages.Select(p => p.Type));
        Assert.Equal([null, "true", null], pages.Select(p => p.DoublePage));
        Assert.False(ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));
    }

    [Fact]
    public void Provenance_with_a_source_replaces_notes_and_the_group_fills_the_translator()
    {
        var path = CreateCbz("Berserk Ch.2.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Notes>Scanned by someone</Notes><Translator>Old</Translator></ComicInfo>
            """);

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null, group: "Hawk Scans",
            provenance: new ComicInfoProvenance("MangaDex", "https://mangadex.org/chapter/x", QualityTier.Scanlator));

        var info = ReadComicInfo(path);
        Assert.Equal("Source: MangaDex; URL: https://mangadex.org/chapter/x; Quality: Scanlator", info.Notes);
        Assert.Equal("Hawk Scans", info.Translator);
    }

    [Fact]
    public void An_imported_files_own_notes_survive_when_maki_knows_only_the_tier()
    {
        var path = CreateCbz("Berserk v03.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Notes>Scanned by someone</Notes><Translator>Old</Translator></ComicInfo>
            """);

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null,
            provenance: new ComicInfoProvenance(null, null, QualityTier.Volume));

        var info = ReadComicInfo(path);
        Assert.Equal("Scanned by someone", info.Notes);
        Assert.Equal("Old", info.Translator);
    }

    [Fact]
    public void Replaces_junk_embedded_title_automatically_and_preserves_real_title_unless_opted_in()
    {
        var junkPath = CreateCbz("Berserk Ch.1.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>(1r0n)</Title><Number>1</Number></ComicInfo>
            """);
        var ch1 = new Chapter { Number = 1m, Title = "(1r0n)" };

        Assert.True(ComicInfoUpdater.UpdateFile(
            junkPath, TestSeries(), ReleaseNameParser.ParseFileName(junkPath), ch1,
            chapterTitleFormat: "{Series Title} Ch.{Chapter Number}"));
        Assert.Equal("Berserk Ch.1", ReadComicInfo(junkPath).Title);

        var realPath = CreateCbz("Berserk Ch.2.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>The Brand</Title><Number>2</Number></ComicInfo>
            """);
        var ch2 = new Chapter { Number = 2m, Title = "The Brand" };

        ComicInfoUpdater.UpdateFile(
            realPath, TestSeries(), ReleaseNameParser.ParseFileName(realPath), ch2,
            chapterTitleFormat: "Chapter {Chapter Number}", replaceChapterTitle: false);
        Assert.Equal("The Brand", ReadComicInfo(realPath).Title);

        Assert.True(ComicInfoUpdater.UpdateFile(
            realPath, TestSeries(), ReleaseNameParser.ParseFileName(realPath), ch2,
            chapterTitleFormat: "Chapter {Chapter Number}", replaceChapterTitle: true));
        Assert.Equal("Chapter 2", ReadComicInfo(realPath).Title);
    }

    [Fact]
    public void Preserves_editorial_and_manually_edited_bracketed_titles_when_replace_is_off()
    {
        var interludePath = CreateCbz("Berserk Ch.3.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>(Interlude)</Title><Number>3</Number></ComicInfo>
            """);
        var ch3 = new Chapter { Number = 3m, Title = "(Interlude)" };
        ComicInfoUpdater.UpdateFile(
            interludePath, TestSeries(), ReleaseNameParser.ParseFileName(interludePath), ch3,
            chapterTitleFormat: "Chapter {Chapter Number}", replaceChapterTitle: false);
        Assert.Equal("(Interlude)", ReadComicInfo(interludePath).Title);

        var editedPath = CreateCbz("Berserk Ch.4.cbz", """
            <?xml version="1.0"?>
            <ComicInfo><Title>(1r0n)</Title><Number>4</Number></ComicInfo>
            """);
        var ch4 = new Chapter { Number = 4m, Title = "(1r0n)", EditedAt = DateTime.UtcNow };
        ComicInfoUpdater.UpdateFile(
            editedPath, TestSeries(), ReleaseNameParser.ParseFileName(editedPath), ch4,
            chapterTitleFormat: "Chapter {Chapter Number}", replaceChapterTitle: false);
        Assert.Equal("(1r0n)", ReadComicInfo(editedPath).Title);
    }

    [Fact]
    public void Linked_unnumbered_chapter_keeps_parsed_volume_title_fallback()
    {
        var path = CreateCbz("Berserk v03.cbz", comicInfoXml: null);
        var linked = new Chapter { Number = null, Volume = null, Title = null, IsOneShot = false };

        ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), linked);

        Assert.Equal("Volume 3", ReadComicInfo(path).Title);
    }

    [Fact]
    public void Imported_summary_survives_when_series_has_no_overview()
    {
        var path = CreateCbz("Berserk v06.cbz", "<ComicInfo><Summary>Imported summary</Summary></ComicInfo>");
        var series = TestSeries();
        series.Overview = null;

        ComicInfoUpdater.UpdateFile(path, series, ReleaseNameParser.ParseFileName(path), null);

        Assert.Equal("Imported summary", ReadComicInfo(path).Summary);
    }

    [Fact]
    public void Oversized_comicinfo_is_replaced_without_reading_unbounded()
    {
        var padding = new string('x', 1024 * 1024 + 100);
        var path = CreateCbz("Berserk v07.cbz", $"<ComicInfo><Series>Old</Series><Summary>{padding}</Summary></ComicInfo>");

        var rewritten = ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null);

        Assert.True(rewritten);
        Assert.Equal("Berserk", ReadComicInfo(path).Series);
    }

    [Fact]
    public void RewriteArchive_rejects_entry_exceeding_max_bytes_and_keeps_original()
    {
        var path = Path.Combine(_dir, "Bomb v01.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("001.jpg", CompressionLevel.Optimal);
            using var stream = entry.Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 65; i++)
            {
                stream.Write(chunk);
            }
        }

        Assert.Throws<InvalidDataException>(() =>
            ComicInfoUpdater.UpdateFile(path, TestSeries(), ReleaseNameParser.ParseFileName(path), null));
        Assert.False(File.Exists(path + ".partial"));
    }
}
