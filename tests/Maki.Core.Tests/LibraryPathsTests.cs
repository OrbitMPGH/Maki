using Maki.Core.Paths;

namespace Maki.Core.Tests;

public class LibraryPathsTests
{
    [Fact]
    public void A_walk_told_of_unreadable_folders_goes_on_past_them()
    {
        var root = Directory.CreateTempSubdirectory("maki-locked-").FullName;
        var locked = Path.Combine(root, "locked");
        Directory.CreateDirectory(locked);
        Directory.CreateDirectory(Path.Combine(root, "open"));
        File.WriteAllText(Path.Combine(locked, "a.cbz"), "a");
        File.WriteAllText(Path.Combine(root, "open", "b.cbz"), "b");
        using var denied = DeniedFolder.TryCreate(locked);
        try
        {
            if (denied is null)
            {
                return;
            }

            var skipped = new List<string>();
            var files = LibraryPaths.EnumerateFilesNoLinks(root, null, (folder, _) => skipped.Add(folder)).ToList();

            Assert.Equal([Path.Combine(root, "open", "b.cbz")], files);
            Assert.Equal([locked], skipped);
            Assert.Throws<UnauthorizedAccessException>(() => LibraryPaths.EnumerateFilesNoLinks(root).ToList());
        }
        finally
        {
            denied?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("@eaDir", true)]
    [InlineData("#recycle", true)]
    [InlineData("SYNO@.fileindexdb", true)]
    [InlineData("$Recycle.Bin", true)]
    [InlineData("Recycle", false)]
    [InlineData("#Killstagram", false)]
    [InlineData(".hack", false)]
    public void Folders_a_nas_keeps_for_itself_are_told_from_series(string name, bool system) =>
        Assert.Equal(system, LibraryPaths.IsSystemFolder(Path.Combine("library", name)));

    [Fact]
    public void IsSameDirectory_tells_a_case_only_spelling_from_a_second_folder()
    {
        var root = Directory.CreateTempSubdirectory("maki-same-dir-").FullName;
        try
        {
            var lower = Path.Combine(root, "chainsaw man");
            var upper = Path.Combine(root, "Chainsaw Man");
            Directory.CreateDirectory(lower);
            Directory.CreateDirectory(Path.Combine(root, "Other"));

            Assert.True(LibraryPaths.IsSameDirectory(lower, lower + Path.DirectorySeparatorChar));
            Assert.False(LibraryPaths.IsSameDirectory(lower, Path.Combine(root, "Other")));
            if (Directory.Exists(upper))
            {
                // Case-insensitive filesystem: both spellings are the one folder.
                Assert.True(LibraryPaths.IsSameDirectory(lower, upper));
            }
            else
            {
                Directory.CreateDirectory(upper);
                Assert.False(LibraryPaths.IsSameDirectory(lower, upper));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IsSameFile_tells_a_case_only_spelling_from_a_second_file()
    {
        var root = Directory.CreateTempSubdirectory("maki-same-file-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "chainsaw man"));
            var lower = Path.Combine(root, "chainsaw man", "x.cbz");
            var upper = Path.Combine(root, "Chainsaw Man", "X.cbz");
            File.WriteAllText(lower, "a");
            File.WriteAllText(Path.Combine(root, "chainsaw man", "y.cbz"), "a");

            Assert.True(LibraryPaths.IsSameFile(lower, lower));
            Assert.False(LibraryPaths.IsSameFile(lower, Path.Combine(root, "chainsaw man", "y.cbz")));
            if (File.Exists(upper))
            {
                // Case-insensitive filesystem: both spellings open the one file.
                Assert.True(LibraryPaths.IsSameFile(lower, upper));
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(root, "Chainsaw Man"));
                File.WriteAllText(upper, "a");
                Assert.False(LibraryPaths.IsSameFile(lower, upper));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IsSameFile_tells_apart_files_whose_folders_differ_in_case_at_two_levels()
    {
        var root = Directory.CreateTempSubdirectory("maki-same-file-deep-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Foo", "Bar"));
            if (Directory.Exists(Path.Combine(root, "foo")))
            {
                // Case-insensitive filesystem: there cannot be a second tree to tell apart.
                return;
            }

            Directory.CreateDirectory(Path.Combine(root, "foo", "bar"));
            var upper = Path.Combine(root, "Foo", "Bar", "x.cbz");
            var lower = Path.Combine(root, "foo", "bar", "x.cbz");
            File.WriteAllText(upper, "a");
            File.WriteAllText(lower, "a");

            Assert.False(LibraryPaths.IsSameDirectory(Path.Combine(root, "Foo", "Bar"), Path.Combine(root, "foo", "bar")));
            Assert.False(LibraryPaths.IsSameFile(upper, lower));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Resolve_reads_a_backslash_as_a_separator_on_every_host()
    {
        var root = Directory.CreateTempSubdirectory("maki-library-paths-").FullName;
        try
        {
            Assert.Equal(Path.Combine(root, "Berserk", "Berserk c001.cbz"),
                LibraryPaths.Resolve(root, @"Berserk\Berserk c001.cbz"));
            Assert.Null(LibraryPaths.Resolve(root, @"Berserk\..\..\outside.cbz"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderComparer_ignores_case_on_every_host()
    {
        Assert.True(LibraryPaths.FolderComparer.Equals("One Piece", "one piece"));
    }

    // Regression: a root folder path saved with the wrong separator style (forward slashes typed
    // into a Windows install) used to reach the UI as e.g. "/data/library/manga\My Series (2017)"
    // because SeriesDto.FromEntity joined it with a bare Path.Combine, which only supplies the
    // platform separator between its arguments and never touches what's already inside them.
    // LibraryPaths.Resolve runs the join through Path.GetFullPath, which normalizes every separator
    // in the result to the platform's own; this is what the display path is built from now.
    // The bug only exists on Windows: Path.Combine there always inserts '\', so a root path stored
    // with '/' produces a mixed result. On Linux the platform separator is '/' already, so a root
    // path typed with '/' was never mixed to begin with.
    [WindowsFact]
    public void Resolve_normalizes_a_root_path_saved_with_the_wrong_separator_style()
    {
        var result = LibraryPaths.Resolve("C:/library/manga", "My Series (2017)");

        Assert.Equal(@"C:\library\manga\My Series (2017)", result);
        Assert.DoesNotContain('/', result!);
    }

    [Fact]
    public void Resolve_rejects_a_relative_path_that_escapes_the_root()
    {
        var root = Directory.CreateTempSubdirectory("maki-library-paths-").FullName;

        Assert.Null(LibraryPaths.Resolve(root, "../elsewhere"));
    }

    // Regression: TrimEndingDirectorySeparator is a no-op on a drive root or the filesystem root,
    // so `root` already ends with a separator there; appending another before the StartsWith check
    // used to make every relative path fail containment (e.g. "D:\\" + "\\My Series" never matches
    // "D:\My Series").
    [Fact]
    public void Resolve_handles_a_drive_or_filesystem_root()
    {
        var root = OperatingSystem.IsWindows() ? "D:\\" : "/";

        var result = LibraryPaths.Resolve(root, "My Series (2017)");

        Assert.Equal(Path.Combine(root, "My Series (2017)"), result);
    }

    [Fact]
    public void TopFolder_reads_the_first_segment()
    {
        Assert.Equal("My Series", LibraryPaths.TopFolder(Path.Combine("My Series", "ch1.cbz")));
        Assert.Null(LibraryPaths.TopFolder("ch1.cbz"));
    }

    [Theory]
    [InlineData("My Series\\ch1.cbz")]
    [InlineData("My Series/ch1.cbz")]
    public void TopFolder_reads_either_separator(string relativePath)
    {
        Assert.Equal("My Series", LibraryPaths.TopFolder(relativePath));
    }

    // Regression: a "." or ".." top segment is not a real folder name, but a caller treating it as
    // one (SeriesFolders.ForAsync feeding a rescan or a relink) would enumerate the whole root or its
    // parent. A bad ChapterFile.RelativePath used to produce exactly this from a raw request path
    // that resolved inside the root while still starting with "./" or "../".
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void TopFolder_treats_a_dot_segment_as_no_folder(string segment)
    {
        Assert.Null(LibraryPaths.TopFolder(Path.Combine(segment, "ch1.cbz")));
    }

    [Fact]
    public void ResolveNoLinks_refuses_a_path_through_a_linked_directory_inside_the_root()
    {
        var root = Directory.CreateTempSubdirectory("maki-nolinks-root-").FullName;
        var outside = Directory.CreateTempSubdirectory("maki-nolinks-outside-").FullName;
        var link = Path.Combine(root, "Series", "linked");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Series"));
            File.WriteAllText(Path.Combine(outside, "ch1.cbz"), "external");
            File.WriteAllText(Path.Combine(root, "Series", "ch2.cbz"), "inside");
            Assert.True(TestLinks.TryLinkDirectory(link, outside));

            var through = Path.Combine("Series", "linked", "ch1.cbz");
            Assert.NotNull(LibraryPaths.Resolve(root, through));
            Assert.Null(LibraryPaths.ResolveNoLinks(root, through));
            Assert.Null(LibraryPaths.ResolveNoLinks(root, Path.Combine("Series", "linked")));
            Assert.Equal(Path.Combine(root, "Series", "ch2.cbz"),
                LibraryPaths.ResolveNoLinks(root, Path.Combine("Series", "ch2.cbz")));
            Assert.Equal(new[] { Path.Combine(root, "Series", "ch2.cbz") },
                LibraryPaths.EnumerateFilesNoLinks(Path.Combine(root, "Series")).ToList());
        }
        finally
        {
            TestLinks.UnlinkDirectory(link);
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_root_folder_reached_through_a_link_is_only_refused_when_asked()
    {
        var parent = Directory.CreateTempSubdirectory("maki-nolinks-parent-").FullName;
        var real = Directory.CreateTempSubdirectory("maki-nolinks-real-").FullName;
        var root = Path.Combine(parent, "library");
        try
        {
            Directory.CreateDirectory(Path.Combine(real, "Series"));
            Assert.True(TestLinks.TryLinkDirectory(root, real));

            var path = LibraryPaths.ResolveNoLinks(root, "Series");
            Assert.NotNull(path);
            Assert.True(LibraryPaths.TraversesLink(root, path, includeRoot: true));
        }
        finally
        {
            TestLinks.UnlinkDirectory(root);
            Directory.Delete(parent, recursive: true);
            Directory.Delete(real, recursive: true);
        }
    }

    [Fact]
    public void Resolve_never_returns_the_root_itself() => AssertNeverTheRoot(".");

    // Only Windows trims trailing dots and spaces; elsewhere "..." is an ordinary name.
    [WindowsTheory]
    [InlineData("...")]
    [InlineData(". .")]
    [InlineData("... ")]
    public void Resolve_never_returns_the_root_for_a_name_Windows_trims_to_nothing(string relative) =>
        AssertNeverTheRoot(relative);

    private static void AssertNeverTheRoot(string relative)
    {
        var root = Path.Combine(Path.GetTempPath(), "maki-root");
        Assert.Null(LibraryPaths.Resolve(root, relative));
        Assert.Null(LibraryPaths.Resolve(root + Path.DirectorySeparatorChar, relative));
    }

    [Fact]
    public void ContainsLink_finds_a_nested_link_and_ResolveForDelete_allows_only_a_linked_leaf()
    {
        var root = Directory.CreateTempSubdirectory("maki-contains-root-").FullName;
        var outside = Directory.CreateTempSubdirectory("maki-contains-outside-").FullName;
        var link = Path.Combine(root, "Series", "Volume 1", "linked");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Series", "Volume 1"));
            File.WriteAllText(Path.Combine(outside, "ch1.cbz"), "external");
            Assert.False(LibraryPaths.ContainsLink(Path.Combine(root, "Series")));
            Assert.True(TestLinks.TryLinkDirectory(link, outside));

            Assert.True(LibraryPaths.ContainsLink(Path.Combine(root, "Series")));
            Assert.Null(LibraryPaths.ResolveForDelete(root, Path.Combine("Series", "Volume 1", "linked", "ch1.cbz")));
            Assert.Equal(link, LibraryPaths.ResolveForDelete(root, Path.Combine("Series", "Volume 1", "linked")));
            Assert.DoesNotContain(LibraryPaths.EnumerateDirectoriesNoLinks(Path.Combine(root, "Series")),
                d => d.StartsWith(link, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TestLinks.UnlinkDirectory(link);
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Makis_own_folders_do_not_make_an_empty_mount_point_the_library()
    {
        var root = Directory.CreateTempSubdirectory("maki-listable-").FullName;
        try
        {
            Assert.False(LibraryPaths.RootListable(root));
            Directory.CreateDirectory(Path.Combine(root, ".maki", "tmp"));
            Directory.CreateDirectory(Path.Combine(root, ".maki-trash", "bin"));
            Assert.False(LibraryPaths.RootListable(root));
            Directory.CreateDirectory(Path.Combine(root, "Berserk"));
            Assert.True(LibraryPaths.RootListable(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
