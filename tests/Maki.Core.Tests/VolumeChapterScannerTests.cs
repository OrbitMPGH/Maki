namespace Maki.Core.Tests;
public class VolumeChapterScannerTests {
    [Fact] public void Scans_a_real_compilation_archive() {
        var path = Path.Combine(Path.GetTempPath(), $"maki-vol-{Guid.NewGuid():N}.cbz");
        try {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
                archive.CreateEntry("ComicInfo.xml");
                foreach (var page in new[] { "Boyish Girlfriend - c049 (v05) - p001 [web] [Manga UP!] [Oak].png", "Boyish Girlfriend - c049 (v05) - p002 [web] [Manga UP!] [Oak].png", "Boyish Girlfriend - c050 (v05) - p001 [web] [Manga UP!] [Oak].png" }) { archive.CreateEntry(page, CompressionLevel.NoCompression); }
            }
            Assert.Equal([49m, 50m], VolumeChapterScanner.ScanCbz(path));
        } finally { File.Delete(path); }
    }
    [Fact] public void Deduplicates_and_sorts() { string[] names = ["x - c010 - p002.jpg", "x - c009 - p001.jpg", "x - c010 - p001.jpg"]; Assert.Equal([9m, 10m], VolumeChapterScanner.ChaptersInNames(names)); }
    [Fact] public void Handles_decimal_chapters() { string[] names = ["Title - c012.5 (v02) - p001.png", "Title - c013 (v02) - p001.png"]; Assert.Equal([12.5m, 13m], VolumeChapterScanner.ChaptersInNames(names)); }
    [Theory] [InlineData("Title - ch049 - p001.png", 49)]
    [InlineData("Title Chapter 49 - 001.png", 49)]
    [InlineData("chapter_001.png", 1)]
    [InlineData("Chapter 007/page 001.png", 7)]
    [InlineData("Title c049p113.png", 49)]
    [InlineData("Vagabond v01 c001 p001.png", 1)]
    public void Recognizes_marker_variants(string name, int expected) { Assert.Equal([(decimal)expected], VolumeChapterScanner.ChaptersInNames([name])); }
    [Theory] [InlineData("Series v05 - p113.png")]
    [InlineData("Comic Compilation cover.png")]
    [InlineData("Arc049 promo.png")]
    [InlineData("x1-9c5e2a7b0d.png")]
    [InlineData("x1-c3f0a9d2b1.png")]
    [InlineData("x1-c35f0a9d2b.png")]
    [InlineData("Title [c2c] - p001.png")]
    public void Returns_empty_when_no_chapter_marker(string name) { Assert.Empty(VolumeChapterScanner.ChaptersInNames([name])); }
    [Fact] public void A_c2c_tag_does_not_hide_the_real_marker_after_it() { Assert.Equal([49m], VolumeChapterScanner.ChaptersInNames(["[c2c] Title - c049 - p001.png"])); }
    [Fact] public void Only_the_first_marker_of_a_page_name_counts() { Assert.Equal([3m], VolumeChapterScanner.ChaptersInNames(["Title - c003/c010 credits.png"])); }
    [Fact] public void Unreadable_archive_yields_empty() { Assert.Empty(VolumeChapterScanner.ScanCbz(Path.Combine(Path.GetTempPath(), "does-not-exist.cbz"))); }
    [Fact] public void BoundariesInNames_returns_first_page_index_per_chapter() { string[] names = ["x - c001 - p001.jpg", "x - c001 - p002.jpg", "x - c001 - p003.jpg", "x - c002 - p001.jpg", "x - c002 - p002.jpg", "x - c003 - p001.jpg",]; Assert.Equal([(1m, 0), (2m, 3), (3m, 5)], VolumeChapterScanner.BoundariesInNames(names)); }
    [Fact] public void BoundariesInNames_ignores_pages_without_a_marker() { string[] names = ["cover.jpg", "x - c001 - p001.jpg", "x - c001 - p002.jpg"]; Assert.Equal([(1m, 1)], VolumeChapterScanner.BoundariesInNames(names)); }
    [Fact] public void ScanCbzBoundaries_reads_a_real_archive_in_page_order() {
        var path = Path.Combine(Path.GetTempPath(), $"maki-bounds-{Guid.NewGuid():N}.cbz");
        try {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
                archive.CreateEntry("ComicInfo.xml");
                foreach (var page in new[] { "x - c001 - p001.png", "x - c001 - p002.png", "x - c002 - p001.png", }) { archive.CreateEntry(page, CompressionLevel.NoCompression); }
            }
            var (totalPages, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path); Assert.Equal(3, totalPages); Assert.Equal([(1m, 0), (2m, 2)], boundaries);
        } finally { File.Delete(path); }
    }
    [Fact] public void ScanCbzBoundaries_orders_unpadded_marker_names_numerically() {
        var path = Path.Combine(Path.GetTempPath(), $"maki-bounds-unpadded-{Guid.NewGuid():N}.cbz");
        try {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
                foreach (var page in new[] { "x - c10 - p1.png", "x - c1 - p1.png", "x - c1 - p2.png", "x - c2 - p1.png", }) { archive.CreateEntry(page, CompressionLevel.NoCompression); }
            }
            var (totalPages, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path); Assert.Equal(4, totalPages); Assert.Equal([(1m, 0), (2m, 2), (10m, 3)], boundaries);
        } finally { File.Delete(path); }
    }
    [Fact] public void ScanCbzBoundaries_unreadable_archive_yields_empty() { var (totalPages, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(Path.Combine(Path.GetTempPath(), "does-not-exist.cbz")); Assert.Equal(0, totalPages); Assert.Empty(boundaries); }
}
