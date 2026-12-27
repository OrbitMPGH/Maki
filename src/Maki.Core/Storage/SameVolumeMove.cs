using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Maki.Core.Storage;

public enum MoveResult
{
    Moved,
    TargetExists,
    CrossVolume,
    Failed
}

/// <param name="Racy">Moved by a check followed by a plain rename, which could have replaced a file that appeared in between.</param>
/// <param name="Indeterminate">
/// Failed with no way to tell whether the source is still there, so both names may be left. A later look that finds the
/// source gone is no proof the move landed: the same outage can hide it.
/// </param>
public readonly record struct MoveOutcome(MoveResult Result, Exception? Error = null, bool Racy = false, bool Indeterminate = false);

/// <summary>
/// A rename that never becomes a copy and never replaces the target. <see cref="File.Move(string, string)"/>
/// quietly copies and deletes when the two paths are on different volumes, which would turn a
/// hardlinked torrent import into a second full copy and leave a half-written file behind if the
/// copy fails. Here a move across volumes is refused, the source untouched, and the caller decides
/// what to do.
/// </summary>
public static class SameVolumeMove
{
    private const int ErrorNotSameDevice = 17;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private const uint MoveFileReplaceExisting = 0x1;
    private const uint MoveFileWriteThrough = 0x8;

    // Linux errno values.
    private const int Eperm = 1;
    private const int Enoent = 2;
    private const int Eexist = 17;
    private const int Exdev = 18;
    private const int Einval = 22;
    private const int Enosys = 38;
    private const int Eopnotsupp = 95;

    private const int AtFdcwd = -100;
    private const uint RenameNoreplace = 1;

    /// <param name="allowLinkFallback">
    /// Whether a filesystem without a no-replace rename may move by a hard link and an unlink of the source.
    /// False where hardlinks do not hold up (a Docker Desktop bind mount, where unlinking one name can take
    /// the other with it); the move then checks and renames, which can race and says so.
    /// </param>
    public static MoveOutcome Move(string source, string target, bool allowLinkFallback = true)
    {
        FaultPoints.Step("fs:same-volume-move:before");
        try
        {
            var outcome = OperatingSystem.IsWindows()
                ? MoveWindows(source, target)
                : MoveUnix(source, target, allowLinkFallback);
            FaultPoints.Step("fs:same-volume-move:after");
            return outcome;
        }
        catch (DllNotFoundException ex)
        {
            return new MoveOutcome(MoveResult.Failed, ex);
        }
    }

    /// <summary>
    /// A rename that replaces <paramref name="target"/> and never copies: across volumes it answers
    /// <see cref="MoveResult.CrossVolume"/> with both files untouched. <see cref="File.Move(string, string, bool)"/>
    /// would copy over the target in place there, leaving it truncated if the copy fails.
    /// </summary>
    public static MoveOutcome Replace(string source, string target)
    {
        FaultPoints.Step("fs:same-volume-replace:before");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (MoveFileEx(Extended(source), Extended(target), MoveFileReplaceExisting | MoveFileWriteThrough))
                {
                    FaultPoints.Step("fs:same-volume-replace:after");
                    return new MoveOutcome(MoveResult.Moved);
                }

                var code = Marshal.GetLastPInvokeError();
                return code == ErrorNotSameDevice
                    ? new MoveOutcome(MoveResult.CrossVolume)
                    : new MoveOutcome(MoveResult.Failed, new Win32Exception(code));
            }

            var outcome = rename(source, target) == 0
                ? new MoveOutcome(MoveResult.Moved)
                : FromErrno(Marshal.GetLastPInvokeError(), "rename");
            if (outcome.Result == MoveResult.Moved)
            {
                FaultPoints.Step("fs:same-volume-replace:after");
            }

