using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Maki.Core.Paths;

public static class HardLinks
{
    public static int? Count(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return GetFileInformationByHandle(handle, out var info) ? (int)info.NumberOfLinks : null;
            }

            if (OperatingSystem.IsLinux())
            {
                // x86_64 has 64-bit st_nlink at offset 16; arm64 has 32-bit st_nlink at offset 20.
                var buffer = new byte[256];
                if (stat(path, buffer) != 0) return null;
                return RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => (int)BitConverter.ToInt64(buffer, 16),
                    Architecture.Arm64 => BitConverter.ToInt32(buffer, 20),
                    _ => null,
                };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    public static bool IsShared(string path) => Count(path) > 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

#pragma warning disable SYSLIB1054, IDE1006
    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int stat(string path, [Out] byte[] buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
