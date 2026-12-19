using System.ComponentModel;
using System.Runtime.Versioning;

namespace Maki.Core.Storage;

public enum MoveResult { Moved, TargetExists, CrossVolume, Failed }

public readonly record struct MoveOutcome(MoveResult Result, Exception? Error = null, bool Racy = false, bool Indeterminate = false);

// Same-volume atomic rename that refuses cross-volume copies and (for Move) never overwrites target.
public static class SameVolumeMove
{
    private const int ErrorNotSameDevice = 17, ErrorFileExists = 80, ErrorAlreadyExists = 183;
    private const uint MoveFileReplaceExisting = 0x1, MoveFileWriteThrough = 0x8;
    private const int Eperm = 1, Enoent = 2, Eexist = 17, Exdev = 18, Einval = 22, Enosys = 38, Eopnotsupp = 95;
    private const int AtFdcwd = -100;
    private const uint RenameNoreplace = 1;

    public static MoveOutcome Move(string source, string target, bool allowLinkFallback = true)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? MoveWindows(source, target)
                : MoveUnix(source, target, allowLinkFallback);
        }
        catch (DllNotFoundException ex) { return new(MoveResult.Failed, ex); }
    }

    public static MoveOutcome Replace(string source, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (MoveFileEx(Extended(source), Extended(target), MoveFileReplaceExisting | MoveFileWriteThrough))
                    return new(MoveResult.Moved);
                var code = Marshal.GetLastPInvokeError();
                return code == ErrorNotSameDevice ? new(MoveResult.CrossVolume) : new(MoveResult.Failed, new Win32Exception(code));
            }
            return rename(source, target) == 0 ? new(MoveResult.Moved) : FromErrno(Marshal.GetLastPInvokeError(), "rename");
        }
        catch (DllNotFoundException ex) { return new(MoveResult.Failed, ex); }
    }

    public static bool Landed(string source, string target) => !Occupied(source) && Occupied(target);

    public static bool Done(MoveOutcome outcome, string source, string target) =>
        outcome.Result == MoveResult.Moved || (!outcome.Indeterminate && Landed(source, target));

    public static bool Occupied(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    [SupportedOSPlatform("windows")]
    private static MoveOutcome MoveWindows(string source, string target)
    {
        if (MoveFileEx(Extended(source), Extended(target), MoveFileWriteThrough))
            return new(MoveResult.Moved);

        var code = Marshal.GetLastPInvokeError();
        return code switch
        {
            ErrorNotSameDevice => new(MoveResult.CrossVolume),
            ErrorFileExists or ErrorAlreadyExists => new(MoveResult.TargetExists),
            _ => new(MoveResult.Failed, new Win32Exception(code))
        };
    }

    public static string Extended(string path)
    {
        if (path.Length < 240 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static MoveOutcome MoveUnix(string source, string target, bool allowLinkFallback) =>
        Chain(() => RenameNoReplace(source, target), () => LinkThenUnlink(source, target),
            () => CheckThenRename(source, target), allowLinkFallback);

    internal static MoveOutcome Chain(
        Func<MoveOutcome?> renameNoReplace, Func<MoveOutcome?> linkThenUnlink, Func<MoveOutcome> checkThenRename,
        bool allowLinkFallback) =>
        renameNoReplace() ?? (allowLinkFallback ? linkThenUnlink() : null) ?? checkThenRename();

    private static MoveOutcome? RenameNoReplace(string source, string target)
    {
        try
        {
            if (renameat2(AtFdcwd, source, AtFdcwd, target, RenameNoreplace) == 0)
                return new MoveOutcome(MoveResult.Moved);
        }
        catch (EntryPointNotFoundException) { return null; }
        return FromRenameErrno(Marshal.GetLastPInvokeError());
    }

    internal static MoveOutcome? FromRenameErrno(int errno) =>
        errno is Einval or Enosys or Eopnotsupp ? null : FromErrno(errno, "renameat2");

    private static MoveOutcome? LinkThenUnlink(string source, string target)
    {
        try
        {
            if (link(source, target) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is Eperm or Eopnotsupp) return null;
                // NFS retransmit can report EEXIST when the link actually succeeded.
                if (errno != Eexist || !SameFile(source, target))
                    return FromErrno(errno, "link");
            }

            if (unlink(source) == 0)
                return new MoveOutcome(MoveResult.Moved);

            return AfterFailedUnlink(source, target, Marshal.GetLastPInvokeError(), LstatErrno, Occupied, p => unlink(p), StampNow);
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    // Disambiguate unlink errors after linking: ENOENT+target means landed; probe==0 means source stayed so roll back target;
    // otherwise keep both names, touch target so trash purge retains it, and report Indeterminate.
    internal static MoveOutcome AfterFailedUnlink(
        string source, string target, int errno, Func<string, int> lstatErrno,
        Func<string, bool> occupied, Action<string> removeTarget, Action<string> stampTarget)
    {
        var probe = lstatErrno(source);
        if (probe == Enoent)
            return occupied(target) ? new(MoveResult.Moved) : FromErrno(errno, "unlink");
        if (probe == 0)
        {
            removeTarget(target);
            return FromErrno(errno, "unlink");
        }
        stampTarget(target);
        return new(MoveResult.Failed, new IOException($"lstat failed with errno {probe}"), Indeterminate: true);
    }

    private static void StampNow(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static int LstatErrno(string path)
    {
        try { return lstat(path, new byte[256]) == 0 ? 0 : Marshal.GetLastPInvokeError(); }
        catch (EntryPointNotFoundException) { return Occupied(path) ? 0 : Enoent; }
    }

    private static MoveOutcome CheckThenRename(string source, string target) =>
        Occupied(target)
            ? new(MoveResult.TargetExists)
            : rename(source, target) == 0
                ? new(MoveResult.Moved, Racy: true)
                : FromErrno(Marshal.GetLastPInvokeError(), "rename");

    private static MoveOutcome FromErrno(int errno, string call) => errno switch
    {
        Eexist => new(MoveResult.TargetExists),
        Exdev => new(MoveResult.CrossVolume),
        _ => new(MoveResult.Failed, new IOException($"{call} failed with errno {errno}"))
    };

    private static bool SameFile(string a, string b)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
            return false;
        try
        {
            var first = new byte[256];
            var second = new byte[256];
            // First 16 bytes of struct stat are 64-bit st_dev + st_ino on Linux x86_64 and arm64.
            return lstat(a, first) == 0 && lstat(b, second) == 0 && first.AsSpan(0, 16).SequenceEqual(second.AsSpan(0, 16));
        }
        catch (EntryPointNotFoundException) { return false; }
    }

    public static ulong? DeviceOf(string directory)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
            return null;
        try
        {
            var buffer = new byte[256];
            return lstat(Path.Combine(directory, "."), buffer) == 0 ? BitConverter.ToUInt64(buffer, 0) : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

#pragma warning disable SYSLIB1054, IDE1006 // libc names kept as-is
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
