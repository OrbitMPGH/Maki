using System.IO.Compression;
using Maki.Api.Services;

namespace Maki.Api.Tests;

/// <summary>
/// Which folders and loose files a root's layout offers to the import scan: grouping folders such
/// as <c>A-Z</c> are walked into, a series folder split into volume folders is not, and comics left
/// directly in the root are grouped by the series their names carry.
/// </summary>
public class LibraryImportLayoutTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-import-layout-" + Guid.NewGuid().ToString("N")[..8]);

    public LibraryImportLayoutTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void WriteZip(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry("001.png").Open());
        writer.Write("page");
    }

    private List<string> Folders(params string[] ignored) =>
        LibraryImportService.ImportFolders(_root, new HashSet<string>(), ignored.ToHashSet())
            .Select(f => f.Name)
            .ToList();

    [Fact]
    public void Grouping_folders_are_walked_into_and_series_folders_are_not()
    {
        WriteZip("A-Z", "Berserk", "Berserk v01.cbz");
        WriteZip("A-Z", "Monster", "Monster v01.cbz");
        WriteZip("Viz", "Shonen", "Naruto", "Naruto v01.cbz");
        WriteZip("Vagabond", "Vagabond v01.cbz");

        Assert.Equal(["A-Z/Berserk", "A-Z/Monster", "Vagabond", "Viz/Shonen/Naruto"], Folders());
    }

    // With nested roots the outer root's scan offered the inner root (or its series folders), and importing
    // one moved it out of the root it belonged to.
    [Fact]
    public void A_folder_that_is_or_holds_another_root_is_never_offered()
    {
        WriteZip("shonen", "One Piece", "One Piece v01.cbz");
        WriteZip("seinen", "inner", "Berserk", "Berserk v01.cbz");
        WriteZip("Vagabond", "Vagabond v01.cbz");
        string[] others = [Path.Combine(_root, "shonen"), Path.Combine(_root, "seinen", "inner")];

        var folders = LibraryImportService.ImportFolders(_root, new HashSet<string>(), new HashSet<string>(), others)
            .Select(f => f.Name);

        Assert.Equal(["Vagabond"], folders);
    }

    // A second root naming the same folder owns everything in it, so neither scan may offer a folder the other holds.
    [Fact]
    public void A_root_that_another_root_duplicates_offers_nothing()
    {
        WriteZip("Vagabond", "Vagabond v01.cbz");

        var folders = LibraryImportService.ImportFolders(
            _root, new HashSet<string>(), new HashSet<string>(), [_root + Path.DirectorySeparatorChar]);

        Assert.Empty(folders);
    }

    [Fact]
    public void A_series_split_into_volume_folders_is_one_folder()
    {
        WriteZip("Berserk", "Vol. 01", "Berserk c001.cbz");
        WriteZip("Berserk", "Vol. 02", "Berserk c010.cbz");
        Directory.CreateDirectory(Path.Combine(_root, "Loose", "Chapter One"));
        File.WriteAllText(Path.Combine(_root, "Loose", "Chapter One", "001.png"), "page");

        Assert.Equal(["Berserk", "Loose"], Folders());
    }

    [Fact]
    public void A_series_kept_in_edition_folders_is_one_folder()
    {
        WriteZip("Vagabond", "VIZBIG Edition", "Vagabond v01.cbz");
        WriteZip("Monster", "Digital", "v01.cbz");
        WriteZip("Pluto", "[Group]", "c001.cbz");
        WriteZip("Slam Dunk", "Shueisha", "Slam Dunk v01.cbz");
        WriteZip("Dragon Ball", "Dragon Ball Z", "Dragon Ball Z v01.cbz");

        Assert.Equal(["Dragon Ball/Dragon Ball Z", "Monster", "Pluto", "Slam Dunk", "Vagabond"], Folders());
    }

    [Fact]
    public void A_series_kept_in_folders_for_its_parts_is_one_folder()
    {
        WriteZip("One-Punch Man", "Volumes", "v01.cbz");
        WriteZip("One-Punch Man", "Chapters 101-200", "c101.cbz");
        WriteZip("Bleach", "Volumes", "v01.cbz");
        WriteZip("Bleach", "Artbook by Kubo", "a.cbz");
        WriteZip("Naruto", "Digital", "v01.cbz");
        WriteZip("Naruto", "Side Stories", "a.cbz");
        WriteZip("Shelf", "Chapter House", "v01.cbz");
        WriteZip("Shelf", "Volume Zero Hour", "v01.cbz");

        Assert.Equal(["Bleach", "Naruto", "One-Punch Man", "Shelf/Chapter House", "Shelf/Volume Zero Hour"], Folders());
    }

    [Fact]
    public void An_ignored_nested_folder_is_skipped_and_depth_is_capped()
    {
        WriteZip("A-Z", "Berserk", "Berserk v01.cbz");
        WriteZip("A-Z", "Extras", "Art v01.cbz");
        WriteZip("One", "Two", "Three", "Four", "Series v01.cbz");

        Assert.Equal(["A-Z/Berserk", "One/Two/Three"], Folders("A-Z/Extras"));
    }

    [Fact]
    public void Loose_root_files_are_grouped_by_series_into_free_folder_names()
    {
        WriteZip("Berserk v01.cbz");
        WriteZip("Berserk v02.cbz");
        WriteZip("Monster 001.cbz");
        WriteZip("Monster", "something.cbz");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "not a comic");

        var groups = LibraryImportService.LooseFileGroups(_root);

        var berserk = Assert.Single(groups, g => g.SeriesName == "Berserk");
        Assert.Equal("Berserk", berserk.FolderName);
        Assert.Equal(["Berserk v01.cbz", "Berserk v02.cbz"], berserk.Files);
        var monster = Assert.Single(groups, g => g.SeriesName == "Monster");
        Assert.Equal("Monster (2)", monster.FolderName);
    }

    [Theory]
    [InlineData("Berserk", true)]
    [InlineData("Viz/Shonen/Naruto", true)]
    [InlineData("A/B/C/D", false)]
    [InlineData("A-Z/../Berserk", false)]
    [InlineData("A-Z\\Berserk", false)]
    [InlineData("/Berserk", false)]
    [InlineData("", false)]
    public void Only_plain_relative_folder_paths_are_accepted(string name, bool valid) =>
        Assert.Equal(valid, LibraryImportService.IsImportFolderPath(name));

    [Fact]
    public void Makis_config_folder_is_known_only_when_it_lies_inside_the_library()
    {
        var config = Directory.CreateDirectory(Path.Combine(_root, "maki-config", "cache")).Parent!.FullName;
        WriteZip("maki-config", "cache", "chapter-1.cbz");
        WriteZip("Vagabond", "Vagabond v01.cbz");

        Assert.Equal(config, HealthPaths.ConfigInside(config, _root));
        Assert.Null(HealthPaths.ConfigInside(_root, _root));
        Assert.Null(HealthPaths.ConfigInside(_root, config));
        Assert.Equal(["Vagabond v01.cbz"], HealthPaths.ArchivesOutside(config, _root).Select(Path.GetFileName));
        Assert.Single(HealthPaths.ArchivesOutside(_root, config));
    }
}
