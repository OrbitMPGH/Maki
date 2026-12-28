using System.IO.Compression;
using Maki.Core.Import;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace Maki.Core.Tests;

/// <summary>
/// A multi-volume pack is split into one file per volume. The layout follows a real pack: a
/// wrapper folder named for the range, one folder per volume, and volume 4's pages a folder deeper.
/// </summary>
public class VolumePackSplitterTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-split-" + Guid.NewGuid().ToString("N")[..8]);

    public VolumePackSplitterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static readonly string[] Pack =
    [
        "RAWS_Sample Title vol 01-08/RAWS_Sample Title v01/RAWS_001.jpg",
        "RAWS_Sample Title vol 01-08/RAWS_Sample Title v01/RAWS_002.jpg",
        "RAWS_Sample Title vol 01-08/RAWS_Sample Title v02/RAWS_174.jpg",
        "RAWS_Sample Title vol 01-08/RAWS_Sample Title v04/RAWS_サンプル（4）/RAWS_186.jpg",
        "RAWS_Sample Title vol 01-08/RAWS_Sample_Title_v08/RAWS_178.jpg"
    ];

    private static ComicSource Source(string path, params string[] pages) =>
        new("Pack.cbz", ComicSourceKind.Cbz, path, 1000, pages);

    [Fact]
    public void Splits_into_one_source_per_volume_in_volume_order()
    {
        var parts = VolumePackSplitter.Split(Source("pack.cbz", Pack));

        Assert.Equal(
            ["RAWS_Sample Title v01.cbz", "RAWS_Sample Title v02.cbz",
             "RAWS_Sample Title v04.cbz", "RAWS_Sample_Title_v08.cbz"],
            parts.Select(p => p.Name));
        Assert.Equal([1, 2, 4, 8], parts.Select(p => ReleaseNameParser.ParseFileName(p.Name).Volume!.Value));
        Assert.Equal([2, 1, 1, 1], parts.Select(p => p.Pages.Count));
        Assert.All(parts, p => Assert.False(p.IsReadyToPlace));
    }

    [Theory]
    [InlineData("Title v01/001.jpg")]
    [InlineData("001.jpg")]
    public void Leaves_a_single_volume_whole(string page)
    {
        var source = Source("one.cbz", page, page.Replace("001", "002"));
        Assert.Same(source, Assert.Single(VolumePackSplitter.Split(source)));
    }

    [Fact]
    public void Leaves_the_pack_whole_when_a_page_sits_outside_every_volume_folder()
    {
        var source = Source("pack.cbz", [.. Pack, "RAWS_Sample Title vol 01-08/cover.jpg"]);
        Assert.Same(source, Assert.Single(VolumePackSplitter.Split(source)));
    }

    [Fact]
    public void Leaves_the_pack_whole_when_two_folders_read_as_the_same_volume()
    {
        var source = Source("pack.cbz", "A v01/1.jpg", "B v01/1.jpg");
        Assert.Same(source, Assert.Single(VolumePackSplitter.Split(source)));
    }

    [Fact]
    public void Pages_listed_with_backslashes_stay_with_their_volume()
    {
        var parts = VolumePackSplitter.Split(Source("pack.cbr",
            @"Title v01\001.jpg", @"Title v01\002.jpg", @"Title v02\001.jpg"));

        Assert.Equal([2, 1], parts.Select(p => p.Pages.Count));
        Assert.Equal(["Title v01/", "Title v02/"], parts.Select(p => p.Slice));
    }

    [Fact]
    public void A_volume_folder_name_that_is_no_valid_file_name_is_cleaned()
    {
        var parts = VolumePackSplitter.Split(Source("pack.cbz", "Title: v01/001.jpg", "Title: v02/001.jpg"));

        Assert.Equal(["Title v01.cbz", "Title v02.cbz"], parts.Select(p => p.Name));
        Assert.Equal(["Title: v01/", "Title: v02/"], parts.Select(p => p.Slice));
    }

    [Fact]
    public void Written_volume_holds_only_its_own_pages_without_the_volume_folder()
    {
        var pack = Path.Combine(_root, "Sample Title vol 01-08.cbz");
        using (var archive = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            foreach (var name in Pack)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(name);
            }
        }

        Assert.Single(ComicSourceScanner.Scan(pack));
        var parts = ComicSourceScanner.Scan(pack).SelectMany(VolumePackSplitter.Split).ToList();
        Assert.Equal(4, parts.Count);

        var target = Path.Combine(_root, "out", "v04.cbz");
        ComicSourceConverter.Materialize(parts.Single(p => p.Name.EndsWith("v04.cbz")), target, useHardlinks: false);

        using var written = ZipFile.OpenRead(target);
        var entry = Assert.Single(written.Entries);
        Assert.Equal("RAWS_サンプル（4）/RAWS_186.jpg", entry.FullName);
        Assert.True(File.Exists(pack), "the pack itself is never touched");
    }

    private string OldZip(int codePage, params (string Name, byte[] Bytes)[] entries)
    {
        var pack = Path.Combine(_root, "Pack.zip");
        using var archive = ZipFile.Open(pack, ZipArchiveMode.Create,
            System.Text.CodePagesEncodingProvider.Instance.GetEncoding(codePage)!);
        foreach (var (name, bytes) in entries)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(bytes);
        }

        return pack;
    }

    [Theory]
    [InlineData(437, "Vol 01 café", "Vol 02 café")]
    [InlineData(932, "日本語 v01", "日本語 v02")]
    public void Volume_folders_named_in_an_old_code_page_keep_their_pages(int codePage, string first, string second)
    {
        var pack = OldZip(codePage, ($"{first}/001.jpg", [1]), ($"{first}/002.jpg", [2]), ($"{second}/001.jpg", [3]));

        var parts = ComicSourceScanner.Scan(pack).SelectMany(VolumePackSplitter.Split).ToList();
        Assert.Equal([$"{first}/", $"{second}/"], parts.Select(p => p.Slice));

        var pages = parts.Select((part, i) =>
        {
            var target = Path.Combine(_root, "out", $"{i}.cbz");
            ComicSourceConverter.Materialize(part, target, useHardlinks: false);
            using var written = ZipFile.OpenRead(target);
            return written.Entries.Select(e =>
            {
                using var stream = e.Open();
                return (e.FullName, stream.ReadByte());
            }).ToList();
        }).ToList();
        Assert.Equal([("001.jpg", 1), ("002.jpg", 2)], pages[0]);
        Assert.Equal([("001.jpg", 3)], pages[1]);
    }

    [Theory]
    [InlineData(437, "Vol 01 café/ch01.cbz")]
    [InlineData(932, "第一話/ch01.cbz")]
    public void A_comic_inside_a_pack_named_in_an_old_code_page_is_found(int codePage, string name)
    {
        using var inner = new MemoryStream();
        using (var comic = new ZipArchive(inner, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var page = comic.CreateEntry("001.jpg").Open();
            page.WriteByte(1);
        }

        var source = Assert.Single(ComicSourceScanner.Scan(OldZip(codePage, (name, inner.ToArray()))));
        var target = Path.Combine(_root, "out", "ch01.cbz");
        ComicSourceConverter.Materialize(source, target, useHardlinks: false);

        using var written = ZipFile.OpenRead(target);
        Assert.Equal("001.jpg", Assert.Single(written.Entries).FullName);
    }

    [Fact]
    public void A_volume_without_pages_fails_and_leaves_what_is_there()
    {
        var pack = OldZip(437, ("Vol 01/001.jpg", [1]), ("Vol 02/001.jpg", [2]));
        var target = Path.Combine(_root, "v03.cbz");
        File.WriteAllText(target, "the volume in the library");

        Assert.Throws<InvalidDataException>(() => ComicSourceConverter.Materialize(
            Assert.Single(ComicSourceScanner.Scan(pack)) with { Slice = "Vol 03/" }, target, useHardlinks: false));

        Assert.Equal("the volume in the library", File.ReadAllText(target));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void A_pack_that_needs_repacking_splits_the_same_way()
    {
        var pack = Path.Combine(_root, "Sample Title vol 01-08.cbt");
        using (var stream = File.Create(pack))
        using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, new WriterOptions(CompressionType.None)))
        {
            foreach (var name in Pack)
            {
                writer.Write(name, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(name)), DateTime.UtcNow);
            }
        }

        var parts = ComicSourceScanner.Scan(pack).SelectMany(VolumePackSplitter.Split).ToList();
        Assert.Equal(4, parts.Count);

        var target = Path.Combine(_root, "out", "v02.cbz");
        ComicSourceConverter.Materialize(parts.Single(p => p.Name.EndsWith("v02.cbz")), target, useHardlinks: false);

        using var written = ZipFile.OpenRead(target);
        Assert.Equal("RAWS_174.jpg", Assert.Single(written.Entries).FullName);
    }
}