            return outcome;
        }
        catch (DllNotFoundException ex)
        {
            return new MoveOutcome(MoveResult.Failed, ex);
        }
    }

    /// <summary>The source is gone and the target is there: the move happened whatever was reported.</summary>
    public static bool Landed(string source, string target) => !Occupied(source) && Occupied(target);

    /// <summary>Whether a move with this outcome happened: moved, or reported failed and <see cref="Landed"/>, unless it was indeterminate.</summary>
    public static bool Done(MoveOutcome outcome, string source, string target) =>
        outcome.Result == MoveResult.Moved || (!outcome.Indeterminate && Landed(source, target));

    public static bool Occupied(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    [SupportedOSPlatform("windows")]
    private static MoveOutcome MoveWindows(string source, string target)
    {
        // No MOVEFILE_REPLACE_EXISTING and no MOVEFILE_COPY_ALLOWED: an existing target and another
        // volume are both errors.
        if (MoveFileEx(Extended(source), Extended(target), MoveFileWriteThrough))
        {
            return new MoveOutcome(MoveResult.Moved);
        }

        var code = Marshal.GetLastPInvokeError();
        return code switch
        {
            ErrorNotSameDevice => new MoveOutcome(MoveResult.CrossVolume),
            ErrorFileExists or ErrorAlreadyExists => new MoveOutcome(MoveResult.TargetExists),
            _ => new MoveOutcome(MoveResult.Failed, new Win32Exception(code))
        };
    }

    /// <summary>The <c>\\?\</c> form of a path too long for the Win32 call without it.</summary>
    public static string Extended(string path)
    {
        if (path.Length < 240 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>
    /// <c>renameat2</c> with <c>RENAME_NOREPLACE</c> where kernel and filesystem have it; then, when allowed,
    /// a hard link and an unlink of the source, which refuses an existing target just the same; and only on
    /// a filesystem without hard links, or where they are not allowed, a check then a rename, which can race
    /// and says so.
    /// </summary>
    private static MoveOutcome MoveUnix(string source, string target, bool allowLinkFallback) =>
        Chain(() => RenameNoReplace(source, target), () => LinkThenUnlink(source, target),
            () => CheckThenRename(source, target), allowLinkFallback);

    /// <summary>The Unix order of attempts; a null step means "not supported here, try the next".</summary>
    internal static MoveOutcome Chain(
        Func<MoveOutcome?> renameNoReplace, Func<MoveOutcome?> linkThenUnlink, Func<MoveOutcome> checkThenRename,
        bool allowLinkFallback) =>
        renameNoReplace() ?? (allowLinkFallback ? linkThenUnlink() : null) ?? checkThenRename();

    private static MoveOutcome? RenameNoReplace(string source, string target)
    {
        try
        {
            if (renameat2(AtFdcwd, source, AtFdcwd, target, RenameNoreplace) == 0)
            {
                return new MoveOutcome(MoveResult.Moved);
            }
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }

        return FromRenameErrno(Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// What a failed <c>renameat2</c> means: null when the kernel or filesystem has no no-replace rename (a
    /// FUSE mount such as Docker Desktop's answers <c>EOPNOTSUPP</c>), so the next way is tried.
    /// </summary>
    internal static MoveOutcome? FromRenameErrno(int errno) =>
        errno is Einval or Enosys or Eopnotsupp ? null : FromErrno(errno, "renameat2");

    private static MoveOutcome? LinkThenUnlink(string source, string target)
    {
        try
        {
            if (link(source, target) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is Eperm or Eopnotsupp)
                {
                    return null;
                }

                // An NFS retransmit can report EEXIST for a link that was made: then both names are
                // already one file, and only the source name is left to remove.
                if (errno != Eexist || !SameFile(source, target))
                {
                    return FromErrno(errno, "link");
                }
            }

            if (unlink(source) == 0)
            {
                return new MoveOutcome(MoveResult.Moved);
            }

            var unlinkErrno = Marshal.GetLastPInvokeError();
            return AfterFailedUnlink(source, target, unlinkErrno, LstatErrno, Occupied, path => unlink(path), StampNow);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The source's unlink reported a failure after the link was made. A remote filesystem can report one for
    /// an unlink that happened (a lost acknowledgement): with the source verifiably gone (<c>ENOENT</c>) and the
    /// target there, the move has landed. Only while the source is verifiably still there is the target link
    /// taken back. When the source cannot be looked at (<c>EIO</c>, <c>ESTALE</c>) both names stay, since the
    /// target may be the last one left; it is stamped with the current time, so a trash purge that finds it with
    /// no record (the caller reads the move as failed) gives it a full retention period instead of its old write time.
    /// That outcome is <see cref="MoveOutcome.Indeterminate"/>, so a caller does not read it as landed from a second look.
    /// </summary>
    /// <param name="lstatErrno">0 when the path can be looked at, else the errno looking at it gave.</param>
    internal static MoveOutcome AfterFailedUnlink(string source, string target, int errno, Func<string, int> lstatErrno,
        Func<string, bool> occupied, Action<string> removeTarget, Action<string> stampTarget)
    {
        var probe = lstatErrno(source);
        if (probe == Enoent)
        {
            return occupied(target) ? new MoveOutcome(MoveResult.Moved) : FromErrno(errno, "unlink");
        }

        if (probe == 0)
        {
            removeTarget(target);
            return FromErrno(errno, "unlink");
        }

        stampTarget(target);
        return new MoveOutcome(MoveResult.Failed, new IOException($"lstat failed with errno {probe}"), Indeterminate: true);
    }

    private static void StampNow(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int LstatErrno(string path)
    {
        try
        {
            return lstat(path, new byte[256]) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        catch (EntryPointNotFoundException)
        {
            return Occupied(path) ? 0 : Enoent;
        }
    }

    private static MoveOutcome CheckThenRename(string source, string target)
    {
        if (Occupied(target))
        {
            return new MoveOutcome(MoveResult.TargetExists);
        }

        return rename(source, target) == 0
            ? new MoveOutcome(MoveResult.Moved, Racy: true)
            : FromErrno(Marshal.GetLastPInvokeError(), "rename");
    }

    private static MoveOutcome FromErrno(int errno, string call) => errno switch
    {
        Eexist => new MoveOutcome(MoveResult.TargetExists),
        Exdev => new MoveOutcome(MoveResult.CrossVolume),
        _ => new MoveOutcome(MoveResult.Failed, new IOException($"{call} failed with errno {errno}"))
    };

    /// <summary>
    /// Same device and inode, read from the first two fields of <c>struct stat</c>, which are 64-bit
    /// on both 64-bit Linux layouts (x86-64 and the generic one arm64 uses). Anywhere else, false.
    /// </summary>
    private static bool SameFile(string a, string b)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
        {
            return false;
        }

        try
        {
            var first = new byte[256];
            var second = new byte[256];
            return lstat(a, first) == 0 && lstat(b, second) == 0 &&
                   first.AsSpan(0, 16).SequenceEqual(second.AsSpan(0, 16));
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// The device a directory is on (<c>st_dev</c>, following a symlinked directory), so a cache keyed by it notices
    /// a filesystem mounted over the path. Null where it cannot be read: off 64-bit Linux, or a libc without
    /// <c>lstat</c>.
    /// </summary>
    public static ulong? DeviceOf(string directory)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
        {
            return null;
        }

        try
        {
            var buffer = new byte[256];
            return lstat(Path.Combine(directory, "."), buffer) == 0 ? BitConverter.ToUInt64(buffer, 0) : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

#pragma warning disable SYSLIB1054, IDE1006 // libc names kept as-is, see FileLinker
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int renameat2(int oldDirFd, string oldPath, int newDirFd, string newPath, uint flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int link(string oldPath, string newPath);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int unlink(string path);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int rename(string oldPath, string newPath);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int lstat(string path, [Out] byte[] buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
