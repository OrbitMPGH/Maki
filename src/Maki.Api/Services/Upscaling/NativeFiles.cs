using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

/// <summary>Two libc calls .NET has no API for: <c>fsync</c> on a folder, and a device node's major:minor. Linux only; elsewhere they do nothing.</summary>
internal static unsafe class NativeFiles
{
    private const int AtFdCwd = -100;
    private const uint StatxBasicStats = 0x7ff;

    /// <summary>Makes a rename or a new entry in <paramref name="folder"/> durable. Best effort.</summary>
    public static void FlushDirectory(string folder)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            var fd = Open(folder, 0);
            if (fd < 0)
            {
                return;
            }

            try
            {
                _ = Fsync(fd);
            }
            finally
            {
                _ = Close(fd);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    /// <summary>The <c>major:minor</c> of a device node, as sysfs writes it in a device's <c>dev</c> file; null when it is not a device or cannot be read.</summary>
    public static string? DeviceNumber(string node)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            // struct statx has one layout on every architecture: stx_rdev_major at 128, stx_rdev_minor at 132.
            var buffer = stackalloc byte[256];
            if (Statx(AtFdCwd, node, 0, StatxBasicStats, buffer) != 0)
            {
                return null;
            }

            var major = *(uint*)(buffer + 128);
            var minor = *(uint*)(buffer + 132);
            return major == 0 && minor == 0 ? null : $"{major}:{minor}";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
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
