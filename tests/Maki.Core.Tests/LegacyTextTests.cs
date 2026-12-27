using System.IO.Compression;
using System.Text;
using Maki.Core.ComicInfo;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Parsing;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

public sealed class LegacyTextTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-legacy-text-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Encoding CodePage(int id) => CodePagesEncodingProvider.Instance.GetEncoding(id)!;

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><a>René Goñi</a>", 1252)]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-8\"?><a>René Goñi</a>", 1252)]
    [InlineData("<?xml version=\"1.0\" encoding=\"windows-1251\"?><a>Берсерк</a>", 1251)]
    [InlineData("<?xml version=\"1.0\"?><a>ベルセルク</a>", 932)]
    [InlineData("<?xml version=\"1.0\"?><a>René ベルセルク</a>", 65001)]
    public void Text_in_an_old_encoding_is_read_as_it_was_written(string text, int codePage)
    {
        var encoding = codePage == 65001 ? new UTF8Encoding(false) : CodePage(codePage);
        Assert.Equal(text, LegacyText.Decode(encoding.GetBytes(text)));
    }

    [Fact]
    public void A_byte_order_mark_decides_and_is_dropped()
    {
        Assert.Equal("é", LegacyText.Decode([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("é")]));
        Assert.Equal("é", LegacyText.Decode([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("é")]));
    }

    [Fact]
    public void Updating_a_file_keeps_accents_a_Windows_1252_ComicInfo_had()
    {
        var path = Path.Combine(_dir, "a.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var stream = archive.CreateEntry("ComicInfo.xml").Open())
            {
                stream.Write(CodePage(1252).GetBytes("<?xml version=\"1.0\"?><ComicInfo><Characters>René Goñi</Characters></ComicInfo>"));
            }

            using var page = archive.CreateEntry("001.jpg").Open();
            page.Write("x"u8);
        }

        var series = new Series { Title = "Berserk", FolderName = "Berserk" };
        Assert.True(ComicInfoUpdater.UpdateFile(path, series, ReleaseNameParser.ParseFileName("Berserk Ch.1.cbz"), null));

        using var written = ZipFile.OpenRead(path);
        using var reader = new StreamReader(written.GetEntry("ComicInfo.xml")!.Open());
        Assert.Contains("René Goñi", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(932, "第一話/表.jpg", "第一話/裏.jpg")]
    [InlineData(437, "Château/é.jpg", "Château/ü.jpg")]
    public void Page_names_in_an_old_code_page_stay_apart_through_a_rewrite(int codePage, string first, string second)
    {
        var path = Path.Combine(_dir, $"{codePage}.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create, CodePage(codePage)))
        {
            foreach (var name in new[] { first, second })
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write("x"u8);
            }
        }

        Assert.Equal([first, second], CbzReader.PageNames(path).Order(StringComparer.Ordinal));
        var series = new Series { Title = "Berserk", FolderName = "Berserk" };
        ComicInfoUpdater.UpdateFile(path, series, ReleaseNameParser.ParseFileName("Berserk Ch.1.cbz"), null);

        using var written = ZipFile.OpenRead(path);
        Assert.Equal([first, second], written.Entries.Select(e => e.FullName).Where(n => n != "ComicInfo.xml").Order(StringComparer.Ordinal));
    }
}
