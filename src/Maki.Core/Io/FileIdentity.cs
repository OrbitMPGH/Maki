using System.Runtime.Versioning;
using Maki.Core.Paths;
using Microsoft.Win32.SafeHandles;

namespace Maki.Core.Io;

public enum FileSameness { Different, Same, Unknown }

/// <summary>Checks whether two paths open the same file via OS file identity; treat Unknown as Same.</summary>
public static class FileIdentity
{
    private const int FileBasicInfoClass = 0;

    private static bool IsLinux64 =>
        OperatingSystem.IsLinux() && Environment.Is64BitProcess &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    public static FileSameness Compare(string a, string b)
    {
        var fullA = Path.GetFullPath(a);
        var fullB = Path.GetFullPath(b);
        if (string.Equals(fullA, fullB, StringComparison.Ordinal)) return FileSameness.Same;

        // CIFS without serverino and FUSE mounts can invent an inode per spelling; check directory listing.
        if (string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase) && File.Exists(fullA) && File.Exists(fullB))
        {
            try { return LibraryPaths.IsSameFile(fullA, fullB) ? FileSameness.Same : FileSameness.Different; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return FileSameness.Same; }
        }

        return Of(a) is { } first && Of(b) is { } second
            ? (first == second ? FileSameness.Same : FileSameness.Different)
            : FileSameness.Unknown;
    }

    private static (ulong Device, ulong Index)? Of(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return OfWindows(path);
            if (IsLinux64)
            {
                // First two fields of struct stat are 64-bit on x64 and arm64.
                var buffer = new byte[256];
                return stat(path, buffer) == 0 ? (BitConverter.ToUInt64(buffer, 0), BitConverter.ToUInt64(buffer, 8)) : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException
            or DllNotFoundException or ArgumentException or NotSupportedException)
        {
        }

        return null;
    }

    internal static (ulong Device, ulong Index)? OfHandle(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return OfWindowsHandle(handle);
            if (IsLinux64)
            {
                Span<byte> buffer = stackalloc byte[256];
                var addedRef = false;
                try
                {
                    handle.DangerousAddRef(ref addedRef);
                    var fd = (int)handle.DangerousGetHandle();
                    unsafe
                    {
                        fixed (byte* ptr = buffer)
                            if (fstat(fd, ptr) != 0) return null;
                    }

                    var ino = BitConverter.ToUInt64(buffer[8..]);
                    return ino == 0 ? null : (BitConverter.ToUInt64(buffer), ino);
                }
                finally { if (addedRef) handle.DangerousRelease(); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException
            or DllNotFoundException or ArgumentException or NotSupportedException or ObjectDisposedException)
        {
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static (ulong, ulong)? OfWindows(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return OfWindowsHandle(handle);
    }

    [SupportedOSPlatform("windows")]
    private static (ulong, ulong)? OfWindowsHandle(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) return null;
        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        // Network filesystems that report 0 would make every file collide.
        return index == 0 ? null : (info.VolumeSerialNumber, index);
    }

    // NTFS ChangeTime advances on writes/metadata updates even when LastWriteTimeUtc is preserved.
    internal static long ChangeTimeTicks(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            return GetFileInformationByHandleEx(handle, FileBasicInfoClass, out var info, (uint)Marshal.SizeOf<FileBasicInfo>())
                ? info.ChangeTime
                : 0;
        }
        catch { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

#pragma warning disable SYSLIB1054, IDE1006 // native names kept as-is, see FileLinker
    [SupportedOSPlatform("windows"), DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [SupportedOSPlatform("windows"), DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass,
        out FileBasicInfo information, uint bufferSize);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int stat(string path, [Out] byte[] buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int fstat(int fd, byte* buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
