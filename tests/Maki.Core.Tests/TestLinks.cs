using System.Diagnostics;
namespace Maki.Core.Tests;
internal static class TestLinks {
    public static bool TryLinkDirectory(string link, string target) {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return true; }
        try {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            process.WaitForExit(10_000); return process.ExitCode == 0 && Directory.Exists(link);
        } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
    public static bool TryLinkFile(string link, string target) {
        try { File.CreateSymbolicLink(link, target); return File.Exists(link); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
    public static void UnlinkDirectory(string link) {
        if (Directory.Exists(link) || File.Exists(link)) { Directory.Delete(link); }
    }
}
internal sealed class WindowsFactAttribute : FactAttribute {
    public WindowsFactAttribute() {
        if (!OperatingSystem.IsWindows()) { Skip = "Windows only"; }
    }
}
internal sealed class WindowsTheoryAttribute : TheoryAttribute {
    public WindowsTheoryAttribute() {
        if (!OperatingSystem.IsWindows()) { Skip = "Windows only"; }
    }
}
internal sealed class NotWindowsFactAttribute : FactAttribute {
    public NotWindowsFactAttribute() {
        if (OperatingSystem.IsWindows()) { Skip = "Not on Windows"; }
    }
}
internal sealed class FileSymlinkFactAttribute : FactAttribute {
    private static readonly Lazy<bool> Supported = new(() => { var dir = Directory.CreateTempSubdirectory("maki-symlink-probe-").FullName; try { var target = Path.Combine(dir, "target"); File.WriteAllText(target, ""); return TestLinks.TryLinkFile(Path.Combine(dir, "link"), target); } finally { Directory.Delete(dir, recursive: true); } });
    public FileSymlinkFactAttribute() {
        if (!Supported.Value) { Skip = "This host cannot create file symlinks (on Windows, enable Developer Mode)"; }
    }
}
