using System.Runtime.InteropServices;

namespace Maki.Core.Paths;

/// <summary>
/// <c>stat</c> on macOS. On Intel the plain symbol still fills the old struct with a 32-bit inode, and the one
/// everything is compiled against has a suffix; Apple silicon only ever had the new one.
/// </summary>
internal static class Darwin
{
    public static int Stat(string path, byte[] buffer) =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 ? stat64(path, buffer) : stat(path, buffer);

    public static unsafe int FStat(int fd, byte* buffer) =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 ? fstat64(fd, buffer) : fstat(fd, buffer);

#pragma warning disable SYSLIB1054, IDE1006 // libc names kept as-is, see FileLinker
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int stat(string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int stat64(string path, [Out] byte[] buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int fstat(int fd, byte* buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern unsafe int fstat64(int fd, byte* buffer);
#pragma warning restore SYSLIB1054, IDE1006
}
