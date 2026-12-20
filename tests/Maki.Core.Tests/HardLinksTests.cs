using Maki.Core.Paths;
namespace Maki.Core.Tests;
public class HardLinksTests {
    [Fact] public void A_hardlinked_file_reports_as_shared() {
        var dir = Directory.CreateTempSubdirectory("maki-hardlinks-").FullName;
        try {
            var original = Combine(dir, "a.cbz");
            File.WriteAllText(original, "bytes");
            Equal(1, HardLinks.Count(original));
            False(HardLinks.IsShared(original));
            True(FileLinker.TryHardlink(original, Combine(dir, "b.cbz")), "this filesystem cannot hardlink");
            Equal(2, HardLinks.Count(original));
            True(HardLinks.IsShared(original));
        } finally { Directory.Delete(dir, recursive: true); }
    }
}
