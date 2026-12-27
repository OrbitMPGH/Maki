using System.Runtime.InteropServices;
using System.Text;

namespace Maki.Core.Storage;

/// <summary>Who may read and write a file Maki made to take another one's place, off Windows.</summary>
public static class FileModes
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;
    private const uint Unchanged = uint.MaxValue;
    private const string PosixAcl = "system.posix_acl_access";

    /// <summary>
    /// Gives <paramref name="made"/> the owner, group, permissions and POSIX ACL of <paramref name="replaced"/>, as far
    /// as Maki may set them. Only root can hand over the owner, and anybody else only a group they are in. A mode such
    /// as 640 means nothing without its group, so where either could not be carried over the file only gains
    /// permissions: taking the usual ones away would lock out whoever read the old file through that group. With an
    /// ACL that cannot come along the mode is left alone, since it does not say who may read. Nothing happens when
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
            var owners = CarryOwners(replaced, made);
            if (!CarryAcl(replaced, made, owners))
            {
                return;
            }

            var has = File.GetUnixFileMode(made) & Permissions;
            if (!owners)
            {
                mode |= has;
            }

            // Setting even the same mode drops the ACL a NAS keeps beside it (Synology, ZFS).
            if (mode != has)
            {
                File.SetUnixFileMode(made, mode);
            }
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

    /// <summary>False when <paramref name="replaced"/> has an ACL that <paramref name="made"/> did not get.</summary>
    private static bool CarryAcl(string replaced, string made, bool owners)
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }

        try
        {
            var names = new byte[65536];
            var length = (int)llistxattr(replaced, names, names.Length);
            var acls = length <= 0
                ? []
                : Encoding.UTF8.GetString(names, 0, length).Split('\0')
                    .Where(n => n.Contains("acl", StringComparison.OrdinalIgnoreCase)).ToList();
            if (acls.Count == 0)
            {
                return true;
            }

            // Its entry for the group names nobody, so it means as little as the mode without the group.
            if (!owners || acls is not [PosixAcl])
            {
                return false;
            }

            var acl = new byte[65536];
            var size = lgetxattr(replaced, PosixAcl, acl, acl.Length);
            return size > 0 && lsetxattr(made, PosixAcl, acl, size, 0) == 0;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return true;
        }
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

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint llistxattr(string path, [Out] byte[] list, nint size);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint lgetxattr(string path, string name, [Out] byte[] value, nint size);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int lsetxattr(string path, string name, byte[] value, nint size, int flags);
#pragma warning restore SYSLIB1054, IDE1006
}
