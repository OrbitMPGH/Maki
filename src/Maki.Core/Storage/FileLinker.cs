using System.Runtime.Versioning;

namespace Maki.Core.Storage;

public enum FilePlacement { Hardlinked, Copied }

public static class FileLinker
{
    public static FilePlacement Place(string source, string target, bool preferHardlink)
    {
        if (preferHardlink && TryHardlink(source, target))
            return FilePlacement.Hardlinked;

        CopyThroughPartial(source, target);
        return FilePlacement.Copied;
    }

    private static void CopyThroughPartial(string source, string target)
    {
        if (File.Exists(target))
            throw new IOException($"The file '{target}' already exists.");

        var partial = target + ".partial";
        try
        {
            File.Copy(source, partial, overwrite: true);
            File.Move(partial, target);
        }
        catch
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static bool TryHardlink(string source, string target)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? CreateHardLink(SameVolumeMove.Extended(target), SameVolumeMove.Extended(source), IntPtr.Zero)
                : link(source, target) == 0;
        }
        catch (Exception) { return false; }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

#pragma warning disable SYSLIB1054, IDE1006 // libc name kept as-is
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int link(string oldPath, string newPath);
#pragma warning restore SYSLIB1054, IDE1006
}
