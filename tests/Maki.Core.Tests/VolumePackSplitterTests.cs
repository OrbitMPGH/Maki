using SharpCompress.Common;
using SharpCompress.Writers;
namespace Maki.Core.Tests;
public class VolumePackSplitterTests : IDisposable {
    private readonly string _root =
        Combine(GetTempPath(), "maki-split-" + Guid.NewGuid().ToString("N")[..8]);
    public VolumePackSplitterTests() => Directory.CreateDirectory(_root);
    public void Dispose() {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private static readonly string[] Pack =
    ["RAWS_Sample Title vol 01-08/RAWS_Sample Title v01/RAWS_001.jpg", "RAWS_Sample Title vol 01-08/RAWS_Sample Title v01/RAWS_002.jpg", "RAWS_Sample Title vol 01-08/RAWS_Sample Title v02/RAWS_174.jpg", "RAWS_Sample Title vol 01-08/RAWS_Sample Title v04/RAWS_サンプル（4）/RAWS_186.jpg", "RAWS_Sample Title vol 01-08/RAWS_Sample_Title_v08/RAWS_178.jpg"];
    private static ComicSource Source(string path, params string[] pages) => new("Pack.cbz", ComicSourceKind.Cbz, path, 1000, pages);
    [Fact] public void Splits_into_one_source_per_volume_in_volume_order() {
        var parts = VolumePackSplitter.Split(Source("pack.cbz", Pack));
        Equal(["RAWS_Sample Title v01.cbz", "RAWS_Sample Title v02.cbz", "RAWS_Sample Title v04.cbz", "RAWS_Sample_Title_v08.cbz"], parts.Select(p => p.Name));
        Equal([1, 2, 4, 8], parts.Select(p => ReleaseNameParser.ParseFileName(p.Name).Volume!.Value));
        Equal([2, 1, 1, 1], parts.Select(p => p.Pages.Count));
        All(parts, p => False(p.IsReadyToPlace));
    }
    [Theory] [InlineData("Title v01/001.jpg")]
    [InlineData("001.jpg")]
    public void Leaves_a_single_volume_whole(string page) { var source = Source("one.cbz", page, page.Replace("001", "002")); Same(source, Single(VolumePackSplitter.Split(source))); }
    [Fact] public void Leaves_the_pack_whole_when_a_page_sits_outside_every_volume_folder() { var source = Source("pack.cbz", [.. Pack, "RAWS_Sample Title vol 01-08/cover.jpg"]); Same(source, Single(VolumePackSplitter.Split(source))); }
    [Fact] public void Leaves_the_pack_whole_when_two_folders_read_as_the_same_volume() { var source = Source("pack.cbz", "A v01/1.jpg", "B v01/1.jpg"); Same(source, Single(VolumePackSplitter.Split(source))); }
    [Fact] public void Pages_listed_with_backslashes_stay_with_their_volume() { var parts = VolumePackSplitter.Split(Source("pack.cbr", @"Title v01\001.jpg", @"Title v01\002.jpg", @"Title v02\001.jpg")); Equal([2, 1], parts.Select(p => p.Pages.Count)); Equal(["Title v01/", "Title v02/"], parts.Select(p => p.Slice)); }
    [Fact] public void A_volume_folder_name_that_is_no_valid_file_name_is_cleaned() { var parts = VolumePackSplitter.Split(Source("pack.cbz", "Title: v01/001.jpg", "Title: v02/001.jpg")); Equal(["Title v01.cbz", "Title v02.cbz"], parts.Select(p => p.Name)); Equal(["Title: v01/", "Title: v02/"], parts.Select(p => p.Slice)); }
    [Fact] public void Written_volume_holds_only_its_own_pages_without_the_volume_folder() {
        var pack = Combine(_root, "Sample Title vol 01-08.cbz");
        using (var archive = ZipFile.Open(pack, ZipArchiveMode.Create)) {
            foreach (var name in Pack) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write(name); }
        }
        Single(ComicSourceScanner.Scan(pack));
        var parts = ComicSourceScanner.Scan(pack).SelectMany(VolumePackSplitter.Split).ToList();
        Equal(4, parts.Count);
        var target = Combine(_root, "out", "v04.cbz");
        ComicSourceConverter.Materialize(parts.Single(p => p.Name.EndsWith("v04.cbz")), target, useHardlinks: false);
        using var written = ZipFile.OpenRead(target);
        var entry = Single(written.Entries);
        Equal("RAWS_サンプル（4）/RAWS_186.jpg", entry.FullName);
        True(File.Exists(pack), "the pack itself is never touched");
    }
    [Fact] public void A_pack_that_needs_repacking_splits_the_same_way() {
        var pack = Combine(_root, "Sample Title vol 01-08.cbt");
        using (var stream = File.Create(pack))
        using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, new WriterOptions(CompressionType.None))) {
            foreach (var name in Pack) { writer.Write(name, new MemoryStream(UTF8.GetBytes(name)), DateTime.UtcNow); }
        }
        var parts = ComicSourceScanner.Scan(pack).SelectMany(VolumePackSplitter.Split).ToList();
        Equal(4, parts.Count);
        var target = Combine(_root, "out", "v02.cbz");
        ComicSourceConverter.Materialize(parts.Single(p => p.Name.EndsWith("v02.cbz")), target, useHardlinks: false);
        using var written = ZipFile.OpenRead(target);
        Equal("RAWS_174.jpg", Single(written.Entries).FullName);
    }
}
