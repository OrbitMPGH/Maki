namespace Maki.Core.Tests;
public class DiskSpaceTests {
    private static readonly string[] DockerMounts = ["/", "/config", "/manga", "/manga/nas", "/proc"];
    [Theory] [InlineData("/manga", "/manga")]
    [InlineData("/manga/Berserk", "/manga")]
    [InlineData("/manga/nas/Berserk", "/manga/nas")]
    [InlineData("/manga2/Berserk", "/")]
    public void A_linux_folder_resolves_to_its_own_mount_rather_than_the_root(string path, string expected) { Equal(expected, DiskSpace.LongestMount(path, DockerMounts, Ordinal)); }
    [Theory] [InlineData(@"d:\Manga", @"D:\")]
    [InlineData(@"E:\Manga", null)]
    public void Windows_drive_letters_match_case_insensitively(string path, string? expected) { Equal(expected, DiskSpace.LongestMount(path, [@"C:\", @"D:\"], OrdinalIgnoreCase)); }
    [Fact] public void A_real_folder_reports_free_space() { True(DiskSpace.AvailableFor(GetTempPath()) > 0); }
}
