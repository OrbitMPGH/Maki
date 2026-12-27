using System.Diagnostics;
using System.Runtime.InteropServices;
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
    public void Somebody_let_in_by_name_still_is()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Make("old", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var made = Make("made", Usual);
        // Version 2, then tag, permissions and id: owner rw, user 12345 r, group none, mask r, others none.
        byte[] acl =
        [
            2, 0, 0, 0,
            0x01, 0, 6, 0, 0xff, 0xff, 0xff, 0xff,
            0x02, 0, 4, 0, 0x39, 0x30, 0, 0,
            0x04, 0, 0, 0, 0xff, 0xff, 0xff, 0xff,
            0x10, 0, 4, 0, 0xff, 0xff, 0xff, 0xff,
            0x20, 0, 0, 0, 0xff, 0xff, 0xff, 0xff,
        ];
        // A temp folder on a filesystem without ACLs has nothing to test.
        if (lsetxattr(old, "system.posix_acl_access", acl, acl.Length, 0) != 0) return;

        FileModes.TryCarry(old, made);

        var carried = new byte[256];
        var size = (int)lgetxattr(made, "system.posix_acl_access", carried, carried.Length);
        Assert.Equal(acl, carried[..Math.Max(size, 0)]);
        Assert.Equal(File.GetUnixFileMode(old), File.GetUnixFileMode(made));
    }

#pragma warning disable SYSLIB1054, IDE1006, CA2101
    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern int lsetxattr(string path, string name, byte[] value, nint size, int flags);

    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern nint lgetxattr(string path, string name, [Out] byte[] value, nint size);
#pragma warning restore SYSLIB1054, IDE1006, CA2101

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
