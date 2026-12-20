namespace Maki.Core.Tests;
public class CbzReaderTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("maki-cbz-reader-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private string WriteZip(string name, params string[] entries) {
        var path = Path.Combine(_root, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries) { using var writer = new StreamWriter(archive.CreateEntry(entry).Open()); writer.Write("page"); }
        return path;
    }
    [Fact] public void PageNames_orders_unpadded_names_numerically() { var path = WriteZip("unpadded.cbz", "10.jpg", "1.jpg", "2.jpg"); Assert.Equal(["1.jpg", "2.jpg", "10.jpg"], CbzReader.PageNames(path)); }
    [Fact] public void PageNames_skips_macos_resource_fork_stubs() { var path = WriteZip("mac.cbz", "001.jpg", "002.jpg", "__MACOSX/._001.jpg", "__MACOSX/._002.jpg", "._001.jpg"); Assert.Equal(["001.jpg", "002.jpg"], CbzReader.PageNames(path)); }
    [Theory] [InlineData("Chapter 1/001.png", true)]
    [InlineData("._001.jpg", false)]
    [InlineData("Chapter 1/._001.jpg", false)]
    [InlineData("__MACOSX/Chapter 1/001.jpg", false)]
    [InlineData(@"C:\import\__MACOSX\001.jpg", false)]
    [InlineData(".hidden.png", false)]
    public void IsImage_rejects_mac_metadata(string entry, bool expected) { Assert.Equal(expected, CbzReader.IsImage(entry)); }
    [Fact] public void Opens_a_readable_entry() { var path = WriteZip("ok.cbz", "001.jpg"); using var stream = CbzReader.OpenPage(path, "001.jpg"); Assert.NotNull(stream); }
    [Fact] public void Returns_null_for_a_missing_entry_rather_than_throwing() { var path = WriteZip("ok.cbz", "001.jpg"); Assert.Null(CbzReader.OpenPage(path, "does-not-exist.jpg")); }
    [Fact] public void A_corrupt_entry_returns_null_instead_of_throwing() {
        var path = WriteZip("corrupt.cbz", "001.jpg"); var bytes = File.ReadAllBytes(path);
        for (var i = 0; i < 4 && i < bytes.Length; i++) { bytes[i] = 0xFF; }
        File.WriteAllBytes(path, bytes); Assert.Null(CbzReader.OpenPage(path, "001.jpg"));
    }
    [Fact] public void An_unreadable_archive_returns_null_instead_of_throwing() { var path = Path.Combine(_root, "not-a-zip.cbz"); File.WriteAllText(path, "not a zip at all"); Assert.Null(CbzReader.OpenPage(path, "001.jpg")); }
}
