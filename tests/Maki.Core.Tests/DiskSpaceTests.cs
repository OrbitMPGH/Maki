using Maki.Core.Storage;

namespace Maki.Core.Tests;

public class DiskSpaceTests
{
    private static readonly string[] DockerMounts = ["/", "/config", "/manga", "/manga/nas", "/proc"];

    [Theory]
    [InlineData("/manga", "/manga")]
    [InlineData("/manga/Berserk", "/manga")]
    [InlineData("/manga/nas/Berserk", "/manga/nas")]
    [InlineData("/manga2/Berserk", "/")]
    public void A_linux_folder_resolves_to_its_own_mount_rather_than_the_root(string path, string expected)
    {
        Assert.Equal(expected, DiskSpace.LongestMount(path, DockerMounts, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"d:\Manga", @"D:\")]
    [InlineData(@"E:\Manga", null)]
    public void Windows_drive_letters_match_case_insensitively(string path, string? expected)
    {
        Assert.Equal(expected, DiskSpace.LongestMount(path, [@"C:\", @"D:\"], StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_real_folder_reports_free_space()
    {
        Assert.True(DiskSpace.AvailableFor(Path.GetTempPath()) > 0);
    }

    [Fact]
    public void A_real_folder_reports_the_size_of_its_disk_with_the_free_space()
    {
        var space = DiskSpace.For(Path.GetTempPath());

        Assert.NotNull(space);
        Assert.InRange(space.Value.Free, 1, space.Value.Total);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void No_path_has_no_space_to_report(string? path)
    {
        Assert.Null(DiskSpace.For(path));
        Assert.Null(DiskSpace.AvailableFor(path));
    }
}
