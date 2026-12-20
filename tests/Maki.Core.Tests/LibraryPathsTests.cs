using Maki.Core.Paths;
namespace Maki.Core.Tests;
public class LibraryPathsTests {
    [Fact] public void IsSameDirectory_tells_a_case_only_spelling_from_a_second_folder() {
        var root = Directory.CreateTempSubdirectory("maki-same-dir-").FullName;
        try {
            var lower = Combine(root, "chainsaw man");
            var upper = Combine(root, "Chainsaw Man");
            Directory.CreateDirectory(lower);
            Directory.CreateDirectory(Combine(root, "Other"));
            True(LibraryPaths.IsSameDirectory(lower, lower + Path.DirectorySeparatorChar));
            False(LibraryPaths.IsSameDirectory(lower, Combine(root, "Other")));
            if (Directory.Exists(upper)) { True(LibraryPaths.IsSameDirectory(lower, upper)); }
            else { Directory.CreateDirectory(upper); False(LibraryPaths.IsSameDirectory(lower, upper)); }
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public void IsSameFile_tells_a_case_only_spelling_from_a_second_file() {
        var root = Directory.CreateTempSubdirectory("maki-same-file-").FullName;
        try {
            Directory.CreateDirectory(Combine(root, "chainsaw man"));
            var lower = Combine(root, "chainsaw man", "x.cbz");
            var upper = Combine(root, "Chainsaw Man", "X.cbz");
            File.WriteAllText(lower, "a");
            File.WriteAllText(Combine(root, "chainsaw man", "y.cbz"), "a");
            True(LibraryPaths.IsSameFile(lower, lower));
            False(LibraryPaths.IsSameFile(lower, Combine(root, "chainsaw man", "y.cbz")));
            if (File.Exists(upper)) { True(LibraryPaths.IsSameFile(lower, upper)); }
            else { Directory.CreateDirectory(Combine(root, "Chainsaw Man")); File.WriteAllText(upper, "a"); False(LibraryPaths.IsSameFile(lower, upper)); }
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public void IsSameFile_tells_apart_files_whose_folders_differ_in_case_at_two_levels() {
        var root = Directory.CreateTempSubdirectory("maki-same-file-deep-").FullName;
        try {
            Directory.CreateDirectory(Combine(root, "Foo", "Bar"));
            if (Directory.Exists(Combine(root, "foo"))) { return; }
            Directory.CreateDirectory(Combine(root, "foo", "bar"));
            var upper = Combine(root, "Foo", "Bar", "x.cbz");
            var lower = Combine(root, "foo", "bar", "x.cbz");
            File.WriteAllText(upper, "a");
            File.WriteAllText(lower, "a");
            False(LibraryPaths.IsSameDirectory(Combine(root, "Foo", "Bar"), Combine(root, "foo", "bar")));
            False(LibraryPaths.IsSameFile(upper, lower));
        } finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public void Resolve_reads_a_backslash_as_a_separator_on_every_host() {
        var root = Directory.CreateTempSubdirectory("maki-library-paths-").FullName;
        try { Equal(Combine(root, "Berserk", "Berserk c001.cbz"), LibraryPaths.Resolve(root, @"Berserk\Berserk c001.cbz")); Null(LibraryPaths.Resolve(root, @"Berserk\..\..\outside.cbz")); }
        finally { Directory.Delete(root, recursive: true); }
    }
    [Fact] public void FolderComparer_ignores_case_on_every_host() { True(LibraryPaths.FolderComparer.Equals("One Piece", "one piece")); }
    [WindowsFact]
    public void Resolve_normalizes_a_root_path_saved_with_the_wrong_separator_style() { var result = LibraryPaths.Resolve("C:/library/manga", "My Series (2017)"); Equal(@"C:\library\manga\My Series (2017)", result); DoesNotContain('/', result!); }
    [Fact] public void Resolve_rejects_a_relative_path_that_escapes_the_root() { var root = Directory.CreateTempSubdirectory("maki-library-paths-").FullName; Null(LibraryPaths.Resolve(root, "../elsewhere")); }
    [Fact] public void Resolve_handles_a_drive_or_filesystem_root() { var root = OperatingSystem.IsWindows() ? "D:\\" : "/"; var result = LibraryPaths.Resolve(root, "My Series (2017)"); Equal(Combine(root, "My Series (2017)"), result); }
    [Fact] public void TopFolder_reads_the_first_segment() { Equal("My Series", LibraryPaths.TopFolder(Combine("My Series", "ch1.cbz"))); Null(LibraryPaths.TopFolder("ch1.cbz")); }
    [Theory] [InlineData("My Series\\ch1.cbz")]
    [InlineData("My Series/ch1.cbz")]
    public void TopFolder_reads_either_separator(string relativePath) { Equal("My Series", LibraryPaths.TopFolder(relativePath)); }
    [Theory] [InlineData(".")]
    [InlineData("..")]
    public void TopFolder_treats_a_dot_segment_as_no_folder(string segment) { Null(LibraryPaths.TopFolder(Combine(segment, "ch1.cbz"))); }
    [Fact] public void ResolveNoLinks_refuses_a_path_through_a_linked_directory_inside_the_root() {
        var root = Directory.CreateTempSubdirectory("maki-nolinks-root-").FullName;
        var outside = Directory.CreateTempSubdirectory("maki-nolinks-outside-").FullName;
        var link = Combine(root, "Series", "linked");
        try {
            Directory.CreateDirectory(Combine(root, "Series"));
            File.WriteAllText(Combine(outside, "ch1.cbz"), "external");
            File.WriteAllText(Combine(root, "Series", "ch2.cbz"), "inside");
            True(TestLinks.TryLinkDirectory(link, outside));
            var through = Combine("Series", "linked", "ch1.cbz");
            NotNull(LibraryPaths.Resolve(root, through));
            Null(LibraryPaths.ResolveNoLinks(root, through));
            Null(LibraryPaths.ResolveNoLinks(root, Combine("Series", "linked")));
            Equal(Combine(root, "Series", "ch2.cbz"), LibraryPaths.ResolveNoLinks(root, Combine("Series", "ch2.cbz")));
            Equal(new[] { Combine(root, "Series", "ch2.cbz") }, LibraryPaths.EnumerateFilesNoLinks(Combine(root, "Series")).ToList());
        } finally { TestLinks.UnlinkDirectory(link); Directory.Delete(root, recursive: true); Directory.Delete(outside, recursive: true); }
    }
    [Fact] public void A_root_folder_reached_through_a_link_is_only_refused_when_asked() {
        var parent = Directory.CreateTempSubdirectory("maki-nolinks-parent-").FullName;
        var real = Directory.CreateTempSubdirectory("maki-nolinks-real-").FullName;
        var root = Combine(parent, "library");
        try { Directory.CreateDirectory(Combine(real, "Series")); True(TestLinks.TryLinkDirectory(root, real)); var path = LibraryPaths.ResolveNoLinks(root, "Series"); NotNull(path); True(LibraryPaths.TraversesLink(root, path, includeRoot: true)); }
        finally { TestLinks.UnlinkDirectory(root); Directory.Delete(parent, recursive: true); Directory.Delete(real, recursive: true); }
    }
    [Fact] public void Resolve_never_returns_the_root_itself() => AssertNeverTheRoot(".");
    [WindowsTheory]
    [InlineData("...")]
    [InlineData(". .")]
    [InlineData("... ")]
    public void Resolve_never_returns_the_root_for_a_name_Windows_trims_to_nothing(string relative) => AssertNeverTheRoot(relative);
    private static void AssertNeverTheRoot(string relative) { var root = Combine(GetTempPath(), "maki-root"); Null(LibraryPaths.Resolve(root, relative)); Null(LibraryPaths.Resolve(root + Path.DirectorySeparatorChar, relative)); }
    [Fact] public void ContainsLink_finds_a_nested_link_and_ResolveForDelete_allows_only_a_linked_leaf() {
        var root = Directory.CreateTempSubdirectory("maki-contains-root-").FullName;
        var outside = Directory.CreateTempSubdirectory("maki-contains-outside-").FullName;
        var link = Combine(root, "Series", "Volume 1", "linked");
        try {
            Directory.CreateDirectory(Combine(root, "Series", "Volume 1"));
            File.WriteAllText(Combine(outside, "ch1.cbz"), "external");
            False(LibraryPaths.ContainsLink(Combine(root, "Series")));
            True(TestLinks.TryLinkDirectory(link, outside));
            True(LibraryPaths.ContainsLink(Combine(root, "Series")));
            Null(LibraryPaths.ResolveForDelete(root, Combine("Series", "Volume 1", "linked", "ch1.cbz")));
            Equal(link, LibraryPaths.ResolveForDelete(root, Combine("Series", "Volume 1", "linked")));
            DoesNotContain(LibraryPaths.EnumerateDirectoriesNoLinks(Combine(root, "Series")), d => d.StartsWith(link, OrdinalIgnoreCase));
        } finally { TestLinks.UnlinkDirectory(link); Directory.Delete(root, recursive: true); Directory.Delete(outside, recursive: true); }
    }
}
