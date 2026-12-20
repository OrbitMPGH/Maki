namespace Maki.Api.Tests;
public class LibraryImportLayoutTests : IDisposable {
    private readonly string _root =
        Combine(GetTempPath(), "maki-import-layout-" + Guid.NewGuid().ToString("N")[..8]);
    public LibraryImportLayoutTests() => Directory.CreateDirectory(_root);
    public void Dispose() {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private void WriteZip(params string[] parts) { var path = Combine([_root, .. parts]); Directory.CreateDirectory(GetDirectoryName(path)!); using var archive = ZipFile.Open(path, ZipArchiveMode.Create); using var writer = new StreamWriter(archive.CreateEntry("001.png").Open()); writer.Write("page"); }
    private List<string> Folders(params string[] ignored) => LibraryImportService.ImportFolders(_root, new HashSet<string>(), ignored.ToHashSet()).Select(f => f.Name).ToList();
    [Fact] public void Grouping_folders_are_walked_into_and_series_folders_are_not() {
        WriteZip("A-Z", "Berserk", "Berserk v01.cbz");
        WriteZip("A-Z", "Monster", "Monster v01.cbz");
        WriteZip("Viz", "Shonen", "Naruto", "Naruto v01.cbz");
        WriteZip("Vagabond", "Vagabond v01.cbz");
        Equal(["A-Z/Berserk", "A-Z/Monster", "Vagabond", "Viz/Shonen/Naruto"], Folders());
    }
    [Fact] public void A_folder_that_is_or_holds_another_root_is_never_offered() {
        WriteZip("shonen", "One Piece", "One Piece v01.cbz");
        WriteZip("seinen", "inner", "Berserk", "Berserk v01.cbz");
        WriteZip("Vagabond", "Vagabond v01.cbz");
        string[] others = [Combine(_root, "shonen"), Combine(_root, "seinen", "inner")];
        var folders = LibraryImportService.ImportFolders(_root, new HashSet<string>(), new HashSet<string>(), others).Select(f => f.Name);
        Equal(["Vagabond"], folders);
    }
    [Fact] public void A_root_that_another_root_duplicates_offers_nothing() { WriteZip("Vagabond", "Vagabond v01.cbz"); var folders = LibraryImportService.ImportFolders(_root, new HashSet<string>(), new HashSet<string>(), [_root + Path.DirectorySeparatorChar]); Empty(folders); }
    [Fact] public void A_series_split_into_volume_folders_is_one_folder() {
        WriteZip("Berserk", "Vol. 01", "Berserk c001.cbz");
        WriteZip("Berserk", "Vol. 02", "Berserk c010.cbz");
        Directory.CreateDirectory(Combine(_root, "Loose", "Chapter One"));
        File.WriteAllText(Combine(_root, "Loose", "Chapter One", "001.png"), "page");
        Equal(["Berserk", "Loose"], Folders());
    }
    [Fact] public void A_series_kept_in_edition_folders_is_one_folder() {
        WriteZip("Vagabond", "VIZBIG Edition", "Vagabond v01.cbz");
        WriteZip("Monster", "Digital", "v01.cbz");
        WriteZip("Pluto", "[Group]", "c001.cbz");
        WriteZip("Slam Dunk", "Shueisha", "Slam Dunk v01.cbz");
        WriteZip("Dragon Ball", "Dragon Ball Z", "Dragon Ball Z v01.cbz");
        Equal(["Dragon Ball/Dragon Ball Z", "Monster", "Pluto", "Slam Dunk", "Vagabond"], Folders());
    }
    [Fact] public void An_ignored_nested_folder_is_skipped_and_depth_is_capped() { WriteZip("A-Z", "Berserk", "Berserk v01.cbz"); WriteZip("A-Z", "Extras", "Art v01.cbz"); WriteZip("One", "Two", "Three", "Four", "Series v01.cbz"); Equal(["A-Z/Berserk", "One/Two/Three"], Folders("A-Z/Extras")); }
    [Fact] public void Loose_root_files_are_grouped_by_series_into_free_folder_names() {
        WriteZip("Berserk v01.cbz");
        WriteZip("Berserk v02.cbz");
        WriteZip("Monster 001.cbz");
        WriteZip("Monster", "something.cbz");
        File.WriteAllText(Combine(_root, "notes.txt"), "not a comic");
        var groups = LibraryImportService.LooseFileGroups(_root);
        var berserk = Single(groups, g => g.SeriesName == "Berserk");
        Equal("Berserk", berserk.FolderName);
        Equal(["Berserk v01.cbz", "Berserk v02.cbz"], berserk.Files);
        var monster = Single(groups, g => g.SeriesName == "Monster");
        Equal("Monster (2)", monster.FolderName);
    }
    [Theory] [InlineData("Berserk", true)]
    [InlineData("Viz/Shonen/Naruto", true)]
    [InlineData("A/B/C/D", false)]
    [InlineData("A-Z/../Berserk", false)]
    [InlineData("A-Z\\Berserk", false)]
    [InlineData("/Berserk", false)]
    [InlineData("", false)]
    public void Only_plain_relative_folder_paths_are_accepted(string name, bool valid) => Equal(valid, LibraryImportService.IsImportFolderPath(name));
}
