using System.IO.Compression;
using Maki.Core.Download;

namespace Maki.Core.Tests;

public class CbzPackagerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-packager-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private List<string> Pages(int count)
    {
        var file = Path.Combine(_dir, "src.jpg");
        File.WriteAllBytes(file, [1]);
        return Enumerable.Repeat(file, count).ToList();
    }

    private static List<string> PageEntries(string cbz)
    {
        using var archive = ZipFile.OpenRead(cbz);
        return archive.Entries.Select(e => e.FullName).Where(n => n != "ComicInfo.xml").ToList();
    }

    [Fact]
    public void Names_pages_with_three_digits_by_default()
    {
        var target = Path.Combine(_dir, "out.cbz");
        CbzPackager.Package(Pages(3), "<ComicInfo/>", target);
        Assert.Equal(["001.jpg", "002.jpg", "003.jpg"], PageEntries(target));
    }

    [Fact]
    public void Pads_wider_so_page_names_still_sort_past_999()
    {
        var target = Path.Combine(_dir, "out.cbz");
        CbzPackager.Package(Pages(1001), "<ComicInfo/>", target);

        var names = PageEntries(target);
        Assert.Equal("0001.jpg", names[0]);
        Assert.Equal("1001.jpg", names[^1]);
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
    }

    [Fact]
    public void Join_keeps_every_page_even_when_two_entries_share_a_name()
    {
        var dir = Directory.CreateTempSubdirectory("maki-cbz-join-").FullName;
        try
        {
            string Archive(string file, params (string Name, string Text)[] pages)
            {
                var path = Path.Combine(dir, file);
                using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
                foreach (var (name, text) in pages)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(text);
                }

                return path;
            }

            var target = Path.Combine(dir, "joined.cbz");
            var counts = CbzPackager.Join(
                [Archive("a.cbz", ("001.jpg", "one"), ("001.jpg", "two")), Archive("b.cbz", ("10.jpg", "four"), ("9.jpg", "three"))],
                (pages, _) => $"<ComicInfo>{pages}</ComicInfo>", target);

            Assert.Equal([2, 2], counts);
            using var joined = System.IO.Compression.ZipFile.OpenRead(target);
            Assert.Equal(["one", "two", "three", "four"], Maki.Core.Reading.CbzReader.PageNames(joined).Select(n =>
            {
                using var reader = new StreamReader(joined.GetEntry(n)!.Open());
                return reader.ReadToEnd();
            }));
            Assert.Throws<InvalidDataException>(() => CbzPackager.Join([Archive("empty.cbz")], (_, _) => "", target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
