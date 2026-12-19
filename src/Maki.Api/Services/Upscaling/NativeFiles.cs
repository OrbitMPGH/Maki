using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

// Linux-only libc helpers (directory fsync and device major:minor); no-op elsewhere.
internal static unsafe class NativeFiles
{
    private const int AtFdCwd = -100;
    private const uint StatxBasicStats = 0x7ff;

    public static void FlushDirectory(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var fd = Open(folder, 0);
            if (fd < 0) return;
            try { _ = Fsync(fd); }
            finally { _ = Close(fd); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static string? DeviceNumber(string node)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            // struct statx has one layout on every arch: stx_rdev_major at 128, stx_rdev_minor at 132.
            var buffer = stackalloc byte[256];
            if (Statx(AtFdCwd, node, 0, StatxBasicStats, buffer) != 0) return null;
            var major = *(uint*)(buffer + 128);
            var minor = *(uint*)(buffer + 132);
            return major == 0 && minor == 0 ? null : $"{major}:{minor}";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* buffer);
}
