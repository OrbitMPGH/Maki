using System.Diagnostics;
using Maki.Core.Storage;

namespace Maki.Core.Tests;

public sealed class FileModesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-modes-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const UnixFileMode Usual = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private string Make(string name, UnixFileMode mode)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, name);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }

        return path;
    }

    private static string Run(string command, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(command, args) { RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    [NotWindowsFact]
    public void The_new_file_takes_the_old_ones_permissions_narrower_or_wider()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var mode in new[]
                 {
                     UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                     Usual | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite,
                 })
        {
            var old = Make("old", mode);
            var made = Make("made", Usual);

            FileModes.TryCarry(old, made);

            Assert.Equal(mode, File.GetUnixFileMode(made));
        }
    }

    [NotWindowsFact]
    public void The_group_comes_along_where_Maki_is_in_it()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Make("old", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var made = Make("made", Usual);
        var other = Run("id", "-G").Split(' ').FirstOrDefault(g => g != Run("stat", "-c", "%g", made));
        if (other is null) return;
        Run("chgrp", other, old);
        // chgrp may drop bits on its own.
        File.SetUnixFileMode(old, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        FileModes.TryCarry(old, made);

        Assert.Equal($"640 {other}", Run("stat", "-c", "%a %g", made));
        Assert.Equal(Run("stat", "-c", "%u %g", old), Run("stat", "-c", "%u %g", made));
    }

    [NotWindowsFact]
    public void Permissions_only_grow_when_the_owner_cannot_come_along()
    {
        // A file of root's that anybody may read, and nobody but root hands it over.
        const string roots = "/etc/passwd";
        if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess || FileModes.OwnersOf(roots) is not { User: 0 }) return;
        var made = Make("made", Usual | UnixFileMode.GroupWrite);

        FileModes.TryCarry(roots, made);

        Assert.Equal(Usual | UnixFileMode.GroupWrite, File.GetUnixFileMode(made));
    }

    [NotWindowsFact]
    public void A_link_or_a_missing_file_changes_nothing()
    {
        if (OperatingSystem.IsWindows()) return;
        var made = Make("made", Usual);
        var link = Path.Combine(_dir, "link");
        File.CreateSymbolicLink(link, Make("target", UnixFileMode.UserRead | UnixFileMode.UserWrite));

        FileModes.TryCarry(link, made);
        FileModes.TryCarry(Path.Combine(_dir, "gone"), made);

        Assert.Equal(Usual, File.GetUnixFileMode(made));
    }
}
