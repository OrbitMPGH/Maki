using Maki.Core.Parsing;
using System.IO.Compression;
using System.Text;
using Maki.Core.Import;
using Maki.Core.Reading;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace Maki.Core.Tests;

/// <summary>
/// What a completed download or an import folder actually holds. Every shape here came off a real
/// instance: five of that library's thirty-seven grabs failed to import, and not one of them was
/// a CBZ.
/// </summary>
public class ComicSourceScannerTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-sources-" + Guid.NewGuid().ToString("N")[..8]);

    public ComicSourceScannerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void A_repack_keeps_the_comicinfo_and_leaves_no_partial_file()
    {
        var folder = WriteLooseFiles("Series 05", "001.jpg", "002.jpg");
        File.WriteAllText(Path.Combine(folder, "ComicInfo.xml"), "<ComicInfo><Title>Five</Title></ComicInfo>");
        var tar = WriteTar("Series 06.cbr", ("001.jpg", Page("one")), ("ComicInfo.xml", Page("<ComicInfo><Title>Six</Title></ComicInfo>")));

        foreach (var (source, title) in new[] { (folder, "Five"), (tar, "Six") })
        {
            var output = At("out", title + ".cbz");
            ComicSourceConverter.Materialize(Assert.Single(ComicSourceScanner.Scan(source)), output, useHardlinks: false);

            using var zip = ZipFile.OpenRead(output);
            using var reader = new StreamReader(zip.GetEntry("ComicInfo.xml")!.Open());
            Assert.Contains(title, reader.ReadToEnd());
            Assert.Single(Directory.GetFiles(At("out"), title + "*"));
        }
    }

    [Fact]
    public void Unpadded_pages_are_in_reading_order()
    {
        var zip = WriteZip("Something 1.cbz", "Something - 10.jpg", "Something - 2.jpg", "Something - 1.jpg");
        Directory.CreateDirectory(At("Something 2"));
        foreach (var n in new[] { 10, 2, 1 }) File.WriteAllText(At("Something 2", $"{n}.jpg"), "page");

        Assert.Equal(["Something - 1.jpg", "Something - 2.jpg", "Something - 10.jpg"], Assert.Single(ComicSourceScanner.Scan(zip)).Pages);
        Assert.Equal(["1.jpg", "2.jpg", "10.jpg"], Assert.Single(ComicSourceScanner.Scan(At("Something 2"))).Pages);
    }

    [Fact]
    public void Hidden_folders_below_the_download_are_left_alone()
    {
        WriteZip("grab/Series 01.cbz", "1.jpg");
        WriteZip("grab/.unwanted/Series 02.cbz", "1.jpg");
        Directory.CreateDirectory(At("grab", ".Trash-1000", "Series 03"));
        File.WriteAllText(At("grab", ".Trash-1000", "Series 03", "1.jpg"), "page");

        Assert.Equal("Series 01.cbz", Assert.Single(ComicSourceScanner.Scan(At("grab"))).Name);
    }

    [Fact]
    public void A_zip_with_a_password_is_refused_instead_of_placed()
    {
        var zip = WriteZip("Locked 1.cbz", "1.jpg", "2.jpg");
        Lock(zip);

        var source = Assert.Single(ComicSourceScanner.Scan(zip));
        var target = At("library", "Locked 1.cbz");

        var refused = Assert.Throws<InvalidDataException>(() => ComicSourceConverter.Materialize(source, target));
        Assert.Contains("encrypted", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(target));
    }

    /// <summary>Sets the encryption flag on every entry, in the directory and in front of its bytes.</summary>
    internal static void Lock(string zip)
    {
        var bytes = File.ReadAllBytes(zip);
        for (var i = 0; i + 10 < bytes.Length; i++)
        {
            if (bytes[i] != 'P' || bytes[i + 1] != 'K') continue;
            if (bytes[i + 2] == 3 && bytes[i + 3] == 4) bytes[i + 6] |= 1;
            if (bytes[i + 2] == 1 && bytes[i + 3] == 2) bytes[i + 8] |= 1;
        }

        File.WriteAllBytes(zip, bytes);
    }

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    private string WriteZip(string relativePath, params string[] entries)
    {
        var path = At(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
            writer.Write("page");
        }

        return path;
    }

    /// <summary>
    /// A tar stands in for the RAR sets in the report: SharpCompress cannot write RAR, and both
    /// formats reach the converter through the same <c>ArchiveFactory</c> autodetect and the same
    /// entry stream. Only the container differs.
    /// </summary>
    private string WriteTar(string relativePath, params (string Name, byte[] Bytes)[] entries)
    {
        var path = At(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path))
        using (var writer = WriterFactory.OpenWriter(
                   stream, ArchiveType.Tar, new WriterOptions(CompressionType.None)))
        {
            foreach (var (name, bytes) in entries)
            {
                writer.Write(name, new MemoryStream(bytes), DateTime.UtcNow);
            }
        }

        return path;
    }

    private static byte[] Page(string text) => Encoding.UTF8.GetBytes(text);

    private string WriteLooseFiles(string folder, params string[] names)
    {
        var dir = At(folder);
        Directory.CreateDirectory(dir);
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(dir, name), "page");
        }

        return dir;
    }

    [Fact]
    public void Chapters_restarting_in_every_volume_folder_take_the_folder_in_their_name()
    {
        WriteZip("Akira/Vol 1/001.cbz", "001.jpg");
        WriteZip("Akira/Vol 1/002.cbz", "001.jpg");
        WriteZip("Akira/Vol 2/001.cbz", "001.jpg");
        WriteZip("Akira/Vol 2/003.cbz", "001.jpg");

        var names = ComicSourceScanner.Scan(_root).Select(s => s.Name).Order();

        Assert.Equal(["002.cbz", "003.cbz", "Vol 1 Ch.001.cbz", "Vol 2 Ch.001.cbz"], names);
        var parsed = ReleaseNameParser.ParseFileName("Vol 2 Ch.001.cbz");
        Assert.Equal((2, 1m), (parsed.Volume, parsed.Number));
    }

    [Fact]
    public void A_folder_whose_only_picture_is_its_cover_is_not_a_comic()
    {
        WriteLooseFiles("Akira", "cover.jpg");
        WriteLooseFiles("Akira/Akira v01", "Akira v01.epub", "001.jpg");
        WriteZip("Akira/Akira v02.cbz", "001.jpg");

        Assert.Equal("Akira v02.cbz", Assert.Single(ComicSourceScanner.Scan(_root)).Name);
    }

    [Fact]
    public void A_cbz_is_left_alone()
    {
        WriteZip("My Series v01.cbz", "001.jpg", "002.jpg");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        Assert.Equal("My Series v01.cbz", source.Name);
        Assert.Equal(ComicSourceKind.Cbz, source.Kind);
        Assert.Equal(2, source.Pages.Count);
    }

    [Fact]
    public void A_finder_zip_does_not_count_its_resource_fork_stubs_as_pages()
    {
        WriteZip("My Series v02.cbz", "001.jpg", "002.jpg", "__MACOSX/._001.jpg", "__MACOSX/._002.jpg");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        Assert.Equal(["001.jpg", "002.jpg"], source.Pages);
    }

    [Fact]
    public void A_macosx_folder_beside_loose_pages_is_not_a_comic()
    {
        WriteLooseFiles("Akira v01", "001.jpg", "002.jpg", "._001.jpg", "._002.jpg");
        WriteLooseFiles("Akira v01/__MACOSX", "._001.jpg", "._002.jpg");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        Assert.Equal("Akira v01.cbz", source.Name);
        Assert.Equal(["001.jpg", "002.jpg"], source.Pages);
    }

    // A CBZ already is a zip, so this one only ever needed the extension check to accept it.
    [Fact]
    public void A_zip_of_pages_is_a_comic_under_a_cbz_name()
    {
        WriteZip("Soratobi Tamashii.zip", "001.jpg", "002.jpg");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        Assert.Equal("Soratobi Tamashii.cbz", source.Name);
        Assert.Equal(ComicSourceKind.Zip, source.Kind);
        Assert.True(source.IsReadyToPlace);
    }

    [Fact]
    public void A_zip_is_placed_without_being_rebuilt()
    {
        var zip = WriteZip("Soratobi Tamashii.zip", "001.jpg");
        var source = Assert.Single(ComicSourceScanner.Scan(_root));
        var target = At("out", source.Name);

        ComicSourceConverter.Materialize(source, target, useHardlinks: false);

        Assert.Equal(new FileInfo(zip).Length, new FileInfo(target).Length);
        Assert.Equal(["001.jpg"], CbzReader.PageNames(target));
    }

    [Fact]
    public void A_non_zip_archive_is_repacked_into_a_readable_cbz()
    {
        WriteTar(
            "Narutaru_vol.03.cbt",
            ("Narutaru - c018 - p001.jpg", Page("first")),
            ("Narutaru - c019 - p001.jpg", Page("second")));

        var source = Assert.Single(ComicSourceScanner.Scan(_root));
        Assert.Equal("Narutaru_vol.03.cbz", source.Name);
        Assert.Equal(ComicSourceKind.Repack, source.Kind);

        var target = At("out", source.Name);
        ComicSourceConverter.Materialize(source, target);

        // Page names carry the chapter markers a compilation is linked by, so they survive the
        // rebuild untouched rather than being renumbered.
        Assert.Equal(
            ["Narutaru - c018 - p001.jpg", "Narutaru - c019 - p001.jpg"],
            CbzReader.PageNames(target));

        using var stream = CbzReader.OpenPage(target, "Narutaru - c018 - p001.jpg");
        using var reader = new StreamReader(stream!);
        Assert.Equal("first", reader.ReadToEnd());
    }

    // One failed grab was ten .cbr, each holding one .rar per chapter.
    [Fact]
    public void An_archive_of_archives_yields_one_comic_per_inner_archive()
    {
        var first = WriteTar("inner/Bokura no Hentai c001.cbt", ("c001 p001.jpg", Page("one")));
        var second = WriteTar("inner/Bokura no Hentai c002.cbt", ("c002 p001.jpg", Page("two")));
        WriteTar(
            "Bokura no Hentai v01.cbt",
            ("Bokura no Hentai c001.cbt", File.ReadAllBytes(first)),
            ("Bokura no Hentai c002.cbt", File.ReadAllBytes(second)));
        Directory.Delete(At("inner"), recursive: true);

        var sources = ComicSourceScanner.Scan(_root).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

        Assert.Equal(
            ["Bokura no Hentai c001.cbz", "Bokura no Hentai c002.cbz"],
            sources.Select(s => s.Name));
        Assert.All(sources, s => Assert.Equal(ComicSourceKind.Repack, s.Kind));
        Assert.All(sources, s => Assert.NotNull(s.Entry));

        var target = At("out", sources[0].Name);
        ComicSourceConverter.Materialize(sources[0], target);
        Assert.Equal(["c001 p001.jpg"], CbzReader.PageNames(target));
    }

    // 2,621 loose .jpg in six per-volume folders was the largest of the failed grabs.
    [Fact]
    public void A_folder_of_loose_pages_is_one_comic_per_folder()
    {
        WriteLooseFiles("Akira/Akira v01", "001.jpg", "002.jpg");
        WriteLooseFiles("Akira/Akira v02", "001.jpg");

        var sources = ComicSourceScanner.Scan(_root).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

        Assert.Equal(["Akira v01.cbz", "Akira v02.cbz"], sources.Select(s => s.Name));
        Assert.All(sources, s => Assert.Equal(ComicSourceKind.LooseImages, s.Kind));

        var target = At("out", sources[0].Name);
        ComicSourceConverter.Materialize(sources[0], target);
        Assert.Equal(["001.jpg", "002.jpg"], CbzReader.PageNames(target));
    }

    [Fact]
    public void Pages_beside_an_archive_belong_to_it_rather_than_forming_a_comic()
    {
        WriteZip("My Series v01.cbz", "001.jpg");
        File.WriteAllText(At("folder.jpg"), "cover");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));
        Assert.Equal(ComicSourceKind.Cbz, source.Kind);
    }

    [Fact]
    public void A_convertible_file_never_displaces_the_cbz_already_made_from_it()
    {
        WriteZip("My Series v01.cbz", "001.jpg", "002.jpg");
        WriteZip("My Series v01.zip", "001.jpg");

        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        Assert.Equal(ComicSourceKind.Cbz, source.Kind);
        Assert.Equal(2, source.Pages.Count);
    }

    // ".cbz" on a tar body: the extension says zip, the bytes say otherwise, and the bytes win.
    [Fact]
    public void An_archive_is_typed_by_its_bytes_not_its_extension()
    {
        WriteTar("Disguised v01.cbz", ("Disguised - c001 - p001.jpg", Page("first")));
        WriteZip("Honest v02.rar", "001.jpg");

        var sources = ComicSourceScanner.Scan(_root).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

        Assert.Equal(["Disguised v01.cbz", "Honest v02.cbz"], sources.Select(s => s.Name));
        Assert.Equal(ComicSourceKind.Repack, sources[0].Kind);
        Assert.Equal(ComicSourceKind.Zip, sources[1].Kind);

        var target = At("out", sources[0].Name);
        ComicSourceConverter.Materialize(sources[0], target);
        Assert.Equal(ArchiveSignature.Container.Zip, ArchiveSignature.Sniff(target));
        Assert.Equal(["Disguised - c001 - p001.jpg"], CbzReader.PageNames(target));
    }

    // A library import builds the CBZ in the folder the file already sits in, so the target is the
    // mislabelled file's own path. It used to see that name taken and link the 7z unread.
    [Fact]
    public void A_mislabelled_archive_is_rebuilt_under_its_own_name()
    {
        var original = WriteTar("Blue Period Ch.4.cbz", ("001.jpg", Page("first")));
        var originalBytes = File.ReadAllBytes(original);
        var source = Assert.Single(ComicSourceScanner.Scan(_root));

        ComicSourceConverter.Materialize(source, At(source.Name));

        Assert.Equal(ArchiveSignature.Container.Zip, ArchiveSignature.Sniff(original));
        Assert.Equal(["001.jpg"], CbzReader.PageNames(original));
        Assert.Equal(originalBytes, File.ReadAllBytes(At("Blue Period Ch.4.cbt")));
    }

    [Fact]
    public void Repacking_in_place_leaves_a_real_zip_alone()
    {
        var zip = WriteZip("Honest Ch.1.cbz", "001.jpg");

        Assert.False(ComicSourceConverter.RepackMislabelled(zip));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void Repacking_in_place_names_the_original_after_its_container()
    {
        var path = WriteTar("Disguised Ch.2.cbz", ("001.jpg", Page("first")));

        Assert.True(ComicSourceConverter.RepackMislabelled(path));

        Assert.Equal(["001.jpg"], CbzReader.PageNames(path));
        Assert.True(File.Exists(At("Disguised Ch.2.cbt")));
    }

    [Fact]
    public void Repacking_in_place_gets_past_what_a_killed_run_left()
    {
        var path = WriteTar("Disguised Ch.3.cbz", ("001.jpg", Page("first")));
        var partial = Maki.Core.Naming.FileNameSanitizer.PartialPath(path);
        File.WriteAllText(partial, "half");

        Assert.True(ComicSourceConverter.RepackMislabelled(path));

        Assert.Equal(["001.jpg"], CbzReader.PageNames(path));
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public void Repacking_in_place_leaves_the_original_alone_until_the_new_file_is_built()
    {
        var path = WriteTar("Disguised Ch.4.cbz", ("001.jpg", Page("first")));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var before = File.ReadAllBytes(path);

        Assert.Throws<OperationCanceledException>(() => ComicSourceConverter.RepackMislabelled(path, cancelled.Token));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 }, ".cb7")]
    [InlineData(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }, ".cbr")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }, null)]
    public void A_container_names_its_comic_extension(byte[] head, string? expected) =>
        Assert.Equal(expected, ArchiveSignature.ComicExtension(ArchiveSignature.Detect(head)));

    [Theory]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }, ArchiveSignature.Container.Zip)]
    [InlineData(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 }, ArchiveSignature.Container.Other)]
    [InlineData(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }, ArchiveSignature.Container.Other)]
    [InlineData(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 }, ArchiveSignature.Container.Other)]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46 }, ArchiveSignature.Container.Unknown)]
    [InlineData(new byte[0], ArchiveSignature.Container.Unknown)]
    public void Signatures_are_read_off_the_leading_bytes(byte[] head, ArchiveSignature.Container expected) =>
        Assert.Equal(expected, ArchiveSignature.Sniff(head));

    [Fact]
    public void An_archive_holding_nothing_readable_is_not_a_comic()
    {
        WriteTar("Notes.cbt", ("readme.txt", Page("nothing to see")));

        Assert.Empty(ComicSourceScanner.Scan(_root));
    }

    [Fact]
    public void The_failure_message_says_what_was_found()
    {
        WriteLooseFiles("scans", "a.txt", "b.txt", "c.pdf");

        Assert.Equal([(".txt", 2), (".pdf", 1)], ComicSourceScanner.Census(_root));
        Assert.Empty(ComicSourceScanner.Census(At("nothing")));
    }

    [Fact]
    public void Only_the_named_files_of_a_shared_folder_are_comics()
    {
        WriteZip("Mine v01.cbz", "001.jpg");
        WriteZip("Theirs v01.cbz", "001.jpg");
        foreach (var name in new[] { "p1.jpg", "p2.jpg", "theirs.jpg" }) File.WriteAllText(At(name), "page");
        WriteLooseFiles("Mine v02", "001.jpg");
        WriteLooseFiles("Theirs v02", "001.jpg");

        Assert.Equal(["Mine v01.cbz", "Mine v02.cbz"], ComicSourceScanner.Scan(_root, "Berserk", only:
            ["Mine v01.cbz", "Mine v02/001.jpg", "../outside.cbz", "missing.cbz"]).Select(s => s.Name).Order());

        var loose = Assert.Single(ComicSourceScanner.Scan(_root, "Berserk v03", only: ["p1.jpg", "p2.jpg"]));
        Assert.Equal("Berserk v03.cbz", loose.Name);
        Assert.Equal(["p1.jpg", "p2.jpg"], loose.Pages);
        var built = At("built.cbz");
        ComicSourceConverter.Materialize(loose, built);
        using (var zip = ZipFile.OpenRead(built)) Assert.Equal(["p1.jpg", "p2.jpg"], zip.Entries.Select(e => e.Name));
        File.Delete(built);
        Assert.Equal([(".jpg", 1)], ComicSourceScanner.Census(_root, ["p1.jpg"]));
    }

    [Fact]
    public void A_mac_stub_beside_a_comic_is_not_a_comic()
    {
        WriteZip("Real v01.cbz", "001.jpg");
        File.WriteAllText(At("._Real v01.cbz"), "Finder");

        Assert.Equal(["Real v01.cbz"], Directory.GetFiles(_root).Where(ComicFile.IsComic).Select(Path.GetFileName));
        Assert.False(ComicSourceScanner.IsArchive(At("._Real v01.cbz")));
        Assert.False(ComicFile.IsPdf("._x.pdf"));
    }
}
