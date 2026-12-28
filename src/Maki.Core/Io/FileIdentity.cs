using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Maki.Core.Paths;
using Microsoft.Win32.SafeHandles;

namespace Maki.Core.Io;

public enum FileSameness
{
    Different,
    Same,
    Unknown,
}

/// <summary>
/// Whether two paths open one file, from the filesystem's own identity: device and inode on Linux and macOS,
/// volume serial and file index on Windows. Path strings cannot answer it: two roots can name one
/// share (<c>Z:\Manga</c> and <c>\\nas\manga</c>), and a case-insensitive mount opens two spellings
/// as one file. Anything that acts on "these are two copies" must treat <see cref="FileSameness.Unknown"/>
/// as the same file.
/// </summary>
public static class FileIdentity
{
    public static FileSameness Compare(string a, string b)
    {
        var fullA = Path.GetFullPath(a);
        var fullB = Path.GetFullPath(b);
        if (string.Equals(fullA, fullB, StringComparison.Ordinal))
        {
            return FileSameness.Same;
        }

        // CIFS without serverino and FUSE mounts invent an inode per name, so two spellings of one
        // file can carry two numbers. Only a listing that holds both spellings proves two files.
        if (string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase) && File.Exists(fullA) && File.Exists(fullB))
        {
            try
            {
                return LibraryPaths.IsSameFile(fullA, fullB) ? FileSameness.Same : FileSameness.Different;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return FileSameness.Same;
            }
        }

        if (Of(a) is not { } first || Of(b) is not { } second)
        {
            return FileSameness.Unknown;
        }

        return first == second ? FileSameness.Same : FileSameness.Different;
    }

    private static (ulong Device, ulong Index)? Of(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return OfWindows(path);
            }

            if (OperatingSystem.IsLinux() && Environment.Is64BitProcess &&
                RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
            {
                // The first two fields of struct stat, 64-bit on both layouts.
                var buffer = new byte[256];
                return stat(path, buffer) == 0
                    ? (BitConverter.ToUInt64(buffer, 0), BitConverter.ToUInt64(buffer, 8))
                    : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                var buffer = new byte[256];
                return Darwin.Stat(path, buffer) == 0
                    ? (BitConverter.ToUInt32(buffer, 0), BitConverter.ToUInt64(buffer, 8))
                    : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException
                                       or DllNotFoundException or ArgumentException or NotSupportedException)
        {
        }

        return null;
    }

    /// <summary>Filesystem identity read directly from an already-opened handle, or null when unavailable.</summary>
    internal static (ulong Device, ulong Index)? OfHandle(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return OfWindowsHandle(handle);
            }

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() && Environment.Is64BitProcess &&
                RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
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
                        {
                            if ((OperatingSystem.IsMacOS() ? Darwin.FStat(fd, ptr) : fstat(fd, ptr)) != 0) return null;
                        }
                    }

                    var dev = OperatingSystem.IsMacOS() ? BitConverter.ToUInt32(buffer) : BitConverter.ToUInt64(buffer);
                    var ino = BitConverter.ToUInt64(buffer[8..]);
                    return ino == 0 ? null : (dev, ino);
                }
                finally
                {
                    if (addedRef) handle.DangerousRelease();
                }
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
        if (!GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        // Some network filesystems report no index at all, which would make every file the same.
        return index == 0 ? null : (info.VolumeSerialNumber, index);
    }

    /// <summary>
    /// Kernel-maintained metadata change timestamp (NTFS <c>ChangeTime</c>) from an open handle on
    /// Windows, or 0 where unavailable. Advances on writes and timestamp updates even when a caller
    /// preserves <c>LastWriteTimeUtc</c>.
    /// </summary>
    internal static long ChangeTimeTicks(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            return GetFileInformationByHandleEx(handle, FileBasicInfoClass, out var info, (uint)Marshal.SizeOf<FileBasicInfo>())
                ? info.ChangeTime
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private const int FileBasicInfoClass = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

#pragma warning disable SYSLIB1054, IDE1006 // native names kept as-is, see FileLinker
    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass,
        out FileBasicInfo information, uint bufferSize);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int stat(string path, [Out] byte[] buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int fstat(int fd, byte* buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
