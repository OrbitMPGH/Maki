using System.Runtime.InteropServices;

namespace Maki.Core.Storage;

/// <summary>Who may read and write a file Maki made to take another one's place, off Windows.</summary>
public static class FileModes
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;
    private const uint Unchanged = uint.MaxValue;

    /// <summary>
    /// Gives <paramref name="made"/> the owner, group and permissions of <paramref name="replaced"/>, as far as Maki
    /// may set them. Only root can hand over the owner, and anybody else only a group they are in. A mode such as 640
    /// means nothing without its group, so where either could not be carried over the file only gains permissions:
    /// taking the usual ones away would lock out whoever read the old file through that group. Nothing happens when
    /// <paramref name="replaced"/> is no regular file. Never call it on a file that may be hardlinked elsewhere.
    /// </summary>
    public static void TryCarry(string replaced, string made)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var from = new FileInfo(replaced);
            if (!from.Exists || from.LinkTarget is not null)
            {
                return;
            }

            var mode = (from.UnixFileMode & Permissions) | UnixFileMode.UserRead;
            if (!CarryOwners(replaced, made))
            {
                mode |= File.GetUnixFileMode(made) & Permissions;
            }

            File.SetUnixFileMode(made, mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A share that keeps no modes refuses them. The file is as good without.
        }
    }

    /// <summary>Whether <paramref name="made"/> now has the owner and group of <paramref name="replaced"/>. False where they cannot be read.</summary>
    private static bool CarryOwners(string replaced, string made)
    {
        if (OwnersOf(replaced) is not { } wanted || OwnersOf(made) is not { } has)
        {
            return false;
        }

        if (wanted == has)
        {
            return true;
        }

        var group = wanted.Group == has.Group ? Unchanged : wanted.Group;
        if (wanted.User != has.User)
        {
            if (chown(made, wanted.User, group) == 0)
            {
                return true;
            }

            _ = group == Unchanged ? 0 : chown(made, Unchanged, group);
            return false;
        }

        return chown(made, Unchanged, group) == 0;
    }

    /// <summary>
    /// <c>st_uid</c> and <c>st_gid</c>, which lie at different places in the two 64-bit Linux layouts of
    /// <c>struct stat</c>. Null on anything else.
    /// </summary>
    internal static (uint User, uint Group)? OwnersOf(string path)
    {
        var offset = !OperatingSystem.IsLinux() ? 0 : RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 28,
            Architecture.Arm64 => 24,
            _ => 0
        };
        if (offset == 0)
        {
            return null;
        }

        try
        {
            var buffer = new byte[256];
            return lstat(path, buffer) == 0
                ? (BitConverter.ToUInt32(buffer, offset), BitConverter.ToUInt32(buffer, offset + 4))
                : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

#pragma warning disable SYSLIB1054, IDE1006 // libc names kept as-is, see FileLinker
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int chown(string path, uint owner, uint group);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int lstat(string path, [Out] byte[] buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
