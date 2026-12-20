namespace Maki.Core.Tests;
public class FileIdentityTests {
    [Fact] public void Two_files_differ_and_a_second_name_for_one_folder_is_the_same_file() {
        var root = Directory.CreateTempSubdirectory("maki-file-identity-").FullName;
        var link = root + "-link";
        try {
            var a = Combine(root, "a.cbz");
            var b = Combine(root, "b.cbz");
            File.WriteAllText(a, "x");
            File.WriteAllText(b, "x");
            Equal(FileSameness.Same, FileIdentity.Compare(a, a));
            Equal(FileSameness.Unknown, FileIdentity.Compare(a, Combine(root, "absent.cbz")));
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) { return; }
            Equal(FileSameness.Different, FileIdentity.Compare(a, b));
            if (File.Exists(Combine(root, "A.CBZ"))) { Equal(FileSameness.Same, FileIdentity.Compare(a, Combine(root, "A.CBZ"))); }
            if (MakeDirectoryLink(link, root)) { Equal(FileSameness.Same, FileIdentity.Compare(a, Combine(link, "a.cbz"))); }
        } finally { if (Directory.Exists(link)) Directory.Delete(link); Directory.Delete(root, recursive: true); }
    }
    private static bool MakeDirectoryLink(string link, string target) {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return true; }
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, })!;
        mklink.WaitForExit();
        return mklink.ExitCode == 0 && Directory.Exists(link);
    }
}
